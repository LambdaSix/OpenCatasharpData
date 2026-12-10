using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenCatasharpData.Models;

namespace OpenCatasharpData.Resolution;

/// <summary>Raised for a patch CDDA would reject; the resolver turns it into an error diagnostic.</summary>
internal sealed class CddaPatchException(string path, string message) : Exception(message)
{
    public string Path { get; } = path;
}

/// <summary>
/// Applies one child record's relative, proportional, extend and delete directives to its
/// inherited JSON, following CDDA's loader rules for each kind of member. Works on deep-cloned
/// nodes only.
/// </summary>
internal sealed partial class CddaJsonPatch
{
    private static readonly string[] AggregateDamageKeys = ["all", "physical", "non_physical"];

    // damage_unit members and their values when a damage entry omits them.
    private static readonly Dictionary<string, float> DamageUnitDefaults = new(StringComparer.Ordinal)
    {
        ["amount"] = 0f,
        ["armor_penetration"] = 0f,
        ["armor_multiplier"] = 1f,
        ["damage_multiplier"] = 1f,
        ["constant_armor_multiplier"] = 1f,
        ["constant_damage_multiplier"] = 1f
    };

    // Relative damage adds these; CDDA's damage_unit += leaves constant_armor_multiplier alone.
    private static readonly string[] RelativeDamageFields =
        ["amount", "armor_penetration", "armor_multiplier", "damage_multiplier", "constant_damage_multiplier"];

    private readonly CddaInheritanceProfile _profile;
    private readonly CddaResolverOptions _options;
    private readonly CddaSourceRecord _source;
    private readonly List<CddaResolutionDiagnostic> _diagnostics;
    private readonly List<CddaAppliedPatch> _applied;

    public CddaJsonPatch(
        CddaInheritanceProfile profile, CddaResolverOptions options, CddaSourceRecord source,
        List<CddaResolutionDiagnostic> diagnostics, List<CddaAppliedPatch> applied)
    {
        _profile = profile;
        _options = options;
        _source = source;
        _diagnostics = diagnostics;
        _applied = applied;
    }

    public static readonly string[] Directives = ["relative", "proportional", "extend", "delete"];

    public static JsonObject? DirectiveObject(JsonObject child, string directive) =>
        child.TryGetPropertyValue(directive, out var node) switch
        {
            false => null,
            true when node is JsonObject map => map,
            _ => throw new CddaPatchException(directive, $"'{directive}' must be a JSON object.")
        };

    /// <summary>Applies relative and proportional to members the child does not set itself.</summary>
    public void ApplyArithmetic(JsonObject effective, JsonObject child)
    {
        var relative = DirectiveObject(child, "relative");
        var proportional = DirectiveObject(child, "proportional");
        var members = (proportional?.Select(member => member.Key) ?? [])
            .Concat(relative?.Select(member => member.Key) ?? [])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var readsArmor = ReadsArmorSlot(child);
        foreach (var name in members)
        {
            if (SkipsForArmorSlot(name, readsArmor, proportional?.ContainsKey(name) == true ? "proportional" : "relative"))
                continue;

            // CDDA reads an explicit value first and then skips both directives for that member.
            if (child.ContainsKey(name))
            {
                var ignored = (relative?.ContainsKey(name) == true, proportional?.ContainsKey(name) == true) switch
                {
                    (true, true) => "'relative' and 'proportional' are",
                    (false, true) => "'proportional' is",
                    _ => "'relative' is"
                };
                Warn(name, $"{ignored} ignored because the record sets '{name}' itself, as in CDDA.");
                continue;
            }
            RejectMandatory(name, proportional?.ContainsKey(name) == true ? "proportional" : "relative");

            if (_profile.UnpatchableMembers.Contains(name))
            {
                Warn(name, "CDDA stores this member as an optional value, which relative and proportional " +
                           "cannot change; it reports the directive and leaves the value unchanged.");
                continue;
            }

            if (proportional is not null && proportional.TryGetPropertyValue(name, out var factor))
            {
                if (relative?.ContainsKey(name) == true)
                    Warn(name, "Both relative and proportional are given; CDDA applies proportional and ignores relative.");
                ApplyMember(effective, name, factor, CddaPatchOperation.Proportional);
            }
            else
            {
                ApplyMember(effective, name, relative![name], CddaPatchOperation.Relative);
            }
        }
    }

    /// <summary>Applies extend (or delete) to inherited containers.</summary>
    public void ApplyContainers(JsonObject effective, JsonObject child, bool delete)
    {
        var directive = delete ? "delete" : "extend";
        var patch = DirectiveObject(child, directive);
        if (patch is null) return;

        var readsArmor = ReadsArmorSlot(child);
        foreach (var (name, value) in patch)
        {
            if (SkipsForArmorSlot(name, readsArmor, directive)) continue;
            if (child.ContainsKey(name))
            {
                Warn(name, $"'{directive}' is ignored because the record sets '{name}' itself, as in CDDA.");
                continue;
            }
            RejectMandatory(name, directive);

            if (!effective.TryGetPropertyValue(name, out var inherited) || inherited is null)
            {
                if (delete)
                    Warn(name, "Nothing to delete: the parent does not set this member.");
                else
                    effective[name] = value is JsonArray or JsonObject ? value.DeepClone() : new JsonArray(value?.DeepClone());
                continue;
            }

            if (_profile.KeyedLists.TryGetValue(name, out var keyKind))
                effective[name] = delete
                    ? DeleteKeyed(name, inherited, value, keyKind)
                    : ExtendKeyed(name, inherited, value, keyKind);
            else if (_profile.MergeOnExtendMembers.Contains(name))
                MergeOnExtend(name, inherited, value, delete);
            else if (_profile.MapMembers.Contains(name))
                ApplyMapMember(name, inherited, value, delete);
            else if (inherited is JsonArray list)
                ApplyList(name, list, value, delete);
            else if (inherited is JsonObject inheritedObject && value is JsonObject update && !_profile.StrictObjectContainers)
                MergeLegacy(inheritedObject, update, delete, name);
            else
                throw new CddaPatchException(name,
                    $"CDDA does not support '{directive}' on this member; it is not a list or map.");
        }
    }

    private void RejectMandatory(string name, string directive)
    {
        if (_profile.MandatoryMembers.Contains(name))
            throw new CddaPatchException(name, $"CDDA reads '{name}' as mandatory, which does not allow '{directive}'.");
    }

    private void ApplyMember(JsonObject effective, string name, JsonNode? operand, CddaPatchOperation operation)
    {
        // CDDA patches the member's default when no ancestor sets it.
        if ((!effective.TryGetPropertyValue(name, out var inherited) || inherited is null) &&
            (inherited = _profile.DefaultOf(name)) is null)
        {
            ReportMissing(name, operand, operation);
            return;
        }

        if (_profile.KeyedLists.TryGetValue(name, out var keyKind))
        {
            if (operation == CddaPatchOperation.Proportional || keyKind != CddaKeyedListKind.Quality)
                throw new CddaPatchException(name, $"CDDA does not support {Verb(operation)} on this list.");
            effective[name] = RelativeQualities(name, inherited, operand);
        }
        else if (_profile.MeleeDamageMembers.Contains(name))
        {
            effective[name] = PatchMeleeDamage(name, inherited, operand, operation);
        }
        else if (IsDamageInstance(inherited) && operand is JsonObject or JsonArray)
        {
            effective[name] = operation == CddaPatchOperation.Proportional
                ? ProportionalDamage(name, inherited, operand)
                : RelativeDamage(name, inherited, operand);
        }
        else
        {
            effective[name] = PatchValue(name, inherited, operand, operation);
        }
    }

    private JsonNode? PatchValue(string path, JsonNode inherited, JsonNode? operand, CddaPatchOperation operation)
    {
        if (operand is JsonObject changes)
        {
            if (inherited is not JsonObject inheritedObject)
                throw new CddaPatchException(path, $"An object {Verb(operation)} needs an inherited object.");

            var result = (JsonObject)inheritedObject.DeepClone();
            foreach (var (key, value) in changes)
            {
                var childPath = $"{path}.{key}";
                if (!result.TryGetPropertyValue(key, out var previous) || previous is null)
                {
                    ReportMissing(childPath, value, operation);
                    continue;
                }
                result[key] = PatchValue(childPath, previous, value, operation);
            }
            return result;
        }

        if (operand is null)
            throw new CddaPatchException(path, $"A null {Verb(operation)} operand is not valid.");

        if (IsString(operand) && operation == CddaPatchOperation.Relative && !IsString(inherited))
            throw new CddaPatchException(path, "Invalid adder: a unit string cannot be added to a plain number.");

        // Discriminators such as damage_type select an entry rather than change it.
        if (IsString(operand) && !TryUnitOperand(operand, out _))
        {
            if (JsonNode.DeepEquals(inherited, operand)) return inherited.DeepClone();
            throw new CddaPatchException(path, "String discriminator does not match the inherited value.");
        }

        return operation == CddaPatchOperation.Proportional
            ? Proportional(path, inherited, operand)
            : Relative(path, inherited, operand);
    }

    private JsonNode? Proportional(string path, JsonNode inherited, JsonNode factorNode)
    {
        if (!TryNumber(factorNode, out var factor, out var exactFactor))
            throw new CddaPatchException(path, "Invalid scalar: proportional needs a number.");
        if (factor <= 0 || factor == 1)
        {
            Warn(path, $"Invalid scalar {Format(factor)}; CDDA reports it and leaves the value unchanged.");
            return inherited.DeepClone();
        }

        if (TryNumber(inherited, out var value, out var exactValue))
        {
            var kind = NumericKind(path);
            var product = value * factor;
            JsonNode result = kind switch
            {
                CddaNumericKind.Integer => JsonValue.Create((long)Math.Truncate(product)),
                CddaNumericKind.Real => JsonValue.Create((float)product),
                CddaNumericKind.FlooredReal => JsonValue.Create(MathF.Floor((float)product)),
                _ => JsonValue.Create(product)
            };
            Record(path, CddaPatchOperation.Proportional, inherited, factorNode, result, exactValue * exactFactor, kind);
            return result;
        }

        if (IsString(inherited))
        {
            var (family, quantity) = ParseUnits(path, inherited, null);
            // CDDA multiplies the integer base amount in double precision and truncates.
            var scaled = (long)Math.Truncate(quantity.BaseAmount * factor);
            JsonNode result = JsonValue.Create(family.Format(scaled));
            Record(path, CddaPatchOperation.Proportional, inherited, factorNode, result,
                quantity.BaseAmount * exactFactor, null);
            return result;
        }

        throw new CddaPatchException(path, "Proportional cannot be applied to this value.");
    }

    private JsonNode? Relative(string path, JsonNode inherited, JsonNode adderNode)
    {
        if (IsString(inherited) || IsString(adderNode))
        {
            if (!IsString(inherited) || !IsString(adderNode))
                throw new CddaPatchException(path, "Invalid adder: unit strings can only be added to unit strings.");
            var (family, baseQuantity) = ParseUnits(path, inherited, null);
            var (_, adder) = ParseUnits(path, adderNode, family);
            var sum = checked(baseQuantity.BaseAmount + adder.BaseAmount);
            JsonNode result = JsonValue.Create(family.Format(sum));
            Record(path, CddaPatchOperation.Relative, inherited, adderNode, result, sum, null);
            return result;
        }

        if (!TryNumber(inherited, out var value, out var exactValue))
            throw new CddaPatchException(path, "Relative cannot be applied to this value.");
        if (!TryNumber(adderNode, out var addend, out var exactAddend))
            throw new CddaPatchException(path, "Invalid adder: relative needs a number.");

        var kind = NumericKind(path);
        JsonNode resultNode;
        switch (kind)
        {
            case CddaNumericKind.Integer:
                if (!IsIntegral(adderNode) || !IsIntegral(inherited))
                    throw new CddaPatchException(path, "Invalid adder: this member is an integer in CDDA.");
                resultNode = JsonValue.Create(checked((long)exactValue + (long)exactAddend));
                break;
            case CddaNumericKind.Real:
                resultNode = JsonValue.Create((float)value + (float)addend);
                break;
            case CddaNumericKind.FlooredReal:
                resultNode = JsonValue.Create(MathF.Floor((float)value + (float)addend));
                break;
            default:
                resultNode = IsIntegral(inherited) && IsIntegral(adderNode)
                    ? JsonValue.Create((long)(exactValue + exactAddend))
                    : JsonValue.Create(value + addend);
                break;
        }
        Record(path, CddaPatchOperation.Relative, inherited, adderNode, resultNode, exactValue + exactAddend, kind);
        return resultNode;
    }

    private CddaNumericKind? NumericKind(string path)
    {
        var kind = _profile.NumericKindOf(path, _options);
        if (kind is null)
            Warn(path, "The member's numeric type is not known, so the result is not rounded as CDDA would. " +
                       "Add it to CddaResolverOptions.NumericKinds.");
        return kind;
    }

    private (CddaUnitFamily Family, CddaParsedQuantity Quantity) ParseUnits(
        string path, JsonNode node, CddaUnitFamily? required)
    {
        var text = node.GetValue<string>();
        foreach (var family in required is null ? CddaUnitFamily.Patchable : [required])
            if (family.TryParse(text, out var quantity, out _))
                return (family, quantity);

        throw new CddaPatchException(path, required is null
            ? $"'{text}' is not a CDDA quantity with integer amounts and known unit symbols."
            : $"'{text}' is not a CDDA {required.Name} quantity.");
    }

    private static bool TryUnitOperand(JsonNode node, out CddaUnitFamily? family)
    {
        var text = node.GetValue<string>();
        foreach (var candidate in CddaUnitFamily.Patchable)
        {
            if (!candidate.TryParse(text, out _, out _)) continue;
            family = candidate;
            return true;
        }
        family = null;
        return false;
    }

    private static bool IsDamageUnit(JsonNode? node) =>
        node is JsonObject unit && unit.TryGetPropertyValue("damage_type", out var type) && type is not null && IsString(type);

    private static bool IsDamageInstance(JsonNode node) =>
        IsDamageUnit(node) || node is JsonArray { Count: > 0 } units && units.All(IsDamageUnit);

    private static IEnumerable<JsonObject> DamageUnits(JsonNode node) =>
        node is JsonArray units ? units.Cast<JsonObject>() : [(JsonObject)node];

    private JsonNode ProportionalDamage(string path, JsonNode inherited, JsonNode? operand)
    {
        if (operand is not JsonObject patch || !patch.TryGetPropertyValue("damage_type", out var typeNode) ||
            typeNode is null || !IsString(typeNode))
            throw new CddaPatchException(path, "No damage_type provided to proportional damage.");

        var result = inherited.DeepClone();
        var unit = DamageUnits(result).FirstOrDefault(entry => JsonNode.DeepEquals(entry["damage_type"], typeNode))
            ?? throw new CddaPatchException(path,
                $"Proportional damage modifies damage_type '{typeNode.GetValue<string>()}', which the parent does not have.");

        foreach (var (key, factorNode) in patch)
        {
            if (key == "damage_type") continue;
            var fieldPath = $"{path}.{key}";
            if (!DamageUnitDefaults.TryGetValue(key, out var fallback))
                throw new CddaPatchException(fieldPath, "Not a damage field CDDA can scale.");
            if (!TryNumber(factorNode!, out var factorValue, out var exactFactor))
                throw new CddaPatchException(fieldPath, "Proportional multiplier must be a number.");
            var factor = (float)factorValue;
            if (factor == 1 || factor < 0)
                throw new CddaPatchException(fieldPath, "Proportional multiplier must be a positive number other than 1.0.");

            var previous = unit[key];
            var (current, exactCurrent) = NumberOr(previous, fallback);
            JsonNode scaled = JsonValue.Create(current * factor);
            Record(fieldPath, CddaPatchOperation.Proportional, previous ?? JsonValue.Create(fallback),
                factorNode!, scaled, exactCurrent * exactFactor, CddaNumericKind.Real);
            unit[key] = scaled;

            if (key == "amount" && unit["barrels"] is JsonArray barrels)
                foreach (var barrel in barrels.OfType<JsonObject>())
                    barrel["amount"] = JsonValue.Create(NumberOr(barrel["amount"], 0f).Value * factor);
        }
        return result;
    }

    private JsonNode RelativeDamage(string path, JsonNode inherited, JsonNode? operand)
    {
        if (operand is null || !IsDamageInstance(operand))
            throw new CddaPatchException(path, "Relative damage must be a damage object or an array of them.");

        var result = inherited.DeepClone();
        foreach (var adder in DamageUnits(operand))
        {
            var type = adder["damage_type"]!;
            var targets = DamageUnits(result).Where(unit => JsonNode.DeepEquals(unit["damage_type"], type)).ToArray();
            if (targets.Length == 0)
            {
                Warn(path, $"The parent has no '{type.GetValue<string>()}' damage; CDDA adds nothing.");
                continue;
            }

            foreach (var (key, value) in adder)
            {
                if (key == "damage_type" || RelativeDamageFields.Contains(key)) continue;
                if (key == "constant_armor_multiplier")
                    Warn($"{path}.{key}", "CDDA does not add constant_armor_multiplier in relative damage.");
                else
                    throw new CddaPatchException($"{path}.{key}", "Not a damage field CDDA can add to.");
            }

            foreach (var target in targets)
            {
                foreach (var key in RelativeDamageFields)
                {
                    if (!adder.TryGetPropertyValue(key, out var addNode) || addNode is null) continue;
                    var fieldPath = $"{path}.{key}";
                    if (!TryNumber(addNode, out var addValue, out var exactAdd))
                        throw new CddaPatchException(fieldPath, "Invalid adder: relative needs a number.");

                    var addend = (float)addValue;
                    // CDDA treats an adder multiplier of exactly 1 as "not given".
                    if (key != "amount" && key != "armor_penetration" && addend == 1f)
                    {
                        addend = 0f;
                        exactAdd = 0m;
                    }

                    var previous = target[key];
                    var (current, exactCurrent) = NumberOr(previous, DamageUnitDefaults[key]);
                    JsonNode sum = JsonValue.Create(current + addend);
                    Record(fieldPath, CddaPatchOperation.Relative, previous ?? JsonValue.Create(DamageUnitDefaults[key]),
                        addNode, sum, exactCurrent + exactAdd, CddaNumericKind.Real);
                    target[key] = sum;
                }

                if (adder["amount"] is { } amountNode && target["barrels"] is JsonArray barrels &&
                    TryNumber(amountNode, out var barrelAdd, out _))
                    foreach (var barrel in barrels.OfType<JsonObject>())
                        barrel["amount"] = JsonValue.Create(NumberOr(barrel["amount"], 0f).Value + (float)barrelAdd);
            }
        }
        return result;
    }

    private JsonNode PatchMeleeDamage(string path, JsonNode inherited, JsonNode? operand, CddaPatchOperation operation)
    {
        if (inherited is not JsonObject map || operand is not JsonObject patch)
            throw new CddaPatchException(path, $"Melee damage {Verb(operation)} must be an object of damage types.");

        var result = (JsonObject)map.DeepClone();
        var inheritsAggregate = AggregateDamageKeys.Any(result.ContainsKey);
        foreach (var (key, valueNode) in patch)
        {
            if (!TryNumber(valueNode!, out _, out _))
                throw new CddaPatchException($"{path}.{key}", "Melee damage values must be numbers.");
            var resolvable = operation == CddaPatchOperation.Proportional
                ? key == "all" || result.ContainsKey(key) || !inheritsAggregate && !AggregateDamageKeys.Contains(key)
                : result.ContainsKey(key) && !AggregateDamageKeys.Contains(key) ||
                  !inheritsAggregate && !AggregateDamageKeys.Contains(key);
            if (!resolvable)
                throw new CddaPatchException($"{path}.{key}",
                    "Resolving this needs CDDA's damage-type registry (which types 'all', 'physical' and " +
                    "'non_physical' expand to), which JSON-level resolution does not have.");
        }

        foreach (var key in result.Select(member => member.Key).ToArray())
        {
            var operand1 = patch[key] ?? (operation == CddaPatchOperation.Proportional ? patch["all"] : null);
            var (current, exactCurrent) = NumberOr(result[key], 0f);
            float updated;
            if (operand1 is null)
            {
                updated = MathF.Floor(current);
            }
            else
            {
                TryNumber(operand1, out var operandValue, out var exactOperand);
                updated = operation == CddaPatchOperation.Proportional
                    ? MathF.Floor(current * (float)operandValue)
                    : MathF.Floor(current + (float)operandValue);
                Record($"{path}.{key}", operation, result[key]!, operand1, JsonValue.Create(updated),
                    operation == CddaPatchOperation.Proportional ? exactCurrent * exactOperand : exactCurrent + exactOperand,
                    CddaNumericKind.FlooredReal);
            }
            result[key] = JsonValue.Create(updated);
        }

        // A relative entry for a type the parent leaves at zero adds to that zero.
        if (operation == CddaPatchOperation.Relative)
            foreach (var (key, valueNode) in patch)
            {
                if (map.ContainsKey(key)) continue;
                TryNumber(valueNode!, out var addValue, out var exactAdd);
                var sum = MathF.Floor((float)addValue);
                result[key] = JsonValue.Create(sum);
                Record($"{path}.{key}", operation, JsonValue.Create(0), valueNode!, JsonValue.Create(sum), exactAdd,
                    CddaNumericKind.FlooredReal);
            }
        return result;
    }

    private JsonNode RelativeQualities(string path, JsonNode inherited, JsonNode? operand)
    {
        var result = inherited.DeepClone();
        foreach (var (key, levelNode) in KeyedEntries(path, operand, CddaKeyedListKind.Quality))
        {
            if (levelNode is null || !IsIntegral(levelNode))
                throw new CddaPatchException($"{path}.{key}", "Relative quality needs an integer level.");
            var add = levelNode.GetValue<long>();

            if (result is JsonObject map)
            {
                if (map[key] is not { } level)
                    throw new CddaPatchException($"{path}.{key}", "relative: no existing quality to modify.");
                map[key] = JsonValue.Create(checked(level.GetValue<long>() + add));
                Record($"{path}.{key}", CddaPatchOperation.Relative, level, levelNode, map[key]!,
                    level.GetValue<long>() + add, CddaNumericKind.Integer);
                continue;
            }

            var list = (JsonArray)result;
            var index = IndexOfKey(list, key, CddaKeyedListKind.Quality);
            if (index < 0)
                throw new CddaPatchException($"{path}.{key}", "relative: no existing quality to modify.");

            var entry = list[index]!.DeepClone();
            switch (list[index])
            {
                case JsonArray pair:
                    pair[1] = JsonValue.Create(checked(pair[1]!.GetValue<long>() + add));
                    break;
                case JsonObject qualityObject:
                    qualityObject["level"] = JsonValue.Create(checked(qualityObject["level"]!.GetValue<long>() + add));
                    break;
                default:
                    throw new CddaPatchException($"{path}.{key}", "relative: the inherited quality has no level.");
            }
            var previousLevel = entry is JsonArray previousPair ? previousPair[1]! : entry["level"]!;
            Record($"{path}.{key}", CddaPatchOperation.Relative, previousLevel, levelNode,
                list[index] is JsonArray updatedPair ? updatedPair[1]! : list[index]!["level"]!,
                previousLevel.GetValue<long>() + add, CddaNumericKind.Integer);
        }
        return result;
    }

    private JsonNode ExtendKeyed(string path, JsonNode inherited, JsonNode? value, CddaKeyedListKind kind)
    {
        var result = inherited.DeepClone();
        foreach (var (key, amount, entry) in KeyedEntriesWithSource(path, value, kind))
        {
            if (ContainsKey(result, key, kind))
                throw new CddaPatchException($"{path}.{key}", "extend: the parent already has this entry and CDDA rejects inserting it again.");

            switch (result)
            {
                case JsonObject map:
                    map[key] = amount?.DeepClone() ?? JsonValue.Create(1);
                    break;
                case JsonArray list:
                    list.Add(entry ?? new JsonArray(JsonValue.Create(key), amount?.DeepClone()));
                    break;
                default:
                    throw new CddaPatchException(path, "extend: the inherited value is not a list.");
            }
        }
        return result;
    }

    private JsonNode DeleteKeyed(string path, JsonNode inherited, JsonNode? value, CddaKeyedListKind kind)
    {
        var result = inherited.DeepClone();
        foreach (var (key, _) in KeyedEntries(path, value, kind))
        {
            var removed = result switch
            {
                JsonObject map => map.Remove(key),
                JsonArray list when IndexOfKey(list, key, kind) is var index and >= 0 => RemoveAt(list, index),
                _ => false
            };
            if (!removed)
                throw new CddaPatchException($"{path}.{key}", "delete: no entry with this id to delete.");
        }
        return result;
    }

    private static bool RemoveAt(JsonArray list, int index)
    {
        list.RemoveAt(index);
        return true;
    }

    private static bool ContainsKey(JsonNode container, string key, CddaKeyedListKind kind) => container switch
    {
        JsonObject map => map.ContainsKey(key),
        JsonArray list => IndexOfKey(list, key, kind) >= 0,
        _ => false
    };

    private static int IndexOfKey(JsonArray list, string key, CddaKeyedListKind kind)
    {
        for (var index = 0; index < list.Count; index++)
            if (EntryKey(list[index], kind) == key) return index;
        return -1;
    }

    private static string? EntryKey(JsonNode? entry, CddaKeyedListKind kind) => entry switch
    {
        JsonValue value when IsString(value) && kind != CddaKeyedListKind.Pair => value.GetValue<string>(),
        JsonArray { Count: 2 } pair when pair[0] is JsonValue id && IsString(id) => id.GetValue<string>(),
        JsonObject quality when kind == CddaKeyedListKind.Quality && quality["id"] is JsonValue id && IsString(id) =>
            id.GetValue<string>(),
        JsonObject inline when kind == CddaKeyedListKind.Weighted =>
            inline.Select(member => member.Value).OfType<JsonValue>().Where(IsString)
                .Select(id => id.GetValue<string>()).FirstOrDefault(),
        _ => null
    };

    private static IEnumerable<(string Key, JsonNode? Amount)> KeyedEntries(
        string path, JsonNode? value, CddaKeyedListKind kind) =>
        KeyedEntriesWithSource(path, value, kind).Select(entry => (entry.Key, entry.Amount));

    // Like CDDA, an array holds entries, an object (except for pairs) maps ids to amounts,
    // and anything else is a single entry.
    private static IEnumerable<(string Key, JsonNode? Amount, JsonNode? Entry)> KeyedEntriesWithSource(
        string path, JsonNode? value, CddaKeyedListKind kind)
    {
        if (value is JsonObject map && kind != CddaKeyedListKind.Pair)
        {
            foreach (var (key, amount) in map)
                yield return (key, amount, null);
            yield break;
        }

        JsonNode?[] entries = value is JsonArray array ? array.ToArray() : [value];
        foreach (var entry in entries)
        {
            var key = EntryKey(entry, kind)
                ?? throw new CddaPatchException(path, $"Cannot read an id from '{entry?.ToJsonString()}'.");
            JsonNode? amount = entry switch
            {
                JsonArray pair => pair[1],
                JsonObject quality when kind == CddaKeyedListKind.Quality => quality["level"],
                JsonObject inline => inline.Select(member => member.Value).FirstOrDefault(node => node is not null && !IsString(node)),
                _ => null
            };
            yield return (key, amount, entry?.DeepClone());
        }
    }

    private static void MergeOnExtend(string path, JsonNode inherited, JsonNode? value, bool delete)
    {
        if (delete)
            throw new CddaPatchException(path, "CDDA does not support 'delete' on this member.");
        if (inherited is not JsonObject target || value is not JsonObject update)
            throw new CddaPatchException(path, "extend on this member needs an object.");
        // CDDA re-reads the given members over the inherited ones, like a child record would.
        foreach (var (key, member) in update)
            target[key] = member?.DeepClone();
    }

    private static void ApplyMapMember(string path, JsonNode inherited, JsonNode? value, bool delete)
    {
        if (inherited is not JsonObject target)
            throw new CddaPatchException(path, "The inherited value is not an object.");

        if (!delete)
        {
            if (value is not JsonObject update)
                throw new CddaPatchException(path, "extend on a map needs an object.");
            foreach (var (key, member) in update)
                if (!target.TryAdd(key, member?.DeepClone()))
                    throw new CddaPatchException($"{path}.{key}", "extend: the key already exists and CDDA rejects inserting it again.");
            return;
        }

        var keys = value switch
        {
            JsonObject update => update.Select(member => member.Key).ToArray(),
            JsonArray names => names.Select(name => name?.GetValue<string>() ?? string.Empty).ToArray(),
            JsonValue single when IsString(single) => [single.GetValue<string>()],
            _ => throw new CddaPatchException(path, "delete on a map needs keys.")
        };
        foreach (var key in keys)
            if (!target.Remove(key))
                throw new CddaPatchException($"{path}.{key}", "delete: no such key to delete.");
    }

    private static void ApplyList(string path, JsonArray list, JsonNode? value, bool delete)
    {
        var entries = value is JsonArray array ? array.ToArray() : [value];
        var isSet = list.All(entry => entry is JsonValue && IsString(entry));
        foreach (var entry in entries)
        {
            var index = -1;
            for (var candidate = 0; candidate < list.Count; candidate++)
            {
                if (!JsonNode.DeepEquals(list[candidate], entry)) continue;
                index = candidate;
                break;
            }

            if (delete)
            {
                if (index < 0)
                    throw new CddaPatchException(path, $"delete: {entry?.ToJsonString()} is not in the inherited list.");
                list.RemoveAt(index);
            }
            else if (index < 0 || !isSet || entry is not JsonValue)
            {
                list.Add(entry?.DeepClone());
            }
        }
    }

    // Record types without member knowledge keep the original recursive merge.
    private static void MergeLegacy(JsonObject target, JsonObject patch, bool delete, string path)
    {
        foreach (var (key, value) in patch)
        {
            var fieldPath = $"{path}.{key}";
            if (!target.TryGetPropertyValue(key, out var previous))
            {
                if (!delete) target[key] = value?.DeepClone();
                continue;
            }

            if (previous is JsonArray list)
                ApplyList(fieldPath, list, value, delete);
            else if (previous is JsonObject inner && value is JsonObject update)
                MergeLegacy(inner, update, delete, fieldPath);
            else if (delete && JsonNode.DeepEquals(previous, value))
                target.Remove(key);
            else
                throw new CddaPatchException(fieldPath, $"Unsupported {(delete ? "delete" : "extend")} field shape.");
        }
    }

    private void ReportMissing(string path, JsonNode? operand, CddaPatchOperation operation) =>
        Warn(path, $"The parent does not set this member. CDDA applies {Verb(operation)} " +
                   $"{operand?.ToJsonString()} to the member's built-in default, which JSON-level " +
                   "resolution does not know, so it was not applied.");

    private void Warn(string path, string message) =>
        _diagnostics.Add(new CddaResolutionDiagnostic(CddaResolutionSeverity.Warning, _source, path, message));

    private void Record(string path, CddaPatchOperation operation, JsonNode inherited, JsonNode operand,
        JsonNode result, decimal exact, CddaNumericKind? kind) =>
        _applied.Add(new CddaAppliedPatch(path, operation, ToElement(inherited), ToElement(operand),
            ToElement(result), exact, kind));

    private static JsonElement ToElement(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }

    private static string Verb(CddaPatchOperation operation) =>
        operation == CddaPatchOperation.Proportional ? "proportional" : "relative";

    private static (float Value, decimal Exact) NumberOr(JsonNode? node, float fallback) =>
        node is not null && TryNumber(node, out var value, out var exact)
            ? ((float)value, exact)
            : (fallback, (decimal)fallback);

    internal static bool TryNumber(JsonNode node, out double value, out decimal exact)
    {
        value = 0;
        exact = 0;
        if (node is not JsonValue jsonValue || jsonValue.GetValueKind() != JsonValueKind.Number) return false;
        var text = node.ToJsonString();
        value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out exact))
            exact = (decimal)value;
        return true;
    }

    private static bool IsIntegral(JsonNode node) =>
        TryNumber(node, out _, out var exact) && exact == decimal.Truncate(exact);

    private static bool IsString(JsonNode node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String;

    private static string Format(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}

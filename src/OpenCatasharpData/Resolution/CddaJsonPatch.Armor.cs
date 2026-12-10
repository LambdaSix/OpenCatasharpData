using System.Text.Json.Nodes;

namespace OpenCatasharpData.Resolution;

// The armor slot reads its patches differently from the generic member rules.
internal sealed partial class CddaJsonPatch
{
    public const string ArmorSubtype = "ARMOR";

    private const string PortionsMember = "armor";
    private const string EncumbranceMember = "encumbrance";
    private const string CoversMember = "covers";
    private const string ThicknessMember = "material_thickness";

    private static readonly string[] ArmorScalars =
        [ThicknessMember, "environmental_protection", "environmental_protection_with_filter"];

    /// <summary>
    /// Applies the armor slot's patches to a record that lists ARMOR in its own subtypes:
    /// item-level covers, the item-level thickness and protections, and portion encumbrance.
    /// </summary>
    public void ApplyArmorSlot(JsonObject effective, JsonObject child, bool parentHasArmor)
    {
        if (!ReadsArmorSlot(child)) return;

        var relative = DirectiveObject(child, "relative");
        var proportional = DirectiveObject(child, "proportional");
        RejectArmorContainers(child, parentHasArmor);

        foreach (var (directive, members) in new[] { ("relative", relative), ("proportional", proportional) })
        {
            if (members?.ContainsKey(PortionsMember) != true) continue;
            if (!parentHasArmor)
                throw new CddaPatchException(PortionsMember, NoArmorParent(directive));
            Warn(PortionsMember, $"CDDA does not support '{directive}' on the armor portion list; " +
                                 "it reports it and leaves the portions unchanged.");
        }

        foreach (var scalar in ArmorScalars)
        {
            JsonNode? adder = null, factor = null;
            var adds = relative?.TryGetPropertyValue(scalar, out adder) == true;
            var scales = proportional?.TryGetPropertyValue(scalar, out factor) == true;
            if (!adds && !scales) continue;
            if (!parentHasArmor)
                throw new CddaPatchException(scalar, NoArmorParent(adds ? "relative" : "proportional"));
            PatchArmorScalar(effective, scalar, adds ? adder : null, scales ? factor : null);
        }

        PatchPortions(effective, child,
            EncumbranceOperand(relative, "relative"), EncumbranceOperand(proportional, "proportional"));
    }

    private bool ReadsArmorSlot(JsonObject child) =>
        _profile.ReadsArmorSlot && CddaInheritanceEngine.HasSubtype(child, ArmorSubtype);

    /// <summary>
    /// True when the generic rules must leave a directive on this member alone: the armor slot
    /// handles it, or (for members only the armor slot reads) CDDA does not read it at all.
    /// </summary>
    private bool SkipsForArmorSlot(string name, bool readsArmor, string directive)
    {
        if (!_profile.ReadsArmorSlot) return false;
        var armorOnly = name is EncumbranceMember or PortionsMember;
        if (readsArmor) return armorOnly || ArmorScalars.Contains(name);
        if (!armorOnly) return false;

        Warn(name, $"CDDA reads '{directive}' on '{name}' only for a record that lists ARMOR in its own " +
                   "subtypes, so it is ignored.");
        return true;
    }

    private void RejectArmorContainers(JsonObject child, bool parentHasArmor)
    {
        foreach (var directive in new[] { "extend", "delete" })
        {
            if (DirectiveObject(child, directive) is not { } members) continue;
            foreach (var name in ArmorScalars.Prepend(PortionsMember))
                if (members.ContainsKey(name))
                    throw new CddaPatchException(name, parentHasArmor
                        ? $"CDDA does not support '{directive}' on this armor member."
                        : NoArmorParent(directive));
            if (members.ContainsKey(EncumbranceMember))
                Warn(EncumbranceMember, $"CDDA does not read '{directive}' on armor encumbrance, so it is ignored.");
        }
    }

    private static string NoArmorParent(string directive) =>
        $"The parent has no armor data, so CDDA reads this record's armor as if there were no copy-from " +
        $"and rejects '{directive}'.";

    // Unlike the generic rule, relative and then proportional both apply on top of the value
    // the record sets or inherits (0 when neither does).
    private void PatchArmorScalar(JsonObject effective, string scalar, JsonNode? adderNode, JsonNode? factorNode)
    {
        var isInteger = scalar != ThicknessMember;
        var kind = isInteger ? CddaNumericKind.Integer : CddaNumericKind.Real;
        JsonNode current = effective[scalar]?.DeepClone() ?? JsonValue.Create(0);
        if (!TryNumber(current, out var value, out var exact))
            throw new CddaPatchException(scalar, "The armor value is not a number.");
        if (!isInteger) value = (float)value;

        foreach (var (operand, operation) in new[]
                 {
                     (adderNode, CddaPatchOperation.Relative), (factorNode, CddaPatchOperation.Proportional)
                 })
        {
            if (operand is null) continue;
            if (!TryNumber(operand, out var amount, out var exactAmount))
                throw new CddaPatchException(scalar, $"Invalid {Verb(operation)} operand: armor values need a number.");

            var raw = operation == CddaPatchOperation.Relative ? value + amount : value * amount;
            JsonNode result = isInteger ? JsonValue.Create((long)Math.Truncate(raw)) : JsonValue.Create((float)raw);
            Record(scalar, operation, current, operand, result,
                operation == CddaPatchOperation.Relative ? exact + exactAmount : exact * exactAmount, kind);

            TryNumber(result, out value, out exact);
            current = result;
        }
        effective[scalar] = current;
    }

    private JsonNode? EncumbranceOperand(JsonObject? directive, string name)
    {
        if (directive is null || !directive.TryGetPropertyValue(EncumbranceMember, out var operand)) return null;
        if (operand is not null && TryNumber(operand, out _, out _)) return operand;
        Warn(EncumbranceMember, $"CDDA reads '{name}' armor encumbrance only when it is a number, so it is ignored.");
        return null;
    }

    // An item-level covers replaces every portion's; encumbrance patches change each positive value.
    private void PatchPortions(JsonObject effective, JsonObject child, JsonNode? adder, JsonNode? factor)
    {
        var covers = child[CoversMember] is JsonArray or JsonValue ? child[CoversMember] : null;
        if (covers is JsonValue && !IsString(covers)) covers = null;
        if (covers is null && adder is null && factor is null) return;

        if (effective[PortionsMember] is not JsonArray portions)
        {
            if (adder is not null || factor is not null)
                Warn(EncumbranceMember, "The record has no armor portions, so the encumbrance patch changes nothing.");
            return;
        }

        for (var index = 0; index < portions.Count; index++)
        {
            if (portions[index] is not JsonObject portion) continue;
            if (covers is not null) portion[CoversMember] = covers.DeepClone();
            if (adder is null && factor is null) continue;

            var path = $"{PortionsMember}[{index}].{EncumbranceMember}";
            switch (portion[EncumbranceMember])
            {
                case JsonArray { Count: >= 2 } range:
                    range[0] = PatchEncumbrance($"{path}[0]", range[0]!, adder, factor);
                    range[1] = PatchEncumbrance($"{path}[1]", range[1]!, adder, factor);
                    break;
                case JsonValue single:
                    portion[EncumbranceMember] = PatchEncumbrance(path, single, adder, factor);
                    break;
            }
        }
    }

    // Encumbrance is an int that CDDA adds to and scales in single precision, truncating after
    // each step and clamping at 0; values of 0 or less are left alone.
    private JsonNode PatchEncumbrance(string path, JsonNode node, JsonNode? adder, JsonNode? factor)
    {
        if (!TryNumber(node, out var number, out _) || number <= 0) return node.DeepClone();

        var value = (long)number;
        JsonNode current = JsonValue.Create(value);
        if (adder is not null)
        {
            TryNumber(adder, out var add, out var exactAdd);
            var sum = (long)((float)value + (float)add);
            Record(path, CddaPatchOperation.Relative, current, adder, JsonValue.Create(factor is null ? Math.Max(0, sum) : sum),
                value + exactAdd, CddaNumericKind.Integer);
            value = sum;
            current = JsonValue.Create(value);
        }
        if (factor is not null)
        {
            TryNumber(factor, out var scale, out var exactScale);
            var product = (long)((float)value * (float)scale);
            Record(path, CddaPatchOperation.Proportional, current, factor, JsonValue.Create(Math.Max(0, product)),
                value * exactScale, CddaNumericKind.Integer);
            value = product;
        }
        return JsonValue.Create(Math.Max(0, value));
    }
}

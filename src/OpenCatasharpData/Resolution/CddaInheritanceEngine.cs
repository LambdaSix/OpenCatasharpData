using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenCatasharpData.Resolution;

/// <summary>The flattened JSON of one record whose copy-from chain resolved.</summary>
internal sealed record CddaResolvedJson(
    CddaSourceRecord Source,
    JsonObject Effective,
    IReadOnlyList<CddaAppliedPatch> AppliedPatches);

/// <summary>
/// Resolves copy-from chains of one record family independently: a failing chain is
/// reported as an error diagnostic on each affected record and the rest still resolve.
/// </summary>
internal sealed class CddaInheritanceEngine
{
    private readonly CddaInheritanceProfile _profile;
    private readonly CddaResolverOptions _options;
    private readonly Dictionary<string, List<CddaSourceRecord>> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<CddaSourceRecord, Outcome> _outcomes = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<CddaSourceRecord> _visiting = new(ReferenceEqualityComparer.Instance);
    private readonly List<string> _chain = [];

    public CddaInheritanceEngine(CddaInheritanceProfile profile, CddaResolverOptions options)
    {
        _profile = profile;
        _options = options;
    }

    public List<CddaResolutionDiagnostic> Diagnostics { get; } = [];

    /// <summary>Resolves every record of the profile's types, in source order.</summary>
    public IReadOnlyList<CddaResolvedJson> ResolveAll(IReadOnlyList<CddaSourceRecord> sources)
    {
        var records = sources.Where(source => _profile.Handles(source.Type)).ToArray();
        foreach (var source in records)
        {
            if (Key(source) is { } key)
            {
                if (!_byKey.TryGetValue(key, out var sharing))
                    _byKey[key] = sharing = [];
                sharing.Add(source);
            }
        }

        var resolved = new List<CddaResolvedJson>();
        foreach (var source in records)
            if (Resolve(source).Result is { } result)
                resolved.Add(result);
        return resolved;
    }

    public static string? Key(CddaSourceRecord source) => source.Id ?? source.AbstractId;

    private Outcome Resolve(CddaSourceRecord source)
    {
        if (_outcomes.TryGetValue(source, out var known)) return known;

        var label = Key(source) ?? source.ToString();
        if (!_visiting.Add(source))
            return Fail(source, "", $"Cyclic copy-from chain detected: {string.Join(" -> ", _chain.Append(label))}.");

        _chain.Add(label);
        try
        {
            var outcome = ResolveUncached(source);
            _outcomes[source] = outcome;
            return outcome;
        }
        finally
        {
            _chain.RemoveAt(_chain.Count - 1);
            _visiting.Remove(source);
        }
    }

    private Outcome ResolveUncached(CddaSourceRecord source)
    {
        if ((source.Id is null) == (source.AbstractId is null))
            return Fail(source, "", "A record must declare exactly one string 'id' or 'abstract'.");

        var key = Key(source)!;
        if (_byKey[key].Count > 1)
        {
            var others = string.Join(", ", _byKey[key].Where(other => !ReferenceEquals(other, source)));
            return Fail(source, "", $"Duplicate identifier '{key}' also found at {others}. " +
                                    "Resolve duplicate or mod load order explicitly rather than guessing.");
        }

        var diagnostics = new List<CddaResolutionDiagnostic>();
        var applied = new List<CddaAppliedPatch>();
        var patch = new CddaJsonPatch(_profile, _options, source, diagnostics, applied);
        try
        {
            if (JsonNode.Parse(source.RawJson.GetRawText()) is not JsonObject child)
                return Fail(source, "", "A record must be a JSON object.");

            JsonObject effective;
            var parentHasArmor = false;
            if (source.CopyFrom is { Length: > 0 } parentId)
            {
                if (!_byKey.TryGetValue(parentId, out var parents))
                    return Fail(source, "copy-from", $"Missing copy-from parent '{parentId}'. " +
                                                     "Include the parent definition in the source dataset.");
                if (Resolve(parents[0]) is not { Result: { } parent })
                    return Fail(source, "copy-from", $"Copy-from parent '{parentId}' could not be resolved.");

                effective = (JsonObject)parent.Effective.DeepClone();
                foreach (var member in _profile.RecordLocalMembers)
                    effective.Remove(member);
                parentHasArmor = HasSubtype(parent.Effective, CddaJsonPatch.ArmorSubtype);
                patch.ApplyArithmetic(effective, child);
            }
            else
            {
                foreach (var directive in CddaJsonPatch.Directives)
                    if (CddaJsonPatch.DirectiveObject(child, directive) is { Count: > 0 })
                        return Fail(source, directive, $"'{directive}' requires a copy-from parent.");
                effective = new JsonObject();
            }

            var subtypes = _profile.AccumulatesSubtypes
                ? (ReadStrings(effective, "subtypes") ?? []).Concat(ReadStrings(child, "subtypes") ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : null;

            effective.Remove("id");
            effective.Remove("abstract");
            foreach (var (name, value) in child)
            {
                if (name == "copy-from" || CddaJsonPatch.Directives.Contains(name)) continue;
                if (subtypes is not null && name == "subtypes") continue;
                effective[name] = value?.DeepClone();
            }

            if (subtypes is not null)
            {
                effective.Remove("subtypes");
                if (subtypes.Length > 0)
                    effective["subtypes"] = new JsonArray(subtypes.Select(name => (JsonNode)JsonValue.Create(name)!).ToArray());
            }

            if (_profile.ReadsArmorSlot)
                patch.ApplyArmorSlot(effective, child, parentHasArmor);
            patch.ApplyContainers(effective, child, delete: false);
            patch.ApplyContainers(effective, child, delete: true);

            Diagnostics.AddRange(diagnostics);
            return new Outcome(new CddaResolvedJson(source, effective, applied));
        }
        catch (CddaPatchException error)
        {
            Diagnostics.AddRange(diagnostics);
            return Fail(source, error.Path, error.Message);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException
                                          or ArgumentException or OverflowException)
        {
            Diagnostics.AddRange(diagnostics);
            return Fail(source, "", error.Message);
        }
    }

    private Outcome Fail(CddaSourceRecord source, string path, string message)
    {
        Diagnostics.Add(new CddaResolutionDiagnostic(CddaResolutionSeverity.Error, source, path, message));
        return new Outcome(null);
    }

    internal static bool HasSubtype(JsonObject record, string subtype) =>
        ReadStrings(record, "subtypes")?.Contains(subtype, StringComparer.Ordinal) == true;

    internal static List<string>? ReadStrings(JsonObject record, string name) =>
        record[name] switch
        {
            null => null,
            JsonArray values => values.Select(value =>
                value is JsonValue item && item.GetValueKind() == JsonValueKind.String
                    ? item.GetValue<string>()
                    : throw new CddaPatchException(name, $"Expected '{name}' to hold strings.")).ToList(),
            _ => throw new CddaPatchException(name, $"Expected '{name}' to be an array of strings.")
        };

    private sealed record Outcome(CddaResolvedJson? Result);
}

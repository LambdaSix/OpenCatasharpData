using System.Text.Json;
using OpenCatasharpData.Models;
using OpenCatasharpData.Parsing;

namespace OpenCatasharpData.Resolution;

/// <summary>
/// A resolution error, thrown by <see cref="CddaResolvedItemCatalog.ThrowIfErrors"/>
/// and <see cref="CddaResolvedDefinitionCatalog{TDefinition}.ThrowIfErrors"/>.
/// </summary>
public sealed class CddaResolutionException : Exception
{
    public CddaResolutionException(CddaSourceRecord source, string message, Exception? inner = null)
        : base($"{source}: {message}", inner)
    {
        SourceRecord = source;
    }

    public CddaSourceRecord SourceRecord { get; }
}

/// <summary>
/// Resolved materialised ITEM plus its immutable original source and flattened
/// JSON. EffectiveSubtypes includes inherited slots; Definition.Subtypes
/// contains only subtypes explicitly authored on this source record.
/// </summary>
public sealed record CddaResolvedItem(
    CddaSourceRecord Source,
    ItemDefinition Definition,
    JsonElement EffectiveJson,
    IReadOnlyList<string> EffectiveSubtypes)
{
    /// <summary>The relative and proportional adjustments this record applied, with exact and CDDA-rounded results.</summary>
    public IReadOnlyList<CddaAppliedPatch> AppliedPatches { get; init; } = [];
}

/// <summary>Fully materialised items, separate from source records and abstract templates.</summary>
public sealed class CddaResolvedItemCatalog
{
    private readonly Dictionary<string, CddaResolvedItem> _byId;

    public CddaResolvedItemCatalog(
        IEnumerable<CddaResolvedItem> items,
        IEnumerable<CddaResolvedItem> templates,
        IEnumerable<CddaSourceRecord> sourceRecords,
        IEnumerable<CddaResolutionDiagnostic>? diagnostics = null)
    {
        Items = Array.AsReadOnly(items.ToArray());
        Templates = Array.AsReadOnly(templates.ToArray());
        SourceRecords = Array.AsReadOnly(sourceRecords.ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics?.ToArray() ?? []);
        _byId = Items.ToDictionary(entry => entry.Definition.IdString!, StringComparer.Ordinal);
    }

    public IReadOnlyList<CddaResolvedItem> Items { get; }
    public IReadOnlyList<CddaResolvedItem> Templates { get; }
    public IReadOnlyList<CddaSourceRecord> SourceRecords { get; }

    /// <summary>Problems found while resolving, in source order. Records with an error are not in Items or Templates.</summary>
    public IReadOnlyList<CddaResolutionDiagnostic> Diagnostics { get; }

    /// <summary>True when at least one record failed to resolve.</summary>
    public bool HasErrors => Diagnostics.Any(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error);

    /// <summary>Throws a <see cref="CddaResolutionException"/> for the first error, for callers that want all-or-nothing.</summary>
    public void ThrowIfErrors()
    {
        var error = Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error);
        if (error is not null)
            throw new CddaResolutionException(error.Source,
                $"{(error.Path.Length == 0 ? "" : $"'{error.Path}': ")}{error.Message}");
    }

    public CddaResolvedItem? FindById(string id) =>
        _byId.TryGetValue(id, out var value) ? value : null;

    public IReadOnlyList<CddaResolvedItem> GetItemsWith<TSlot>() where TSlot : class =>
        Items.Where(entry => entry.Definition.GetSubtype<TSlot>() is not null).ToArray();
}

/// <summary>
/// Opt-in resolver for type=ITEM sources. Copy-from inheritance and the relative,
/// proportional, extend and delete directives are applied to the source JSON before
/// the record parser eagerly materialises every applicable subtype slot.
/// Each copy-from chain resolves independently: a record CDDA would reject gets an
/// error diagnostic and is left out, and the rest of the catalog still resolves.
/// See doc/ITEM_RESOLUTION.md for the rules and their limits.
/// </summary>
public sealed class CddaItemResolver
{
    private readonly CddaRecordParser _parser;
    private readonly CddaResolverOptions _options;

    public CddaItemResolver(CddaRecordParser? parser = null, CddaResolverOptions? options = null)
    {
        _parser = parser ?? CddaRecordParser.Default;
        _options = options ?? CddaResolverOptions.Default;
    }

    public CddaResolvedItemCatalog Resolve(IEnumerable<CddaSourceRecord> sourceRecords)
    {
        ArgumentNullException.ThrowIfNull(sourceRecords);
        var sources = sourceRecords.ToArray();
        var engine = new CddaInheritanceEngine(CddaInheritanceProfile.Item, _options);
        var resolved = new List<CddaResolvedItem>();
        var templates = new List<CddaResolvedItem>();

        foreach (var record in engine.ResolveAll(sources))
        {
            var source = record.Source;
            try
            {
                using var doc = JsonDocument.Parse(record.Effective.ToJsonString());
                if (_parser.Parse(doc.RootElement) is not ItemDefinition item)
                    throw new JsonException("Configured parser did not produce an ItemDefinition.");

                // The effective JSON carries all inherited slots so their DTOs are attached;
                // Subtypes keeps only the source record's own declaration.
                item.Subtypes = ReadStringList(source.RawJson, "subtypes");
                var resolvedItem = new CddaResolvedItem(
                    source, item, doc.RootElement.Clone(),
                    Array.AsReadOnly(CddaInheritanceEngine.ReadStrings(record.Effective, "subtypes")?.ToArray() ?? []))
                {
                    AppliedPatches = record.AppliedPatches
                };

                if (source.AbstractId is null) resolved.Add(resolvedItem);
                else templates.Add(resolvedItem);
            }
            catch (JsonException error)
            {
                engine.Diagnostics.Add(new CddaResolutionDiagnostic(
                    CddaResolutionSeverity.Error, source, "", $"The resolved JSON does not parse: {error.Message}"));
            }
        }

        return new CddaResolvedItemCatalog(resolved, templates, sources, Ordered(engine.Diagnostics, sources));
    }

    internal static IEnumerable<CddaResolutionDiagnostic> Ordered(
        IEnumerable<CddaResolutionDiagnostic> diagnostics, IReadOnlyList<CddaSourceRecord> sources)
    {
        var order = new Dictionary<CddaSourceRecord, int>(ReferenceEqualityComparer.Instance);
        for (var index = 0; index < sources.Count; index++) order.TryAdd(sources[index], index);
        return diagnostics.OrderBy(diagnostic => order.GetValueOrDefault(diagnostic.Source, int.MaxValue));
    }

    private static List<string>? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Array)
            throw new JsonException($"Expected '{name}' to be a string array.");
        return value.EnumerateArray().Select(entry =>
            entry.ValueKind == JsonValueKind.String
                ? entry.GetString()!
                : throw new JsonException($"Expected string member in '{name}'.")).ToList();
    }
}

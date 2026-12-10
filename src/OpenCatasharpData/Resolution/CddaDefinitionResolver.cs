using System.Text.Json;
using OpenCatasharpData.Models;
using OpenCatasharpData.Parsing;

namespace OpenCatasharpData.Resolution;

/// <summary>One resolved definition with its original source and flattened JSON.</summary>
/// <param name="Source">The untouched source record.</param>
/// <param name="Definition">The DTO parsed from <paramref name="EffectiveJson"/>.</param>
/// <param name="EffectiveJson">The record after copy-from and its directives, with the directives removed.</param>
/// <param name="AppliedPatches">The relative and proportional adjustments this record applied.</param>
public sealed record CddaResolvedDefinition<TDefinition>(
    CddaSourceRecord Source,
    TDefinition Definition,
    JsonElement EffectiveJson,
    IReadOnlyList<CddaAppliedPatch> AppliedPatches)
    where TDefinition : CddaDefinition;

/// <summary>Resolved definitions of one record type, with the abstract templates and diagnostics.</summary>
public sealed class CddaResolvedDefinitionCatalog<TDefinition> where TDefinition : CddaDefinition
{
    private readonly Dictionary<string, CddaResolvedDefinition<TDefinition>> _byId;

    internal CddaResolvedDefinitionCatalog(
        IEnumerable<CddaResolvedDefinition<TDefinition>> definitions,
        IEnumerable<CddaResolvedDefinition<TDefinition>> templates,
        IEnumerable<CddaResolutionDiagnostic> diagnostics)
    {
        Definitions = Array.AsReadOnly(definitions.ToArray());
        Templates = Array.AsReadOnly(templates.ToArray());
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
        _byId = Definitions.ToDictionary(entry => entry.Source.Id!, StringComparer.Ordinal);
    }

    /// <summary>Concrete definitions, in source order.</summary>
    public IReadOnlyList<CddaResolvedDefinition<TDefinition>> Definitions { get; }

    /// <summary>Abstract definitions, used only as copy-from parents.</summary>
    public IReadOnlyList<CddaResolvedDefinition<TDefinition>> Templates { get; }

    /// <summary>Problems found while resolving. Records with an error are not in Definitions or Templates.</summary>
    public IReadOnlyList<CddaResolutionDiagnostic> Diagnostics { get; }

    /// <summary>True when at least one record failed to resolve.</summary>
    public bool HasErrors => Diagnostics.Any(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error);

    /// <summary>Throws a <see cref="CddaResolutionException"/> for the first error.</summary>
    public void ThrowIfErrors()
    {
        var error = Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error);
        if (error is not null)
            throw new CddaResolutionException(error.Source,
                $"{(error.Path.Length == 0 ? "" : $"'{error.Path}': ")}{error.Message}");
    }

    public CddaResolvedDefinition<TDefinition>? FindById(string id) =>
        _byId.TryGetValue(id, out var value) ? value : null;
}

/// <summary>
/// Resolves copy-from for any record type, e.g. materials, the same way
/// <see cref="CddaItemResolver"/> does for items. Records of other types are ignored.
/// ITEM and material records use built-in knowledge of how CDDA loads their members;
/// other types get the generic rules described in doc/ITEM_RESOLUTION.md.
/// </summary>
public sealed class CddaDefinitionResolver
{
    private readonly CddaRecordParser _parser;
    private readonly CddaResolverOptions _options;

    public CddaDefinitionResolver(CddaRecordParser? parser = null, CddaResolverOptions? options = null)
    {
        _parser = parser ?? CddaRecordParser.Default;
        _options = options ?? CddaResolverOptions.Default;
    }

    /// <summary>Resolves every record whose "type" equals <paramref name="type"/> (case-insensitive).</summary>
    public CddaResolvedDefinitionCatalog<TDefinition> Resolve<TDefinition>(
        IEnumerable<CddaSourceRecord> sourceRecords, string type)
        where TDefinition : CddaDefinition
    {
        ArgumentNullException.ThrowIfNull(sourceRecords);
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var sources = sourceRecords.ToArray();
        var engine = new CddaInheritanceEngine(CddaInheritanceProfile.For(type), _options);
        var definitions = new List<CddaResolvedDefinition<TDefinition>>();
        var templates = new List<CddaResolvedDefinition<TDefinition>>();

        foreach (var record in engine.ResolveAll(sources))
        {
            try
            {
                // An abstract has no id; give the parser the abstract name so IdString is set.
                if (record.Source.AbstractId is { } abstractId) record.Effective["id"] = abstractId;
                else record.Effective["id"] = record.Source.Id;

                using var doc = JsonDocument.Parse(record.Effective.ToJsonString());
                if (_parser.Parse(doc.RootElement) is not TDefinition definition)
                    throw new JsonException($"The configured parser did not produce a {typeof(TDefinition).Name}.");

                var resolved = new CddaResolvedDefinition<TDefinition>(
                    record.Source, definition, doc.RootElement.Clone(), record.AppliedPatches);
                if (record.Source.AbstractId is null) definitions.Add(resolved);
                else templates.Add(resolved);
            }
            catch (JsonException error)
            {
                engine.Diagnostics.Add(new CddaResolutionDiagnostic(
                    CddaResolutionSeverity.Error, record.Source, "", $"The resolved JSON does not parse: {error.Message}"));
            }
        }

        return new CddaResolvedDefinitionCatalog<TDefinition>(
            definitions, templates, CddaItemResolver.Ordered(engine.Diagnostics, sources));
    }
}

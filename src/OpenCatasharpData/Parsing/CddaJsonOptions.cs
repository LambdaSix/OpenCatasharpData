using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCatasharpData.Parsing;

/// <summary>How unit-bearing strings such as "250 ml" or "1 kg 500 g" are read.</summary>
public enum CddaUnitParsing
{
    /// <summary>
    /// CDDA's own rules: integer amounts, the exact case-sensitive unit symbols CDDA's
    /// reader knows for that quantity, and optional compound sums such as "1 kg 500 g".
    /// </summary>
    Strict,

    /// <summary>
    /// Also accepts decimal amounts, exponents, case-insensitive symbols and spelled-out
    /// unit names that CDDA itself rejects. Useful for hand-written or third-party data.
    /// </summary>
    Lenient
}

/// <summary>
/// The JSON reader and serializer settings the library uses, so callers can parse
/// CDDA JSON consistently with it (comments and trailing commas allowed).
/// </summary>
public static class CddaJsonOptions
{
    /// <summary>Document options for <see cref="JsonDocument"/> and <see cref="System.Text.Json.Nodes.JsonNode"/> parsing.</summary>
    public static JsonDocumentOptions DocumentOptions { get; } = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>Read-only serializer options with strict CDDA unit parsing; the library default.</summary>
    public static JsonSerializerOptions Default { get; } = CreateReadOnly(CddaUnitParsing.Strict);

    /// <summary>Read-only serializer options with lenient unit parsing.</summary>
    public static JsonSerializerOptions Lenient { get; } = CreateReadOnly(CddaUnitParsing.Lenient);

    /// <summary>
    /// Creates a new, mutable copy of the library's serializer options, for callers that
    /// want to add their own converters. Pass it to <see cref="CddaDefaultHandlers.Create"/>.
    /// </summary>
    public static JsonSerializerOptions Create(CddaUnitParsing units = CddaUnitParsing.Strict)
    {
        var options = new JsonSerializerOptions
        {
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip
        };
        if (units == CddaUnitParsing.Lenient) options.Converters.Add(LenientUnitsMarker.Instance);
        return options;
    }

    /// <summary>The unit parsing mode carried by <paramref name="options"/>; strict when absent.</summary>
    public static CddaUnitParsing GetUnitParsing(JsonSerializerOptions? options)
    {
        if (options is null) return CddaUnitParsing.Strict;
        foreach (var converter in options.Converters)
            if (converter is LenientUnitsMarker) return CddaUnitParsing.Lenient;
        return CddaUnitParsing.Strict;
    }

    private static JsonSerializerOptions CreateReadOnly(CddaUnitParsing units)
    {
        var options = Create(units);
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    // Carries the unit mode inside JsonSerializerOptions; it never converts anything itself.
    private sealed class LenientUnitsMarker : JsonConverter<LenientUnitsMarker>
    {
        public static readonly LenientUnitsMarker Instance = new();

        public override LenientUnitsMarker Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(
            Utf8JsonWriter writer, LenientUnitsMarker value, JsonSerializerOptions options) =>
            throw new NotSupportedException();
    }
}

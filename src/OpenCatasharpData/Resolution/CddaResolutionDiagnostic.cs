using System.Text.Json;

namespace OpenCatasharpData.Resolution;

/// <summary>How serious a resolution diagnostic is.</summary>
public enum CddaResolutionSeverity
{
    /// <summary>
    /// CDDA reports the problem but keeps loading; the record is still resolved, with
    /// the value CDDA would end up with where the resolver can compute it.
    /// </summary>
    Warning,

    /// <summary>CDDA rejects the record; it is left out of the resolved results.</summary>
    Error
}

/// <summary>One problem found while resolving a source record.</summary>
/// <param name="Severity">Whether the record was still resolved.</param>
/// <param name="Source">The record the problem belongs to.</param>
/// <param name="Path">Dotted member path, or an empty string for the record as a whole.</param>
/// <param name="Message">What went wrong and what CDDA does about it.</param>
public sealed record CddaResolutionDiagnostic(
    CddaResolutionSeverity Severity,
    CddaSourceRecord Source,
    string Path,
    string Message)
{
    public override string ToString() =>
        $"{Severity}: {Source}: {(Path.Length == 0 ? "" : $"'{Path}': ")}{Message}";
}

/// <summary>The C++ numeric type behind a member, which decides how CDDA rounds patch results.</summary>
public enum CddaNumericKind
{
    /// <summary>An <c>int</c>: proportional results are truncated toward zero.</summary>
    Integer,

    /// <summary>A <c>float</c>: results are rounded to single precision.</summary>
    Real,

    /// <summary>A <c>float</c> that CDDA floors after every patch (item melee damage).</summary>
    FlooredReal
}

/// <summary>Which inheritance directive produced an <see cref="CddaAppliedPatch"/>.</summary>
public enum CddaPatchOperation
{
    Relative,
    Proportional
}

/// <summary>
/// One relative or proportional adjustment applied to an inherited value. The effective
/// JSON holds <see cref="Result"/>, which follows CDDA's arithmetic; <see cref="ExactResult"/>
/// is the same calculation in exact decimal arithmetic, before any rounding.
/// </summary>
/// <param name="Path">Dotted member path, e.g. <c>damage.amount</c>.</param>
/// <param name="Operation">Relative (added) or proportional (multiplied).</param>
/// <param name="Inherited">The parent's value.</param>
/// <param name="Operand">The adder or factor from the child.</param>
/// <param name="Result">The value written to the effective JSON.</param>
/// <param name="ExactResult">The unrounded result; for unit quantities it is in the base unit (mg, ml, mm, mJ, mW, cents or seconds).</param>
/// <param name="Kind">The numeric type used for rounding, or null for unit quantities and members of unknown type.</param>
public sealed record CddaAppliedPatch(
    string Path,
    CddaPatchOperation Operation,
    JsonElement Inherited,
    JsonElement Operand,
    JsonElement Result,
    decimal ExactResult,
    CddaNumericKind? Kind);

/// <summary>Settings for the copy-from resolvers.</summary>
public sealed record CddaResolverOptions
{
    /// <summary>The built-in settings.</summary>
    public static CddaResolverOptions Default { get; } = new();

    /// <summary>
    /// Numeric types of members, keyed by dotted member path. Entries add to, and override,
    /// the built-in tables for ITEM and material records. A numeric member of unknown type is
    /// patched without rounding and reported as a warning.
    /// </summary>
    public IReadOnlyDictionary<string, CddaNumericKind> NumericKinds { get; init; } =
        new Dictionary<string, CddaNumericKind>(StringComparer.Ordinal);
}

namespace OpenCatasharpData.Models;

/// <summary>
/// One kind of CDDA quantity and the unit symbols CDDA's JSON reader accepts for it,
/// each with its size in the family's integer base unit.
/// </summary>
internal sealed class CddaUnitFamily
{
    private readonly (string Symbol, long Factor)[] _units;
    private readonly string[] _canonical;

    private CddaUnitFamily(string name, (string Symbol, long Factor)[] units, string[] canonical)
    {
        Name = name;
        _units = units;
        _canonical = canonical;
    }

    public string Name { get; }

    // Symbols are in CDDA's matching order: a symbol that is a prefix of another comes later.
    public static readonly CddaUnitFamily Mass = new("mass",
        [("mg", 1), ("g", 1_000), ("kg", 1_000_000)], ["kg", "g", "mg"]);
    public static readonly CddaUnitFamily Volume = new("volume",
        [("ml", 1), ("L", 1_000)], ["L", "ml"]);
    public static readonly CddaUnitFamily Length = new("length",
        [("mm", 1), ("cm", 10), ("meter", 1_000), ("km", 1_000_000)], ["km", "meter", "cm", "mm"]);
    public static readonly CddaUnitFamily Energy = new("energy",
        [("mJ", 1), ("J", 1_000), ("kJ", 1_000_000)], ["kJ", "J", "mJ"]);
    public static readonly CddaUnitFamily Power = new("power",
        [("mW", 1), ("W", 1_000), ("kW", 1_000_000)], ["kW", "W", "mW"]);
    public static readonly CddaUnitFamily Money = new("money",
        [("cents", 1), ("cent", 1), ("dollars", 100), ("dollar", 100), ("USD", 100), ("kUSD", 100_000)],
        ["USD", "cent"]);
    public static readonly CddaUnitFamily Duration = new("duration",
        [
            ("turns", 1), ("turn", 1), ("t", 1),
            ("seconds", 1), ("second", 1), ("s", 1),
            ("minutes", 60), ("minute", 60), ("m", 60),
            ("hours", 3_600), ("hour", 3_600), ("h", 3_600),
            ("days", 86_400), ("day", 86_400), ("d", 86_400)
        ],
        ["d", "h", "m", "s"]);
    public static readonly CddaUnitFamily TemperatureDelta = new("temperature",
        [("mC", 1), ("C", 1_000)], ["C", "mC"]);

    /// <summary>Families a JSON patch may combine; each symbol belongs to exactly one.</summary>
    public static readonly IReadOnlyList<CddaUnitFamily> Patchable =
        [Mass, Volume, Length, Energy, Power, Money, Duration];

    public long FactorOf(string symbol)
    {
        foreach (var (unit, factor) in _units)
            if (unit == symbol) return factor;
        throw new ArgumentOutOfRangeException(nameof(symbol), symbol, $"Not a {Name} unit.");
    }

    /// <summary>
    /// Reads a quantity the way CDDA does: one or more signed integer amounts, each
    /// followed by a case-sensitive unit symbol, separated by optional spaces.
    /// </summary>
    public bool TryParse(string text, out CddaParsedQuantity quantity, out string error)
    {
        quantity = default;
        var i = 0;
        if (SkipSpaces(text, ref i))
        {
            error = "empty quantity string";
            return false;
        }

        long total = 0;
        var components = 0;
        string? lastSymbol = null;
        long lastAmount = 0;
        do
        {
            long sign = 1;
            if (text[i] == '-')
            {
                sign = -1;
                i++;
            }
            else if (text[i] == '+')
            {
                i++;
            }

            if (i >= text.Length || !char.IsAsciiDigit(text[i]))
            {
                error = $"number expected at offset {i}";
                return false;
            }

            long amount = 0;
            try
            {
                for (; i < text.Length && char.IsAsciiDigit(text[i]); i++)
                    amount = checked(amount * 10 + (text[i] - '0'));
            }
            catch (OverflowException)
            {
                error = "amount is too large";
                return false;
            }

            if (SkipSpaces(text, ref i))
            {
                error = "missing unit";
                return false;
            }

            var matched = false;
            foreach (var (symbol, factor) in _units)
            {
                if (text.Length - i < symbol.Length ||
                    string.CompareOrdinal(text, i, symbol, 0, symbol.Length) != 0) continue;
                i += symbol.Length;
                try
                {
                    total = checked(total + sign * amount * factor);
                }
                catch (OverflowException)
                {
                    error = "quantity is too large";
                    return false;
                }
                lastSymbol = symbol;
                lastAmount = sign * amount;
                matched = true;
                break;
            }

            if (!matched)
            {
                error = $"unknown {Name} unit at offset {i}; valid units are " +
                        string.Join(", ", _units.Select(unit => unit.Symbol));
                return false;
            }
            components++;
        } while (!SkipSpaces(text, ref i));

        quantity = new CddaParsedQuantity(total, components, lastSymbol!, lastAmount);
        error = string.Empty;
        return true;
    }

    /// <summary>Writes a base-unit amount with the largest unit that divides it exactly.</summary>
    public string Format(long baseAmount)
    {
        foreach (var symbol in _canonical)
        {
            var factor = FactorOf(symbol);
            if (baseAmount % factor == 0)
                return $"{baseAmount / factor} {symbol}";
        }
        return $"{baseAmount} {_canonical[^1]}";
    }

    // CDDA skips only the space character; returns true at the end of the text.
    private static bool SkipSpaces(string text, ref int i)
    {
        while (i < text.Length && text[i] == ' ') i++;
        return i >= text.Length;
    }
}

/// <summary>A quantity read by <see cref="CddaUnitFamily.TryParse"/>.</summary>
/// <param name="BaseAmount">Sum of all components in the family's base unit.</param>
/// <param name="Components">Number of amount-and-unit pairs; more than one is a compound quantity.</param>
/// <param name="Symbol">Unit symbol of the last component.</param>
/// <param name="Amount">Signed amount of the last component, in its own unit.</param>
internal readonly record struct CddaParsedQuantity(long BaseAmount, int Components, string Symbol, long Amount);

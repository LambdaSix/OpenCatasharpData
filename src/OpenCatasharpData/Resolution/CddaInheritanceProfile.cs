using System.Text.Json.Nodes;

namespace OpenCatasharpData.Resolution;

/// <summary>How the entries of a list that CDDA stores keyed by id are identified.</summary>
internal enum CddaKeyedListKind
{
    /// <summary>Item qualities: "ID", ["ID", level], {"id": "ID", ...} or {"ID": level}.</summary>
    Quality,

    /// <summary>Weighted ids: "ID", ["ID", n], an object whose string member is the id, or {"ID": n}.</summary>
    Weighted,

    /// <summary>Pairs such as vitamins: ["ID", amount] only.</summary>
    Pair
}

/// <summary>
/// Per record type knowledge of how CDDA loads members, which the JSON-level
/// resolver needs to reproduce copy-from, relative, proportional, extend and delete.
/// </summary>
internal sealed class CddaInheritanceProfile
{
    private readonly IReadOnlyDictionary<string, CddaNumericKind> _numericKinds;
    private readonly IReadOnlyDictionary<string, string> _defaults;

    private CddaInheritanceProfile(
        IReadOnlyCollection<string> recordTypes,
        IReadOnlyDictionary<string, CddaNumericKind> numericKinds,
        IReadOnlyDictionary<string, string> defaults,
        IReadOnlyDictionary<string, CddaKeyedListKind> keyedLists,
        IReadOnlySet<string> mandatoryMembers,
        IReadOnlySet<string> meleeDamageMembers,
        IReadOnlySet<string> mergeOnExtendMembers,
        IReadOnlySet<string> mapMembers,
        IReadOnlySet<string> recordLocalMembers,
        IReadOnlySet<string> unpatchableMembers,
        bool strictObjectContainers,
        bool accumulatesSubtypes,
        bool readsArmorSlot)
    {
        RecordTypes = recordTypes;
        _numericKinds = numericKinds;
        _defaults = defaults;
        KeyedLists = keyedLists;
        MandatoryMembers = mandatoryMembers;
        MeleeDamageMembers = meleeDamageMembers;
        MergeOnExtendMembers = mergeOnExtendMembers;
        MapMembers = mapMembers;
        RecordLocalMembers = recordLocalMembers;
        UnpatchableMembers = unpatchableMembers;
        StrictObjectContainers = strictObjectContainers;
        AccumulatesSubtypes = accumulatesSubtypes;
        ReadsArmorSlot = readsArmorSlot;
    }

    /// <summary>Record "type" values resolved together, compared case-insensitively.</summary>
    public IReadOnlyCollection<string> RecordTypes { get; }

    public IReadOnlyDictionary<string, CddaKeyedListKind> KeyedLists { get; }

    /// <summary>Members CDDA reads with <c>mandatory</c>, which refuses every patch directive.</summary>
    public IReadOnlySet<string> MandatoryMembers { get; }

    /// <summary>Damage-type maps CDDA floors after relative and proportional (item melee damage).</summary>
    public IReadOnlySet<string> MeleeDamageMembers { get; }

    /// <summary>Objects whose extend re-reads the given members over the inherited ones.</summary>
    public IReadOnlySet<string> MergeOnExtendMembers { get; }

    /// <summary>Objects CDDA stores as string-keyed maps: extend adds keys, delete removes them.</summary>
    public IReadOnlySet<string> MapMembers { get; }

    /// <summary>Members CDDA reads for the declaring record only, so copy-from does not pass them on.</summary>
    public IReadOnlySet<string> RecordLocalMembers { get; }

    /// <summary>Members whose C++ type has no relative or proportional, which CDDA reports and skips.</summary>
    public IReadOnlySet<string> UnpatchableMembers { get; }

    /// <summary>When true, extend or delete on any other object member is an error, as in CDDA.</summary>
    public bool StrictObjectContainers { get; }

    /// <summary>ITEM only: inherited subtypes are kept and the child's are added.</summary>
    public bool AccumulatesSubtypes { get; }

    /// <summary>ITEM only: records that list ARMOR patch the armor slot with its own rules.</summary>
    public bool ReadsArmorSlot { get; }

    public CddaNumericKind? NumericKindOf(string path, CddaResolverOptions options) =>
        options.NumericKinds.TryGetValue(path, out var custom) ? custom :
        _numericKinds.TryGetValue(path, out var kind) ? kind : null;

    /// <summary>
    /// The value CDDA gives a member a record leaves unset, which relative and proportional
    /// then adjust; null when the default is not known.
    /// </summary>
    public JsonNode? DefaultOf(string member) =>
        _defaults.TryGetValue(member, out var json) ? JsonNode.Parse(json) : null;

    public bool Handles(string? type) =>
        type is not null && RecordTypes.Contains(type, StringComparer.OrdinalIgnoreCase);

    // Member types follow the pinned C++ (itype.h, item_factory.cpp).
    public static CddaInheritanceProfile Item { get; } = new(
        ["ITEM"],
        Kinds(CddaNumericKind.Integer,
            "addiction_potential", "blackpowder_tolerance", "calories", "capacity", "chapters",
            "charges", "charges_per_use", "count", "dispersion", "durability", "encumbrance",
            "environmental_protection", "environmental_protection_with_filter", "fun", "handling",
            "healthy", "initial_charges", "intelligence", "light", "loudness", "max_charges",
            "max_encumbrance", "min_dexterity", "min_intelligence", "min_perception", "min_strength",
            "monotony_penalty", "parasites", "quench", "range", "recoil", "reload", "reload_time",
            "shot_spread", "sight_dispersion", "stack_size", "stim", "to_hit", "warmth")
            .Concat(Kinds(CddaNumericKind.Real, "insulation", "material_thickness", "solar_efficiency"))
            .ToDictionary(StringComparer.Ordinal),
        // Members read without a default are value-initialised (0) on a record without copy-from.
        // count, loudness and sight_dispersion are left out: their defaults differ between slots.
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["addiction_potential"] = "0",
            ["blackpowder_tolerance"] = "8",
            ["calories"] = "0",
            ["capacity"] = "0",
            ["chapters"] = "0",
            ["charges"] = "0",
            ["charges_per_use"] = "0",
            ["dispersion"] = "0",
            ["durability"] = "0",
            ["environmental_protection"] = "0",
            ["environmental_protection_with_filter"] = "0",
            ["fun"] = "0",
            ["handling"] = "-1",
            ["healthy"] = "0",
            ["initial_charges"] = "0",
            ["insulation"] = "1.0",
            ["intelligence"] = "0",
            ["light"] = "0",
            ["material_thickness"] = "0",
            ["max_charges"] = "0",
            ["melee_damage"] = "{}",
            ["min_dexterity"] = "0",
            ["min_intelligence"] = "0",
            ["min_perception"] = "0",
            ["min_strength"] = "0",
            ["monotony_penalty"] = "-1",
            ["parasites"] = "0",
            ["price"] = "\"0 cent\"",
            ["price_postapoc"] = "\"-1 cent\"",
            ["quench"] = "0",
            ["range"] = "0",
            ["recoil"] = "0",
            ["reload"] = "100",
            ["reload_time"] = "100",
            ["shot_spread"] = "0",
            ["solar_efficiency"] = "0",
            ["stack_size"] = "0",
            ["stim"] = "0",
            ["to_hit"] = "-2",
            ["volume"] = "\"0 ml\"",
            ["warmth"] = "0",
            ["weight"] = "\"0 mg\""
        },
        new Dictionary<string, CddaKeyedListKind>(StringComparer.Ordinal)
        {
            ["qualities"] = CddaKeyedListKind.Quality,
            ["charged_qualities"] = CddaKeyedListKind.Quality,
            ["material"] = CddaKeyedListKind.Weighted,
            ["min_skills"] = CddaKeyedListKind.Weighted,
            ["vitamins"] = CddaKeyedListKind.Pair
        },
        Set("name", "comestible_type"),
        Set("melee_damage"),
        Set("rot_spawn"),
        Set("properties", "variables"),
        Set("covers"),
        Set(),
        strictObjectContainers: true,
        accumulatesSubtypes: true,
        readsArmorSlot: true);

    public static CddaInheritanceProfile Material { get; } = new(
        ["material"],
        Kinds(CddaNumericKind.Integer, "repair_difficulty", "wind_resist")
            .Concat(Kinds(CddaNumericKind.Real,
                "freezing_point", "latent_heat", "sheet_thickness",
                "specific_heat_liquid", "specific_heat_solid"))
            .ToDictionary(StringComparer.Ordinal),
        // Read without a default, so a record without copy-from gets 0, not the C++ initialiser.
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["freezing_point"] = "0",
            ["latent_heat"] = "0",
            ["repair_difficulty"] = "0",
            ["sheet_thickness"] = "0",
            ["specific_heat_liquid"] = "0",
            ["specific_heat_solid"] = "0"
        },
        new Dictionary<string, CddaKeyedListKind>(StringComparer.Ordinal)
        {
            ["vitamins"] = CddaKeyedListKind.Weighted
        },
        Set("name", "chip_resist", "density", "bash_dmg_verb", "cut_dmg_verb", "dmg_adj"),
        Set(),
        Set(),
        Set(),
        Set(),
        Set("wind_resist"),
        strictObjectContainers: true,
        accumulatesSubtypes: false,
        readsArmorSlot: false);

    /// <summary>A profile with no member knowledge, for record types without a built-in one.</summary>
    public static CddaInheritanceProfile Generic(IReadOnlyCollection<string> recordTypes) => new(
        recordTypes,
        new Dictionary<string, CddaNumericKind>(StringComparer.Ordinal),
        new Dictionary<string, string>(StringComparer.Ordinal),
        new Dictionary<string, CddaKeyedListKind>(StringComparer.Ordinal),
        Set(), Set(), Set(), Set(), Set(), Set(),
        strictObjectContainers: false,
        accumulatesSubtypes: false,
        readsArmorSlot: false);

    public static CddaInheritanceProfile For(string type) =>
        Item.Handles(type) ? Item :
        Material.Handles(type) ? Material :
        Generic([type]);

    private static IEnumerable<KeyValuePair<string, CddaNumericKind>> Kinds(
        CddaNumericKind kind, params string[] members) =>
        members.Select(member => KeyValuePair.Create(member, kind));

    private static HashSet<string> Set(params string[] members) => new(members, StringComparer.Ordinal);
}

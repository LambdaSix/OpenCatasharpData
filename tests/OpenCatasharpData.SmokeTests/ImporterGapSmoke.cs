using System.Text.Json;
using OpenCatasharpData.Models;
using OpenCatasharpData.Parsing;
using OpenCatasharpData.Resolution;

// Expected values are worked out by hand from the pinned CDDA data and loader rules
// (generic_factory.h, units.h, item_factory.cpp, damage.cpp, itype.cpp).
internal static class ImporterGapSmoke
{
    public static void Run()
    {
        GenericCopyFromResolvesMaterials();
        ResolverReportsFailuresPerEntry();
        RelativeAddsUnitStrings();
        PatchesOnUnsetMembersUseCddaDefaults();
        DeleteMatchesKeyedListsById();
        ExtendMergesRotSpawn();
        UnitParsingIsStrictByDefault();
        SingleObjectMaterialIsAPortionMap();
        PatchArithmeticMatchesCdda();
        JsonOptionsArePublic();
        Console.WriteLine("Importer gap tests passed.");
    }

    private static void GenericCopyFromResolvesMaterials()
    {
        // Trimmed from pinned data/json/materials.json.
        var sources = new[]
        {
            Record("""
                {"abstract":"generic_polymer_resin","type":"material","name":"Polymer Resin",
                 "specific_heat_liquid":1.25,"specific_heat_solid":1.25,"density":1.0,"latent_heat":18,
                 "chip_resist":8,"cut_dmg_verb":"gouged"}
                """),
            Record("""
                {"type":"material","id":"fiberglass","name":"Fiberglass Laminate","density":1.8,
                 "copy-from":"generic_polymer_resin","chip_resist":9}
                """),
            Record("""
                {"type":"material","id":"carbonfiber","name":"Carbon Fiber Composite","density":1.55,
                 "copy-from":"fiberglass","conductive":true,"chip_resist":10}
                """),
            Record("""
                {"type":"material","id":"resin_variant","name":"Resin Variant","copy-from":"generic_polymer_resin",
                 "proportional":{"specific_heat_liquid":2},"relative":{"latent_heat":-3}}
                """),
            Record("""
                {"type":"material","id":"tough_resin","name":"Tough Resin","copy-from":"generic_polymer_resin",
                 "relative":{"chip_resist":1}}
                """),
            Record("""{"type":"ITEM","id":"unrelated","name":"unrelated"}""")
        };

        var catalog = new CddaDefinitionResolver().Resolve<MaterialDefinition>(sources, "material");

        var carbon = catalog.FindById("carbonfiber");
        Check(carbon is not null && carbon.Definition.Density == 1.55 && carbon.Definition.ChipResist == 10 &&
            carbon.Definition.Conductive == true && carbon.Definition.Name?.Singular == "Carbon Fiber Composite",
            "Material copy-from chain keeps the child's own values");
        Check(carbon!.EffectiveJson.GetProperty("specific_heat_liquid").GetDouble() == 1.25 &&
            carbon.EffectiveJson.GetProperty("latent_heat").GetInt32() == 18 &&
            carbon.EffectiveJson.GetProperty("cut_dmg_verb").GetString() == "gouged",
            "Material inherits from the abstract two levels up");
        Check(catalog.Templates.Count == 1 && catalog.FindById("fiberglass")?.Definition.Density == 1.8,
            "Abstract materials are templates, concrete ones are definitions");

        var variant = catalog.FindById("resin_variant")!;
        Check(variant.EffectiveJson.GetProperty("specific_heat_liquid").GetDouble() == 2.5 &&
            variant.EffectiveJson.GetProperty("latent_heat").GetDouble() == 15,
            "Material proportional and relative use the material's member types");

        // chip_resist is read with mandatory(), which refuses relative.
        Check(catalog.FindById("tough_resin") is null &&
            catalog.Diagnostics.Any(d => d.Severity == CddaResolutionSeverity.Error &&
                d.Source.Id == "tough_resin" && d.Path == "chip_resist"),
            "Relative on a mandatory material member is an error");
        Check(catalog.Definitions.Count == 3, "Only material records are resolved");
    }

    private static void ResolverReportsFailuresPerEntry()
    {
        var sources = new[]
        {
            Record("""{"type":"ITEM","abstract":"base","name":"base","weight":"100 g"}"""),
            Record("""{"type":"ITEM","id":"good","copy-from":"base","name":"good"}"""),
            Record("""{"type":"ITEM","id":"orphan","copy-from":"not_loaded","name":"orphan"}"""),
            Record("""{"type":"ITEM","id":"bad_patch","copy-from":"base","name":"bad","relative":{"weight":"5 ml"}}"""),
            Record("""{"type":"ITEM","id":"bad_child","copy-from":"bad_patch","name":"bad child"}"""),
            Record("""{"type":"ITEM","id":"after","copy-from":"base","name":"after"}""")
        };

        var catalog = new CddaItemResolver().Resolve(sources);

        Check(catalog.FindById("good")?.Definition.Weight?.Grams == 100m &&
            catalog.FindById("after")?.Definition.Weight?.Grams == 100m,
            "Chains around failing entries still resolve");
        Check(catalog.Items.Count == 2 && catalog.HasErrors, "Failed entries are left out");
        Check(HasError(catalog.Diagnostics, "orphan", "Missing copy-from parent 'not_loaded'") &&
            HasError(catalog.Diagnostics, "bad_patch", "not a CDDA mass quantity") &&
            HasError(catalog.Diagnostics, "bad_child", "'bad_patch' could not be resolved"),
            "Each failed entry has its own error diagnostic");

        var threw = false;
        try { catalog.ThrowIfErrors(); }
        catch (CddaResolutionException error) when (error.SourceRecord.Id == "orphan") { threw = true; }
        Check(threw, "ThrowIfErrors keeps the all-or-nothing behaviour available");
    }

    private static void RelativeAddsUnitStrings()
    {
        var sources = new[]
        {
            Record("""
                {"type":"ITEM","abstract":"unit_parent","subtypes":["GUN","COMESTIBLE"],"name":"parent",
                 "weight":"100 g","volume":"1 L","longest_side":"20 cm","price":"10 USD",
                 "energy_drain":"2 kJ","comestible_type":"FOOD","spoils_in":"6 days"}
                """),
            Record("""
                {"type":"ITEM","id":"unit_child","copy-from":"unit_parent","name":"child",
                 "relative":{"weight":"50 g","volume":"250 ml","longest_side":"5 mm","price":"2 USD 50 cent",
                             "energy_drain":"500 J","spoils_in":"12 hours"}}
                """)
        };

        var item = new CddaItemResolver().Resolve(sources).FindById("unit_child")?.Definition;

        Check(item?.Weight?.Grams == 150m && item.Volume?.Millilitres == 1250m &&
            item.LongestSide?.Millimetres == 205m,
            "Relative mass, volume and length strings add in base units");
        Check(item!.Price?.Text == "1250 cent" && item.GunData?.EnergyDrain?.Joules == 2500m &&
            item.ComestibleData?.SpoilsIn?.Hours == 156m,
            "Relative money, energy and duration strings add in base units");
    }

    private static void PatchesOnUnsetMembersUseCddaDefaults()
    {
        var sources = new[]
        {
            Record("""{"type":"ITEM","abstract":"plain_food","subtypes":["COMESTIBLE","GUN"],"name":"food","comestible_type":"FOOD"}"""),
            Record("""
                {"type":"ITEM","id":"fun_food","copy-from":"plain_food","name":"fun food",
                 "relative":{"fun":3,"melee_damage":{"bash":2},"loudness":5}}
                """)
        };

        var catalog = new CddaItemResolver().Resolve(sources);
        var item = catalog.FindById("fun_food")?.Definition;

        // fun defaults to 0 and item melee damage to 0 for every type, so CDDA ends with 3 and 2.
        Check(item?.ComestibleData?.Fun == 3 && item.MeleeDamage?.Bash == 2m,
            "Relative on a member the parent lacks applies to CDDA's default");
        // loudness defaults differ by slot (-1 for ammo, 0 for guns), so it is reported, not guessed.
        Check(item!.GunData?.Loudness is null && catalog.Diagnostics.Any(d =>
                d.Severity == CddaResolutionSeverity.Warning && d.Path == "loudness" &&
                d.Message.Contains("built-in default", StringComparison.Ordinal)),
            "A patch on an unset member with an unknown default is a warning, not an exception");
    }

    private static void DeleteMatchesKeyedListsById()
    {
        var sources = new[]
        {
            Record("""
                {"type":"ITEM","abstract":"pot","name":"pot","qualities":[["COOK",1],["CUT",2]],
                 "material":[{"type":"steel","portion":3},{"type":"plastic","portion":1}],"flags":["A","B"]}
                """),
            Record("""
                {"type":"ITEM","id":"no_cook","copy-from":"pot","name":"no cook",
                 "delete":{"qualities":["COOK"],"material":["steel"],"flags":["A"]},
                 "relative":{"qualities":[["CUT",1]]}}
                """),
            Record("""{"type":"ITEM","id":"missing_delete","copy-from":"pot","name":"x","delete":{"qualities":["HAMMER"]}}"""),
            Record("""{"type":"ITEM","id":"double_extend","copy-from":"pot","name":"x","extend":{"qualities":[["COOK",2]]}}""")
        };

        var catalog = new CddaItemResolver().Resolve(sources);
        var item = catalog.FindById("no_cook")?.Definition;

        Check(item?.Qualities?.Select(quality => (quality.Id, quality.Level)).SequenceEqual([("CUT", (decimal?)3m)]) == true,
            "Deleting a bare quality id removes the [id, level] entry; relative adds to the level");
        Check(item!.Material?.Select(material => material.Type).SequenceEqual(["plastic"]) == true &&
            item.Flags?.SequenceEqual(["B"]) == true,
            "Material deletes match by id, flags by value");
        Check(HasError(catalog.Diagnostics, "missing_delete", "no entry with this id") &&
            HasError(catalog.Diagnostics, "double_extend", "already has this entry"),
            "Deleting a missing id or extending an existing one is a CDDA error");
    }

    private static void ExtendMergesRotSpawn()
    {
        // From pinned data/json/items/comestibles/egg.json.
        var sources = new[]
        {
            Record("""
                {"type":"ITEM","id":"egg_chicken","subtypes":["COMESTIBLE"],"name":"chicken egg",
                 "comestible_type":"FOOD","rot_spawn":{"monster":"mon_chicken_chick","chance":70}}
                """),
            Record("""{"type":"ITEM","id":"egg_sterile","copy-from":"egg_chicken","name":"sterile","extend":{"rot_spawn":{"chance":0}}}"""),
            Record("""{"type":"ITEM","id":"egg_grouse","copy-from":"egg_chicken","name":"grouse","extend":{"rot_spawn":{"monster":"mon_grouse_chick"}}}"""),
            Record("""
                {"type":"ITEM","abstract":"club","name":"club","melee_damage":{"bash":5}}
                """),
            Record("""{"type":"ITEM","id":"spiked","copy-from":"club","name":"spiked","extend":{"melee_damage":{"cut":2}}}""")
        };

        var catalog = new CddaItemResolver().Resolve(sources);
        var sterile = catalog.FindById("egg_sterile")?.Definition.ComestibleData?.RotSpawn;
        var grouse = catalog.FindById("egg_grouse")?.Definition.ComestibleData?.RotSpawn;

        Check(sterile?.Monster == "mon_chicken_chick" && sterile.Chance == 0m,
            "extend rot_spawn replaces the given member and keeps the rest");
        Check(grouse?.Monster == "mon_grouse_chick" && grouse.Chance == 70m,
            "extend rot_spawn can replace the monster");
        Check(HasError(catalog.Diagnostics, "spiked", "does not support 'extend'"),
            "extend on an object CDDA cannot extend is reported clearly");
    }

    private static void UnitParsingIsStrictByDefault()
    {
        var compound = JsonSerializer.Deserialize<CddaMass>("\"1 kg 500 g\"");
        Check(compound.Milligrams == 1_500_000m && JsonSerializer.Deserialize<CddaMass>("\"500g\"").Grams == 500m,
            "Compound and unspaced integer quantities are accepted");
        Check(JsonSerializer.Deserialize<CddaLength>("\"2 meter\"").Millimetres == 2000m &&
            JsonSerializer.Deserialize<CddaDuration>("\"+1 day -23 hours 50m\"").Seconds == 6600m &&
            JsonSerializer.Deserialize<CddaTemperature>("\"-23 C\"").Celsius == -23m,
            "CDDA unit symbols parse in strict mode");

        string[] rejectedMass = ["\"1.5 kg\"", "\"1 KG\"", "\"1 gram\"", "\"5\""];
        Check(rejectedMass.All(Rejects<CddaMass>) && Rejects<CddaVolume>("\"250 ML\"") &&
            Rejects<CddaLength>("\"15 m\"") && Rejects<CddaEnergy>("\"1 Wh\"") &&
            Rejects<CddaDuration>("\"1.5 h\""),
            "Decimals, wrong case and symbols CDDA lacks are rejected");

        var lenient = CddaJsonOptions.Lenient;
        Check(JsonSerializer.Deserialize<CddaMass>("\"1.5 kg\"", lenient).Grams == 1500m &&
            JsonSerializer.Deserialize<CddaVolume>("\"250 ML\"", lenient).Millilitres == 250m,
            "Lenient parsing is an explicit opt-in");

        const string item = """{"type":"ITEM","id":"mug","weight":"1.5 kg"}""";
        var rejected = false;
        try { CddaRecordParser.Default.Parse(item); }
        catch (JsonException) { rejected = true; }
        Check(((ItemDefinition)CddaRecordParser.Create(lenient).Parse(item)).Weight?.Grams == 1500m && rejected,
            "The default parser is strict and a lenient parser can be built");
    }

    private static void SingleObjectMaterialIsAPortionMap()
    {
        // From pinned data/json/items/fluff.json.
        var item = (ItemDefinition)CddaRecordParser.Default.Parse(
            """{"type":"ITEM","id":"fluff","material":{"paper":2,"plastic":1}}""");
        Check(item.Material?.Select(part => (part.Type, part.Portion))
                .SequenceEqual([("paper", (decimal?)2m), ("plastic", (decimal?)1m)]) == true,
            "A single material object maps each id to its portion");

        var pairs = (ItemDefinition)CddaRecordParser.Default.Parse(
            """{"type":"ITEM","id":"pairs","material":[["steel",3],"wood"]}""");
        Check(pairs.Material?[0].Type == "steel" && pairs.Material[0].Portion == 3m && pairs.Material[1].Type == "wood",
            "Material [id, portion] pairs are read");

        var rejected = false;
        try { CddaRecordParser.Default.Parse("""{"type":"ITEM","id":"x","material":{"type":"steel","portion":1}}"""); }
        catch (JsonException) { rejected = true; }
        Check(rejected, "A lone {type, portion} object is rejected, as CDDA reads it as a portion map");
    }

    private static void PatchArithmeticMatchesCdda()
    {
        var sources = new[]
        {
            Record("""
                {"type":"ITEM","abstract":"round","subtypes":["AMMO","COMESTIBLE"],"name":"round",
                 "comestible_type":"FOOD","dispersion":25,"calories":333,"weight":"333 mg",
                 "damage":{"damage_type":"bullet","amount":39},"melee_damage":{"bash":5,"cut":3},
                 "sleepiness_mod":5}
                """),
            Record("""
                {"type":"ITEM","id":"scaled","copy-from":"round","name":"scaled",
                 "proportional":{"dispersion":0.9,"calories":0.5,"weight":0.5,
                                 "damage":{"damage_type":"bullet","amount":0.9},
                                 "melee_damage":{"bash":0.7},"sleepiness_mod":1.5}}
                """)
        };

        var catalog = new CddaItemResolver().Resolve(sources);
        var scaled = catalog.FindById("scaled")!;
        var item = scaled.Definition;

        Check(item.AmmoData?.Dispersion == 22m && item.ComestibleData?.Calories == 166m,
            "int members truncate: 25 * 0.9 = 22.5 -> 22, 333 * 0.5 = 166.5 -> 166");
        Check(item.Weight?.Milligrams == 166m, "Unit quantities truncate in the base unit: 333 mg * 0.5 -> 166 mg");
        Check(item.AmmoData?.Damage?.Amount == 35.1m, "float damage keeps 39 * 0.9 = 35.1 in single precision");
        Check(item.MeleeDamage?.Bash == 3m && item.MeleeDamage.Cut == 3m,
            "Melee damage is floored: 5 * 0.7 = 3.5 -> 3");

        var weight = scaled.AppliedPatches.Single(patch => patch.Path == "weight");
        var dispersion = scaled.AppliedPatches.Single(patch => patch.Path == "dispersion");
        Check(weight.ExactResult == 166.5m && dispersion.ExactResult == 22.5m &&
            dispersion.Result.GetInt32() == 22 && dispersion.Kind == CddaNumericKind.Integer,
            "Applied patches expose both the exact and the CDDA result");

        Check(item.ComestibleData?.SleepinessModifier == 7.5m && catalog.Diagnostics.Any(d =>
                d.Path == "sleepiness_mod" && d.Severity == CddaResolutionSeverity.Warning),
            "A member of unknown numeric type is left unrounded with a warning");
        var typed = new CddaItemResolver(options: new CddaResolverOptions
        {
            NumericKinds = new Dictionary<string, CddaNumericKind> { ["sleepiness_mod"] = CddaNumericKind.Integer }
        }).Resolve(sources);
        Check(typed.FindById("scaled")?.Definition.ComestibleData?.SleepinessModifier == 7m && !typed.Diagnostics.Any(),
            "Callers can supply a member's numeric type");
    }

    private static void JsonOptionsArePublic()
    {
        using var document = JsonDocument.Parse("/* comment */ [1, 2,]", CddaJsonOptions.DocumentOptions);
        Check(document.RootElement.GetArrayLength() == 2, "Document options allow comments and trailing commas");
        Check(CddaJsonOptions.Default.IsReadOnly && !CddaJsonOptions.Create().IsReadOnly &&
            CddaJsonOptions.GetUnitParsing(CddaJsonOptions.Default) == CddaUnitParsing.Strict &&
            CddaJsonOptions.GetUnitParsing(CddaJsonOptions.Create(CddaUnitParsing.Lenient)) == CddaUnitParsing.Lenient,
            "Serializer options are exposed read-only, with mutable copies on request");
        Check(JsonSerializer.Deserialize<List<int>>("[1, /* c */ 2,]", CddaJsonOptions.Default)?.Count == 2,
            "Serializer options match the library's JSON leniency");
    }

    private static CddaSourceRecord Record(string json) => CddaSourceLoader.ParseRecord(json);

    private static bool HasError(IEnumerable<CddaResolutionDiagnostic> diagnostics, string id, string fragment) =>
        diagnostics.Any(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error &&
            (diagnostic.Source.Id ?? diagnostic.Source.AbstractId) == id &&
            diagnostic.Message.Contains(fragment, StringComparison.Ordinal));

    private static bool Rejects<T>(string json)
    {
        try
        {
            JsonSerializer.Deserialize<T>(json);
            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
    }
}

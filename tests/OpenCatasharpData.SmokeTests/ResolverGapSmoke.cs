using System.Text.Json;
using OpenCatasharpData.Models;
using OpenCatasharpData.Resolution;

// Expected values are worked out by hand from the loader rules in doc/ITEM_RESOLUTION.md.
internal static class ResolverGapSmoke
{
    public static void Run()
    {
        ArmorEncumbrancePatchesEachPortion();
        ArmorScalarsStackRelativeAndProportional();
        ItemLevelCoversStayWithTheRecord();
        ArmorDirectivesCddaRejects();
        ExplicitValueOverridesArithmeticWithAWarning();
        PatchesUseEachMembersCddaDefault();
        Console.WriteLine("Resolver gap tests passed.");
    }

    private static readonly string Hat = """
        {"type":"ITEM","id":"hat","subtypes":["ARMOR"],"name":"hat","material_thickness":0.3,
         "environmental_protection":1,"warmth":8,
         "armor":[{"covers":["head"],"encumbrance":[4,9]},{"covers":["torso"],"encumbrance":5},
                  {"covers":["eyes"],"encumbrance":0}]}
        """;

    private static void ArmorEncumbrancePatchesEachPortion()
    {
        var catalog = new CddaItemResolver().Resolve(
        [
            Record(Hat),
            Record("""{"type":"ITEM","id":"big_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"big","proportional":{"encumbrance":1.5}}"""),
            Record("""{"type":"ITEM","id":"padded_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"padded","relative":{"encumbrance":2},"proportional":{"encumbrance":0.5}}"""),
            Record("""{"type":"ITEM","id":"lined_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"lined","relative":{"encumbrance":0.5},"proportional":{"encumbrance":2}}"""),
            Record("""{"type":"ITEM","id":"thin_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"thin","relative":{"encumbrance":-7}}"""),
            Record("""
                {"type":"ITEM","id":"tight_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"tight",
                 "armor":[{"covers":["head"],"encumbrance":10}],"relative":{"encumbrance":2}}
                """),
            Record("""{"type":"ITEM","id":"undeclared_hat","copy-from":"hat","name":"undeclared","relative":{"encumbrance":2}}""")
        ]);

        // 4 * 1.5 = 6, 9 * 1.5 = 13.5 -> 13, 5 * 1.5 = 7.5 -> 7; a 0 is left alone.
        Check(Encumbrance(catalog, "big_hat") == "[6,13]|7|0",
            "Proportional encumbrance scales each portion's value and fixed maximum, truncated");
        // (4 + 2) * 0.5 = 3, (9 + 2) * 0.5 = 5.5 -> 5, (5 + 2) * 0.5 = 3.5 -> 3.
        Check(Encumbrance(catalog, "padded_hat") == "[3,5]|3|0", "Relative encumbrance is added before scaling");
        // 4 + 0.5 = 4.5 -> 4 before doubling, so 8; 9.5 -> 9 -> 18; 5.5 -> 5 -> 10.
        Check(Encumbrance(catalog, "lined_hat") == "[8,18]|10|0", "Each step truncates to a whole number");
        // 4 - 7 and 5 - 7 clamp at 0; 9 - 7 = 2.
        Check(Encumbrance(catalog, "thin_hat") == "[0,2]|0|0", "Encumbrance is clamped at 0");
        Check(Encumbrance(catalog, "tight_hat") == "12", "The patch also applies to the record's own portions");
        Check(!catalog.FindById("big_hat")!.EffectiveJson.TryGetProperty("encumbrance", out _),
            "No item-level encumbrance is invented");

        var big = catalog.FindById("big_hat")!.AppliedPatches.Single(patch => patch.Path == "armor[0].encumbrance[1]");
        Check(big.ExactResult == 13.5m && big.Result.GetInt32() == 13, "Applied patches name the portion");

        Check(Encumbrance(catalog, "undeclared_hat") == "[4,9]|5|0" && HasWarning(catalog.Diagnostics,
                "undeclared_hat", "encumbrance", "only for a record that lists ARMOR"),
            "A record that does not list ARMOR itself does not read the armor patches");
    }

    private static void ArmorScalarsStackRelativeAndProportional()
    {
        var catalog = new CddaItemResolver().Resolve(
        [
            Record(Hat),
            Record("""
                {"type":"ITEM","id":"thick_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"thick",
                 "material_thickness":1,"relative":{"material_thickness":0.5,"environmental_protection":2.7,
                 "environmental_protection_with_filter":3},"proportional":{"environmental_protection":1.5}}
                """),
            Record("""{"type":"ITEM","id":"padded_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"padded","relative":{"material_thickness":0.2},"proportional":{"warmth":0.5}}"""),
            Record("""{"type":"ITEM","id":"scaled_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"scaled","proportional":{"material_thickness":3}}""")
        ]);

        var thick = catalog.FindById("thick_hat")!.EffectiveJson;
        // The record's own 1 still takes relative: 1 + 0.5.
        Check(thick.GetProperty("material_thickness").GetSingle() == 1.5f,
            "relative thickness applies on top of the record's own value");
        // 1 + 2.7 = 3.7 -> 3, then 3 * 1.5 = 4.5 -> 4.
        Check(thick.GetProperty("environmental_protection").GetInt32() == 4,
            "Protection takes relative then proportional, truncating each step");
        Check(thick.GetProperty("environmental_protection_with_filter").GetInt32() == 3,
            "An unset protection starts from 0");

        var padded = catalog.FindById("padded_hat")!.EffectiveJson;
        // 0.3 + 0.2 in single precision is 0.5; warmth keeps the generic rule: 8 * 0.5 = 4.
        Check(padded.GetProperty("material_thickness").GetSingle() == 0.5f &&
              padded.GetProperty("warmth").GetInt32() == 4,
            "Thickness is a float added to the inherited value");
        // 0.3 is held as the float 0.30000001, so 3 times it is 0.90000004, not the nearest float to 0.9.
        Check(catalog.FindById("scaled_hat")!.EffectiveJson.GetProperty("material_thickness").GetSingle() == 0.90000004f,
            "Thickness is scaled from its single-precision value");
        Check(!catalog.Diagnostics.Any(), "Armor scalar patches raise no diagnostics");
    }

    private static void ItemLevelCoversStayWithTheRecord()
    {
        var catalog = new CddaItemResolver().Resolve(
        [
            Record(Hat),
            Record("""{"type":"ITEM","id":"vest","copy-from":"hat","subtypes":["ARMOR"],"name":"vest","covers":["torso","arm_l"]}"""),
            Record("""{"type":"ITEM","id":"vest_child","copy-from":"vest","subtypes":["ARMOR"],"name":"child"}"""),
            Record("""{"type":"ITEM","id":"own_vest","copy-from":"vest","subtypes":["ARMOR"],"name":"own","armor":[{"covers":["head"]}]}""")
        ]);

        Check(Covers(catalog, "vest") == "torso,arm_l|torso,arm_l|torso,arm_l" &&
              catalog.FindById("vest")!.Definition.ArmorData?.Covers?.Count == 2,
            "Item-level covers replaces every portion's covers and stays on the record");
        Check(Covers(catalog, "vest_child") == "torso,arm_l|torso,arm_l|torso,arm_l",
            "A child inherits the portions the covers was applied to");
        Check(!catalog.FindById("vest_child")!.EffectiveJson.TryGetProperty("covers", out _) &&
              Covers(catalog, "own_vest") == "head",
            "Item-level covers is not inherited, so a child's own portions keep their covers");
    }

    private static void ArmorDirectivesCddaRejects()
    {
        var catalog = new CddaItemResolver().Resolve(
        [
            Record(Hat),
            Record("""{"type":"ITEM","abstract":"plain","name":"plain"}"""),
            Record("""{"type":"ITEM","id":"ok_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"ok","relative":{"material_thickness":1.7}}"""),
            Record("""{"type":"ITEM","id":"extend_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"x","extend":{"material_thickness":1}}"""),
            Record("""{"type":"ITEM","id":"delete_hat","copy-from":"hat","subtypes":["ARMOR"],"name":"x","delete":{"armor":[{"covers":["eyes"]}]}}"""),
            Record("""{"type":"ITEM","id":"relative_armor","copy-from":"hat","subtypes":["ARMOR"],"name":"x","relative":{"armor":[{"encumbrance":1}]}}"""),
            Record("""
                {"type":"ITEM","id":"new_armor","copy-from":"plain","subtypes":["ARMOR"],"name":"x",
                 "armor":[{"covers":["head"]}],"relative":{"environmental_protection":1}}
                """)
        ]);

        Check(catalog.FindById("ok_hat")?.EffectiveJson.GetProperty("material_thickness").GetSingle() == 2f,
            "A valid armor patch resolves");
        Check(HasError(catalog.Diagnostics, "extend_hat", "material_thickness") &&
              HasError(catalog.Diagnostics, "delete_hat", "armor"),
            "extend and delete on armor members are errors");
        Check(catalog.FindById("relative_armor") is not null &&
              HasWarning(catalog.Diagnostics, "relative_armor", "armor", "does not support 'relative'"),
            "relative on the portion list is a warning and leaves it unchanged");
        Check(HasError(catalog.Diagnostics, "new_armor", "environmental_protection"),
            "A patch on an armor value is an error when the parent has no armor data");
    }

    private static void ExplicitValueOverridesArithmeticWithAWarning()
    {
        var catalog = new CddaItemResolver().Resolve(
        [
            Record("""{"type":"ITEM","abstract":"box","name":"box","weight":"100 g","to_hit":1}"""),
            Record("""
                {"type":"ITEM","id":"heavy_box","copy-from":"box","name":"heavy","weight":"200 g","to_hit":3,
                 "relative":{"weight":"50 g","to_hit":1},"proportional":{"to_hit":2}}
                """)
        ]);

        var item = catalog.FindById("heavy_box")!.Definition;
        Check(item.Weight?.Grams == 200m &&
              catalog.FindById("heavy_box")!.EffectiveJson.GetProperty("to_hit").GetInt32() == 3,
            "The record's own values win");
        Check(HasWarning(catalog.Diagnostics, "heavy_box", "weight", "'relative' is ignored because the record sets") &&
              HasWarning(catalog.Diagnostics, "heavy_box", "to_hit", "'relative' and 'proportional' are ignored"),
            "Ignored relative and proportional are reported like extend and delete");
    }

    private static void PatchesUseEachMembersCddaDefault()
    {
        var items = new CddaItemResolver().Resolve(
        [
            Record("""{"type":"ITEM","abstract":"kit","subtypes":["GUN","COMESTIBLE","ARMOR"],"name":"kit","comestible_type":"FOOD"}"""),
            Record("""
                {"type":"ITEM","id":"kit_child","copy-from":"kit","subtypes":["GUN","COMESTIBLE","ARMOR"],"name":"child",
                 "relative":{"to_hit":1,"blackpowder_tolerance":2,"reload":-25,"monotony_penalty":3,"warmth":5,
                             "sight_dispersion":1},
                 "proportional":{"handling":2,"insulation":1.5}}
                """)
        ]);

        var child = items.FindById("kit_child")!.EffectiveJson;
        Check(Int(child, "to_hit") == -1 && Int(child, "blackpowder_tolerance") == 10 && Int(child, "reload") == 75 &&
              Int(child, "monotony_penalty") == 2 && Int(child, "warmth") == 5,
            "relative starts from CDDA's default: -2 + 1, 8 + 2, 100 - 25, -1 + 3, 0 + 5");
        Check(Int(child, "handling") == -2 && child.GetProperty("insulation").GetSingle() == 1.5f,
            "proportional starts from CDDA's default: -1 * 2, 1.0 * 1.5");
        // sight_dispersion is 30 for guns and -1 for gunmods.
        Check(!child.TryGetProperty("sight_dispersion", out _) &&
              HasWarning(items.Diagnostics, "kit_child", "sight_dispersion", "built-in default"),
            "A member whose default differs between slots is still reported");

        var materials = new CddaDefinitionResolver().Resolve<MaterialDefinition>(
        [
            Record("""{"type":"material","abstract":"base_mat","name":"base","density":1,"chip_resist":1,"wind_resist":50}"""),
            Record("""
                {"type":"material","id":"tough_mat","copy-from":"base_mat","name":"tough",
                 "relative":{"repair_difficulty":2,"wind_resist":10},"proportional":{"specific_heat_liquid":2}}
                """)
        ], "material");

        var material = materials.FindById("tough_mat")!.EffectiveJson;
        // Without copy-from CDDA value-initialises these members to 0, not to the C++ initialisers (10, 4.186).
        Check(Int(material, "repair_difficulty") == 2 && material.GetProperty("specific_heat_liquid").GetSingle() == 0f,
            "Material patches start from 0");
        Check(Int(material, "wind_resist") == 50 &&
              HasWarning(materials.Diagnostics, "tough_mat", "wind_resist", "optional value"),
            "wind_resist cannot take relative, so it is unchanged with a warning");
    }

    private static string Encumbrance(CddaResolvedItemCatalog catalog, string id) => string.Join("|",
        catalog.FindById(id)!.EffectiveJson.GetProperty("armor").EnumerateArray()
            .Select(portion => portion.GetProperty("encumbrance").GetRawText()));

    private static string Covers(CddaResolvedItemCatalog catalog, string id) => string.Join("|",
        catalog.FindById(id)!.EffectiveJson.GetProperty("armor").EnumerateArray()
            .Select(portion => string.Join(",", portion.GetProperty("covers").EnumerateArray().Select(part => part.GetString()))));

    private static int? Int(JsonElement record, string name) =>
        record.TryGetProperty(name, out var value) ? value.GetInt32() : null;

    private static CddaSourceRecord Record(string json) => CddaSourceLoader.ParseRecord(json);

    private static bool HasError(IEnumerable<CddaResolutionDiagnostic> diagnostics, string id, string path) =>
        diagnostics.Any(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Error &&
            (diagnostic.Source.Id ?? diagnostic.Source.AbstractId) == id && diagnostic.Path == path);

    private static bool HasWarning(IEnumerable<CddaResolutionDiagnostic> diagnostics, string id, string path, string fragment) =>
        diagnostics.Any(diagnostic => diagnostic.Severity == CddaResolutionSeverity.Warning &&
            (diagnostic.Source.Id ?? diagnostic.Source.AbstractId) == id && diagnostic.Path == path &&
            diagnostic.Message.Contains(fragment, StringComparison.Ordinal));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
    }
}

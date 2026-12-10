using System.Text.Json;
using OpenCatasharpData.Models;
using OpenCatasharpData.Parsing;

internal static class MeasurementSmoke
{
    public static void Run()
    {
        // These cases cover spellings CDDA rejects, so they opt into lenient parsing.
        var lenient = CddaJsonOptions.Lenient;
        var volumeMl = JsonSerializer.Deserialize<CddaVolume>("\"250 ml\"");
        var volumeL = JsonSerializer.Deserialize<CddaVolume>("\"0.25 L\"", lenient);
        Check(volumeMl.Millilitres == 250m && volumeMl.Litres == 0.25m, "Volume conversion");
        Check(volumeMl == volumeL && volumeMl.GetHashCode() == volumeL.GetHashCode(),
            "Equivalent volumes have value equality");
        Check(JsonSerializer.Serialize(volumeL) == "\"0.25 L\"", "Volume JSON source round trip");

        var lengthCm = JsonSerializer.Deserialize<CddaLength>("\"15 cm\"");
        var lengthMm = CddaLength.FromMillimetres(150m);
        Check(lengthCm.Millimetres == 150m && lengthCm == lengthMm,
            "Length normalisation and value equality");
        Check(CddaLength.FromKilometres(1m) == CddaLength.FromMetres(1000m),
            "Kilometre unit found in real CDDA item data");
        Check(JsonSerializer.Serialize(CddaLength.FromMetres(1.25m)) == "\"1.25 m\"",
            "New length values use invariant formatting");

        var massKg = JsonSerializer.Deserialize<CddaMass>("\"1.5 kg\"", lenient);
        Check(massKg.Grams == 1500m && massKg == CddaMass.FromGrams(1500m),
            "Mass normalisation and value equality");
        var unqualified = JsonSerializer.Deserialize<CddaMass>("5");
        Check(!unqualified.HasExplicitUnit && unqualified.Milligrams is null &&
            unqualified.Value == 5m && JsonSerializer.Serialize(unqualified) == "5",
            "Unqualified JSON numbers do not silently acquire units");
        Check(JsonSerializer.Serialize(JsonSerializer.Deserialize<CddaMass>("\"5\"", lenient)) == "\"5\"",
            "Unqualified JSON string remains a string");

        var minutes = JsonSerializer.Deserialize<CddaDuration>("\"15 m\"", lenient);
        Check(minutes.Minutes == 15m && minutes.Seconds == 900m, "Duration 'm' means minutes");
        Check(JsonSerializer.Deserialize<CddaLength>("\"15 m\"", lenient).Metres == 15m,
            "Length 'm' means metres");
        var compound = JsonSerializer.Deserialize<CddaDuration>("\" +1 day -23 hours 50m \"");
        Check(compound.Seconds == 6600m && compound.Unit == CddaDurationUnit.Compound,
            "Signed compound durations");
        Check(JsonDocument.Parse(JsonSerializer.Serialize(compound)).RootElement.GetString() ==
            " +1 day -23 hours 50m ", "Compound duration JSON round trip");
        var turns = JsonSerializer.Deserialize<CddaDuration>("\"1 turn 1 minutes 9 turns\"");
        Check(turns.Seconds == 70m && turns.ToTimeSpan() == TimeSpan.FromSeconds(70),
            "CDDA turns are one second each");
        Check(JsonSerializer.Serialize(CddaDuration.FromDays(2m)) == "\"2 d\"",
            "Typed duration factory serialises correctly");

        var rejectedUnit = false;
        try { JsonSerializer.Deserialize<CddaVolume>("\"10 cm\""); }
        catch (JsonException) { rejectedUnit = true; }
        Check(rejectedUnit, "Dimension mismatch raises JsonException");

        var dto = CddaRecordParser.Default.Parse(
            """
            {"type":"ITEM","id":"measurements","weight":"1 kg","volume":"2 L",
             "longest_side":"25 cm","barrel_length":"100 mm",
             "integral_weight":"500 g","integral_volume":"15 ml",
             "pocket_data":[{"pocket_type":"CONTAINER","max_contains_volume":"1 L",
                             "max_contains_weight":"2 kg","max_item_length":"35 cm",
                             "magazine_well":"250 ml"}]}
            """) as ItemDefinition;
        Check(dto is not null && dto.Weight?.Grams == 1000m &&
            dto.Volume?.Millilitres == 2000m && dto.LongestSide?.Millimetres == 250m &&
            dto.BarrelLength?.Millimetres == 100m &&
            dto.IntegralWeight?.Grams == 500m && dto.IntegralVolume?.Millilitres == 15m,
            "Item dimensions eagerly deserialised into distinct value types");
        Check(dto.PocketData?[0].MaxContainsVolume?.Millilitres == 1000m &&
            dto.PocketData[0].MaxContainsWeight?.Grams == 2000m &&
            dto.PocketData[0].MaxItemLength?.Centimetres == 35m &&
            dto.PocketData[0].MagazineWell?.Millilitres == 250m,
            "Pocket dimensions eagerly typed");

        var food = CddaRecordParser.Default.Parse(
            """{"type":"ITEM","subtypes":["COMESTIBLE"],"id":"food","spoils_in":"6 days"}""")
            as ItemDefinition;
        Check(food?.ComestibleData?.SpoilsIn?.Days == 6m, "Spoilage is a typed duration");
        var gunmod = CddaRecordParser.Default.Parse(
            """{"type":"ITEM","subtypes":["GUNMOD"],"id":"attachment","install_time":"15 m"}""")
            as ItemDefinition;
        Check(gunmod?.GunModData?.InstallTime?.Minutes == 15m, "Gunmod installation duration typed");

        var e = JsonSerializer.Deserialize<CddaEnergy>("\"2 kJ\"");
        var sameEnergy = CddaEnergy.FromJoules(2000m);
        Check(e.Joules == 2000m && e == sameEnergy &&
            e.Kilojoules == 2m, "Energy units convert and compare by joules");
        Check(JsonSerializer.Serialize(e) == "\"2 kJ\"" &&
            JsonSerializer.Serialize(CddaEnergy.FromWattHours(1m)) == "\"1 Wh\"",
            "Energy unit source and factory round trips");
        Check(JsonSerializer.Deserialize<CddaEnergy>("\"1 MJ\"", lenient).Joules == 1000000m &&
            JsonSerializer.Deserialize<CddaEnergy>("\"1 mJ\"").Joules == 0.001m,
            "Mega- and milli-joules remain distinct");

        var power = JsonSerializer.Deserialize<CddaPower>("\"2 kW\"");
        Check(power.Watts == 2000m && power == CddaPower.FromWatts(2000m),
            "Power units convert and compare by watts");
        Check(JsonSerializer.Deserialize<CddaPower>("\"1 MW\"", lenient).Watts == 1000000m &&
            JsonSerializer.Deserialize<CddaPower>("\"1 mW\"").Watts == 0.001m,
            "Megawatts and milliwatts remain distinct");
        Check(JsonSerializer.Serialize(power) == "\"2 kW\"",
            "Power source spelling round-trips");
        var noEnergyUnits = JsonSerializer.Deserialize<CddaEnergy>("5");
        Check(!noEnergyUnits.HasExplicitUnit && noEnergyUnits.Joules is null &&
            JsonSerializer.Serialize(noEnergyUnits) == "5",
            "Unitless energy remains unitless");
        var wrongDimension = false;
        try { JsonSerializer.Deserialize<CddaEnergy>("\"5 W\""); }
        catch (JsonException) { wrongDimension = true; }
        Check(wrongDimension, "Wrong physical dimension is rejected");

        var poweredItem = CddaRecordParser.Default.Parse(
            """{"type":"ITEM","id":"powered","subtypes":["GUN"],"power_draw":"100 W","energy_drain":"2 kJ"}""")
            as ItemDefinition;
        Check(poweredItem?.PowerDraw?.Watts == 100m &&
            poweredItem.GunData?.EnergyDrain?.Joules == 2000m,
            "Electrical measurements are eagerly typed in item and gun data");

        var c = JsonSerializer.Deserialize<CddaTemperature>("\"7 C\"");
        var mC = JsonSerializer.Deserialize<CddaTemperature>("\"7000 mC\"");
        Check(c.Celsius == 7m && c.MilliCelsius == 7000m &&
            c == mC && c.GetHashCode() == mC.GetHashCode(),
            "Celsius and milli-Celsius normalise to the same absolute temperature");
        var zeroC = CddaTemperature.FromCelsius(0);
        var freezingF = JsonSerializer.Deserialize<CddaTemperature>("\"32 F\"", lenient);
        var freezingK = JsonSerializer.Deserialize<CddaTemperature>("\"273.15 K\"", lenient);
        Check(zeroC == freezingF && zeroC == freezingK &&
            freezingF.Fahrenheit == 32m && freezingK.Kelvin == 273.15m,
            "Fahrenheit and Kelvin convert absolute temperatures correctly");
        Check(JsonSerializer.Deserialize<CddaTemperature>("\"-23 C\"").Kelvin == 250.15m &&
            JsonSerializer.Serialize(c) == "\"7 C\"" &&
            JsonSerializer.Serialize(CddaTemperature.FromKelvin(273.15m)) == "\"273.15 K\"",
            "Signed temperatures and original JSON shape");
        var unqualifiedC = JsonSerializer.Deserialize<CddaTemperature>("23");
        Check(!unqualifiedC.HasExplicitUnit && unqualifiedC.Celsius is null &&
            unqualifiedC.Value == 23m && JsonSerializer.Serialize(unqualifiedC) == "23",
            "Bare numbers do not silently acquire Celsius units");
        Check(JsonSerializer.Serialize(
            JsonSerializer.Deserialize<CddaTemperature>("\"23\"")) == "\"23\"",
            "Unitless string retains string source shape");
        var rejectedTemp = false;
        try { JsonSerializer.Deserialize<CddaTemperature>("\"7 kJ\""); }
        catch (JsonException) { rejectedTemp = true; }
        Check(rejectedTemp, "Temperature rejects incompatible physical dimensions");
        var seedTemperature = (ItemDefinition)CddaRecordParser.Default.Parse(
            """{"type":"ITEM","id":"seed_temperature","subtypes":["SEED"],"growth_temp":"-23 C"}""");
        Check(seedTemperature.SeedData?.GrowthTemperature?.Celsius == -23m,
            "Seed growth temperatures use the dedicated value type");
        var edible = (ItemDefinition)CddaRecordParser.Default.Parse(
            """{"type":"ITEM","id":"edible_freezing","subtypes":["COMESTIBLE"],"freezing_point":-8}""");
        Check(edible.ComestibleData?.FreezingPoint?.Celsius == -8m &&
            edible.ComestibleData.FreezingPointCelsius == -8m,
            "Numeric freezing point retains its documented Celsius semantics");

        Console.WriteLine("Typed measurement value tests passed.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAILED: " + message);
    }
}

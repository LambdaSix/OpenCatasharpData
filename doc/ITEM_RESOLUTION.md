# Source versus resolved CDDA data

The raw source loader and ITEM resolver are **opt-in** and intentionally
separate from the existing eagerly typed CddaJsonLoader, which continues to
return definitions exactly as written without applying inheritance.

## Usage

~~~csharp
using OpenCatasharpData.Models;
using OpenCatasharpData.Resolution;

// Read source files without losing copy-from, patches or original JSON.
var source = await CddaSourceLoader.LoadDirectoryRecordsAsync(
    "/path/to/Cataclysm-DDA/data/json/items");

// Resolve all included ITEM records, then produce eagerly typed DTOs.
var catalog = new CddaItemResolver().Resolve(source);
foreach (var problem in catalog.Diagnostics)
    Console.WriteLine(problem);

var item = catalog.FindById("556");
var damage = item?.Definition.AmmoData?.Damage?.Amount;
var original = item?.Source.RawJson;  // Original unmodified JSON.
var effective = item?.EffectiveJson;  // Flattened, directives removed.

// ItemDefinition.Subtypes = the list declared on the child source.
// EffectiveSubtypes = inherited and declared slots, all materialised.
var slotNames = item?.EffectiveSubtypes;
~~~

Alternatively, the convenience API reads the directory and resolves it:

~~~csharp
var result = await CddaSourceLoader.LoadResolvedItemsAsync(
    "/path/to/my-complete-item-data-directory");
var consumables = result.GetItemsWith<ComestibleData>();
~~~

CddaSourceLoader.ParseRecord(json) supports constructing an individual
raw source object. Use new CddaItemResolver(myCddaRecordParser) to pass
the same independent/custom handler registry used for raw DTO loading.

## Result model

- CddaResolvedItemCatalog.Items contains concrete ITEM definitions.
- Templates contains abstract definitions, used only as parents.
- SourceRecords contains the raw input records supplied to the resolver,
  including non-ITEM definitions (they are never resolved by this ITEM resolver).
- Diagnostics lists every problem, in source order. HasErrors tells whether any
  record failed; ThrowIfErrors() turns the first error into a
  CddaResolutionException for callers that want all-or-nothing.
- CddaResolvedItem.Source stores file path, array index and cloned original JSON.
- CddaResolvedItem.Definition is the final eagerly deserialised ItemDefinition
  with all recognised subtype components attached.
- EffectiveJson is the flattened JSON used to construct that DTO.
- EffectiveSubtypes includes the inherited slots. The DTO's Subtypes retains
  only the source record's declared subtypes list.
- AppliedPatches lists each relative or proportional adjustment the record made,
  with the inherited value, the operand, the CDDA-rounded result written to the
  effective JSON, and the exact unrounded result.

Input records are never mutated. Source identity and inheritance provenance
remain available even if a resolved DTO is changed.

## Other record types

CddaDefinitionResolver resolves any record type with the same engine:

~~~csharp
var materials = new CddaDefinitionResolver()
    .Resolve<MaterialDefinition>(source, "material");
var carbon = materials.FindById("carbonfiber")?.Definition;
~~~

ITEM and material records use built-in knowledge of how CDDA loads their members
(numeric types, defaults, keyed lists, members read as mandatory). Other types use
the generic rules: numeric members are patched without rounding (with a warning),
and extend/delete merge nested objects recursively.

## Diagnostics

Each copy-from chain is resolved on its own. A diagnostic has a severity, the
source record, the member path and a message:

- **Error**: CDDA rejects the record (its loader throws). The record is left out
  of the results, and so is every record that copies from it, each with its own
  diagnostic. Everything else still resolves.
- **Warning**: CDDA reports the problem but keeps loading, or the resolver cannot
  reproduce CDDA exactly. The record is resolved.

## Inheritance rules

The rules follow the pinned CDDA loader (generic_factory.h, units.h,
item_factory.cpp, damage.cpp, itype.cpp, material.cpp):

- copy-from with abstract or concrete parents and chained inheritance.
  Missing fields inherit from the parent; explicit child fields replace them.
  relative, proportional, extend and delete for a member the child sets itself
  are ignored, as in CDDA, and each is reported as a warning on that member.
  The armor members below are the exception.
- The child's declared subtypes is **not** inherited as a declared list, but
  the effective subtype slots are inherited so composed components still load.
- relative and proportional need a copy-from parent. When both name the same
  member, CDDA applies proportional and ignores relative (reported as a warning).
- **Arithmetic.** Results follow the C++ member type. int members truncate
  toward zero after multiplying in double precision (25 * 0.9 = 22); float
  members are rounded to single precision; item melee damage is floored after
  every change, including for damage types the patch does not name.
  A member whose type the resolver does not know is left unrounded with a
  warning; supply its type through CddaResolverOptions.NumericKinds.
- **Unit strings.** relative adds unit strings of the same kind, e.g.
  `"relative": { "weight": "50 g" }` on `"100 g"` gives `"150 g"`. Mass, volume,
  length, energy, power, money and duration are supported. proportional
  multiplies the integer base amount (mg, ml, mm, mJ, mW, cents, seconds) and
  truncates. Results are written with the largest unit that divides them
  exactly, e.g. `"1250 cent"`.
- **Damage.** proportional damage selects the entry by damage_type and scales
  amount, armor_penetration and the multipliers (a factor of 1 or below 0 is an
  error); barrel amounts follow amount. relative damage adds to every entry of
  the same type; an adder multiplier of exactly 1 counts as 0, and
  constant_armor_multiplier is not added, as in CDDA. A type the parent lacks
  adds nothing (warning).
- **Members the parent does not set.** CDDA applies relative and proportional
  to the value the root record was given. A member read without a default is
  value-initialised (0), not set to the C++ field's initialiser. The resolver
  uses these defaults:
  - ITEM: price 0 cent, price_postapoc -1 cent, weight, volume and melee damage
    types 0; to_hit -2; handling -1; monotony_penalty -1; blackpowder_tolerance
    8; reload and reload_time 100; insulation 1.0; 0 for addiction_potential,
    calories, capacity, chapters, charges, charges_per_use, dispersion,
    durability, environmental_protection(_with_filter), fun, healthy,
    initial_charges, intelligence, light, material_thickness, max_charges,
    min_strength/dexterity/intelligence/perception, parasites, quench, range,
    recoil, shot_spread, solar_efficiency, stack_size, stim and warmth.
  - material: 0 for freezing_point, latent_heat, repair_difficulty,
    sheet_thickness and the two specific heats.

  count, loudness and sight_dispersion are left out because their defaults
  differ between item slots (ammo count 1, magazine count 0; ammo loudness -1,
  gun 0; gun sight_dispersion 30, gunmod -1). max_encumbrance is not read by
  CDDA's item loader. For these and any other member the resolver reports a
  warning and leaves the member unset.
- **wind_resist** on a material is an optional value in CDDA, which has no
  relative or proportional. CDDA reports the directive and keeps the inherited
  value; so does the resolver, with a warning.
- **Armor slot.** A record that lists ARMOR in its own subtypes reads these
  members with the armor slot's rules instead of the generic ones:
  - An item-level covers (a string or a list) replaces the covers of every
    armor portion of that record, inherited or its own. It is kept on the
    record but not inherited: a child gets the portions it was applied to.
  - material_thickness, environmental_protection and
    environmental_protection_with_filter are item-level values that CDDA copies
    into every portion. relative and then proportional both apply on top of the
    value the record sets or inherits (0 when neither does), even when the record
    sets the member itself. Protections are ints, truncated after each step;
    thickness is a float. A proportional factor is not checked.
  - relative and proportional encumbrance (numbers) change every portion's
    encumbrance and, for an `[encumbrance, max]` pair, its fixed maximum. Each
    value above 0 is added to, then multiplied, in single precision, truncated to
    an int after each step, and clamped at 0; values of 0 or less are left
    alone. No item-level encumbrance is written. Applied patches name the
    portion, e.g. `armor[0].encumbrance[1]`.
  - extend or delete on the three item-level values or on armor is an error.
    relative or proportional on armor is a warning and leaves the portions
    unchanged. extend or delete on encumbrance, and a non-number encumbrance
    patch, are ignored with a warning.
  - When the parent has no armor data (its subtypes lack ARMOR), CDDA builds
    the slot as if there were no copy-from, so any directive on armor or the
    three item-level values is an error.

  CDDA only reads a slot for the subtypes the record lists itself. A record
  that does not list ARMOR gets a warning for relative, proportional, extend or
  delete on encumbrance or armor, which are ignored.
- **proportional factors** of 0 or less, or exactly 1, are reported and leave
  the value unchanged, as CDDA does.
- **Keyed lists** (qualities, charged_qualities, material, min_skills, vitamins)
  are maps keyed by id in CDDA. delete removes the entry with that id whatever
  form it is given in, so `"delete": { "qualities": [ "COOK" ] }` removes
  `["COOK", 1]`. extend with an id that already exists, and delete of an id that
  is not there, are errors. relative on qualities adds to the level of the
  quality with that id.
- **Other lists**: extend appends (string lists act as sets, so duplicates are
  skipped) and delete removes the first equal entry; deleting a value that is not
  there is an error.
- **Objects**: extend on rot_spawn re-reads the given members over the inherited
  ones (`"extend": { "rot_spawn": { "chance": 0 } }` keeps the monster).
  properties and variables are maps: extend adds keys, delete removes them.
  extend or delete on any other ITEM or material object member is an error, as
  CDDA does not support it.
- Members CDDA reads as mandatory (ITEM name; material name, density,
  chip_resist, ...) accept no directives.
- Duplicated identifiers, missing parents and cycles are errors on the records
  involved.

These transformations are performed on a **fresh JSON tree**, then the
existing independent parser handlers materialise fully typed DTOs.

## Important limits

**This is a source-data resolver, not a complete reimplementation of the CDDA
C++ loaders.** It works on JSON, so it only knows what is listed above about
each member:

- Item identity keys must be unique across the supplied dataset. Conflicting
  mod overrides/load-order updates are **rejected**, not guessed at.
- The set of source records must include referenced parents, including
  parent templates located outside the chosen directory.
- Damage types named `all`, `physical` or `non_physical` in melee damage
  patches need CDDA's damage-type registry; patches that depend on it are errors.
- Bound checks that some C++ readers apply after a patch (e.g. not-negative
  values) are not applied.
- CDDA reads a subtype's members (warmth, damage, calories, ...) only when the
  record lists that subtype in its own subtypes, and rejects any directive on a
  slot member when the parent lacks that slot. Apart from the armor rules above,
  the resolver patches slot members whatever the record lists. Pinned data
  always repeats subtypes on records that change slot members.
- This layer does not apply game-side defaults to members nobody patches, or
  validate that the resulting content has equivalent gameplay semantics to CDDA.
- Unmodelled leaf properties survive in the effective JSON and extension data.
- No lazy parsing takes place in the resulting item DTOs. Parsing source JSON
  trees is a separate ingestion/resolution operation, not a DTO accessor.

## Performance

The BenchmarkDotNet project includes ResolutionBenchmarks for resolving 100
already prepared raw source items and parsing a single source record.
Its measurements are separate from the existing file and catalogue benchmarks
so the impact of this opt-in transformation can be evaluated independently.

Run with:

~~~bash
dotnet run --project benchmarks/OpenCatasharpData.Benchmarks -c Release -- \
  --filter '*ResolutionBenchmarks*'
~~~

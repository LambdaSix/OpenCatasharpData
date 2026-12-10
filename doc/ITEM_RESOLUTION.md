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
item_factory.cpp, damage.cpp, itype.cpp):

- copy-from with abstract or concrete parents and chained inheritance.
  Missing fields inherit from the parent; explicit child fields replace them,
  and relative/proportional for a member the child sets itself are ignored.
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
  to the member's default value. The resolver does the same where the default
  is known (for ITEM: price, price_postapoc, weight, volume, dispersion, fun,
  healthy, calories, quench, range, recoil, encumbrance, and melee damage, whose
  types default to 0). For other members it reports a warning and leaves the
  member unset.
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

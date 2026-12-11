# Computed translation twin pin (S.2h1a)

What `tests/Xrmd.Workflows.Tests/ComputedTranslationTwinTests.cs` records of the translations of calculated, formula and rollup
columns: the `ComputedDefinition` or `RollupDefinition` that `CalculatedColumns` (`Translate`, `Check`), `RollupColumnsService`
(`Translate`), and `FormulaTranslator` and `CalculatedTranslator` (`Translate`, called directly) give for a corpus of definitions, or the refusal they raise. It is
written on the code before the translators move from the SDK metadata types onto xrmverse's own model types (plan S.2h1a), and the later
tasks of that plan keep it byte-identical. This is a **twin pin** of the translations, not a golden of a stored or wire format: it
records no row, answer or file of the server.

The same write-if-missing rule applies as in the other golden and twin directories: a missing file is written once and the test fails,
and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

| File | Holds |
|---|---|
| `translations.txt` | One line per case, in corpus order: `{group} {case}: {definition}`, or `{group} {case}: !{exception type}\|{0x error code, or -}\|{HTTP status, or -}\|{message}` for a refusal (the code and the status of an `XrmdFaultException`). |

## The cases

Each case is metadata built with the builders of the translator tests (`CalculatedTranslatorTests`, `RealCalculatedXamlTests`,
`FormulaTranslatorTests`, `FormulaSqlSizeTests` on the tables of `TestMetadata`, `RollupTranslatorTests`), converted once to model
objects (`SdkMetadataBridge.ToModel`: one model per table and relationship of the case, the translated column at its position in its
table). The groups:

- `calculated`, `calculated-refused`: every `.xaml` of `fixtures/calculated/` on the column type its test gives it, every file of
  `fixtures/calculated/real/` on the export's tables (and `Check` for `xrmv_fxtotal`), and the accepted and refused variants of the
  calculated translator tests (options, empty constants, chains and cycles, parent records, date behaviours, result types, definitions
  that are missing or do not parse).
- `formula`, `formula-refused`: the formulas of `fixtures/formula/values.json` (`definitions_as_stored` and `followup.definitions`, as
  columns of one table with the `xrmv_amount` they read, translated and checked), its `refused` keys (Dataverse's refusals; a leading
  `=` is read by xrmverse, so that one is in `formula`), every formula of the formula translator tests, and every formula of the SQL size
  tests, translated and checked (`sql-size`).
- `formula-static`: `FormulaTranslator.Translate` called directly, with a chain callback that throws `no chain` (as are the direct
  calls of the `types` group).
- `rollup`, `rollup-refused`: every `.xaml` of `fixtures/rollup/`, `fixtures/rollup/real/` and `fixtures/rollup/real/designer/`, on the
  model of the rollup translator tests with a hierarchical relationship and without one, and the refusals of those tests.
- `types`: a calculated, a formula and a rollup column of each column type, reading a column of each type, comparing it with (or
  filtering it on) a constant of its type, and reading a parent or related rows through a column of each type. Each case gives the
  definition a value of the column's own type and a choice column the option values `100000000`–`100000002` the definitions use, so it
  reaches the type test it names; a case refused for another reason says so in its name (a choice without an option set or with no
  options). `CalculatedTranslator.Translate` (given `trim.xaml`, a text value) and `FormulaTranslator.Translate` are also called
  directly on a column of each type, so the result-type and column-type refusals are pinned for the types whose SDK columns have no
  `FormulaDefinition`. The column types: a plain `AttributeMetadata`, text, memo, whole number, big integer, decimal, float,
  currency, base currency, yes/no, a date of each behaviour and one without a behaviour, a choice (with options, without an option set,
  with no options), choices, status, status reason, entity name, a lookup, a customer, an owner and a party list lookup; and a table
  without columns or without relationships.

## How the translators are called

By reflection, so that the test compiles and reads the same whichever types the translators take: the public `Translate` or `Check`
whose first parameter takes a `TableDefinition` when there is one, else the one whose first parameter is an `EntityMetadata`. The
model member is given the model objects of the case and finders over them (tables by logical name, relationships by SchemaName in any
case). The SDK member is given their SDK form (`SdkMetadataBridge.ToSdk`), each table converted once for the call, the column taken at
its position in the converted table, as the store's crossings did. Each case gets a new `CalculatedColumns` or `RollupColumnsService`,
so no line depends on another's cache.

`ComputedTranslationTwinTests.Translations_leave_the_definitions_as_they_were` checks, for every case, that the `MetadataJson` text of
each model table, column and relationship of the case is the same after the call as before it, refusals included.

## The text of a definition

A record is written as `{TypeName}(` then its public instance properties in declaration order as `{Name}={value}` joined by `, ` then
`)`; a list as `[a, b]`; a string in double quotes (`\`, `"`, CR and LF escaped); `null` as `null`; a number, a date (`O`) or a yes/no
value invariant; an enum member by name. A message is written on one line (`\`, CR and LF escaped). A value held where its type is
not declared (a property or a list item of type `object`: a literal, a rollup filter value) is followed by `:` and its CLR type name,
so the whole number `Literal(Value=2:Int32)` and the decimal `Literal(Value=2:Decimal)` differ; a value in a typed property (a name, a
mask, an enum) is written without it.

A definition whose text would pass 16,384 characters is written in its shared form: `shared #r where #1=…; #2=…; …`, each distinct record
once (by its text), numbered in the order it is first finished (children first), a record inside another written as its number. A tree
that reads one value several times (the two sides of a blank-safe `=`, the subject of `Switch`) holds it once in memory and would be
written out once per read: the nested formulas of the SQL size tests would take gigabytes.

## What the pin checked on the code as it was

- The model column types set the same `AttributeType` in their constructors as the SDK types do, and `ChoiceSet.Options` is never null
  (an empty list, as the SDK's `OptionSetMetadata.Options`). A column whose `AttributeType` is null in the JSON (a plain
  `AttributeMetadata`) reads null on both sides; a lookup whose `AttributeType` was set to null on the SDK side reads `Lookup` again once
  converted, since the JSON leaves the null out and the constructor sets it.
- The refusal texts that name a column type print the `AttributeType` member name (`String`, `Picklist`, `Virtual` for a multi-choice
  column, `Customer`, …), an empty text where it is null (`which is not a lookup to one table ()`), and in the rollup filter the CLR
  name of the SDK type where it is null (`(AttributeMetadata)`). A date column without a behaviour reads as `UserLocal`.
- A calculated or formula column that reads a plain `AttributeMetadata` column is refused with a `NotSupportedException`
  (`… has no SQL mapping.`), not an `XrmdValidationException`.
- No translator assigns to a member of a table, column or relationship it is given, or changes one of their collections.

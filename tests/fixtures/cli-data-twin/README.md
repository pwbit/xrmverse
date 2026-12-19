# CLI data twin pins (S.2h3b)

What the CLI's table reader `DataTable` (`src/Xrmd.Cli/Commands/DataTable.cs`) and the commands built on it, `xrmd data export`,
`xrmd data import`, `xrmd data query` (`DataCommands.cs`) and `xrmd dev seed` (`DevCommands.cs`), do today, written once from the code
before they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are **twin
pins of the CLI's code**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire format, and
nothing here describes Dataverse.

| File | Written by | What it holds |
| --- | --- | --- |
| `data-columns.txt` | `CliDataTwinTests.Data_columns_are_todays` (`tests/Xrmd.Integration.Tests/`) | for every table of the organization (`table {name}`), in ordinal order: the entity set, primary id, primary name and party navigation `DataTable.LoadAsync` reads; the logical names of its `Columns`; for every attribute of the table's Web API metadata, its `@odata.type` and either `not read` or the kind the reader holds, the properties listed below, `IsDataType` and `IsWritable`; for a lookup, `Navigation(lookup)` and `Navigation(lookup, target)` for each target (or the exception's type and text); every `Unsupported` entry with its server type and the lines `data export` and `dev seed` print for it |
| `commands.txt` | `CliDataTwinTests.Data_commands_are_todays` (`tests/Xrmd.Cli.Tests/`) | one section per run (`=== xrmd {arguments} ===`): the exit code, standard output, standard error, the file an export writes (`file:`) and every request sent (method, path and query, `Prefer` header, body); each import file is written before its run (`=== file {name} ===`) |

## The corpus

- **`data-columns.txt`.** An organization on a database of its own (seeded as every test organization) after these `xrmd` commands, run
  in process: `publisher create` (prefix `sd`), `table create sd_all`, `table choice add sd_level`, `table column add` of one column of
  each schema column type on `sd_all` (a string with `--max-length 8`, a memo, a whole number, a decimal, money, yes/no, a date, a
  choice and a multi-select on `sd_level`, a lookup to `account`, a customer, a file, an image), then a local choice `sd_local` added
  through the Web API (the CLI adds choices bound to a global choice only), `table create sd_act --activity` and
  `table relationship add sd_act --to sd_all`. The organization has 88 tables.
- **`commands.txt`.** A fake Web API (one responder, every answer a fixed JSON text, every id fixed) serving a table `t` (entity set
  `ts`), an activity table `a` (`acts`) and a table `k` (`ks`), and the lookup targets `account`, `contact`, `transactioncurrency`,
  `emptytable` (no active rows), `systemuser` and `team`; one active row of `account` has an id that is not a GUID. The columns of `t`: the primary id; text and memo with and without a maximum
  length (10, 3, 1, 5, 12, none), with and without a label; whole numbers with narrow, full-range, no and negative bounds; big integers
  with and without bounds; decimals, doubles and money with and without bounds and a precision, one money range beyond ±7e28; yes/no; a date; a choice with its
  own options, one bound to a global choice the fake describes (one option without a value), one bound to a global choice without
  options and one without an option set; a multi-select; a state and a status the readers read, and the server's own state and status,
  whose options carry a `#`-prefixed `@odata.type`; a required lookup with two relationship rows (the first wins), an optional custom
  lookup and a required non-custom one without relationship rows, a lookup with a relationship per target, a customer with and
  without relationship rows, a currency lookup, a required lookup to a table without active rows, a lookup without targets, an owner;
  a column stored by another (`AttributeOf`), one not valid for create and one not valid for read; an image (one not valid for create),
  a file, an entity name, a managed property and a calendar-rules column (`@odata.type` `AttributeMetadata`); an unknown `@odata.type`
  with and without an `AttributeType` and one not valid for create; an attribute whose `@odata.type` is last, one without the leading
  `#` and one without an `AttributeType`. `a` has a party list, a lookup with a relationship per target and the server's state; the
  primary id of `k` is an entity name column not valid for create. The relationships come on two pages, with rows of other tables and a
  row with an empty navigation; the activity's party navigation is `a_activity_parties`. `ts` has two record pages (lookups with and
  without the `lookuplogicalname` annotation, nulls, text to quote), a page answering a `$filter` whose two-target lookup has no
  annotation, and a page for queries; a create whose body contains `refused` is answered 400.
- **Runs.** `data export t` as CSV and as JSON, `data export t --filter …` (the lookup without annotation), `data export a`;
  `data import t` of a CSV file (valid rows, a row for each conversion and bind failure, a row with the wrong field count, a refused
  row) and of a JSON file (valid rows, a row for each failure, a value that is not an object, a refused row; `-o json`); `data import t`
  of five files whose header names an unsupported column, a missing one, one not valid for create, one stored by another and one twice
  (after a lookup); `data import k`; `dev seed t --count 5 --seed 7` twice and `dev seed a --count 2 --seed 7`; `data query --odata` and
  `--fetch` of `t`.

## How each test reaches the code

- `data-columns.txt`: `DataTable` is internal; its members are found by reflection by their name and parameter count (`LoadAsync`,
  `Find`, `IsDataType`, `IsWritable`, `Navigation` with one and with two parameters, `SkipMessage`, and the properties `Columns`,
  `Unsupported`, `EntitySet`, `PrimaryId`, `PrimaryName`, `PartyNavigation`), all before any call whose failure the file records.
  `LoadAsync` runs with the CLI's public `XrmdClient` on the test server with a development token, as the commands run it. The
  attributes are read from the same Web API path the reader reads.
- `commands.txt`: every run goes through `CliApp.RunAsync`, signed in with a development profile, against the fake on the CLI's real
  `XrmdClient`.
- Both tests read every property by its name, so they compile and read the same whichever metadata types the reader holds.

## When the seeded metadata changes

`data-columns.txt` covers every table and attribute of a seeded organization, so a change to the seeded metadata (a table, column,
option or relationship that the seed adds, removes or changes) makes `Data_columns_are_todays` fail although `DataTable` did not
change. When the seed change is intended, refresh the file in the pull request that changes the seed: delete it, run
`Data_columns_are_todays` once on SQL Server (it writes the file and fails), run it again on SQL Server and with
`XRMD_TEST_PROVIDER=postgres` (both pass), and check in the diff that only the lines of the changed tables differ. A change to
`DataTable`, `DataCommands.cs` or `DevCommands.cs` never refreshes this file or `commands.txt`.

## How values are written

- An attribute's kind is the `[WireType]` name of a model type, the type name of any other type: `StringAttributeMetadata`,
  `LookupAttributeMetadata`, and so on.
- The properties of each attribute the reader keeps, when its type has them: `LogicalName`, `AttributeType`, `IsValidForCreate`,
  `IsValidForRead`, `AttributeOf`, `IsCustomAttribute`, `SchemaName`, `MaxLength`, `MinValue`, `MaxValue`, `Precision`, `Targets`,
  `RequiredLevel.Value`, `DisplayName.UserLocalizedLabel.Label`, `OptionSet.Name`, `OptionSet.Options[].Value`. A string is written
  `String` and its JSON text, a number or flag as its CLR type and invariant text (`Int32 8`, `Decimal 0.0000000001`, `Boolean true`),
  an enum value as its member name (`Lookup`, `ApplicationRequired`), a list as its items, a missing value `null`.

## Normalisation

- `data-columns.txt`: the empty id is written `{empty}`, any other id `{new}` (none is printed today). The organization's tables and
  attributes are ordered by their logical name, ordinally, in C#; the file is the same on SQL Server and on PostgreSQL.
- `commands.txt`: the run's temporary folder is written `{dir}`. The creates of an import or a seed are sent in parallel, so the
  requests of a run are written in arrival order up to the first create, then the creates ordered by their text, ordinally.

## Facts found while pinning

- For each of the sixteen pairs `StringAttributeMetadata`/`TextColumn`, `MemoAttributeMetadata`/`MemoColumn`,
  `IntegerAttributeMetadata`/`IntegerColumn`, `BigIntAttributeMetadata`/`BigIntColumn`, `DecimalAttributeMetadata`/`DecimalColumn`,
  `DoubleAttributeMetadata`/`DoubleColumn`, `MoneyAttributeMetadata`/`MoneyColumn`, `BooleanAttributeMetadata`/`BooleanColumn`,
  `DateTimeAttributeMetadata`/`DateTimeColumn`, `PicklistAttributeMetadata`/`ChoiceColumn`,
  `MultiSelectPicklistAttributeMetadata`/`MultiChoiceColumn`, `StateAttributeMetadata`/`StateColumn`,
  `StatusAttributeMetadata`/`StatusColumn`, `LookupAttributeMetadata`/`LookupColumn`,
  `UniqueIdentifierAttributeMetadata`/`UniqueIdentifierColumn` and `EnumAttributeMetadata`/`ChoiceColumnBase`, the model type carries the
  SDK type's name as its wire type; among the sixteen, the subtype relations are the same (the picklist, multi-select, state and status
  types derive from the enum type on both sides, no other pair derives from another), and a new instance has the same `AttributeType`
  (`String`, `Memo`, `Integer`, `BigInt`, `Decimal`, `Double`, `Money`, `Boolean`, `DateTime`, `Picklist`, `Virtual` for the
  multi-select, `State`, `Status`, `Lookup`, `Uniqueidentifier`; the enum types are abstract).
- The members of `AttributeTypeCode` and `ColumnTypeCode` have the same names for the same numbers (0 `Boolean` to 20 `EntityName`),
  and so do `AttributeRequiredLevel` and `RequirementLevel` (0 `None`, 1 `SystemRequired`, 2 `ApplicationRequired`, 3 `Recommended`).
- The properties printed have the same CLR types on both sides (`int?` lengths, bounds and precisions, `long?` big integer bounds,
  `decimal?` decimal bounds, `double?` double and money bounds, `bool?` flags), but for `Targets` (an array, a list) and the containers
  of labels, required levels and options, which are printed by their values only.
- Today's reader and `MetadataJson.DeserializeColumn` read the same attributes, after the same reordering of `@odata.type`, with the
  same properties: the 1,931 attributes of the organization of `data-columns.txt` on both engines and the 63 attributes of the corpus
  of `commands.txt`. Neither reads a state or status attribute as the server writes it (its options carry a `#`-prefixed
  `@odata.type`), an unknown `@odata.type`, or `AttributeMetadata` itself; both read an `@odata.type` placed last or without the `#`.
- So every state and status column of the organization (87 each) is named in `Unsupported` with its type, and `data export` and
  `dev seed` print a skip line for it; the other unsupported entries are the party lists of the activities (20) and the image of
  `sd_all`. The file column of `sd_all` reports `IsValidForCreate` false and is neither exported nor named.

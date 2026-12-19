# Schema twin pins (S.2h3a)

What `Xrmd.Schema` (`src/Xrmd.Schema/`), the schema apply of the server (`src/Xrmd.Admin/SchemaApplier.cs`, Admin API
`/admin/schema`) and the CLI's `xrmd table` commands (`src/Xrmd.Cli/Commands/TableCommands.cs`) do today, written once from the code
before they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are **twin
pins of the schema code**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire format, and
nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `column-types.txt` | `SchemaTwinTests.Column_types_are_todays` (`tests/Xrmd.Integration.Tests/`) | one section per schema column of every type and parameter (`=== {case} ===`): the definition the column types build (model CLR type and model JSON) or the exception's type and text; the same for each primary name and table primary; each validation text; then, for every column of every published table of the corpus, the column read back (only this section holds its type name, whether it is generated, and the schema column it exports as, with its options) |
| `bodies.txt` | `SchemaTwinTests.Web_api_bodies_are_todays` | one section per `xrmd table` command body (table, column of each type, relationship, choice): the JSON the CLI sends to the Web API, or the exception's type and text |
| `plans.txt` | `SchemaTwinTests.Plans_are_todays` | one section per document and organization state (`=== {case} ===`): each plan change (its description and its request: message name, then each parameter's key, CLR type and model JSON), the extras, or the rejection's type and text |
| `exports.txt` | `SchemaTwinTests.Exports_are_todays` | one section per organization state and publisher prefix: the exported YAML, or the refusal's type and text |
| `apply.txt` | `SchemaTwinTests.Apply_is_todays` | each Admin API call of a scenario (`POST /admin/schema/apply`, dry run and not, `GET /admin/schema`): status code and body; after each apply, the tables, columns, relationships, choices and solution components it created (model JSON) |
| `table-describe.txt` | `SchemaTwinTests.Table_describe_is_todays` | for every column of every table of the organization: its logical name, `@odata.type`, `AttributeType` and the type `xrmd table describe` prints; then the text and the `-o json` output of `xrmd table describe` for three tables |

## The corpus

- **Columns.** Every schema column type with each parameter the schema YAML has (text with a length and an autonumber format, memo
  with a length, whole numbers, decimals with a precision, money, yes/no, dates, local and global choices and multi-select choices,
  lookups to the same table and to another one, customer columns, files and images with their size and image settings, labels,
  descriptions and schema names, calculated, rollup and formula columns), each primary name kind, and one invalid column for each
  validation text. The schema YAML has no format, bounds or date behaviour; double and big integer columns exist only as columns of
  the edited organization states below.
- **Tables.** A user-owned table with every column type and an N:N relationship, an organization-owned table with activities, queues,
  an autonumber primary name and a lookup back, an activity table, an elastic table, a calculated and a rollup column added from the
  solution fixtures, and small sample, activity and second-publisher documents.
- **Organization states.** Empty, the corpus published, and states edited in the test to reach each rejection (a yes/no choice set
  given where a choice set is expected, columns of other types, team ownership, an intersect table). Each kind of update is a document
  planned against the published state.
- **Columns without a type name or a type code.** A column type fills its type code and type name back when its JSON leaves them out,
  so the columns that have neither are emptied on the model definition and marked as a kept empty setting marks them; the SDK form
  then has them null too, and each case reaches the text its name says.

Each test that writes runs on its own database through `MigrationPhaseHarness`, with its own publishers (`st`, `su`, `sv`) and
solutions (`sttwin`, `sutwin`, `svtwin`).

## How each test reaches the code

- Every member whose signature changes is found by reflection by its name and the kind of its parameters (an SDK type or a model
  type), the model one when both exist, so the tests compile and read the same whichever types the code takes.
- An SDK input is built as the bridge's `ToSdkResult` of the model definition, matching what the schema apply reads today
  (`SchemaApplier` hands the model read's answer to the schema code through `ToSdkResult`), not deserialized from the SDK serializer;
  so a shape only the SDK types can hold is not built. An SDK answer is written as its model twin (`SdkMetadataBridge.ToModel`),
  definitions as their model JSON (`MetadataJson`) with their model CLR type.
- The apply scenario calls the Admin API over HTTP; `xrmd table describe` runs in process against the test server.

## Normalisation

The pins' publisher and solution ids are written `{publisher p}` and `{solution p}`, the empty id `{empty}` and any other id `{new}`.
Dates from 2020 to 2099 are written `{date}`; object type codes the organization assigns `{otc}`. Every list is ordered by an ordinal
key in C#, so the same files pass on SQL Server and on PostgreSQL.

## Facts found while pinning

- For every column, primary name and table primary of the corpus, the model JSON of the bridge's model twin of today's definition
  equals the model JSON of the same definition built directly on the model types.
- The CLI bodies equal the model JSON of the model definitions except for the options' `ExternalValue`: the model's default is an
  empty string, written `"ExternalValue":""`, where today's bodies leave it out. The definitions and plans hold the empty string.
- Every type name the texts print (`BooleanOptionSetMetadata`, `DoubleType`, `LookupType`, `AttributeMetadata`, `TeamOwned` and the
  others) equals the wire type name of its model counterpart; table ownership and column type codes have the names of their SDK
  counterparts value by value.
- For every column of every table of the organization, the type `xrmd table describe` prints equals the type read from the model
  reader's answer; status and state columns, whose options carry nested `@odata.type` values the model reader does not read, print
  their `AttributeType` (`State`, `Status`) on both paths.
- The plan of a new local choice option describes it as `add option {value} ({label}) to choice ` with an empty name; an integer
  column whose type would change reads `is a int column`; the exported options of a choice are ordered by value; a formula is
  stored without its leading `=`.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit", the message of `CoreDump.AssertGolden`);
an existing file is never rewritten. These files are not edited once written: a pin that fails is a change of behaviour. They keep
their bytes (`-text` in `.gitattributes`).

# Migration schema twin pins (S.2h2b2)

What the schema half of xrmverse's migration import (`src/Xrmd.Admin/Migration/Import/SchemaDeltaApplier.cs` and
`src/Xrmd.Admin/Migration/Mapping/ArchiveSchema.cs`) does today, written once from the code before it moves from the Microsoft SDK
types onto xrmverse's model types, and compared on every later run. These files are **twin pins of the import**: they hold what our
own members do for a fixed corpus. They are not goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `source-metadata.txt` | `MigrationSchemaTwinTests.Source_metadata_is_todays` (`tests/Xrmd.Integration.Tests/`) | one section per source metadata item (`=== {title} ({kind}) ===`): what the source metadata converter gives as model JSON with its model CLR type, or the exception's type and text; then the item's cleaned JSON |
| `diff-solutions.txt` | `MigrationSchemaTwinTests.Diff_solutions_are_todays` | one section per case (`## {case}`): each diff solution built (its unique name, version and file name, then `solution.xml` and `customizations.xml`), or the exception's type and text |
| `archive-schema.txt` | `MigrationSchemaTwinTests.Archive_schema_is_todays` | the schema phase of a package with archive maps: its result, the ledger's new issues and chunk marks, then the archive tables, columns and relationships as model JSON, the publisher, the solution, its components, the forms (`formxml`) and views; the same phase again (a resume); then a build whose second table fails, with what is left of it |
| `delta.txt` | `MigrationSchemaTwinTests.Delta_is_todays` | one section per schema phase run (`##### {case} #####`): its result or the exception's type and text, the ledger's new issues (phase, severity, code, table, record, column, text) and chunk marks, then the metadata each item created or not (model JSON, or `none`) |

## The corpora

- **Source metadata.** Every item of `SourceSchemaFixture`, a column of each type the converter names, a column with and without its
  `@odata.type`, nested option sets and labels in several languages with the source server's own properties and annotations at every
  depth, a column of a mapped table, tables, 1:N and N:N relationships (each also given with the other kind's `@odata.type`),
  properties of the wrong JSON kind and option labels (with a label, without one, with none given).
- **Diff solutions.** A new table with its primary name and a lookup to a mapped table; columns bound to a global choice the
  organization lacks and to one it has; an existing global choice and an existing local choice (with and without a custom prefix)
  gaining values; status reasons on an existing table and on a new one; an N:N renamed by a map; an archive entry with a kept
  lookup, a lookup to a table that is not kept (kept as text) and a customer lookup; each refusal the builder throws.
- **Archive tables.** A source catalog with a table of every column type (texts with each format, memo, whole numbers with each
  format and bounds, big integer, decimal, double and money with precision and bounds, yes/no with and without labels, dates of each
  behaviour, choice, state and status, multi-select, kept lookups, a lookup to a later archive table, a lookup kept as text, a
  customer lookup), an activity, and an organization-owned table; the schema delta beside them has a valid table and one without
  metadata.
- **Schema delta.** A format 1 package's `schema/delta.json` and `schema/unsupported.json`: tables (with and without their primary
  name in the columns), a column of each type, lookups with and without a relationship (one to a mapped table, one to a target table
  that does not exist), a customer column, N:N relationships (one named by a map), local and global option values, a carried choice
  gaining options, a status value, a column dropped by `customColumns: drop`, items that already exist, one item of each failure
  kind, a resume, and three runs with `strict`.

Each test that writes runs on its own database through `MigrationPhaseHarness`. The pins' names have a fixed prefix per file
(`new_ds`, `new_sd`, `xrmva_`, `xs_`, `xv_`) and their ids are fixed, with the first and last groups holding their number, so they sort
the same way in .NET, on SQL Server and on PostgreSQL. Chunk marks and other collections read from the database are written in the order of their text; issues in the order the ledger
records them. The same files pass on SQL Server and on PostgreSQL.

## How each test reaches the code

- The converter's member of each kind is found by reflection by its parameters and its answer type (the model type when it has one,
  else the SDK type, whose answer is written as its model twin), so the test compiles and reads the same whichever types it answers
  with.
- The diff solutions are built by the import's own builder, from a source schema and a plan given in the test, against the pins'
  organization.
- The schema phase is the import's own class, run with the harness's context; metadata is read back through the metadata store's
  model members, rows through SQL.

## Normalisation

The pins' own ids are written by name, any other id `{new}`. Dates from 2020 to 2099 are written `{date}`; the build version and file
name of a diff solution `1.{date}.{time}.0` and `_1_{date}_{time}_0.zip`; object type codes the organization assigns `{otc}`. A
database error is written `a database error (DbException)`, so the text is the same on both providers.

## Facts found while pinning

- The converter's model JSON equals, for every item it converts, the model reader's answer for the same cleaned JSON; the items it
  refuses name the converter's own types in their texts.
- The model's text, whole number and date formats, choice set kinds, table ownership, requirement levels, cascade actions and column
  type codes have the names of their SDK counterparts value by value.
- A customer column or a lookup without a relationship in the delta is refused with a warning, and `FailedAsync` marks its chunk
  (`delta.txt`). The schema phase's loop does not check `IsChunkDoneAsync` before marking those items, so running the phase again
  marks them a second time and the insert violates the chunk primary key (`delta.txt`, the resume of the first package).
- The primary name columns of the archive tables are not listed among the archive solution's components.
- A build whose second table fails leaves the publisher and the solution (committed first) and nothing of the tables, components,
  forms or views; the phase throws, and its ledger holds no issue or chunk mark for it.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit", the message of `CoreDump.AssertGolden`);
an existing file is never rewritten. These files are not edited once written: a pin that fails is a change of behaviour. They keep
their bytes (`-text` in `.gitattributes`).

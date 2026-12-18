# Migration import twin pins (S.2h2b1)

What the record phases of xrmverse's migration import (`src/Xrmd.Admin/Migration/Import/`) do today, written once from the code
before they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are **twin
pins of the import**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire format, and
nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `values.txt` | `MigrationImportTwinTests.Values_are_todays` (`tests/Xrmd.Integration.Tests/`) | one section per column (`=== {table}.{column}: {type} ===`): for each package value of the corpus, what the value mapper gives (the value by kind with its CLR type) or the exception it throws, with its code |
| `records.txt` | `MigrationImportTwinTests.Records_are_todays` | a first line with the audit flags read back; then one section per phase run (`=== phase {n} {name} ===`): the phase's result, the rows it leaves read back, their audit rows, the ledger's new issues, deferred lookups, chunk marks and id map; files, the stored image (its thumbnail, by size and hash) and note bodies read back after the files phase, the next autonumber value after post-processing and the record that took it, with its audit rows; then the strict package's records and deferred lookups phases |
| `security.txt` | `MigrationImportTwinTests.Security_is_todays` | the same per phase for the security, records, N:N and sharing phases of the security package, with the N:N links and the shares read back |
| `logic.txt` | `MigrationImportTwinTests.Logic_is_todays` | the audit flags read back; the schema phase that switches the business logic off; `SwitchOffPendingAsync` (twice); `ActivateAsync` as a dry run, with an unknown id, with a list, with all, and with a step update the database refuses; after each, the state of each step and process read back and the run's rows of `meta.migration_deactivated` (activation time written `{date}` or `null`) |
| `verification.txt` | `MigrationImportTwinTests.Verification_is_todays` | the verification phase after the records package (all its phases run first), again after every value column of one record, its customer lookup and a note body are changed directly and the file of its file column is deleted, and after the security package |

## The corpora

- **Values.** A column of every type the value mapper names (text, memo, entity name, whole number, big integer, decimal, float,
  money, boolean, date and time in user local and date only behaviour, choice, state, status, multi-select choice, unique
  identifier, lookup, customer, owner, file, image, party list), each given the same 19 package values (text, numbers in and out of
  range, booleans, dates, ids, references, an id the id map maps, lists, null).
- **Records.** The pins' own table `new_migtwin` (a column of each kind, an autonumber column, self and account lookups, a customer
  lookup, a file and an image column) with `account`, `contact` (one more record than a sub-chunk holds), `phonecall`, `email` with
  its parties, `annotation`, `usersettings` and `appointment`: values of each kind and nulls, a code and a table that do not resolve,
  a reference to a table the organization lacks, a reference of another type, lookups to records that come later or never, a
  sub-chunk the ledger already marks as done, a record refused by the core (its sub-chunk split until the record is alone), files,
  images and note bodies. The strict package writes `task` with strict lookups.
- **Security.** Users of each kind the users mapping writes, users mapped to an existing user, business units, teams of each type,
  roles and field security profiles (one unknown), N:N links between the pins' table and itself and `account`, and shares of records.
- **Logic.** A solution with plug-in steps (one disabled in the package) and processes (on, gone, draft, and one switched off late),
  imported into the pins' database before the schema phase.

Each test runs on its own database through `MigrationPhaseHarness`, with auditing on for the tables the phases write where it can
be set (it cannot be set for `usersettings` and `sdkmessageprocessingstep`; the first line of each file says what was read back),
and set back before the database is dropped. The pins' ids are fixed: the first and last groups of an id hold its number, so the
ids sort the same way in .NET, on SQL Server and on PostgreSQL. Collections read from the database are written in the order of
their text. The same files pass on SQL Server and on PostgreSQL.

## How each test reaches the code

- The phases are the import's own classes, run one by one with the harness's context; the value mapper's `Map` is found by
  reflection and given the column its first parameter takes, so the tests compile and read the same whichever types the import
  takes.
- Rows are read back with the core's `RetrieveImageAsync`, each value by kind (`money`, `choice`, `choices`, `reference`, `records`,
  `record`) with its CLR type, so an SDK value and its model twin are written the same way.
- The refused step update of `logic.txt` is made by a trigger on the steps' table (one per provider), and the database's message is
  written `(the database's error)`.

## Normalisation

The pins' own ids are written by name (`{ada}`, `{acc1}`, `{full}`…), with the organization's (`{admin}`, `{root}`, `{rootteam}`,
`{organization}`, `{basecurrency}`, `{system}`…); any other id is written `{new}`, the empty id `{empty}`. Dates from 2020 to
2099 are written `{date}` (the fixed dates the packages hold, 2001 to 2004, are kept); row versions and the timestamps of file
and image URLs are written `{masked}`. Issues of the solution import itself (`solution-warning`, `component-of-missing-table`) are not written: they are not the record phases'. Line breaks inside a message
are written `\n`.

## Facts found while pinning

- The model's column type and table ownership enums have the names of their SDK counterparts value by value.
- The metadata the phases read (ownership, object type codes, lookup targets, autonumber formats, precisions, N:N intersect
  columns) is the same through the SDK and the model members for every table of the corpus.
- The phases leave no audit rows: they write inside the migration scope. Switching steps and processes on and off afterwards does.
- No plug-in step on Create or Update runs during the phases.
- A unique identifier given to a single-target lookup is written as a deferred lookup, not directly.
- The verification's "could not be read back" issue is not pinned: it needs a read of a record the presence check found to fail,
  which a record that exists does not reach.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit", the message of `CoreDump.AssertGolden`); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

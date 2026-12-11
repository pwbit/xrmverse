# Workflow authoring twin pins (S.2h1b)

What workflow authoring answers today, written once from the code before authoring moves from the Microsoft SDK types onto
xrmverse's model types, and compared on every later run. These files are **twin pins of authoring**: they hold what our own entry
points answer for a fixed corpus. They are not goldens of a stored or wire format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `property-types.txt` | `AuthoringTwinTests.Property_types_are_todays` (`tests/Xrmd.Workflows.Tests/Authoring/`) | one line per column of the table `xrmv_types`: `{logical name}: {PropertyTypes.Of name, or null} [{PropertyTypes.Options}]` |
| `core-message-arguments.txt` | `AuthoringTwinTests.Core_message_arguments_are_todays` | one line per message name: `{name}: {in or out} {argument}:{CLR type name}; …` (nothing after the colon for none) |
| `compiles.txt` | `AuthoringTwinTests.Compiles_are_todays` | one section per YAML document: `=== {name} ===`, then `xaml:` (the canonical XAML of `GoldenXaml.Canonical`) and `row:` (the compiled row's members in declaration order, each value with its CLR type name), or `errors:` (`{line}:{column}: {text}`, in the compiler's order) |
| `requests.txt` | `AuthoringRequestTwinTests.Authoring_is_todays` (`tests/Xrmd.Integration.Tests/`) | one section per scenario: the answer of `WorkflowAuthoring` or its fault (type, code, status, message), `row:` (the stored `workflow` row: the columns an apply writes, then `statecode`, `statuscode`, `type`, `uniquename`, `sdkmessageid`, each value with its type), `audit:` (the new audit rows on the row: action, operation, table, users, time, changed columns and change data) and `steps:` (for each plug-in dump of a step on the `workflow` table, in creation order: message, stage, primary table and input parameters) |

## The corpora

- **Types.** `xrmv_types` holds one column of every SDK metadata class (string, memo, integer, big integer, decimal, double, money,
  boolean, date and time, choice, multi-select choice, state, status, entity name, a lookup to one table and one to three tables,
  customer, owner, party list, unique identifier, image, file and a plain column), a choice without option set, one without options,
  one with an option without value and a status option without state. It is built as SDK metadata with the builders of
  `FakeAuthoringEnvironment` and converted once with `SdkMetadataBridge.ToModel`.
- **Core messages.** The names of the core's messages and of its messages answered outside the pipeline as they are today (copied as
  literals), then `SetState`, `setstate`, `ASSIGN` and `Nope`.
- **Compiles.** Every document of `../workflows/yaml/`, and one document per metadata branch of the compiler: an unknown table and
  column, each column type a workflow cannot read or set, related records through lookups of one and of several tables, option values
  in and out of a choice, state and status pairs, assign with and without an owner, columns not valid for create or update, lookup
  literals to targets and other tables, of records that exist and that do not, perform action of a custom API, of `Assign`, `assign`
  and `SetState`, with a known and an unknown input, and a custom activity with and without the workflow SDK. Each compiles over
  `new FakeAuthoringEnvironment(extraTables: [xrmv_types])`.
- **Requests.** On the database of the parity export: apply a new workflow with a solution (dry run, then real), unchanged, changed
  as a Draft, given a description and an update trigger then without them (the columns cleared to null), changed to background
  mode and back (choice values changed and a stage cleared), activated, changed when Activated; a business rule and an action; a
  child workflow and a workflow whose compile reads the real environment (a lookup literal to the administrator, whose primary name
  goes into the XAML, `performAction` of `Assign` and of a custom API made by the test, `startChild` of the child), applied, applied
  unchanged and exported as YAML; set state by name, by id and to the state it has;
  list all, by kind and by table (only the processes of this test are shown: the database is shared by the collection); export as
  YAML and XAML, by name and by id; the same calls by a second user on the first user's process; the reading workflow applied
  under its own name by a third user, of a role with organization-depth process privileges; an unknown name, an ambiguous name
  and an unknown format.

Auditing is switched on for the organization and for `workflow` during the test only, and set back afterwards. The test then
deletes what it made: its processes, its custom API, its steps, its plug-in type and the dump rows.

## How each test reaches the code

- `PropertyTypes.Of` and `Options` are called by reflection: the public member whose parameter takes a `ColumnDefinition` when there
  is one (with the model column), else the member taking an `AttributeMetadata` (with the SDK column).
- The core message arguments are read by reflection: `CoreMessageArguments.Of(string)` of `Xrmd.Workflows.Authoring` when that type
  exists, else the authoring environment's own `CoreMessageArguments(string)`.
- The compiles call `WorkflowCompiler.CompileAsync` over the fake environment; the requests call `WorkflowAuthoring` from the host's
  services, with `ContextDumpPlugin` steps on Create, Update and SetState of `workflow` (stage 20) and on Retrieve and
  RetrieveMultiple (stage 40), all synchronous.

So the tests compile and read the same whichever types authoring takes.

## Normalisation and long texts

In `requests.txt`, ids are named (`{user}`, `{businessunit}`, `{organization}`, `{useraad}`, `{seconduser}`, `{seconduseraad}`,
`{thirduser}`, `{thirduseraad}`) or numbered `{id1}`… and identity tokens `@1`… in first-seen order, as `plugin-context-golden/`
does; dates are written `{date}`. A long text (the stored row's XAML, a XAML export, a string of more than 200 characters in a dump
or in an audit row's change data) is written as its SHA-256 and length, taken after its ids and dates are normalised, so the hash
is the same on every run and provider.
The XAML of `compiles.txt` is the canonical form (layout and step label ids normalised), in full.

## Facts found while pinning

- Every type test of the compiler, `PropertyTypes` and the authoring environment has a one-to-one counterpart on the model:
  `EnumAttributeMetadata` and `ChoiceColumnBase` hold the same columns (choice, multi-select choice, state, status, entity name),
  `LookupAttributeMetadata` and `LookupColumn` the same (lookup, customer, owner, party list, with the same `AttributeType`), and the
  state, status and status option types theirs; the corpus converts with the same types, targets, options and validity flags.
- A column type a workflow cannot read or set is named by its type code member (`BigInt`, `Virtual`, `EntityName`), or by nothing for
  a column without one.
- An argument type of a core message is the full name of the SDK property type; a generic type keeps its assembly-qualified argument
  (for example `System.Nullable` of `System.Boolean`), verbatim.
- The model entry of the pipeline answers Retrieve (`Entity`), RetrieveMultiple (`EntityCollection`) and Create (`id`) with the core's
  model response; Update answers no result, and SetState, answered by the executor itself, an empty one.
- A step can be registered on Create, Update, SetState, Retrieve and RetrieveMultiple of `workflow`. SetState runs as an Update, so the
  dumps of a state change are those of the Update step.

## Rules

A missing file is written once and its test fails ("twin file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

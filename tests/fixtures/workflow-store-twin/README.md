# Workflow store twin pins (S.2h1c)

What the workflow rows, the store, the activation and the import of process triggers do today, written once from the code before
they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are **twin pins of
the store**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire format, and nothing here
describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `rows.txt` | `WorkflowStoreTwinTests.Rows_are_todays` (`tests/Xrmd.Workflows.Tests/`) | one section per record, entity or row: the `WorkflowRow` read from it, property by property in declaration order, each value with its CLR type (`Int32 3`, `Boolean true`, `String "x"`, `null`; `OwnerId` as `reference {logical name} {id} name {name}`), or the exception (type and message); for a row, the record written from it, column by column in order, `{name}: {CLR type} {value}` |
| `store.txt` | `WorkflowStoreTwinTests.Store_is_todays` (`tests/Xrmd.Integration.Tests/`) | one section per scenario: the core calls (`ExecuteCoreAsync`, `ExecuteNonPipelineAsync`, `RetrieveImageAsync`, with their Target and the caller, nested request and server values), the answer or the fault (type, code, status, message), the `GetAsync` row, the `workflow` and `processtrigger` rows read back (model values with their CLR types) and the audit rows on them |
| `activation.txt` | `WorkflowStoreTwinTests.Activation_is_todays` | the same per scenario for `WorkflowActivation`: activate, deactivate and the owner of an activation after an Assign |
| `import.txt` | `WorkflowStoreTwinTests.Imported_triggers_are_todays` | the same per import of a solution holding a business rule: the core calls on `workflow` and `processtrigger`, the import answer (warnings by text) or the fault, the rows and triggers read back and their audit rows |
| `writes.txt` | `WorkflowStoreTwinTests.Process_writes_are_todays` | one section per public Create, Update, `POST` or `PATCH` of `workflow`: the answer or the fault (for the Web API, the status and body), the row read back and its audit rows |

## The corpora

- **Rows.** Model records read with `WorkflowStore.FromRecord`: a full Draft, an empty record, an update list of spaces and an empty
  one, the two trigger flags absent and false, every column null, an activation of an action, and a column of another type
  (`category` an `Int32`, `ondemand` a `String`, `rank` an `Int64` and a money value, `ownerid` a `Guid`, `parentworkflowid` a
  `String`, `mode` a list of choices), then one value of another type for every other column the row reads (a string column, a
  choice or a flag as an `Int32`, `rank` as a `String`, a reference as a `Guid`, `activeworkflowid` as a `String`) and for
  `statuscode`, which it does not read. Each such record holds that one column only. The same corpus as SDK entities (`rank` a `Money`, `mode` an `OptionSetValueCollection`), and
  an entity without an id. Rows written back: a default row, a full row owned by a team, an activation, an activated definition
  and an action with its message.
- **Store.** Save a new Draft without an owner, with a user owner and with a team owner; save it again changed (an Update); a
  business rule with two triggers (one with an id and a `processtriggerid` attribute, one without an id), then with the first
  changed and the second left out; a trigger of another table; a row without an id; a new action, then the action saved as a
  workflow and on another table; an activation. Get a business rule with a scope 2 trigger, its activation, a Draft locked and not,
  a missing id locked and not, and a Draft whose `processtriggerscope` is 2 without triggers. Set the state to Activated and back, assign to a user and to a team, delete the business rule.
- **Activation.** Activate a missing id; activate background workflows as `Caller.Internal` and as their owner, a real-time workflow owned by another
  user, a business rule, actions as `Caller.Internal` and owned by another user, and an activated workflow again. Refused: an
  activation (not a definition), a category not run, no XAML, malformed XAML, a real-time workflow with a wait, update triggers
  listing a rollup column and its `_date`, `_state` and `_base` companions, waits on a rollup of the primary record, of a companion,
  of a record related through a lookup of one table and of two tables (on its first target, `account`, and on its second,
  `contact`), and of a created record. Accepted: an update trigger listing
  a simple column, a wait through a lookup name the table does not have and a wait on a table that does not exist. Deactivate with
  and without a pending system job of the activation; the owner of an activation after an Assign of its definition to the same
  owner, another user and a team, and of a definition without an activation.
- **Import.** A business rule whose triggers have child names in another case, a `processtriggerid` as an attribute and as an
  element, nil and empty elements, an upper-case `primaryentitytypecode`, a `formid` the organization has and one it does not, a
  `methodid`, a `controltype`, a `scope` and a `pipelinestage`. It is imported as the administrator, again without its last trigger,
  under a new name as `Caller.Internal`, and again as `Caller.Internal` after an Assign; then a `scope` that is not a number and a
  `formid` that is not an id are refused.
- **Writes.** Through the test's organization service, a Create of a Draft and an Update of its name, XAML and update list, then a
  Create and an Update with each wrong type of the rows corpus; through the Web API, a `POST` and a `PATCH` of a Draft, then a
  choice given as a string, a Boolean as a string and an integer as a decimal.

Each integration test runs on its own database. Auditing is switched on for the organization, `workflow` and `processtrigger`
during the test (the first line of each of their files says what it found) and set back afterwards. The audit rows of one record
are written by creation time, action and operation, then by their change data with its ids masked. The same files pass on SQL
Server and on PostgreSQL.

## How each test reaches the code

- An SDK entity is read by the store's `FromEntity(Entity)` member when it exists, else by `FromRecord(entity.ToModel())`; a row is
  written by `ToRecord(WorkflowRow)` when it exists, else by `ToEntity(row).ToModel()`.
- `SaveAsync` is called by reflection with the triggers as the type its third parameter takes (`Entity` or `Record`), `AssignAsync`
  with the owner as its third parameter's type, and `WorkflowRow.OwnerId` is set by reflection as the reference type it holds.
- The store and the activation are built over a `CoreCallRecorder` of the host's core (the activation's action messages too); the
  import uses a `SolutionImporter` built on that recorder, as `SolutionImportProbeTests` builds it, and only the calls on `workflow`
  and `processtrigger` are written.

So the tests compile and read the same whichever types the store takes.

## Normalisation and long texts

Ids are named (`{user}`, `{businessunit}`, `{organization}`, `{useraad}`, `{system}`, and the names each test gives its own records)
or numbered `{id1}`… in first-seen order; `{empty}` is the empty id; dates are written `{date}` and row versions `{version}`. A long
text (a XAML, a string of 200 characters or more in a call, a row or an audit row's change data) is written as its SHA-256 and
length, taken after its ids and dates are normalised.

## Facts found while pinning

- The record written from a row holds every column the store writes, null ones included, in this order: `name`, `description`,
  `uniquename`, `category`, `mode`, `scope`, `type`, `primaryentity`, `xaml`, `triggeroncreate`, `triggerondelete`,
  `triggeronupdateattributelist`, `createstage`, `updatestage`, `deletestage`, `runas`, `processtriggerscope`, `rank`, `ondemand`,
  `subprocess`, `asyncautodelete`, `syncworkflowlogonfailure`, `istransacted`, `inputparameters`, `introducedversion`,
  `iscustomizable`, `parentworkflowid`, `activeworkflowid`, `sdkmessageid`, `xrmverse_unsupportedsteps`, `statecode`,
  `statuscode`. Choices are written as choice values, references without a name, and no owner column (the store adds it on Create).
- A column of another type in a record or an entity fails with the same cast text either way, for example
  `Unable to cast object of type 'System.Int64' to type 'System.Nullable`1[System.Int32]'.`
- Every core call of the store, the activation and the trigger import is made as `Caller.Internal`, with no nested request and no
  server values.
- A wrong type in a public Create or Update of `workflow` is refused by the core's value validation (`expects a value of type …`),
  and in the Web API by the literal conversion.
- A `formid` the organization does not have is dropped with an import warning; a `scope` or a `formid` that is not a number or an id
  fails the import with a 400.

## Rules

A missing file is written once and its test fails ("twin file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

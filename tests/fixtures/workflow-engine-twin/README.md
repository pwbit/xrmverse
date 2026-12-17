# Workflow engine twin pins (S.2h1d)

What the workflow engine, its pipeline hooks, its background jobs and its custom activity host do today, written once from the
code before they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are
**twin pins of the engine**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire format,
and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `values.txt` | `WorkflowEngineTwinTests.Values_are_todays` (`tests/Xrmd.Workflows.Tests/`) | one section per case (`=== {name} ===`): an expression of a step (`ExpressionEvaluator`), a condition (`ConditionEvaluator`) or a set of job variables (`WorkflowJobState`), and its result or its fault (type and message, byte for byte); for job variables the JSON text, then the variables parsed back and restored |
| `steps.txt` | `WorkflowEngineTwinTests.Steps_are_todays` (`tests/Xrmd.Integration.Tests/`) | one section per step kind and run: the core calls, the dumps of the `ContextDumpPlugin` steps on the requests of the steps (each keyed collection with an `(order)` line: its keys in the order the plug-in reads them), the outcome (the run's outcome and variables, or the job's result), the rows read back and their audit rows |
| `hooks.txt` | `WorkflowEngineTwinTests.Hooks_are_todays` | the same per public call that reaches a hook: the caller's answer or fault (type, code, status, message) |
| `jobs.txt` | `WorkflowEngineTwinTests.Jobs_are_todays` | the same per step of a background job (queued, run, suspended, woken, resumed, failed, canceled, deleted), with the `asyncoperation` rows (their `data` byte for byte) and the `meta.workflow_wait` rows |
| `activities.txt` | `WorkflowEngineTwinTests.Activities_are_todays` | one section per run of a custom activity: the dumps of the plug-ins its organization service reaches, the answer or fault (status, code, message), the new accounts, tasks, notes, jobs and trace rows read back through the Web API; then an organization on the xrmverse SDK |

## The corpora

- **Values.** Each literal type and an unknown one; a column read with a matching and a mismatching type; both conversions with a
  right and a wrong value and an unsupported pair; add, subtract, multiply, increment, decrement and set on whole numbers (32 and 64
  bits), decimals, floats, money and a date, with a null operand, an overflow, a result that is not whole and a text operand;
  concatenations of text, references with and without a name, an option and only nulls; first non-null; the execution time; a
  variable; an action output read before and after; a cast to each known type of a null and of a value of the same and of another
  type; a multi-select column read as a whole number, in a concatenation and in an `Equal`. Each condition operator on numbers, money, options, dates of each kind, text (case), booleans, references, nulls and mixed
  kinds, and an unknown operator. Job variables of every kept type, one that is not kept (a record, a collection), a malformed `data`
  and a variable with an unknown tag.
- **Steps.** Each in three runs: an activated real-time workflow at stage 40 of a public Update (the production path, through the
  pipeline's hook, with the Update as the parent context); a background run through the worker; and a run of the engine called
  directly in the caller's transaction at stage 40, with no parent context (labelled "engine run without a parent"). The steps: a
  create of a record with every kind of value (an activity table and one that is not); updates of the primary, a related and a
  created record with a null clearing a column; assigns to a user and a team, and to an account, a text, money, an option and no one
  (refused); a set state; a send email of a created email variable; bound and global action calls (an input left null) whose outputs
  a later step reads; each branch of a condition; a stop that succeeds and one that cancels; a stop whose message is an option; a
  child workflow; a step on an empty related record, on the record of an option column and on a record created in a branch not taken.
- **Hooks.** A real-time workflow between plug-ins of ranks 1 and 3 at stage 20 (Create and Update); business rules (a default on
  Create, none on Update, an error); a real-time workflow run as its owner (a user, a team); a stage 40 workflow whose step's plug-ins
  read their `ParentContext`; a plug-in step registered on `ExecuteWorkflow`; bound and global XAML actions through the organization
  service, the Web API and a workflow step, an optional input left out, an input a stage 20 plug-in changes (through the three
  paths), outputs of the wrong type (a whole number set from money, an option and a reference, money set from a decimal, a reference
  set from a text) and an action with an input and an output of each type (all set, and the optional ones null); a stage 20 Create
  whose step reads the primary record, with its id given as the entity's id, as its key column, or not given; `ExecuteWorkflow` of background and real-time workflows (definition and
  activation), with and without input arguments, of a missing record or process, a Draft, a workflow not on demand, an action, a run
  that cancels and a request without an `EntityId`; the write checks of the `workflow` table through the organization service and the Web API (plug-ins
  that widen the Target, put a value of another type or leave a null element, a value of another type and a null element sent by the
  caller, and the refused Updates). `ContextDumpPlugin` steps at stages 20 and 40 of the bound, global, wrong-output and typed
  actions.
- **Jobs.** Queueing by a Create (a user owner, a team owner), by `ExecuteWorkflow` of another user and by a real-time run; children
  (background and real-time parents) and the three child refusals (not activated, not a child process, another table) and a depth
  that grows until it is refused; waits on the primary record, on a related record, on an empty lookup and on a created record, with
  a timeout due and not due, with and without timeout steps, on several records (refused); postpones due, not due and without a
  date; a wait whose timeout is money or an option; a wait whose condition reads no record and that has no timeout; a wait woken by a write that leaves its condition false and one that makes it true, resumed with its variables; a wait failed
  by the delete of its record and canceled by the delete of its workflow; a run suspended with a variable that cannot be kept; a wait
  in a run in the caller's transaction; a completed job with `asyncautodelete`.
- **Activities.** The activities of `Xrmd.TestWorkflowActivities` on the published host of `CustomWorkflowActivityTests`,
  registered as it registers them, on the create of an account, in real time (stage 40) and in the background: a task created from a
  text and a reference input, its output read by the next step; a reference to the wrong table; a missing required input; a whole
  number input, and one given a text; the context values the activity reads; stops that succeed, cancel and fail; an abort; a crash
  (its trace row); a failure of the activity's service, swallowed; an unknown kind; an unregistered type; `EchoTypesActivity`, with
  an input and an output of money, an option, a decimal, a float, a boolean, a date, a reference, a whole number and a text, whose
  outputs a second `EchoTypesActivity` reads (each writes a note with the type and value of each input and the keys and value types of
  the context's parameter bags and images), in real time and in the background, then a decimal input given money, an option input
  given a whole number, an empty date and an empty money input, and an optional date input left out; an activity that runs longer than
  the plug-in timeout of the host. `ContextDumpPlugin` steps
  at stages 20 and 40 of the create of a task show what the plug-ins of the activity's own call see, its `ParentContext` included.
  Then an organization on the xrmverse SDK: the import of an activated definition with a custom activity step, a create that runs
  it, its deactivation and activation, and a create again.

Each integration test runs on its own database. Auditing is switched on for the organization and the tables the scenarios write
(`xrmv_wftwin`, `account`, `task`, `email`, `workflow`) during the recorded tests and set back afterwards; the first line of `steps.txt`, `hooks.txt` and `jobs.txt`
says what it found. `asyncoperation` cannot be audited (the update of its `IsAuditEnabled` is refused, as the first line shows), so its rows are
read back in full instead. The audit rows of one record are ordered by action, operation and their change data with ids and dates
masked. `activities.txt` has no audit rows: its host is a separate process on its own database, where auditing is not switched on;
its rows are read back in full through the Web API instead. A series ordered by a key fails the test when two different rows share
the key, so a tie in the database's order is reported instead of renumbering ids. The same files pass on SQL Server and on
PostgreSQL.

## How each test reaches the code

- `Values_are_todays` gives the columns the values read and the run's variables as SDK values while `WorkflowRun.Primary` is an SDK
  reference, and as their `SdkRecords.ValueToModel` once it is a model reference (it reads the declared type of the property). A
  value is written by its kind, the same text for an SDK value and its model twin: `option 3`, `money 2.5`, `reference account {id}
  name {name}`, `record …`, `collection …`, and a primitive with its CLR type (`Int32 3`, `Decimal 2.5`, `String "x"`, `DateTime
  {kind} {value}`, `null`).
- The engine runs that `Steps_are_todays` and `Jobs_are_todays` make themselves build their `WorkflowRun` by reflection, with the
  primary record as the type `WorkflowRun.Primary` declares (`EntityReference` or `RecordReference`); background runs go through
  the worker (`AsyncOperationWorker`) on the host's services; everything else is a public call (the organization service, the Web
  API, `ExecuteWorkflow`, `SetState`).
- The three recorded tests run on a host whose `IPipelineCore` is a `CoreCallRecorder` of the host's core. Their `ContextDumpPlugin`
  steps are configured with the `#order` suffix, which adds the `(order)` line to each keyed collection of a dump; without the suffix
  the plug-in writes what it wrote before, so the other goldens that use it are unchanged. Reads of whole
  `workflow` rows that follow one another (the definitions loaded for a run) are ordered by the row's name and type.
- `Activities_are_todays` runs on a published host (its own process): what it writes is read through that host's Web API and its
  dump table.

So the tests compile and read the same whichever types the engine, the hooks, the jobs and the activity host take.

## Normalisation and long texts

Ids are named (`{user}`, `{businessunit}`, `{organization}`, `{useraad}`, `{system}`, `{seconduser}`, `{team}` and the names each
test gives its own records) or numbered `{id1}`… in first-seen order; `{empty}` is the empty id; identity tokens of the dumps are
numbered `@1`… in first-seen order; dates from 2020 to 2099 are written `{date}` (the fixed dates the scenarios write, 2001 and from
2100, are kept); row versions are written `{version}`; the run suffix of `activities.txt` is written `{run}`. A long text (a string of
200 characters or more in a call or a row, but the `data` of a job) is written as its SHA-256 and length, taken after its ids and
dates are normalised. Of a trace row's exception details only the first line is kept.

## Facts found while pinning

- In an organization on the xrmverse SDK, a definition with a custom activity step is imported and activated, with the step listed
  in `xrmverse_unsupportedsteps`; a create it runs on fails with a 400 naming `xrmd sdk install`.
- A whole number input of a custom activity given a text is refused before the activity runs (`converting System.String to the
  TargetType System.Int32 is not supported`), when the definition runs.
- In a background run the plug-ins of the activity's own call see no `ParentContext`; in a real-time run they see the context of the
  triggering request.
- A wait in a run in the caller's transaction fails (`can only run in a background workflow`).
- A plug-in step cannot be registered on `ExecuteWorkflow`: the message has no `sdkmessage` row (404).
- A stage 20 plug-in that changes an input of a XAML action is seen by the action's run (its output `Echo` carries the new value),
  through the organization service, the Web API and a workflow step.
- An optional input of a value type left null reaches a XAML action as its default: its echoed outputs are `false`, `0`,
  `0001-01-01` unspecified.
- In a custom activity, an empty value for a date input is refused, an empty money input arrives as null, and an optional date input
  left out arrives as `0001-01-01` unspecified; in a background run the context's parameter bags and images are empty.
- A stage 20 Create that gives the primary record's id (as the entity's id or as its key column) and whose real-time step reads the
  primary record fails with a 404 naming the given id; without an id it succeeds.
- A workflow cannot read or set a BigInt column (the definition does not compile), so no step of these files touches one.

## Rules

A missing file is written once and its test fails ("twin file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

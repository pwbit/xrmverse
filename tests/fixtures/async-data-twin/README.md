# Asynchronous job data twin pins (S.2i3b3b)

The stored `data` of the system jobs an asynchronous step and a bulk duplicate detection write, what the worker makes of it, and
what the ExecuteWorkflow message answers for empty and non-empty arguments, written once from the code before the job data and the
last two SDK helpers move to the chain's edge, and compared on every later run. These files are **twin pins**: they hold what our own
members store and answer for a fixed corpus; nothing here describes Dataverse.

`step-data.txt` and `job-data.txt` hold **stored bytes**: the `asyncoperation.data` column, whole, as our own serializers write it. A
difference there is a change of the stored format (a job queued before an upgrade must still be read after it), never a pin to
rewrite.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `step-data.txt` | `AsyncDataTwinTests.Step_data_is_todays` (`tests/Xrmd.Integration.Tests/`) | for an asynchronous post-operation step (stage 40, mode 1) of `ContextDumpPlugin` (it writes its dump into `pb_pipe2log`), through the SDK entry: a Create of `pb_pipe` with plain values; an Update whose `Target` is the early-bound `Xrmd.TestPlugins.EarlyBound.Pipe`; a Create whose `Target` a synchronous stage-40 step (`NullElementPlugin`) gave an `OptionSetValueCollection` holding a null element (outside the model set); a Create with a shared variable a synchronous step (`SharedVariablePlugin`) set; a nested Create (a synchronous `CreateRecordPlugin` step creates a `pb_pipelog` row, whose asynchronous step has a parent context); a custom API whose entity input holds an `Int32[]` value (outside the model set) and one whose entity input holds a value that is no data contract (outside the type allowlist). Each entry: the answer or the fault; each job queued (name, operation type, message, table, depth) and its stored `data`, or `jobs: none`; the run of each job by the worker (state/status and message); and what the step saw (each entry of `InputParameters` and `SharedVariables` with its CLR type, the attributes of a record, the same of the parent context) |
| `job-data.txt` | `AsyncDataTwinTests.Job_data_is_todays` | `BulkDetectDuplicates` of `contact` rows sharing one email address, with a published rule on it: through the SDK entry, a `QueryExpression` with a `BooleanManagedProperty` condition value (the model writer does not carry it, so the SDK writer writes it and the SDK reader reads it); through the model door, the model twins of a `QueryExpression`, a `QueryByAttribute` and a `FetchExpression`; through the SDK entry, a `QueryExpression` whose stored `data` is then replaced by a payload no reader reads and by XML that is not a query. Each entry: the answer or the fault, the job row and its stored `data`, the replacement when there is one, the run (state/status and message) and the number of `duplicaterecord` rows the job wrote |
| `helpers.txt` | `AsyncDataTwinTests.Helpers_are_todays` | `ExecuteWorkflow` of an activated real-time on-demand workflow on an `account` row through the model door (`OrganizationService.ExecuteAsync(Request)`), its `InputArguments` an empty and a non-empty SDK `InputArgumentCollection` (carried as they are in the model request), an empty list and a list of one value: the answer (name and results) or the fault, then the number of tasks the workflow created so far |

An answer is `ok` and the CLR type of the response (with its name for a model response); a failure is
`fault {type} {status} 0x{code} String "…"` or `exception {type} String "…"`. A job run is `{statecode}/{statuscode}` and its message.
Every value is printed with its CLR type name and its invariant text.

## How each test reaches the code

- Each test runs on the shared organization through `CoreScenarioKit` (the administrator's `OrganizationService`, as
  `TestServices.NewOrganizationService` builds it). The SDK entry is `ExecuteAsync(OrganizationRequest)`, the model door
  `ExecuteAsync(Request)` with the model twin of the SDK request (`SdkMessages.ToModel`) or a model request.
- The jobs are run one at a time by an `AsyncOperationWorker` of the test's own (the fixture host's worker is disabled), with no
  retry, as the existing asynchronous tests run them.
- The steps are registered with `PluginTestHelper` on the `Xrmd.TestPlugins` assembly; the custom API comes from
  `CustomApiTestSolution`; the duplicate detection setup is `DuplicateDetectionTestKit`; the workflow is the provisional create step of
  `realtime-create-update` (`WorkflowTestHelper`). No new test plug-in type.
- The `pb_pipe` rows have fixed ids (`00000000-0000-4000-8000-0000b3b0{n:D4}`) and names starting with `b3b `; they, the log rows,
  every `asyncoperation` row and the registered steps are removed before and after each test; the account, the tasks and the
  workflow of `helpers.txt` after their test.

## Normalisation

Ids are written by role (`{user}`, `{businessunit}`, `{organization}`, the fixed rows `{s:rowN}`, the jobs `{s:jobN}`, the steps
`{s:step …}`; the empty id `{empty}`), any other id as `{idN}` in first-seen order over the file. Dates are `{date}`; the run id in
the names and addresses of the duplicate detection rows is `{run}`; the identity tokens of a context dump are removed. The same files
pass on SQL Server and on PostgreSQL.

## A missing file

`CoreDump.AssertGolden` writes a missing file once and fails the test; an existing file is never rewritten. After this item's first
task these files are not edited.

## Cases pinned elsewhere

These cases of the same code are already pinned and are not repeated here:

- The stored `data` of an asynchronous inner Create whose targets are early-bound, and of the asynchronous steps of a `CreateMultiple`:
  `merge-golden/CreateMultipleEarlyBoundAsyncStep.txt` and `merge-golden/CreateMultipleAsyncSteps.txt`.
- The bytes of the SDK serializer for an asynchronous context and for the three kinds of query: `remote-context-golden/`; the model
  writer against the SDK writer, context by context and query by query (a shared variable of a type outside the model set, a query with
  a managed property value, nesting limits): the serializer unit tests in `tests/Xrmd.Pipeline.Tests` (`ModelSetTests`,
  `SerializerSwitchTests`, `AsyncQueryDefinitionTests`, `AsyncContextSerializerTests`).
- `BulkDetectDuplicates` through the SDK entry with a paged `QueryExpression`, a `QueryByAttribute`, a `FetchExpression` with a link,
  a `QueryExpression` with `TopCount` and one with a `Money[]` condition value (the stored `data`, the run and the duplicate records):
  `duplicate-edge-golden/jobs.txt`; the same queries through the pipeline and the core boundary: `DuplicateEdgeProbeTests`.
- `ExecuteWorkflow` through the SDK entry with an empty and a non-empty `InputArgumentCollection`: `workflow-engine-twin/hooks.txt`.

## Cases left out

- A shared variable of a type outside the model set or outside the type allowlist set by a step: no existing plug-in sets one
  (`SharedVariablePlugin` sets text, `ContextDumpPlugin` an `Int32`). The SDK fallback and the fault are reached here through a
  `Target` value a synchronous step sets and through a custom API input instead; the serializer unit tests cover the shared variable.
- The Web API delta read and its `$count` on a page a post-operation step of `RetrieveEntityChanges` leaves as an SDK page with no model
  twin: no existing plug-in replaces that output (`OutputEditorPlugin` edits the outputs of Retrieve and RetrieveMultiple). The page
  reader is covered by `DeltaPageTests` (`tests/Xrmd.WebApi.Tests`).

## Facts found while pinning

- The job of an asynchronous step whose `Target` is an early-bound entity stores the entity under its early-bound type
  (`i:type="d4p1:Pipe"` in the `Xrmd.TestPlugins.EarlyBound` namespace); the worker then fails the job (3/31) because it cannot read
  that type back.
- A context holding a value that is no data contract is refused when the job is queued (500 `0x80040216`, "cannot be serialized"):
  the request fails and no job row is written.
- The query job of a `QueryExpression` with a `BooleanManagedProperty` condition value is written by the SDK writer and read by the SDK
  reader; the run then fails (3/31) on the condition value. A payload that is not well-formed XML and XML that is not a query each fail
  the run (3/31) with the reader's message.
- An empty `InputArgumentCollection` carried in a model request is no argument (the workflow runs); a non-empty one is refused as a
  non-empty list is.

## The code these pins were written on

Written on the code of main after S.2i3b3a (#536), before the port of S.2i3b3b, where:

- `AsyncOperationQueue` is built by the host's registration and, as a fallback, by `RollupJobScheduler`, which writes no step or query
  data; `BulkDetectDuplicatesJob` is built by the host's registration only.
- The queue writes a step job's `data` with `AsyncContextSerializer.Serialize(StepContext, SdkMirror)`, the worker reads it with
  `AsyncContextSerializer.DeserializeModel(string, SdkMirror)` into a new mirror, and the bulk duplicate detection job writes and reads
  its query with `AsyncContextSerializer.SerializeJobQuery` and `DeserializeQueryDefinition`.
- `SdkChainEdge.IsPlainTwin` and `NewChain` are one call each (`IsPlainTwin` of the chain's mirror, `new SdkMirror()`), and
  `ModelSet.CanCarry(RemoteContext, Func<object, bool>?)` asks its predicate about each model object as the serializer's call with
  `SdkMirror.IsPlainTwin` does.
- Of `Xrmd.Abstractions.Sdk`, the queue and the worker use only `SdkMirror`, `ExecuteWorkflowMessage.cs` only
  `SdkMessages.EmptyArguments` and `DeltaQuery.cs` only `SdkRecords.CopyChanges`.

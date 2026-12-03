# SDK seam golden dump (S.2f5a)

What `tests/Xrmd.Integration.Tests/SdkSeamProbeTests.cs` saw of the core-message predicate (`IPipelineCore.IsCoreMessage`
and `IsNonPipelineMessage`), of the pipeline's held window (`CoreHandOff.Held`) and of the names the core's SDK boundary
(`CoreSdkBoundary.ExecuteCoreAsync`) answers. It was captured on the code before the predicate's second name
(`AnswersOnModel`) merges into `IsCoreMessage` and before the test seams that see nothing are removed (plan S.2f5a, Task 1;
items 1, 2 and 3 of the plan's Review Focus). Later tasks keep it byte-identical. `.gitattributes` turns off line-ending
conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`), as the administrator.

- The custom API `xt_f5seamapi` (no plug-in type, no request parameter, no response property) is made once by
  `Windows_are_todays` (`CustomApiTestSolution.CreateAsync`) and removed in its `finally`, alone: its `customapi` row is
  deleted through the organization service (which deletes its `sdkmessage` and `sdkmessagefilter`), the publisher
  `xrmverseapis` only when the test made it, and the custom API registry is invalidated; nothing else of the shared
  organization is touched.
- The Draft process of the `ExecuteWorkflow` window case is made once by `Windows_are_todays`
  (`FileMessageProbeTests.DraftWorkflowAsync`: a real-time process on `pb_pipe`, saved as a Draft, named `f4 draft` and
  eight random hex digits) and deleted, with its `Default` solution component, when the test's kit is disposed (an `await using`, so also when the test fails).

Fixed ids are `d0d0d0d0-0000-4000-8000-0000000f5{n:D3}` (the `f5` range, used by no earlier probe): the boundary cases 1xx
(the account 101), the window cases 2xx (the accounts 201 to 205, the `pb_pipe` row 206). Before each case the rows of its
ids are deleted (accounts through the service, the `pb_pipe` row in SQL); at the end of each test, the rows of all its ids.

### One file, one section per test

`dispatch.txt` holds three sections, in this order: `=== names ===` (`Names_are_todays`), `=== windows ===`
(`Windows_are_todays`) and `=== boundary ===` (`Boundary_names_are_todays`), a blank line between two sections. Each test
compares only its own section with the file. A section missing from the file is written once, in its place, and the test
fails; an existing section is never rewritten. The file holds no other text.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`); no id reaches the file today, since only the class and
`ResponseName` of a response are written, and no fault message of these cases names an id. The Draft process's name is
written `f4 draft {name}` (its random part removed). Dates never reach the file.

## File

`dispatch.txt`:

- `names`: one line per name, sorted ordinal (so the empty name comes first, and the upper-case `RETRIEVEMULTIPLE` before
  the names that start with `Re`): `{name}: core={IsCoreMessage} nonpipeline={IsNonPipelineMessage}` of the host's core.
  The test asserts the one predicate, `IsCoreMessage` (`AnswersOnModel` was compared with it on the original capture, until S.2f5a removed it), and does not write `AnswersOnModel`.
- `windows`: per case `{case}: held=[{the names of the held requests, in order}]`, then the outcome: the response's CLR
  type and `ResponseName` (`CoreDump.ValueText`), or the fault's type, error code and HTTP status (an
  `XrmdFaultException`) and message.
- `boundary`: per case `{case}:`, then the outcome as above.

The doors: `windows` runs each request through the pipeline's SDK entry (`CoreScenarios.ViaPipelineAsync`:
`PipelineExecutor.ExecuteAsync` as the administrator at depth 1, the pipeline opening its own session), which the
organization service, SOAP, the Web API, MCP and the CLI reach. `boundary` calls `CoreSdkBoundary.ExecuteCoreAsync` (what
a plug-in's service and a custom workflow activity reach) with the host's `IPipelineCore`, the nested delegate a plug-in's
service gets (the pipeline in the same session), each case in a transaction of its own rolled back after the call.

### What each case changes

`names` (Review Focus 1):

- **Every name of `CoreOperations.CoreMessages`** (`core=True`) and **of `NonPipelineMessages`** (`nonpipeline=True`): no
  name is in both sets.
- **`create`, `RETRIEVEMULTIPLE`, `initializefileblocksupload`**: a core name in another case: `core=True`, as its
  canonical name.
- **`CreateMultiple`**: a bulk name, no core message (`BulkStage` runs it on a standard table).
- **`ExecuteWorkflow`** and **`Upsert`** are core names (`ExecuteWorkflow` is refused by the core; `Upsert` is the elastic
  Upsert's name): one line each.
- **`xt_f5seamapi`** (a custom API name), **`NoSuchMessage`** and **the empty name**: neither set.

`windows` (Review Focus 2):

- **Create** of an account (201): no window (a core message on the model), `CreateResponse`.
- **The same Create named `create`** (an `OrganizationRequest("create")`, account 202): no window either; the response is
  the typed `CreateResponse` named `Create` (the canonical name).
- **Upsert of an account** (a standard table, account 203, created): a merge run on the model, no window (`Held` is not
  called for a merge run), `UpsertResponse`; its inner Create opens none.
- **CreateMultiple of two accounts** (204, 205): a merge run, no window; its inner Creates open none;
  `CreateMultipleResponse`.
- **`xt_f5seamapi`** (a custom API without a plug-in): one window, with its own request; an `OrganizationResponse` named
  for the API.
- **`ExecuteWorkflow` of the Draft process** (on the `pb_pipe` row 206): one window, with its request; the workflows' hook
  refuses the Draft at stage 30 (400 `0x80040203`). (`ExecuteWorkflow` of an unknown process, refused by the guard before
  the window, is pinned by `FileMessageProbeTests.Held_window_is_only_for_custom_stage_30` and
  `core-response-golden/ExecuteWorkflow.txt`, and not repeated.)
- **`NoSuchMessage`**: refused by the pipeline before any window (`NotSupportedException` "is not supported yet").

`boundary` (Review Focus 3):

- **`NoSuchMessage` without server values**: `NotSupportedException` "is not supported yet".
- **`NoSuchMessage` with server values** (`createdon` 2020-01-02 UTC, an SDK value): `InvalidOperationException` "Server
  values are written on a Create only". The two cases separate the order of the core's checks: the server-values check
  comes first; a name check first would answer `NotSupportedException` for both.
- **`create` of an account** (an `OrganizationRequest("create")`, account 101): the typed `CreateResponse`, named
  `Create`.
- **`WhoAmI`** (a name answered outside the pipeline, sent to the pipeline entry): `NotSupportedException` "Request
  'WhoAmI' is not supported yet."
- **`ExecuteWorkflow`**: the core's refusal, `InvalidOperationException` "ExecuteWorkflow runs through the pipeline".
- **AddToQueue through the core with the pipeline's nested delegate** (whose nested Create answer the boundary reads
  through `ModelResponse`) is already pinned by `core-response-golden/AddToQueue.txt` (`CoreResponseGoldenTests`) and is
  not repeated here.

## Step 1 (checked before the probes)

- **`AnswersOnModel(name) == IsCoreMessage(name)`** for each of the 95 names of `names` on today's code. No difference
  was found, so the merge of Task 2 changes no answer.
- **Each case does what its line says** on today's code (above): the window cases open a window only for the custom API
  and for `ExecuteWorkflow` of a Draft process; the boundary cases raise the faults and the typed response written.
- **The door each reaches**: through the pipeline, `Create` and `create` reach the core's model dispatch (no window), the
  Upsert and the CreateMultiple run their merge stage 30 whose inner Creates reach it, the custom API and `ExecuteWorkflow`
  hold the window at stage 30, and `NoSuchMessage` stops at the pipeline's custom-message check. Through the boundary,
  `create` and `ExecuteWorkflow` take the model path of `CoreSdkBoundary.CoreAsync` (the server values read in, the
  response paired with its typed SDK response) and reach the core's dispatch; `NoSuchMessage` and `WhoAmI` are no core
  names, so the boundary hands them to `IPipelineCore.ExecuteCoreAsync` unchanged (the server values as the caller gave
  them) and the core's dispatch refuses them.
- **Every case could be built** on today's code; none is left out.
- **Divergences**: none found. A message name in another case is answered as its canonical name through both doors; this
  is pinned as it is, and this plan does not change it.

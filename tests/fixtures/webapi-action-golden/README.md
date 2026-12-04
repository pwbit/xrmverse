# Web API action golden dumps (S.2f6c1)

What `tests/Xrmd.Integration.Tests/WebApiActionProbeTests.cs` saw of the Web API's record team, role privilege, queue, email
and workflow operations (`AddUserToRecordTeam`, `RemoveUserFromRecordTeam`, `AddPrivilegesRole`, `RemovePrivilegeRole`,
`AddToQueue`, `RemoveFromQueue`, `RouteTo`, `AddPrincipalToQueue`, `PickFromQueue`, `ReleaseToQueue`, `RetrieveUserQueues`,
`SendEmail`, `ExecuteWorkflow`): what a step, a webhook and a queued job see of each operation, what a step that changes an
input or an output does to the stored rows and the answer, which outcome each input gets, and what each operation answers.
They were captured on the code before those operations go through the organization service's model door (plan S.2f6c1,
Task 1; items 1 to 4 of the plan's Review Focus). Later tasks keep these files byte-identical. The same write-if-missing
rule applies as in the other golden directories: a missing file is written once and the test fails, and an existing file is
never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Every test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`); no test makes an
organization of its own. Requests are sent as the fixture's administrator (`DevTokenFactory.Create(fx.AdminObjectId,
fx.BaseUrl)`) unless a case names another caller (`> (as …)`). Each test arranges its own set of rows (its "world", with
fixed ids) and uses:

- an `account` and a second `account`, an access team template on `account` (read access; `AutoCreateAccessTeams` is turned
  on for `account` and turned off again when no team template of `account` remains), a `contact` with an email address,
  and draft `email` rows to that contact;
- five queues: two private queues and a public queue owned by the administrator, a public and a private queue owned by the
  member with the privileges (whose default queue is that private queue); the default mailbox the server makes for each
  queue is read back and removed with it;
- four workflows made from the XAML of `realtime-create-update` (a task with a fixed subject): a background and a
  real-time on-demand workflow, a background workflow that is not on demand, and a draft; each activated workflow has an
  activation the server makes, read back and named;
- a role with no privileges (the target of AddPrivilegesRole and RemovePrivilegeRole), and users made in SQL with fixed ids
  and object ids, each with a role of its own: a user that is the subject of the user-bound operations (Basic read on
  `account`), a member with the privileges (Global privileges on `account`, activities, `queue`, `queueitem`, `role`,
  `systemuser`, `team`, `teamtemplate`, `workflow`, `contact`, `prvWorkflowExecution`, and Basic `prvCreateQueue`), a
  member without the privileges (Basic read on `account`), and the non-member of `WebApiRecordProbeTests` (an Entra object
  id no `systemuser` holds);
- the elastic table `new_ed1sensor` (`ElasticEdgeProbeTests.EnsureTablesAsync`) and one of its rows, for AddToQueue of an
  elastic row in a change set;
- `pb_pipe2log` (`kit.EnsurePipeAsync`), the log `Xrmd.TestPlugins.ContextDumpPlugin` writes a whole context to;
- the test plug-ins `ContextDumpPlugin` and `BridgeProbePlugin` (`PluginTestHelper.RegisterTypeAsync`/`RegisterStepAsync`).
  `BridgeProbePlugin` gained three modes for this item, additive only: `input|{name}={kind}:{value}` sets
  `InputParameters[name]`, `output|{name}={kind}:{value}` sets `OutputParameters[name]` (kind `guid`, `bool`, `string` or
  `null`), and `rows|{column}={value}` sets the column on each entity of `OutputParameters["EntityCollection"]`;
- a webhook service endpoint (`WebhookKey` auth) whose URL is a `WebhookDeliveryTests.Receiver`, as `SdkBridgeProbeTests`
  arranges it: `PipelineOptions.WebhookAllowAnyPort` is set for the test and restored in a `finally`;
- for the migration lock, an organization service of the administrator on the shared organization's services holding a
  `MigrationLock` instance of its own with a run set, so the shared organization is never locked; for the change set,
  `TestServices.NewOrganizationServiceInChangeSet`, begun and disposed without a commit.

Fixed ids are `d0d0d0d0-0000-4000-8000-0000f6c1{n:D4}` (the `f6c1` range, used by no earlier probe): contexts 01xx, steps
02xx, faults 03xx, answers 04xx; 05xx and 06xx are kept for the tests of Tasks 2 to 4. Within a world the offset names the
row (account +0, team template +1, user +2, …, emails +30 to +69, ids no row holds +90 to +99).

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its
own, by id: the queue items of the world's queues and emails, the queue memberships of its queues and users, the activity
parties, emails, tasks the workflows made and their activity pointers, the access teams of its accounts with their members
and their `principalobjectaccess` rows, the team template, the workflows (deactivated first) and their activations, the
queues and their mailboxes, the accounts, the contact, the elastic row, the users and roles with their role assignments and
role privileges; the steps the test registered (by the ids their registration returned) and the plug-in types it
registered, then the step registry is invalidated; the webhook endpoint, its steps and its secret; the `pb_pipe2log` rows
and the `asyncoperation` rows that were not there before the test (the ids read before, deleted one by one). Between cases
a test puts its world back (queue items, memberships, the target role's privileges and the access teams removed). The
class never calls `PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync` itself.

### Normalisation

Ids are written by role (`kit.Name`, `GuardKit.Normalize`): `{a:account}`, `{a:private queue 1}`, `{a:member}`… by what they
are, including the ids the server makes (`{a:access team}`, `{a:queue item of email 2}`, `{a:workflow job}`, `{a:activation
of background workflow}`, the queues' mailboxes, the `sdkmessage` ids of the thirteen names); `{user}`, `{businessunit}`,
`{organization}`, `{empty}` for the kit's own; every other id numbered `{idN}` in first-seen order. The base URL is
`{base}`; an ISO date of 2024 or later `{date}` (the `enteredon` 2020 date a case sends is kept); an etag `W/"{etag}"`;
`versionnumber` `"{version}"` in JSON and `{version}` in a dump or a queued context; a row version `{rowversion}`; the date
of a webhook body or a queued context `{date}`; the identity tokens `ContextDumpPlugin` writes for each object `@1`, `@2`…
per case; a custom table's object type code in a fault text `OTC={otc}`. RetrieveUserQueues with `IncludePublic=true`
lists every public queue of the organization, including those other classes left: in `answers.txt` the two
`IncludePublic=true` answers are therefore not written as received but filtered: the body is parsed, its `value` keeps only
the world's queues, it is written again with the default JSON escaping, and the line `< (only the probe's queues kept)`
follows it. Every other body is written as received.

Each Web API case is written as `--- label`, then the request (`> (as caller)` when not the administrator, `> METHOD path`,
the headers that matter, the body), then the answer (`< status`, `OData-Version` and the content type when set, and the
body as received). Then what the case reads behind it: `dumps: N` and each dump in sequence order, `webhook bodies: N` and
each `RemoteExecutionContext` JSON as received, `queued jobs: N` with each job's message, operation type, state and stored
context (`WebApiBulkProbeTests.OrderedJobsAsync`), and the stored rows read back in SQL (`stored queue items`, `stored
queue memberships`, `stored role privileges`, `stored emails`, `stored access teams`, `stored access team members`,
`stored workflow tasks`), ordered by the names of their ids. In `contexts.txt` the steps of one stage have distinct ranks
(dump 1, webhook 3, asynchronous dump 5), so their order is fixed.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `contexts.txt` | `Contexts_are_todays` | Review Focus 1. Sections `registrations`, `record team`, `role privilege`, `queue`, `email`, `workflow`. |
| `steps.txt` | `Steps_are_todays` | Review Focus 2. Sections `inputs at 20`, `outputs at 40`. |
| `faults.txt` | `Faults_are_todays` | Review Focus 3. Sections `http` (per caller), `batch`, `organization service`. |
| `answers.txt` | `Answers_are_todays` | Review Focus 4. Sections `AccessTeamId`, `QueueItemId`, `Subject`, `Id`, `no content`, `RetrieveUserQueues`. |

### What each case reads

`contexts.txt` (Review Focus 1): `ContextDumpPlugin` at stages 10, 20 and 40, a synchronous webhook step at 40 and an
asynchronous `ContextDumpPlugin` step at 40 on each of the thirteen messages.

- **registrations**: one line per step: `registered` or the registration's fault.
- **record team**: AddUserToRecordTeam, then RemoveUserFromRecordTeam, of the user on the account with the team template.
- **role privilege**: AddPrivilegesRole of `prvReadAccount` without and with `BusinessUnitId`, then RemovePrivilegeRole.
- **queue**: AddToQueue of an email; with `SourceQueue`; with `QueueItemProperties` (`priority`, `statuscode`,
  `workerid@odata.bind`, `enteredon`); RemoveFromQueue; RouteTo a queue and RouteTo a user (to the user's default queue);
  AddPrincipalToQueue; PickFromQueue without and with `RemoveQueueItem`; ReleaseToQueue of a picked item; RetrieveUserQueues
  with `IncludePublic` inline and as a parameter alias.
- **email**: SendEmail with `IssueSend` false, with `IssueSend` true, and with a `TrackingToken`.
- **workflow**: ExecuteWorkflow of the background workflow (the job's stored context) and of the real-time workflow (the
  task it writes).

`steps.txt` (Review Focus 2): per case the step's registration line (`registered` or the fault), the request and the
answer, the queued jobs and the stored rows.

- **inputs at 20**: a `BridgeProbePlugin` step at 20 that sets `IssueSend` true on a SendEmail sent with false; sets
  `TrackingToken`; sets `RemoveQueueItem` true on a PickFromQueue sent with false; sets AddToQueue's `Target` to null; sets
  AddToQueue's `DestinationQueueId` to the second private queue; sets AddPrivilegesRole's `Privileges` to null; sets
  ExecuteWorkflow's `EntityId` to the second account.
- **outputs at 40**: a step at 40 that sets `AccessTeamId` to an id no team holds, then to null; `QueueItemId` likewise;
  `Subject` to a text, then to null; ExecuteWorkflow's `Id`; and one that sets `description` on each row of
  RetrieveUserQueues' `EntityCollection`.

`faults.txt` (Review Focus 3):

- **http**: for each operation the valid request and pairs of inputs that differ by one: the operation bound to another
  entity set (RouteTo has no binding), without a key, with a malformed key (for a function, RetrieveUserQueues, a malformed
  key and a parameter list that differs by one); with a malformed body, an unknown parameter with a required parameter
  missing, the required parameter missing alone, and the unknown parameter alone (for each operation that takes a body;
  RemoveFromQueue and ReleaseToQueue take none and get a body with a parameter); a reference without `@odata.type` or of
  another type (`Record`, `TeamTemplate`, `Privilege`, `Target`, `Principal`, `SystemUser`); a value of the wrong type or
  out of range (`Depth`, `IssueSend`, `TrackingToken`, `EntityId`, `IncludePublic`); each referenced row that does not
  exist; RouteTo to a user without a default queue; the state checks (an AddToQueue with a `SourceQueue` the row is
  not in, a SendEmail of an email already sent, an ExecuteWorkflow of a workflow that is not on demand and of a draft). The
  same cases as the administrator, a member with the privileges, a member without the privileges and the non-member
  (`=== as … ===`); the arranged rows are made again before each caller.
- **batch**: each of the thirteen operations in a change set followed by a POST of `accounts` with an invalid value, then
  the same operation alone in a change set; AddToQueue of the elastic row in a change set; SendEmail, ExecuteWorkflow and
  RetrieveUserQueues as batch requests outside a change set: the batch answer and the stored rows.
- **organization service**: through the organization service's SDK member, AddToQueue and RetrieveUserQueues under the
  migration lock (`=== under the migration lock ===`), then the thirteen requests and AddToQueue of the elastic row in an
  open change set (`=== in a change set ===`); each outcome on one line, then the stored rows (the change set is not
  committed).

`answers.txt` (Review Focus 4), the stored rows after each case:

- **AccessTeamId**: AddUserToRecordTeam making the access team, the same again, RemoveUserFromRecordTeam, and
  RemoveUserFromRecordTeam on a record with no access team.
- **QueueItemId**: AddToQueue making an item, then the same row added to another queue (the item moves).
- **Subject**: SendEmail of an email with a subject and of one without.
- **Id**: ExecuteWorkflow of the background workflow (the job) and of the real-time workflow.
- **no content**: AddPrivilegesRole (`Depth` as a number), RemovePrivilegeRole, RemoveFromQueue, RouteTo,
  AddPrincipalToQueue, PickFromQueue, ReleaseToQueue.
- **RetrieveUserQueues**: the user's private queues as the administrator with `Prefer: odata.include-annotations="*"`; the
  member's queues with the public ones, as the member; then, with `description` of `queue` marked secured in the metadata
  store for the case and restored in a `finally`, the member's queues as the member and as the administrator.

## Findings

- **The SDK edge's branch.** A scratch run (not committed) confirmed that each of the thirteen names takes the default
  branch of `OrganizationService.ExecuteAsync(OrganizationRequest)`: under the migration lock RetrieveUserQueues runs and
  the other twelve are refused with 503 before the pipeline; none is refused by name in a change set; each reaches the
  pipeline (the dumps of `contexts.txt`).
- **The typed requests as the routes build them.** `request.Parameters` holds the constructor's parameters first, in the
  constructor's order, then the ones the route adds: AddUserToRecordTeam and RemoveUserFromRecordTeam `Record`,
  `TeamTemplateId`, `SystemUserId`; AddPrivilegesRole `RoleId`, `Privileges` (each `RolePrivilege` with
  `BusinessUnitId` `Guid.Empty` when none is given and `PrivilegeName` null); RemovePrivilegeRole `RoleId`, `PrivilegeId`;
  SendEmail `EmailId`, `IssueSend`, then `TrackingToken` when given; ExecuteWorkflow `EntityId`, `WorkflowId`; AddToQueue
  `Target`, `DestinationQueueId`, then `SourceQueueId` and `QueueItemProperties` when given; RemoveFromQueue and
  ReleaseToQueue `QueueItemId`; RouteTo `Target`, `QueueItemId`; AddPrincipalToQueue `QueueId`, `Principal` (an entity with
  no attributes); PickFromQueue `QueueItemId`, `WorkerId`, `RemoveQueueItem`; RetrieveUserQueues `UserId`,
  `IncludePublic`. `SdkMessages.ToModel` and `SdkMirror.In` keep that order and those values.
- **The request type a step does not see.** Each name run through the pipeline's model entry with a model request and
  through the SDK member gave the same dumps at 10, 20 and 40, webhook body, queued context and, for ExecuteWorkflow, the
  same job and workflow writes. ExecuteWorkflow's model answer is a shell read in from its SDK twin (as the door's
  `ReadAnswer` does), after which it holds `Id`.
- **Operations in a `$batch` change set.** Ten operations run in a change set: the two record team, the two role privilege
  and the six queue write operations (rolled back with the change set when the following POST fails). SendEmail,
  ExecuteWorkflow and RetrieveUserQueues are refused there with 400 ("… cannot run in a change set: only record writes,
  $ref and actions can."); outside a change set they run. AddToQueue of an elastic row in a change set answers 400 ("The
  elastic table 'new_ed1sensor' does not support transactions: it cannot be written in a change set."), as through the SDK
  member.
- **A secured column on `queue`.** `queue` has no secured column. RetrieveUserQueues' path for a column the caller cannot
  read is arranged by marking `description` secured in the metadata store for the case
  (`InMemoryMetadata.ChangeColumn`), as `DuplicateEdgeProbeTests` does.
- **Every case of the plan's list was built.** Each registration's outcome is the `registrations` section of
  `contexts.txt` and the registration line of each case in `steps.txt`.
- **Time of the class**: about 18 s of test time on SQL Server in the filtered run (`Contexts_are_todays` 4.0 to
  4.9 s, `Steps_are_todays` 1.5 s, `Faults_are_todays` 10 to 11 s, `Answers_are_todays` 1.2 s), about 21 s when the class
  runs alone and creates the elastic table; about 12 s on PostgreSQL (`Faults_are_todays` 7.1 s). No case uses an own
  database.

## Divergences

The outcome on today's code as the administrator (each other caller's outcome is in `faults.txt`):

- **SendEmail and ExecuteWorkflow in a `$batch` change set** are refused with 400 by the batch, and nothing of the change
  set is stored (`faults.txt`, section `batch`).
- **RouteTo a user** routes to the user's default queue (`systemuser.queueid`); a user without one answers 400
  (`contexts.txt`, `RouteTo a user`; `faults.txt`, `RouteTo, a user without a default queue`).
- **AddPrivilegesRole** accepts `Depth` as a member name in any case (`"local"`) or as a number, and refuses a combined
  value (`"Local,Deep"`) and a number out of range (`faults.txt`).

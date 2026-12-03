# Audit read golden dumps (S.2f2)

What `tests/Xrmd.Integration.Tests/AuditReadProbeTests.cs` saw of the five audit messages (RetrieveAuditDetails,
RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory and DeleteAuditData) through each
door: the organization service, SOAP, the core boundary (`CoreSdkBoundary.ExecuteNonPipelineAsync`, what the plug-in service
and the custom workflow activity service call) and the Web API, and through a real plug-in. They were captured on the code
before `AuditReader`, `AuditFieldSecurity` and `AuditMessages` move from the Dataverse SDK types onto the server's model
(plan S.2f2, Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these files byte-identical. The same
write-if-missing rule applies as in the other golden directories: a missing file is written once and the test fails, and an
existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with one table, made once
if missing and never deleted:

- `new_f2audited`: user-owned, auditing on, primary name `new_name`, with the audited `new_text` (String), `new_big`
  (BigInt), `new_choices` (Choices), `new_money` (Currency, with `transactioncurrencyid` and `exchangerate`), the lookup
  `new_accountid` to `account`, the secured audited `new_secret` (no field security profile grants it) and the N:N
  `new_f2audited_account` with `account`.

The organization's auditing is switched on for each test and set back to what it was in a `finally`. Fixed ids are
`d0d0d0d0-0000-4000-8000-0000000f2{n:D3}` (the `f2` range, used by no earlier probe): `messages.txt` 1xx, `doors.txt` 2xx.
Each test deletes the rows of its hundred at its start and at its end (the records through the service, their N:N rows,
shares and field shares in SQL, and every audit row of them). The records are deleted through the service, so their
cascades run as for any caller; the rest is deleted in SQL. Users and roles are made per run in the root business unit
with fixed names (`f2 reader`, `f2 no audit`, `f2 summary only`, `f2 history only`, `f2 share user`, `f2 doors role`, …);
at the end of each test they are removed in SQL with every audit row of them, their role assignments, shares, field shares
and privileges, and the `grant-` roles that gave them their privileges. Each cleanup step runs in the `finally` of the one
before it, so a failed step does not skip the next.

**Every case starts from a known state.** The read cases read rows arranged once at the start of the test and never
changed by a read. A delete case arranges its own rows first: the rows of its ids and their audit rows are deleted, then
written again (DeleteRecordChangeHistory: a row created and updated; DeleteAuditData: every row of a closed quarter deleted
first with a DeleteAuditData as the administrator, then one audit row in each quarter of 2001 and one in the current
quarter, all written in SQL). After the call the case lists the audit rows of its ids that are left.

**The order of a history.** After each write of an arrangement, the audit row it wrote is given its own `createdon` in SQL,
one second after the previous write's, as `audit-write-golden`'s
`reads.txt` arrangement does. So the newest-first order, the pages and the names do not depend on the clock's resolution
or on the database engine. The stamps start an hour before the test, or at the start of the current quarter when that is
later, so every stamp, and DeleteAuditData's row of the current quarter (dated ten minutes after the first stamp at the
latest), is in the current quarter whatever the time of the run: no file changes at a quarter boundary. The role privilege rows hold one grant each, so no list depends on how the engine sorts
privilege ids (see `audit-write-golden/README.md`). The files are the same on SQL Server and PostgreSQL.

### Normalisation

Ids are written by role (`kit.Name`): the audit rows by the write that made them (`{a:create}`, `{a:update 1}`,
`{a:share}`, …, or `{a:audit n}` in `messages.txt`) and their transactions (`{a:transaction of create}`), the records,
users (`{a:reader}`, and `{a:reader aad}` for its object id), roles, the privileges of the table and the audit privileges by
name, `{user}` for the administrator, `{businessunit}` for the root business unit, `{unknown}` for the unknown audit id.
`createdon` (with its formatted value) is taken out of every audit record of an answer, as in `audit-write-golden`'s
`reads.txt`; its type, kind and formatted value are pinned by `core-response-golden/RetrieveAuditDetails.txt`. The 2001 dates of DeleteAuditData
stay as they are; Web API dates from 2024 on would be `{date}` (the files hold none). The SOAP fault's timestamp is left
out. No run id, timestamp, row version or token reaches a file.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `messages.txt` | `Audit_messages_are_todays` | Review Focus 2 to 5. Per case a line `{door} {case}:`, then the typed response (`CoreDump.Response`: its CLR type, `ResponseName` and its results with every public member, attributes and formatted values by name) or the fault (type, error code, HTTP status, message); for a delete, the audit rows of the case's ids left after the call; for one call of each message, the caller's request after the call. |
| `doors.txt` | `Audit_doors_are_todays` | Review Focus 1, 3 and 4. The arranged rows, then for each door the same cases, the Web API's JSON as returned; then the boundary in one transaction, then the plug-in. |

### What each case changes

`messages.txt` (the door is the organization service as the administrator unless the line names another):

- **RetrieveAuditDetails** of the row's create (with the caller's request after the call); **without AuditId**, with
  **AuditId as a string** and **null**: 400 "missing or of the wrong type"; **an unknown audit id**: 404;
  **retrieveauditdetails**: the message name in lower case answers, with the canonical `ResponseName`; **auditid**: a
  parameter name in lower case is not found (400).
- **The message name in a fault.** Through the service and the boundary, a request named in lower case with a parameter
  missing or of the wrong type (`retrieveauditdetails` without AuditId, `retrieverecordchangehistory` with PagingInfo as a
  string and with Target without an id, `retrieveattributechangehistory` without AttributeLogicalName,
  `deleterecordchangehistory` without Target, `deleteauditdata` without EndDate): the 400 prints the name as the caller
  wrote it.
- **RetrieveRecordChangeHistory** without paging (the whole history; the request after the call); **without Target**,
  **Target as an Entity**: 400 "missing or of the wrong type"; **Target without an id** or **without a table**: 400 "must
  name a table and a record id"; **Target of an unknown table**: an empty collection; **PagingInfo as a string** or **as
  an AuditDetailCollection**: 400 "must be a PagingInfo"; **Count -1** and **5001**: 400; **Count 0**: a page of 5000 with
  the total; **PageNumber -1**: 400; **PageNumber 0**: the first page; **page 1 of 1 with the total**, **page 2 with its own
  cookie**, **page 3 past the end** (empty, `MoreRecords` false, the total still counted); **a foreign cookie**: 400;
  **retrieverecordchangehistory**: the message name in lower case answers; **target** and **paginginfo** in lower case: 400.
- **RetrieveAttributeChangeHistory new_text** in a page of 1 with the total (the request after the call); **without
  Target**, **without AttributeLogicalName**, **AttributeLogicalName empty** or **a number**: 400; **a column the table
  does not have** and **NEW_TEXT** (the name in upper case): an empty collection; **page 2 of 1 past the end** of
  `new_choices`; **Target as an Entity, no AttributeLogicalName and PagingInfo as a string** and **no
  AttributeLogicalName and PagingInfo as a string**: which check answers first.
- **DeleteRecordChangeHistory** of a row with two audit rows (2, none left; the request after the call), **of the same row
  again** (0), **of a record with no audit rows** (0); **without Target**, **Target as an Entity**: 400.
- **DeleteAuditData** until **2001-03-31T23:59:59 Utc** (the last day of the first quarter: 1, the request after the call),
  **2001-06-29 Unspecified** (the day before the last day of the second quarter: 1), **2001-06-30 Unspecified** (its last
  day: 2), **2001-11-15 Local** (inside the fourth quarter: 3), **DateTime.MaxValue** and **now** (the four closed quarters
  of 2001, never the current quarter: 4); **without EndDate**, **EndDate as a string**: 400, nothing deleted.
- **webapi DeleteRecordChangeHistory in a change set**, **webapi DeleteAuditData in a change set**: refused (400) by the
  change set guard, nothing deleted.
- **RetrieveAuditHistory** (no such message) through the service and through the **boundary**: `NotSupportedException`;
  **boundary retrieveauditdetails** answers; **boundary RetrieveAuditDetails without AuditId**: 400.
- **no audit** (read on the table only): each of the five messages refused (403) naming its privilege
  (`prvReadAuditSummary`, `prvReadRecordAuditHistory` for both histories, `prvDeleteRecordChangeHistory`,
  `prvDeleteAuditPartitions`); without AuditId or Target the parameter is checked first (400). **summary only**: both
  histories refused naming `prvReadRecordAuditHistory`; **history only**: the details and the history refused naming
  `prvReadAuditSummary`; both users asking for the attribute history of the secured `new_secret`: the privilege is demanded
  before the column's read.
- **reader** (both read privileges, no profile for `new_secret`): the details of the create and the history without
  `new_secret` (images and `changedata`); the attribute history of `new_secret` refused (403 FieldReadDenied), on the row and
  on a record with no audit rows; **with a field share** of `new_secret` on the row: the attribute history and the history
  with its values.
- Review Focus 5: **AuditId as an AttributeAuditDetail** (400 "missing or of the wrong type"), **PagingInfo as an
  AttributeAuditDetail** (400 "must be a PagingInfo"), **Create with an AttributeAuditDetail as the value of new_text** (400
  naming `AttributeAuditDetail`), **an AuditDetailCollection as the value of an Equal** and **of a LastXDays condition**
  (400, each printing `Microsoft.Crm.Sdk.Messages.AuditDetailCollection`), **an AttributeAuditDetail as Query** through the
  service, the **pipeline** and the **boundary core** (400 "not a QueryBase"), **ExecuteCosmosSqlQuery with an
  AttributeAuditDetail query parameter** (400 printing `Microsoft.Crm.Sdk.Messages.AttributeAuditDetail`), **transactioncurrency
  with an AttributeAuditDetail exchangerate** and **teamtemplate with an AttributeAuditDetail defaultaccessrightsmask** (400
  from the column type check, naming `AttributeAuditDetail`), **UpdateOptionValue with an AttributeAuditDetail Label** and
  **ExportSolution with an AttributeAuditDetail Managed** (400 naming it).
- **Each of the five SDK audit types** (`AttributeAuditDetail`, `RelationshipAuditDetail`, `ShareAuditDetail`,
  `RolePrivilegeAuditDetail`, `AuditDetailCollection`) as a caller's value through each text that prints its type: the
  Create value of `new_text` (the column type check), an Equal and a LastXDays condition, and an ExecuteCosmosSqlQuery
  parameter (400, each printing the type's full name).

`doors.txt`: one `new_f2audited` row created (every column of the table), updated twice (`new_text`, `new_choices` and
`new_secret`; then `new_big`, `new_choices` and `new_money` cleared), associated with an account, shared (Read and Write) and the share modified (Read); a role given a privilege at
Deep, then the privilege removed; a second role given a privilege at Global, whose stored depth is then set to 9 in SQL. Then for the
**service**, **soap** (an `Execute` envelope, the response deserialized as the client does) and the **boundary** (each
call in a transaction rolled back after): RetrieveAuditDetails of the create and the second update, the relationship, the share and
the modified share (old and new masks), the role privilege, the removed role privilege (old and new grants) and the depth 9
row; RetrieveRecordChangeHistory page 1 and page 2 of two rows with the total count (6) (the cookie of
page 1 sent back); RetrieveAttributeChangeHistory of `new_choices`; the reader's history (no profile for `new_secret`);
DeleteRecordChangeHistory of a row of the door's own (rows left: none, or both for the boundary, whose transaction is
rolled back); DeleteAuditData until 2001-06-30 Utc (rows left: the third and fourth quarters of 2001 and the current one,
or all for the boundary). Then the **boundary in one transaction**: an audited Update of the row through
`CoreSdkBoundary.ExecuteCoreAsync`, the history's first page in the same transaction (the new row first, its `createdon` set in the
transaction after every stamp; total 7), a DeleteRecordChangeHistory of the row (7), the count in the transaction (0), and
the rows after the rollback (the six again). Then the **webapi**: the same reads (`GET audits({id})/Microsoft.Dynamics.CRM.RetrieveAuditDetails`,
`GET RetrieveRecordChangeHistory(Target=@t,PagingInfo=@p)`, `GET RetrieveAttributeChangeHistory(Target=@t,AttributeLogicalName=@a)`,
the reader's `GET RetrieveRecordChangeHistory(Target=@t)`), `POST DeleteRecordChangeHistory` and `POST DeleteAuditData`,
JSON as returned. Last, `AuditHistoryPlugin` registered on Update of the pipe table at stage 20 (the table's auditing on for
the case): the `pb_data` it stores.

## Step 1 (checked before the probes)

- **The public members of the answers.** By reflection over the public properties on today's answers (and in every dump,
  which writes each public property): `AuditDetail.AuditRecord` (and `ExtensionData`, never set);
  `AttributeAuditDetail`: `OldValue`, `NewValue`, `DeletedAttributes` (no setter), `InvalidNewValueAttributes` (no setter,
  an empty collection), `LocLabelLanguageCode` (0); `RelationshipAuditDetail`: `RelationshipName`, `TargetRecords` (no
  setter); `ShareAuditDetail`: `Principal`, `OldPrivileges`, `NewPrivileges`; `RolePrivilegeAuditDetail`:
  `OldRolePrivileges`, `NewRolePrivileges`, `InvalidNewPrivileges` (no setter, an empty collection);
  `AuditDetailCollection`: `AuditDetails` (no setter), `MoreRecords`, `PagingCookie`, `TotalRecordCount`, `Count` (no
  setter, the number of `AuditDetails`) and the indexer `Item`; `RolePrivilege`: `PrivilegeId`, `Depth`, `BusinessUnitId`,
  `PrivilegeName` (`""`), `RecordFilterId` (the empty id) and `RecordFilterUniqueName` (`""`). Today's reader sets
  `AuditRecord`, `OldValue`, `NewValue`, `DeletedAttributes`, `RelationshipName`, `TargetRecords`, `Principal`, both
  masks, both privilege arrays, `AuditDetails`, `MoreRecords`, `PagingCookie` and `TotalRecordCount`, and each grant through
  the `RolePrivilege(int, Guid, Guid)` constructor; every other member keeps the value its constructor gives.
- **Fault texts that print the type of a value a caller sends.** Each text in `src/` found by `GetType().Name`,
  `GetType().FullName`, `SdkTypeNames` and `TypeName(` that a caller's SDK audit detail can reach has a case above: the
  column type check (`EntityValidator`), the condition value texts (`ValueCoercer` through `ConditionValues.Display`, and
  the positive integer operators of `ConditionCompiler`), ExecuteCosmosSqlQuery's parameter types, the metadata messages'
  parameter types (`MetadataOperations`) and ExportSolution's options. The others cannot be reached with one:
  - `CoreOperations` "Query type '…' is not supported": the request is refused first with "not a QueryBase" (service,
    pipeline and core boundary; cases above).
  - `CurrencyRules` (the exchange rate) and `AccessTeamRules` (a template's access mask): the column type check refuses the
    value first (cases above).
  - `ChangeData.SdkName` (a value that cannot be stored in the audit change data): a caller's value reaches the column type
    check first (the Create cases above), so an audit detail never reaches the change data; the text is pinned for other
    types by `Xrmd.Audit.Tests/ChangeDataTests.cs` and `AuditWriteProbeTests`.
  - `CustomApiValidator`: it reads the SDK request the pipeline holds, as the caller sent it.
  - `JsonPathConditions`: a JSON path compares the values of a Cosmos SQL query, whose parameters are refused unless they
    are text, numbers or Booleans (case above).
  - The remote and webhook context writers: an audit detail is not in their value set; the context is written from its SDK
    view (plan S.2f2, Decision 3).
  - The workflow texts (`ExpressionEvaluator`, `WorkflowPipelineHook`, `CustomActivityRunner`, `WorkflowJobState`), the
    TDS translator, the schema, solution, migration and admin tools: their values come from records, workflow definitions,
    SQL or files, never from an audit detail a caller sends.
- **Which route carries DeleteRecordChangeHistory or DeleteAuditData in a change set to `RefuseOutsideChangeSet`.** None
  of the Web API: the audit routes are not change set endpoints, so the change set guard refuses them (400 "cannot run in a
  change set: only record writes, $ref and actions can.") before the organization service is called. The `$batch` change
  set is the only place a `ChangeSet` session is begun, and no change set endpoint sends an audit message, so the audit
  branch of `RefuseOutsideChangeSet` is reached by no route today.
- **Each case does what its line says** on today's code (above): the deletes remove the rows listed, the refusals are the
  faults shown, and the hidden values are absent from the reader's answers.

## What today's code shows (recorded as it is)

- The five messages answer the same classes and members through the service, SOAP and the boundary. The Web API writes
  the details without `AuditRecord`, `NewPrivileges` of a share as .NET flag names, and a role privilege's `Depth` as its
  name (`"Deep"`) or, for an undefined depth, its number (`"9"`).
- A message name is matched ignoring case; a parameter name is matched as written. A column name of
  RetrieveAttributeChangeHistory is matched as written: `NEW_TEXT` finds no change.
- A message name is printed in a parameter fault as the caller wrote it (`'retrieveauditdetails'`).
- Parameters are checked before privileges (RetrieveAttributeChangeHistory: Target, then AttributeLogicalName, then
  PagingInfo); the history demands `prvReadRecordAuditHistory` before `prvReadAuditSummary`, and both privileges before
  the read of a secured column.
- A history in a transaction sees the audit rows of an uncommitted write of that transaction, and a DeleteRecordChangeHistory
  in a transaction is undone by its rollback; without a session each delete commits on its own.
- A plug-in at stage 20 of Update reads the history before the Update's own audit row is written (`total=1`).

## Differences found (Decision 7)

- **SOAP and an undefined privilege depth.** A role privilege grant whose stored depth the SDK does not define (9, written
  in SQL) is answered by the service and the boundary (`PrivilegeDepth:9`) and by the Web API (`"Depth":"9"`), but through
  SOAP the response cannot be serialized (the data contract serializer refuses an enum value it does not define): a 500
  "An unexpected error occurred." No message writes such a depth (`RoleGrantsAsync` reads only the four depths, see
  `audit-write-golden/README.md`); only a row changed outside the server holds one.
- **The audit actions in a Web API change set** are refused with the change set guard's 400, as every request that is not
  a record write, `$ref` or action is. Whether Dataverse accepts them in a change set is not verified.
- No other difference from Dataverse was found that `docs/known-issues.md` or `docs/auditing.md` does not already list.

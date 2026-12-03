# Organization service elastic edge golden dumps (S.2f5b)

What `tests/Xrmd.Integration.Tests/OrgElasticEdgeProbeTests.cs` saw of the organization service's elastic edge: the singles
of an elastic bulk message (`ElasticBulkAsync`), the `Target` of `CalculateRollupField`, `StoredPartitionAsync`, and the
routing of Retrieve and Delete by key (`NeedsKey`). They were captured on the code before the bulk singles run on the
pipeline's model entry in one request chain and before the rest of the edge moves onto the model members (plan S.2f5b,
Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these files byte-identical. The same write-if-missing
rule applies as in the other golden directories: a missing file is written once and the test fails, and an existing file
is never rewritten. `.gitattributes` turns off line-ending conversion for this directory.

## Arrangement

Each test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`) with the S.2e4d1 tables
(`ElasticEdgeProbeTests.EnsureTablesAsync`: the elastic `new_ed1sensor`, see
[`elastic-edge-golden`](../elastic-edge-golden/README.md#arrangement)) and `new_ed2cosmos`
(`ElasticMessageProbeTests.EnsureCosmosTableAsync`, see
[`elastic-message-golden`](../elastic-message-golden/README.md#arrangement)), made once if missing and never deleted.

Every call goes through the organization service (`TestServices.NewOrganizationService`), as one of two callers:

- **administrator**: the fixture's administrator (`fx.AdminObjectId`);
- **non-member**: the Entra object id `d0d0d0d0-0000-4000-8000-000000f5b999`, which no `systemuser` has (written
  `{a:non-member object id}`).

Only the organization service is used. The Web API cannot share one value between two targets or send a non-member, and
the pipeline and the core's SDK boundary refuse an elastic bulk request before any target (pinned by
`elastic-message-golden/bulk.txt`); none of them calls these edge members.

Fixed ids are `d0d0d0d0-0000-4000-8000-000000f5b{n:D3}` (the `f5b` range, used by no earlier probe): bulk 1xx (five per
case: 100 + 5 × case + k), rollup 2xx, partition 3xx, keys 4xx; 5xx is kept for Task 2's test, 999 is the non-member's
object id. Row names start with `f5b-`; the partitions are `f5b-p1` and `f5b-p2`.

**Cleanup removes only what the test created.** The rows of a test's ids are removed before each case and in a `finally`
(`ElasticEdgeProbeTests.ForgetRowsAsync`, plus the `new_ed2cosmos` rows by id). The plug-in steps and types the bulk test
registers are deleted by their ids in a `finally` around their case (and again at the end of the test), then the step
registry is invalidated. The context dump's `pb_pipe2log` rows are deleted by id: only the rows that were not there before
the case. The shared tables and the test plug-in assembly (`PluginTestHelper.EnsureAssemblyAsync`) stay. No test clears a
shared registration table. Running the class twice in a row gives the same files.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{a:case N row K}` for the bulk rows (N is the case's position in
`bulk.txt`, from 0), the other rows by what they are. A session token is written by role, as in `elastic-message-golden`:
`0:{version} = version of row {id}` (the stored row whose `versionnumber` it is). A plug-in's object tokens are numbered
`@1`, `@2`… in first-seen order. A stored value is written without its engine's CLR type. No date reaches the files.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `bulk.txt` | `Bulk_singles_are_todays` | Review Focus 1 to 3. Per case: the outcome line (`OK {type}\|{ResponseName}`, or the fault's type, code, status and text, then the `Plugin.BulkApiErrorDetails` JSON as it is), the response's `Ids` and session token by role, the caller's `Targets` after the call (each `Id`, `partitionid`, key attributes, attribute names; for each choice or lookup value the rows hold, whether it is still one instance), the stored rows (`new_ed1sensor`: `new_name`, `partitionid`; `new_ed2cosmos`: `pb_name`, `partitionid`, `new_choice`), and for `optional parameters` the `InputParameters` of each dump the step wrote. |
| `rollup.txt` | `Rollup_targets_are_todays` | Review Focus 4. `CalculateRollupField` as the administrator, then as the non-member: per case the outcome line and `CoreDump.ValueText` of the caller's `Target` after the call. |
| `partition.txt` | `Stored_partitions_are_todays` | Review Focus 5. `StoredPartitionAsync` as the administrator, then as the non-member: per case `{case}: {partition or null}`, or the outcome line of the fault. |
| `keys.txt` | `Key_references_are_todays` | Review Focus 5. Retrieve and Delete through `ExecuteAsync`: per case the outcome line, what the `CoreOperations.MessageRequest` seam saw at the core (`seam: {name}({parameter names}) Target=… KeyAttributes=[…] partitionId=…`, or `not reached`), the returned `Entity`'s id and `partitionid` (none of these cases returns one today), and whether the arranged row is gone or kept. |

### What each case changes

`bulk.txt` (all CreateMultiple unless named otherwise):

- **post-op shared choice** (Review Focus 1): two `new_ed2cosmos` rows `f5b-row1` and `f5b-row2` share one
  `OptionSetValue` (Alpha). A synchronous post-operation step (stage 40, `Xrmd.TestPlugins.InPlaceOptionPlugin`,
  configuration `new_choice=100000001|pb_name=f5b-row1`) on Create of `new_ed2cosmos` sets the choice of the first row to
  Beta in place, after that row was written. The first row is stored with Alpha, the second with Beta, and the caller's two
  entities still hold one instance, now Beta. No step reads the value back. The same request without the step stores Alpha
  twice (`elastic-message-golden/bulk.txt` line 232, `service CreateMultiple of new_ed2cosmos whose rows share one choice
  and one lookup value`), so the case separates a single that reads its target again from one that keeps the value read
  when the bulk was read. The pre-operation form (a step at 20) is in `elastic-message-golden/steps.txt`.
- **non-member order** (Review Focus 2): the non-member; first target invalid (a 104-character `new_name`), second valid.
  Outcome: the 400 of the first target's text; details `0:400, 1:403`; no row stored.
- **non-member valid targets**: the non-member, two valid targets. Outcome: 403; details `403, 403`; no row stored.
- **administrator order twin**: the administrator, the request of `non-member order`. Outcome: the same 400; details
  `0:400` only; the second row stored.
- **validation after key fill** (UpdateMultiple, Review Focus 2): the administrator; two arranged sensor rows updated by
  key (primary id and `partitionid`), the first with a `new_name` that is too long. Outcome: 400, details `0:400`; the
  caller's first `Entity` holds the id from its key after the call; the second row updated.
- **validation after key fill, non-member**: the non-member, the same request. Outcome: 400, details `0:400, 1:403`; the
  caller's first `Entity` holds the id from its key after the call; no row changed.
- **non-member DeleteMultiple by key**: the non-member, two arranged rows by key. Outcome: 403, details `403, 403`; the
  caller's references keep `Id` empty; both rows kept.
- **optional parameters** (Review Focus 3): the administrator; two `new_ed2cosmos` rows without `partitionid`, with the
  request's `SuppressDuplicateDetection` (true), `SolutionUniqueName` (`f5bnosuchsolution`) and `partitionId` (`f5b-p2`).
  A context dump step at 20 on Create of `new_ed2cosmos` (`Xrmd.TestPlugins.ContextDumpPlugin`, writing to `pb_pipe2log`)
  sees, for each single, `InputParameters` `Target` (an `Entity`) and `partitionId` (a `String`) only. Outcome:
  `CreateMultipleResponse` with both `Ids` and the token of the second row. The rows are stored without a partition (a
  Create takes its partition from the `partitionid` value only, as `docs/elastic-tables.md` says).
- **null target**: the administrator; `Targets` (`EntityName` `new_ed1sensor`) holds a valid entity and a null.
  Outcome: 400 `Target 1 … is a '(none)' record`, no error details, no row stored.
- **change set, administrator**: the administrator, a CreateMultiple in a change set
  (`TestServices.NewOrganizationServiceInChangeSet`, begun, then rolled back). Outcome: the elastic table's change-set
  400; details `0:400, 1:400`.
- **change set, non-member**: the non-member, the same request. Outcome: 403; details `403, 403`.
- **change set, invalid first target**: the administrator, first target invalid. Outcome: the 400 of the first target's
  text; details `0:400, 1:400` (the second target's 400 is the change-set one).

Each of these outcomes is compared with the outcome of its twin: the same request from the other caller, the same caller
with two valid targets, or the same request outside a change set.

`rollup.txt` (`FieldName` `xrmv_ordertotal` on `account`, `name` on `new_ed1sensor`, as `rollup-edge-golden` does):

- **standard table by key** (`accountnumber`): 400 for both callers.
- **standard table by id, no row**: 404 for the administrator, 403 for the non-member.
- **elastic primary-id key, no row**: 404 for the administrator, 403 for the non-member; after the call both callers'
  `EntityReference.Id` holds the key's id.
- **elastic primary-id key and partition of a stored row**: 400 (`name` is no rollup column) for the administrator, 403
  for the non-member; after the call both callers' reference holds the row's id.
- **elastic id and key differ**: 400 for both; the reference keeps its id.
- **elastic key attribute that is not a key** (`new_name`): 400 for both; the id stays empty.
- **unknown table**, **upper-case standard table** (`ACCOUNT`), **upper-case elastic table by key** (`NEW_ED1SENSOR`):
  400 "was not found in the MetadataCache" for both callers; the reference unchanged.
- **Target an Entity**: 400 (`Target` is not an `EntityReference`) for the administrator, 403 for the non-member.

`partition.txt`:

- **standard table** (a stored row and no row): null for both callers.
- **elastic table, missing row**: null for the administrator, 403 for the non-member.
- **elastic rows in `f5b-p1`, in `f5b-p2`, without partition**: `"f5b-p1"`, `"f5b-p2"`, null for the administrator; 403
  for the non-member.
- **unknown table**, **upper-case standard table**, **upper-case elastic table**: 400 for both callers.

`keys.txt`:

- **Delete standard row by id with the partitionId parameter**: the administrator; the row is deleted; the seam shows
  `Delete(Target)` without `partitionId` (the edge sends a standard row by id through `DeleteAsync`, which drops the
  parameter).
- **Delete standard row by key** (`accountnumber`): the administrator; 404 `account With Id = {empty}`, the core not
  reached, the row kept. The Retrieve twin is `elastic-edge-golden/keys.txt` line 261 (a 400 from the core).
- **Retrieve and Delete of an unknown table**, **of `ACCOUNT`**, **of `NEW_ED1SENSOR`** (with the `partitionId`
  parameter, and by key): the administrator; 400 "was not found in the MetadataCache", the core not reached, the rows kept.
- **non-member Retrieve unknown table**: the non-member; 400.
- **non-member Retrieve standard row by id**: the non-member; 403, the row kept.
- **non-member Delete standard row by key**: the non-member; 403, the row kept.

No case of `keys.txt` returns an `Entity` today (the Retrieves that return a row are repeats, see below), so the
`Entity:` line of the file format appears in none of them; a successful Retrieve is pinned by `elastic-edge-golden`.

## Step 1 (checked before the probes)

- **Each case gives the outcome its line says** on today's code, as the files show: each response, fault, filled id and
  stored value.
- **The edge member each case reaches**: every bulk case except `null target` runs `ElasticBulkAsync` (the edge's
  `BulkTargets.Prepare` names an elastic table, and each target runs as the SDK single through the edge's own
  `ExecuteAsync`). `null target` stops in `BulkTargets.Prepare` (the SDK `TableOf`) before `ElasticBulkAsync`, so a null
  `Entity` inside `Targets` is refused before the loop and never reaches a single. Every rollup case runs the
  `CalculateRollupField` branch of the switch: the reference cases normalise the caller's `EntityReference`
  (`NormalizeRollupTarget`) before `RunAsync`, and `Target an Entity` skips that. Every partition case calls
  `StoredPartitionAsync`. In the key cases, Retrieve and Delete of a known table take the `NeedsKey` branch (a standard
  row by id → `DeleteAsync`, by key → the pipeline with the reference as given). For an unknown or upper-case table, the
  table lookup inside the `NeedsKey` call refuses first.
- **The post-operation case separates**, as described under `post-op shared choice`: the shared choice is changed in place
  by the stage 40 step of the first row only, and no step reads it back.
- **Repeats dropped**, each already pinned:
  - `elastic-edge-golden/keys.txt` line 494 (`service partitionId on a standard table`): the Retrieve of a standard row
    with the `partitionId` parameter.
  - `elastic-edge-golden/keys.txt` line 261 (`service key attributes on a standard table (record)`): the Retrieve of a
    standard row by key.
  - `elastic-edge-golden/rows.txt` and `keys.txt`: Retrieve and Delete of an elastic row by key, by id, and with the
    `partitionId` parameter.
  - `elastic-message-golden/bulk.txt` line 232: the shared-choice CreateMultiple without a step.

  No case of `bulk.txt`, `partition.txt` or `keys.txt` repeats a line of `elastic-message-golden/` or
  `elastic-edge-golden/`. The administrator's lines of `standard table by key` and `unknown table` in `rollup.txt` read
  like `service account by key accountnumber` and `service table nosuch` of `rollup-edge-golden/faults.txt` (another
  organization). They are kept as the twins of the non-member's lines.
- **Every case of Review Focus 1–5 could be built**; none is left out. One expectation of the plan does not hold on
  today's code, and the golden pins the code as it is: in `validation after key fill`, the caller's `Entity` gets the id
  from the key, but no `partitionid` attribute. An Update by key keeps the partition as a key attribute only. A
  `partitionid` attribute is added in place only by a Create or an Upsert (`elastic-message-golden/upsert.txt`).
- **Divergences** (Decision 5): one difference from Dataverse is pinned as it is. It is the `Delete standard row by key`
  case through the organization service. A Delete of a standard table's row by alternate key answers 404 `<table> With
  Id = 00000000-0000-0000-0000-000000000000 Does Not Exist` instead of the explicit 400 refusal of key attributes that
  Retrieve gives. It is the same shape as the listed `CalculateRollupField` by key row of `docs/known-issues.md`. It still
  fails explicitly. The upper-case table names refused with the unknown-table 400 are pinned as they are; table names are
  logical names, which are lower case.

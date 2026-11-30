# Rollup edge golden dumps (S.2e4a)

What `tests/Xrmd.Integration.Tests/RollupEdgeProbeTests.cs` saw of the rollups, captured on the code before `CalculateRollupField`,
the rollup calculator, the rollup initial values of a Create, the job stamps and the access-denied text move onto the model types
(plan S.2e4a, Task 1; Review Focus 1, 2, 3 and 5). Later tasks keep these files byte-identical. Same write-if-missing rule as the
other golden directories: a missing file is written once and the test fails; an existing file is never rewritten. `.gitattributes`
disables line-ending conversion for this directory.

## Arrangement

Each test runs on an organization database of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`):
`CoreScenarioKit.RollupAsync` (the table `xrmv_calcorder`, the decimal rollup `account.xrmv_ordertotal` of the parity export, an account
`{a:account}` with the orders 100/status 2, 25.5/2 and 7/1), then the Currency columns `account.xrmv_budget` and
`xrmv_calcorder.xrmv_price`, the Currency rollup `xrmv_ordermoney` (the export's `xrmv_ordertotal` definition over `xrmv_price`: SUM of
the price of the orders of status 2) and the hierarchical Currency rollup `xrmv_treebudget` (the export's definition: SUM of
`account.xrmv_budget` over `account_parent_account`), as `RollupMessageTests` and `RollupCalculationTests` arrange theirs. The three
orders get the prices 40, 2.5 and 1000, the account a budget of 20 and a child account `{a:child}` a budget of 50. The host's async
worker is off, so no rollup job runs.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `edges.txt` | `CalculateRollupField_edges_are_todays` | `xrmv_ordertotal` and `xrmv_ordermoney` through the organization service, the pipeline, the SDK boundary and the Web API function: the response's CLR type, `ResponseName`, result keys, the `Entity` (columns in order, `CoreDump.ValueText`) and the request after the call; for the Web API the status and the body |
| `faults.txt` | `CalculateRollupField_faults_are_todays` | one line per path and case, `{path} {case}: {type}\|0x{code}\|{status}\|{message}\|Target.Id={id of the caller's own Target after the call}` (`-` where there is none) |
| `masked.txt` | `CalculateRollupField_masking_and_steps_are_todays` | the response a writer without a field security profile gets for the secured `xrmv_ordertotal` |
| `steps.txt` | same | the `InputParameters` and `OutputParameters` a synchronous post-operation step on `CalculateRollupField` sees (`ContextDumpPlugin` of `PluginContextGoldenTests`) |
| `create.txt` | `Create_with_rollups_is_todays` | a Create of `account` giving `xrmv_ordertotal`, `xrmv_ordermoney`, `xrmv_ordermoney_base` and `xrmv_treebudget` between ordinary columns, in no alphabetical order: the caller's `Entity` after the call, the `InputParameters` (Target) and `PostEntityImages` of a synchronous post-operation step with a post-image, the column names of the Target and post-image in enumeration order (`AttributeOrderPlugin`), and the stored rollup columns with `_base`, `_state` and `_date` |
| `stamps.txt` | `Rollup_job_stamps_are_todays` | `{table}.{column}: {RollupJobData.Stamp(view)}` for every rollup column of `IMetadataStore.GetAllEntities()`, then `{operationtype} {name}: {data}` of every `asyncoperation` of type 57 and 58 |

The access-denied text is pinned by `tests/Xrmd.Core.Tests/Errors/AccessDeniedTextTests.cs` (no golden file).

## Paths

- **service**: `OrganizationService.ExecuteAsync` as the administrator.
- **pipeline**: `PipelineExecutor.ExecuteAsync` at depth 1 with no session, as path (a) of `CoreResponseGoldenTests`.
- **boundary** (the plug-in path): `CoreSdkBoundary.ExecuteCoreAsync` (through `PipelineCoreSdk`, with `serverSetValues` for the
  "server values" case) as the administrator, in a transaction rolled back after. `MetadataReadProbeTests.ViaBoundaryAsync` calls
  `CoreSdkBoundary.ExecuteNonPipelineAsync`, which does not answer a core message such as `CalculateRollupField`; the probe has a
  boundary helper of its own, built as that one, on `ExecuteCoreAsync`.
- **webapi**: `GET CalculateRollupField(Target=@t,FieldName=@f)` on the organization's own host.

## Normalisation

`CoreScenarioKit.Normalize` over the whole file: the ids the test names (`{a:account}`, `{a:child}`, `{a:created}`, `{a:writer}`) and
the kit's known ids (`{user}`, `{businessunit}`, `{organization}`, `{unknown}`) by role, every other id `{id1}`, `{id2}`... in first-seen
order, `{empty}` for the empty id, formatted dates `{date}`. `CoreDump` writes dates `{date:Kind}`; the Web API body has its ISO dates
`{date}` and its etag `{etag}`; the plug-in dumps have their identity tokens renumbered `@1`, `@2`... in first-seen order and their
dates `{date}` (written so by the plug-in). Stored dates are `DateTime:{date:Utc}` (the column holds UTC).

## What today's paths show (recorded as they are)

- **Review Focus 2, the elastic Target by key** (`elastic by primary-id key`, `Id = Guid.Empty`, `FieldName = "name"`): the service and
  the boundary fill the caller's `EntityReference.Id` in place (`Target.Id={id1}`). The service then answers 404 (the security check
  reads the row, which does not exist) and the boundary the "not a rollup" fault 0x80060554. **The pipeline path does not show the
  fill**: the caller's Target keeps `{empty}`, while the 404 names the key's id.
- **Review Focus 2, the standard table by key** (`account by key accountnumber`): the service and the boundary refuse the key with
  today's text (0x80040203, 400) before anything else. **The pipeline path answers 404 `account With Id = {empty} Does Not Exist`**
  instead: on that path the key is not refused first.
- The post-operation step's Target and post-image are written by the context dump plug-in, which writes every bag by key. The
  column order of Review Focus 1 is pinned in `create.txt` by the caller's `Entity` (built in no alphabetical order, the rollup values
  between ordinary columns; they are dropped and the ordinary columns keep their order) and by a second step of the same Create,
  `Xrmd.TestPlugins.AttributeOrderPlugin` (rank 2, its own post-image), which records the Target's and the post-image's column names in
  their enumeration order ("column order the post-operation step sees"); and in the responses of `edges.txt`.

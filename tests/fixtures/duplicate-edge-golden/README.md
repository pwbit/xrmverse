# Duplicate detection edge golden dumps (S.2e4b)

What `tests/Xrmd.Integration.Tests/DuplicateEdgeProbeTests.cs` and `tests/Xrmd.Core.Tests/MatchCodeGoldenTests.cs` saw of duplicate
detection, captured on the code before `PublishDuplicateRule`, `UnpublishDuplicateRule`, `RetrieveDuplicates`, `BulkDetectDuplicates`,
the match codes and the publish and bulk detection jobs move from the Dataverse SDK types onto the server's model (plan S.2e4b, Task 1;
Review Focus 1 to 5). Later tasks keep these files byte-identical. Same write-if-missing rule as the other golden directories: a
missing file is written once and the test fails; an existing file is never rewritten. `.gitattributes` disables line-ending
conversion for this directory. The files hold on both engines (SQL Server and PostgreSQL: checked on both).

## Arrangement

Each integration test runs on the shared organization (`CoreScenarioKit.StartAsync(fx, ownDatabase: false)`), whose duplicate
detection kit (`CoreScenarioKit.DuplicatesAsync`, `DuplicateDetectionTestKit`) turns the organization switch and `contact`'s
`IsDuplicateDetectionEnabled` on, creates the rules (`contact` → `contact`, Exact Match on `emailaddress1` unless said otherwise), runs
their publish jobs with a worker of its own and deletes the rules on dispose. Rows carry values unique to the run
(`DuplicateDetectionTestKit.Mail`, the run id written `{run}`), except in `codes.txt`, whose rows have fixed values (below).

**Columns added for the test.** The seeded `contact` has no `gendercode`, `donotemail`, `numberofchildren`, `creditlimit`,
`address1_latitude` or `birthdate`. `Duplicate_values_are_todays` and `Match_codes_are_todays` add them to the shared `contact` through
`IMetadataStore.AddAttributeAsync` (Choice with options 1 and 2, Yes/No, Whole Number 0–1000, Currency of precision source 2, Float of
precision 5, Date Only), and delete at the end only the columns they added (after the rules that name them), so no other test sees them.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `answers.txt` | `Duplicate_answers_are_todays` | each message on each path: the response's CLR type, `ResponseName`, the result keys, each result (`CoreDump.ValueText`, by name; for `DuplicateCollection` a line with `EntityName`, `MoreRecords`, `PagingCookie` and the row count first) and the request after the call; then the Web API's status and body for the four operations. RetrieveDuplicates is asked with `BusinessEntity` attributes `telephone1`, `emailaddress1`, `lastname` (in that order) and `PagingInfo { Count = 1, PageNumber = 1 }` over two matches; both matches have the same values and the one name `{a:match}`, so whichever comes first the file is the same |
| `faults.txt` | `Duplicate_faults_are_todays` | one line per path and case, `{path} {case}: {type}\|0x{code}\|{status}\|{message}`, with `\|jobs={n}` for the two job messages: the `asyncoperation` rows of their operation type (7 publish, 8 bulk detection) the call added; then server values on the boundary path for each of the four |
| `values.txt` | `Duplicate_values_are_todays` | RetrieveDuplicates on the service and boundary paths with values of each kind (Review Focus 2, 3), each group under the one rule it needs (published for the group, unpublished after): the matched ids by name, in name order, or the fault line; then the `BusinessEntity` after the call |
| `masked.txt` | `RetrieveDuplicates_masking_and_steps_are_todays` | the `RetrieveDuplicatesResponse` (by name) a reader gets when `telephone1` is secured in memory and its field security cannot read it (as `RetrieveDuplicatesTests` arranges it), then the F3 line (0x8004F504) for the same reader under a rule on `telephone1` |
| `steps.txt` | same | the registration of a synchronous post-operation step (the context dump plug-in of `PluginContextGoldenTests`) on `RetrieveDuplicates` and on `BulkDetectDuplicates`, then the number of dumps the two calls wrote (see below) |
| `codes.txt` | `Match_codes_are_todays` | `{rule} job: {state}/{status}/{message}` of each publish, `{rule} {row}: {code hex \| null}` of each row (Review Focus 1), then the Create/Update check lines |
| `jobs.txt` | `Bulk_detect_jobs_are_todays` | for each query kind: the stored `asyncoperation` (`name`, `operationtype`, `primaryentitytype`, `messagename`, `data`), the job run's `state/status/message` and the `duplicaterecord` rows (`baserecordid`, `duplicateruleid`, `asyncoperationid`, `ownerid`), or the fault line (Review Focus 4) |
| `publish.txt` | `Publish_rows_are_todays` | after Publish: the rule's `statecode`, `statuscode`, both match code table columns and `modifiedby`; the job's `operationtype`, `name`, `regardingobjectid`, `ownerid`, `statecode`; the `meta.matchcode_table` row. After the job: the rule's columns and the codes of the test's two rows. After Unpublish: the rule's columns, the registry rows and whether the match code table exists |
| `normalize.txt` | `MatchCodeGoldenTests.Codes_are_todays` (unit) | `{case}: {normalized \| fault} {one} {two}`: `MatchCode.Normalize` of each value kind under an Exact Match condition (or the operator named), then the hex of `MatchCode.Compute` (base side) for a rule with that one condition and for a rule with that condition and a second one (`other` = `"x"`); `null` for no code |

`RetrieveDuplicates_columns_follow_RetrieveMultiple` (Review Focus 5) has no golden: on each path, each row RetrieveDuplicates returns
has the columns of a RetrieveMultiple with `ColumnSet(true)` of the same rows on the same path in the same run, in the same order, each
value of the same CLR type.

## Paths (Step 1 checked)

- **service**: `OrganizationService.ExecuteAsync` as the administrator.
- **pipeline**: `CoreScenarios.ViaPipelineAsync` (`CoreResponseGoldenTests.cs`): `PipelineExecutor.ExecuteAsync` at depth 1 with no session.
- **boundary** (the plug-in path): `IPipelineCore.ExecuteCoreAsync` (as `PipelineCoreSdk` calls it) as the administrator, with
  `serverSetValues` for the "server values" lines, in a transaction rolled back after (as `RollupEdgeProbeTests.ViaBoundaryAsync`). The
  four names are in `CoreOperations.CoreMessages` and not in `NonPipelineMessages`, so this path answers all four.
- **webapi**: the routes of `DuplicateDetectionActions`, as `DuplicateDetectionWebApiTests` calls them, on the shared host
  (`kit.CreateClient()`, a `DevTokenFactory` token of the administrator): `POST duplicaterules({id})/Microsoft.Dynamics.CRM.PublishDuplicateRule`,
  `POST UnpublishDuplicateRule`, `GET RetrieveDuplicates(BusinessEntity=@b,MatchingEntityName=@m,PagingInfo=@p)`, `POST BulkDetectDuplicates`
  (Learn's body: a `QueryExpression` with `EntityName` only, which is all the route accepts). Only in `answers.txt`.

Every path answers every message; none is left out. `values.txt` uses the service and boundary paths only, as the brief asks.

## Normalisation

`CoreScenarioKit.Normalize` over the whole file: the ids the test names (`{a:rule}`, `{a:match}`, `{a:anna}`, `{a:twin}`, `{a:dup}`,
`{a:job …}`...) and the kit's known ids (`{user}`, `{businessunit}`, `{organization}`, `{unknown}`) by role, every other id `{id1}`,
`{id2}`... in first-seen order, `{empty}` for the empty id, formatted dates `{date}`; then the run id `{run}`. `CoreDump` writes dates
`{date:Kind}` and row versions `{rowversion}`. The Web API bodies are re-written with their properties in name order (the all-columns
row comes in the cached metadata's order, which a metadata reload changes), their ISO dates `{date}`, etags `{etag}` and
`versionnumber` `{rowversion}`. Stored rows are written `column=value` without the engine's CLR type (dates `{date}`, Booleans `0`/`1`),
in the order of their masked text, so they read the same on both engines. In `publish.txt` the rule's id in a table name
(`matchcode_{N}`) is `{rule:N}`.

**`codes.txt` has fixed values.** A code is a hash of the values, so its rows (marked `firstname` = `crg-dup-codes`, deleted before
and after) have fixed values; their `parentcustomerid` names an account with a fixed id and their `ownerid` a user with a fixed id
(inserted like `SecurityTestHelper.CreateUserAsync`, with read on contact), both created once per database. The conditions of the
rules created with `operatorparam` or several conditions (`lastname first 3`, `telephone1 last 4`, `lastname + telephone1`) get fixed
ids distinct across the test, `d0d0d0d0-0000-4000-8000-0000000c{rule:D2}{position:D2}` (rules 1 to 3): the conditions join a code in
`duplicateruleconditionid` order, so random ids would change the two-condition rule's codes from run to run (the ids of one rule differ
only in their last bytes, so they sort the same way on both engines). A rule left by an earlier run that holds one of these ids is
deleted at the start of the test. The rows `full`, `variant` and `blank` are created before each batch
of rules is published (`… before`: the code is the publish job's) and again after it (`… after`: the code is the Create's, deleted after
the batch). The rules are published in batches of at most `MaxPublishedPerBaseTable` (5), unpublished between batches.

`normalize.txt` builds its Local date from the UTC instant (`ToLocalTime()` of 23:30 UTC), so the file is the same in every time
zone. Its owner lookup is a lookup with the targets `systemuser` and `team`: the SDK's `AttributeType` has no public setter, so the
column cannot be typed Owner through public members (as a multi-target lookup it takes the same branch of `Normalize`).

## What today's code shows (recorded as it is)

- **No path difference.** For every message and case the service, pipeline and boundary paths give the same answer, fault and request
  after the call (`answers.txt` differs between paths only in the job name each path is given; `faults.txt` and `values.txt` line by
  line).
- **Publish with a matching table without `IsDuplicateDetectionEnabled`** cannot be asked: today the rule's Create already refuses
  `matchingentityname` = `account` while `account` has the flag off. The case's line is that refusal, marked `(arrangement)`, with no
  `|jobs=`.
- **`MatchingEntityName` `"Contact"` and a `BusinessEntity` named `"Contact"`** are refused with 400 "The entity with a name =
  'Contact' was not found in the MetadataCache." (the names are case-sensitive).
- **Steps on the duplicate messages** cannot be registered today: the message catalog has no `sdkmessage` row for `RetrieveDuplicates`
  or `BulkDetectDuplicates`, so the step's Create answers 404 `sdkmessage With Id = … Does Not Exist`; `steps.txt` records the two
  refusals and `dumps: 0`. A later change that registers these messages changes this file, which is then a recorded difference.
- **A `Money[]` condition value** in a bulk detection query is refused at enqueue by the SDK serializer of the job data
  (`ArgumentException` "Invalid name character in 'Money[]'…"): `jobs.txt` records that fault line instead of a job.
- **A FetchExpression with a one-to-many link** repeats its parent row; the job examines it once (one `duplicaterecord`).
- **`UnMaskedData` true** is refused with 400 on every path; **server values** are refused on the boundary path for all four messages
  (`InvalidOperationException`, "Server values are written on a Create only").
- A bare `Guid` on `parentcustomerid` (Customer) is 400; on the single-target `transactioncurrencyid` it is coded as a reference to
  `transactioncurrency` and matches. An `EntityReference` without `LogicalName` matches nothing (no fault).

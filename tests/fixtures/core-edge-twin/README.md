# Core edge twin pins (S.2i2b)

What the organization service's SDK edge answers today for the messages it answers outside the pipeline, what its write and read
checks answer and leave in the caller's entity, and the `data` a duplicate detection job is queued with, written once from the code
before the SDK twins these paths call move into the edge, into the asynchronous serializer or to the tests, and compared on every later
run. These files are **twin pins**: they hold what our own members answer for a fixed corpus. They are not goldens of a stored or wire
format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `edge-messages.txt` | `CoreEdgeTwinTests.Edge_messages_are_todays` (`tests/Xrmd.Integration.Tests/`) | on an organization of its own with the tables below, the rows `ce shared` (shared with the second user), `ce unshared` and `ce parent` of `ce_item`, the app module `ce_app`, the web resource `ce_/page.js` and the import of the managed test solution `s2g2managed` 1.0.0.0 under a fixed import job id: the outcome of each request through `OrganizationService.ExecuteAsync(OrganizationRequest)` as the administrator and, for RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess, RetrieveUserPrivileges and WhoAmI, as the user `crg user` of the core response goldens' scenarios: the two access reads (each row, a missing `Target`, a missing `Principal`, an unknown row and table, another casing), RetrieveUserPrivileges (each user, an unknown id, no or an empty `UserId`), SetAutoNumberSeed, GetAutoNumberSeed and GetNextAutoNumberValue (the autonumber column `ce_code`, a column without a format, an unknown table and column, values of other types, missing parameters, another casing), LocalTimeFromUtcTime and UtcTimeFromLocalTime (codes 85, 4 and 9999, a `DateTime` of each kind, missing parameters and parameters of another type), RetrieveAppComponents, InitializeFrom (`ce_item` to `ce_child` with each `TargetFieldType`, missing parameters, unknown tables and rows, a pair without a map), RetrieveUnpublished, RetrieveEnvironmentVariableSecretValue, WhoAmI and RetrieveFormattedImportJobResults (no, an empty, an unknown and a string `ImportJobId`, and the import job of the test) |
| `edge-writes.txt` | `CoreEdgeTwinTests.Edge_write_checks_are_todays` (`tests/Xrmd.Integration.Tests/`) | on an organization of its own with the tables below, the rows `ce target` and `ce read` of `ce_item` and a row of `ce_elastic` in partition `p1`: each entity of the pin (valid, an unknown table, a null table name, an attribute the table lacks, a value of the wrong type, a value for the calculated column `ce_total` with and without a value of the wrong type, a key of the standard table, a key of the elastic table with and without a `partitionid` value that differs, a `partitionid` value on the elastic table) through `CreateAsync(Entity)`, `UpdateAsync(Entity)` and `ExecuteAsync` of Create, Update, Upsert, CreateMultiple and UpdateMultiple: the outcome, then the caller's entity after the call, also after a fault; then the reads `RetrieveAsync(string, Guid, ColumnSet)`, `RetrieveMultipleAsync(QueryBase)` and `ExecuteAsync` of Retrieve and RetrieveMultiple, with each `UnMaskedData` value (`true`, `"true"`, `" TRUE "`, `false`, `"x"`, `1`, null, absent, and the name in another casing) and each query (a `QueryExpression`, one of an unknown table, one with an unknown column, a `QueryByAttribute`, one with more values than attributes, a `FetchExpression`, one of malformed XML); last a `systemuser` created through `CreateAsync(Entity)`, its entity after the call, its `usersettings.owneridtype` and whether its `queueid` is set, read with SQL |
| `job-query-data.txt` | `CoreEdgeTwinTests.Job_query_data_is_todays` (`tests/Xrmd.Integration.Tests/`) | on an organization of its own with the tables below, duplicate detection on for the organization and for `ce_item` and a published rule on `ce_name`: BulkDetectDuplicates through `OrganizationService.ExecuteAsync(OrganizationRequest)` with two `QueryExpression`s, a `QueryByAttribute`, a `FetchExpression` and two `QueryExpression`s with a condition value of a type outside the model set (a `float`, a `short`), then through the Web API action `BulkDetectDuplicates` with a `QueryExpression` and a `FetchExpression`: the `data` of each job's `asyncoperation` row, read with SQL, or the fault |

The tables, created through the organization service under the publisher `cepublisher` (prefix `ce`): `ce_item` (user-owned:
`ce_name`, the autonumber `ce_code` with the format `CE-{SEQNUM:4}`, `ce_plain`, the money `ce_amount`, the whole number `ce_quantity`
and the calculated money `ce_total` = amount × quantity, from `tests/fixtures/calculated/arithmetic-money.xaml`), `ce_child` (with the
lookup `ce_itemid` to `ce_item`) and the elastic `ce_elastic`.

Every value is printed with its kind (the CLR type name of a value, the response's type) and its invariant text; an exception as its
type, error code, HTTP status and text.

## How each test reaches the code

- Each test runs on an organization on a database of its own (`XrmdFixture.WithOwnDatabase`, through `CoreScenarioKit`), so every
  row is a seeded one or one the test writes. The seed has no elastic table and no app module: the tests create `ce_elastic` and
  `ce_app`.
- Every member is reached through its public entry point (`OrganizationService`, the Web API action), with signatures S.2i2b does
  not change, so the tests compile and read the same before and after the ports.

## Normalisation

Ids are named by role (`{user}`, `{businessunit}`, `{organization}`, `{ce:...}` for the rows and ids the test names, `{unknown}` for an
id of no row, `{empty}`) or numbered `{id1}`, `{id2}`... in first-seen order; dates after 2023 are `{date:Kind}`, formatted dates
`{date}`, row versions `{rowversion}`, custom object type codes `{otc}`. A privilege name in a text is written `{privilege}`. The list of
a RetrieveUserPrivileges answer is written as its count and the SHA-256 of its entries, one line each, ordered; the workbook of
RetrieveFormattedImportJobResults as its length and the SHA-256 of its text with each time of the import log (`HH:mm:ss.ff`) written
`{time}`. The time zone cases with a `DateTime` of kind `Local` give the same instant (LocalTimeFromUtcTime) or the same wall clock
(UtcTimeFromLocalTime) as the other kinds, so the answers do not depend on the machine's zone. Every list is ordered by an ordinal key
in C#, so the same files pass on SQL Server and on PostgreSQL.

## Facts found while pinning

- The organization service's `factory` and the access messages' `factory` are the one `IDbConnectionFactory` registration of the
  host.
- The SDK view of a table (`GetEntity`) is the table's model definition written out (`SdkMetadataBridge.ToSdk`), with its
  `ObjectTypeCode`; it is null exactly when `GetTable` is null.
- The `UnMaskedData` values `true`, `"true"` and `" TRUE "` are refused; `false`, `"x"`, `1`, null, an absent parameter and the
  parameter named in another casing are accepted.
- A `QueryByAttribute` with more values than attributes is answered as the one with its first value.
- A value for the calculated column is removed from the caller's entity when the write's checks pass; a check that fails on another
  value leaves it.
- A write by key on the elastic table gets the key's id in the caller's entity, also when a later check fails.
- The Web API action `BulkDetectDuplicates` takes a `QueryExpression` with its `EntityName` only.

## Rules

A missing file is written once and its test fails ("golden file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

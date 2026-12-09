# Web API metadata read golden dumps (S.2f6a)

What `tests/Xrmd.Integration.Tests/WebApiMetadataProbeTests.cs` saw of the Web API's and MCP's reads of table and column
metadata: the CSDL of `$metadata`, the JSON reader and writer of records per column kind, the navigation names that depend
on relationships, the hidden columns and party lists on every query path, the file, image, `$ref`, delta and elastic
routes, and the operations that resolve a table by name. They were captured on the code before these reads move from the
SDK metadata classes to the model (plan S.2f6a, Task 1; items 1 to 5 of the plan's Review Focus). Later tasks keep these
files byte-identical. The same write-if-missing rule applies as in the other golden directories: a missing file is written
once and the test fails, and an existing file is never rewritten. `.gitattributes` turns off line-ending conversion for this
directory.

## Arrangement

`Csdl_is_todays` runs on an organization of its own (`CoreScenarioKit.StartAsync(fx, ownDatabase: true)`), which the kit
disposes; every other test runs on the shared organization (`ownDatabase: false`). All requests are sent as the fixture's
administrator (`DevTokenFactory.Create(fx.AdminObjectId, fx.BaseUrl)`), MCP calls through the MCP client of `McpTests`.
The tests use:

- the probe table `new_f6akinds` (user-owned, primary column `new_name`, entity set `new_f6akindss`), made once if missing
  (`WebApiMetadataProbeTests.EnsureKindsTableAsync`) and kept. One column per kind: `new_memo`, `new_int`, `new_bigint`,
  `new_decimal` (precision 2), `new_double`, `new_money`, `new_bool`, `new_date` (date only), `new_when` (user local),
  `new_choice` (local options 1 and 2), `new_choices` (multi-select, options 1 and 2), `new_image`, `new_file`,
  `new_accountid` (lookup to `account`, relationship `new_account_new_f6akinds`), `new_customerid` (Customer: `account`
  and `contact`, relationships `new_f6akinds_customer_account` and `new_f6akinds_customer_contact`) and `new_parentid`
  (self lookup with the schema name `new_ParentId`, relationship `new_f6akinds_parent`). It holds no row but the test's
  own;
- `email` regarding an `account`, with `to` and `cc` parties, a `queue` and its `queueitem` (records, writes, MCP);
- for the delta cases, `new_crgtracked` (`CoreScenarioKit.EnsureTrackedTableAsync`);
- for the elastic cases, `new_ed2cosmos` of [`elastic-message-golden`](../elastic-message-golden/README.md#arrangement)
  (`ElasticEdgeProbeTests.EnsureTablesAsync`, then `ElasticMessageProbeTests.EnsureCosmosTableAsync`);
- for the audit rows, `new_f2audited` of [`audit-read-golden`](../audit-read-golden/README.md#arrangement)
  (`AuditReadProbeTests.EnsureTableAsync`) and its many-to-many relationship `new_f2audited_account`; the organization's
  auditing is switched on for the arrangement of the row (created with `t0`, then updated to `t1`) and restored in a
  `finally`;
- for the custom API output `Entity`, the custom API `xt_F6aOne` registered on `Xrmd.TestPlugins.CustomApiEchoPlugin`
  (the arrangement of `CustomApiWebApiTests`: an input parameter `Ent` of type Entity and an output `EntOut` the plug-in
  echoes).

Fixed ids are `d0d0d0d0-0000-4000-8000-000000f6a{n:D3}` (the `f6a` range, used by no earlier probe): records 1xx, writes
2xx, queries 3xx, routes 4xx, operations 6xx, MCP 7xx; 5xx is kept for the tests of Tasks 2 and 3, apart from the two rows
of the after-change case of `Csdl_is_todays` (501, 502), which live in the own database only.

**Cleanup.** What the class removes itself, before each test and in a `finally`, each step in a `try`/`finally` of its own
and each row by id: the parent links between the test's `new_f6akinds` rows, then those rows; the queue items of the
test's queues and the test's emails, queues, contacts and accounts; the test's `new_crgtracked` rows and their entries in
the deletion log (`meta.deleted_record`); the test's `new_ed2cosmos` rows (by `new_ed2cosmosid`); the test's
`new_f2audited` rows, their many-to-many links and the audit rows they wrote; the `xt_F6aOne` custom API row and its
publisher when the test made it, then the custom API registry is invalidated. Every request body that could make a row
carries a fixed id of the test (the wrong-type MCP `create_record`, the CreateMultiple target of an unknown table, the
nested account of the elastic POST), so a row a later change lets through is removed with the others; the one body that
cannot carry an id, the wrong-type `new_f6akindsid` POST, sets `new_name` to `f6a stray id`, and a row of that name is
deleted by its id. The class never calls
`PluginTestHelper.ClearAsync` or `SolutionImportTests.ClearImportAsync` itself.

What the shared `CoreScenarioKit` clears, as for every test that uses it: its start and its dispose run
`PluginTestHelper.ClearAsync`. It also leaves, to the kit's dispose, the `Xrmd.TestPlugins` plug-in assembly and the `CustomApiEchoPlugin` plug-in type that
`CustomApiTestSolution.CreateAsync` ensures for `xt_F6aOne`. Running the class twice in a row in one database gives the same files and leaves none of
the class's rows.

### Normalisation

Ids are written by role (`kit.Name`, `kit.Normalize`): `{a:row a}`, `{a:account}`, `{a:late row}`… by what they are, every
other id numbered `{idN}` in first-seen order. The base URL is `{base}` (also inside `@odata.context`, `@odata.id`,
`OData-EntityId`, `Location` and next and delta links); a date of 2024 or later `{date}` (fixed dates of the arrangement
are kept); an etag `W/"{etag}"`; `versionnumber` `"{version}"`; a `$deltatoken` `{token}`; the base64 body of `new_image`
in a record `{image}`; `new_image_timestamp` and the `Timestamp=` of an image URL `{timestamp}`.

Each case is written as `--- label`, then the request (`> METHOD path`, the headers that matter, the body or `{N bytes}`),
then the answer (`< status`, the `OData-EntityId`, `Location`, `Preference-Applied`, `x-ms-file-name`, `x-ms-file-size` and
`mimetype` headers when set, and the body as received). A binary body is `{mediaType, N bytes, sha256 HEX}`. Two kinds of
answer are reshaped, and say so in their label:

- an all-columns GET is written with its members sorted by name (`(members by name)`): the order of an all-columns record
  follows the order of the table's columns in the metadata cache, which changes after a reload;
- the first delta page is written with the probe's rows only (`(the probe's rows only)`): `new_crgtracked` is shared.

A stored row read back through the organization service is `CoreDump.ValueText` of the attributes the case names.

## Files

| File | Test | What it holds |
| --- | --- | --- |
| `csdl.txt` | `Csdl_is_todays` | Review Focus 1 to 3. Section `fresh`: every `EntityType` element and every `EntitySet` element of the container in `$metadata` of a fresh organization with `new_f6akinds` made, in document order, each as the server wrote it (a slice of the body). Section `after-change`: the `new_f6akinds` `EntityType` and `EntitySet` after `new_late` (text) and `new_lateaccountid` (lookup to `account`, relationship `new_account_new_f6akinds_late`) were added, the line `other elements changed: …`, then a POST and a GET that use the new column and lookup. |
| `records.txt` | `Records_are_todays` | Review Focus 2 to 4. Sections `row`, `expand`, `collection`, `activity`. |
| `writes.txt` | `Writes_are_todays` | Review Focus 1 and 2. Sections `kinds`, `binds`, `elastic`. |
| `queries.txt` | `Queries_are_todays` | Review Focus 2 and 4. Sections `odata`, `hidden`. |
| `routes.txt` | `Routes_are_todays` | Sections `ref`, `files`, `delta`, `cosmos`, `unknown entity set`. |
| `operations.txt` | `Operations_are_todays` | Review Focus 5. Sections `entity reference parameter`, `entity parameter of CreateMultiple on the elastic table`, `custom API output Entity`, `InitializeFrom`, `operations with an unknown table`, `RetrieveRecordChangeHistory`, `bound actions on an unknown entity set`. |
| `mcp.txt` | `Mcp_answers_are_todays` | Review Focus 4. MCP `query` and `create_record`: per call the arguments, `isError` and the text answered (and the stored row of a create). |

`Metadata_helpers_answer_alike` writes no file: for every table and column of `kit.Store.GetAllTables()` it checks that the
model column's class and the SDK view's class (`SdkMetadataView.SdkView(table, column)`) are a pair of Decision 2's table,
that the `AttributeType` names are equal, and that each helper pair of Decision 2 answers alike on the SDK view and on the
model (`ActivitySchema.IsPartyList`, `IsManagedLookup`, `CustomerColumns.IsCustomer`, `FileColumns.IsStoredCompanion` in
both overloads, `IsUrlCompanion`, `IsAttachmentObjectId`, `TypeMapping.IsPolymorphicLookup`, `SystemAttributes.PrimaryIdName`,
`ElasticTables.IsElastic`, and for every lookup `EntityMetadataExtensions.ReferencingNavigationName` and
`CustomerNavigations` with the store's relationships in each form). A mismatch lists every failing table and column. On
today's code it passes: no pairing of Decision 2 is disproved.

### What each case reads

`csdl.txt`:

- **fresh**: the EDM type each column kind gets (`Edm.String` for text and memo, `Edm.Int32`, `Edm.Int64`, `Edm.Decimal`,
  `Edm.Double`, money as `Edm.Decimal`, `Edm.Boolean`, `Edm.DateTimeOffset` for date only and user local, choices as
  `Edm.Int32`, multi-select as `Edm.String`, the image as `Edm.Binary` with its companions, the file as `Edm.Guid` with
  its name), the `_x_value` property of each lookup, and the
  navigation names that depend on relationships: one per Customer target (`new_customerid_account`,
  `new_customerid_contact`), the schema name of the self lookup (`new_ParentId`), the activity lookups
  (`regardingobjectid_account_email`, `partyid_contact`), the per-target navigations of
  `sdkmessageprocessingstep.eventhandler` (`eventhandler_plugintype`, `eventhandler_serviceendpoint`) and
  `queueitem.objectid`. It separates a builder that reads a kind, a relationship or a navigation name from another source
  by any changed attribute or order. Hidden columns (`audit.changedata`) and party list columns of the activities are
  absent.
  `sdkmessageprocessingstep.eventhandler` (a polymorphic non-Customer lookup with per-target navigations) is pinned in
  `$metadata` only; its arm is also exercised as an annotation and an `$expand` (`queueitem.objectid`, `$expand=objectid_email`)
  and as a bind (`regardingobjectid_account_email@odata.bind`).
- **after-change**: the `new_f6akinds` elements gain the property `new_late`, the property `_new_lateaccountid_value`, the
  navigation `new_lateaccountid` and its binding to `accounts`; the line reads
  `other elements changed: none (180 other elements, same order: True)`. The POST binds the new lookup and sets the new
  column (204); the GET reads both back with `$expand=new_lateaccountid($select=name)`. It separates a snapshot rebuilt at
  the new metadata stamp from a cached one. These two calls are in `csdl.txt` rather than `records.txt` because they run in
  the own database of this test only.

`records.txt`:

- **row**: an image PATCH on row a, then row a (every column set; `new_parentid` names row b, `new_customerid` a contact)
  by an all-columns GET without and with `Prefer: odata.include-annotations="*"` (the formatted values, the
  `associatednavigationproperty` and `lookuplogicalname` of each lookup), then `$select` of each column alone, including
  `_new_accountid_value`, `_new_customerid_value` and `_new_parentid_value`. It separates the writer's arm per kind.
- **expand**: `$expand` of `new_accountid` (200); of each Customer navigation and of both (400, `$expand of the polymorphic
  lookup '…' is not supported yet.`); of `new_ParentId` two levels deep (200); of `new_parentid`, the logical name (400,
  `Could not find a property named 'new_parentid'`). It separates navigation names taken from the schema name from the
  logical name.
- **collection**: `Prefer: odata.maxpagesize=1` on the probe's rows, then the next link.
- **activity**: an `email` by GET; with `$expand=email_activity_parties($select=…)`; an all-columns GET of the email (the
  shape line lists which party list columns are present: none); a `queueitem` with `objectidtypecode`, and its
  `$expand=objectid_email`.

`writes.txt`:

- **kinds** (Review Focus 1): per kind a POST with a valid value (204, the stored value read back) and the same id with a
  value of the wrong JSON type (400, `Cannot convert the literal '…' to the type of property '…' (Type).`, the type being the
  column's `AttributeType`: String, Memo, Integer, BigInt, Decimal, Double, Money, Boolean, DateTime, Picklist, Virtual for
  the multi-select and the image, State, Status, Uniqueidentifier, EntityName for `activitytypecode` of an `email`);
  `new_money_base` in the body (204; the case reads no stored value back); `new_file` in the body, valid or not (400,
  `Property 'new_file' … (Virtual) cannot be written.`, the reader's `_` arm).
- **binds** (Review Focus 2): `new_accountid@odata.bind` as `/accounts(id)`, `accounts(id)` and a full URL (204, read back);
  each Customer navigation (204); the Customer column's own name (400, ambiguous); a Customer navigation bound to the other
  target's set (400); both Customer navigations (400); a lookup bound to a set it does not target (400); `new_ParentId@odata.bind`
  (204) and `new_parentid@odata.bind` (400); `_new_accountid_value` in the body (400, read-only); `new_accountid` without a
  bind (400); an unknown property (400); a bind to an unknown entity set (400); an `email` POST with parties and
  `regardingobjectid_account_email@odata.bind` (204, read back with its parties); a PATCH with parties (204, read back);
  a PATCH of the party list column `to` (400).
- **elastic**: a POST with a nested collection (400, no deep insert on an elastic table) and with a nested record under the
  lookup's name (400); a POST (204); PATCH, GET and DELETE by `(new_ed2cosmosid=…,partitionid='p')` (204, 200, 204);
  `CreateMultiple` with typed `Targets` (200) and a GET of a row it made.

`queries.txt`:

- **odata**: `$select` of a lookup by `_x_value` (200) and by its navigation name (400); `$filter` on a lookup value and on
  a choice; `$orderby` of money and of a lookup (the probe's rows all hold an account, so no null lookup is ordered);
  `$apply` with `groupby` of a choice and `sum` of `new_money`; `$expand` with a nested `$select` (200), with an option
  other than `$select` and `$expand` (400), of a column that is no navigation (400) and of a collection-valued name
  (400); `fetchXml` of `new_f6akinds` with a `link-entity` to `account`.
- **hidden** (Review Focus 4): `$select=changedata` on `audits` (400, no such property); FetchXML naming `changedata` as a
  column, in a condition, in an order and as a link's `from` and `to` (400, the column is not part of the Web API);
  `$select=to` on `emails` (400) and FetchXML naming `to` (400, the parties are read through `email_activity_parties`);
  an all-columns GET of an `audit` row of the probe's `new_f2audited` row (200, without `changedata`).

`routes.txt`:

- **ref**: `$ref` POST and DELETE on the one-to-many `new_account_new_f6akinds` (the row read after each) and on the
  many-to-many `new_f2audited_account` (204 each); on `new_accountid`, a single-valued navigation (400), and DELETE on
  `new_ParentId/$ref` without the record (400).
- **files**: PATCH and `GET new_image/$value` (the 107-byte PNG of the probe); PATCH, `GET new_file/$value` and
  `GET new_file`; a navigation property on the file route by GET, `/$value` and PATCH (400, navigation properties are not
  path segments); a column that is no file (400); DELETE of `new_file` (204).
- **delta**: `Prefer: odata.track-changes` on `new_crgtracked`, a change and a deletion, `$count` with the token (3), the
  delta link.
- **cosmos**: GET of `new_ed2cosmos` by key and partition (200), by key alone (404) and by key with `partitionId` (200).
- **unknown entity set**: GET, GET by key, PATCH, DELETE and `$count` on `nosuchsets` (404, `Resource not found for the
  segment 'nosuchsets'.`).

`operations.txt` (Review Focus 5):

- **entity reference parameter**: `InitializeFileBlocksDownload` with a `Target` of `@odata.type` `email` by `activityid`
  (400, the email has no `new_file`: the table and key were resolved), of an unknown table (400, names `new_nosuch`), with an
  extra property (400) and by `emailid` (400; only `activityid` identifies the email record).
- **entity parameter of CreateMultiple on the elastic table**: typed `Targets` (200), a target of another table (400), of
  an unknown table (400) and without `@odata.type` (400).
- **custom API output Entity**: `xt_F6aOne` with `Ent` a record of `new_f6akinds` (200, `EntOut` with its `@odata.type`
  and key) and of an unknown table (400 at the input: `names the entity type 'new_nosuch', which does not exist.`).
- **InitializeFrom**: from an `account` to `new_f6akinds` and from `new_f6akinds` to `new_f6akinds`
  (`TargetFieldType'All'`, 200), and to an unknown table (400).
- **operations with an unknown table**: `AddToQueue` with a `Target` of an unknown table (400) and with an email (200);
  `AddUserToRecordTeam` with a `Record` of an unknown table (400); `CalculateRollupField` on `new_nosuchs` (404);
  `RetrieveDuplicates` with `MatchingEntityName` unknown (400) and `new_f6akinds` (200), and with a `BusinessEntity` of an
  unknown table (400).
- **RetrieveRecordChangeHistory**: of the probe's `new_f2audited` row (200, its two audit rows as JSON) and of an unknown
  table (400).
- **bound actions on an unknown entity set**: one bound action per actions file (`RetrievePrincipalAccess`,
  `PublishDuplicateRule`, `SendEmail`, `AddToQueue`, `AddUserToRecordTeam`, `AddPrivilegesRole`, `CreateMultiple`,
  `ExecuteWorkflow`, the custom API) on `new_nosuchs` (404, `Resource not found for the segment 'new_nosuchs'.`).

`mcp.txt` (Review Focus 4): `query` with `odata`
`new_f6akindss?$select=…&$expand=new_accountid($select=name)` (the probe's rows with the lookup's annotations); `query`
selecting `to` on `emails` and `changedata` on `audits` (`isError: true`, the Web API's 400 text); `query` with a
`fetchXml` naming `changedata` as a column, filtered on the probe's audited row and ordered by `operation`
(`isError: false`, the two audit rows with `auditid` only); `create_record` on `new_f6akinds` with a bind (the stored row
read back), with a wrong-type value and on an unknown table (`isError: true`).

## Step 1's findings

- **Each case reaches its member.** Each case has a twin, run once in a scratch run and not committed, that names an
  absent column, navigation or table instead (`new_nosuch`, `new_parentid` for `new_ParentId`, `new_nosuchs`, a lookup to a
  table it does not target); every twin's answer differs from the case's.
- **The reader's `_` arm.** On the tables of the shared organization that have an entity set, no column is ManagedProperty,
  Virtual (other than image and multi-select, which have their own arms) or CalendarRules. The one column of an entity set
  found to reach the arm is a file column (`new_file`, `AttributeType` Virtual on the SDK view): `writes.txt`, `new_file:
  valid` and `new_file: wrong type`. ManagedProperty and CalendarRules: none found, no case.
- **A lookup whose first target has no entity set**: none on a fresh organization, and none can be made (every table a
  solution or the metadata API makes gets an entity set, `{logical}s` by default). No case.
- **`$metadata`**: the same bytes on two runs and on SQL Server and PostgreSQL; 312,519 bytes with `new_f6akinds` made
  (92 `EntityType` and 90 `EntitySet` elements in section `fresh` of `csdl.txt`, which is 283,095 bytes). `Csdl_is_todays`, the own-database
  case, takes about 12 s on SQL Server and 6 s on PostgreSQL.
  The `fresh` section is expected to change when the system schema grows, in the plan that grows it; it is otherwise never
  regenerated.
- **Custom API output `Entity`**: `xt_F6aOne` returns an `Entity` of a known table (`new_f6akinds`). One of a table the store
  does not know cannot be built: the Web API refuses the unknown `@odata.type` of the input parameter with 400, so the
  plug-in never runs; the case pins that 400.
- **InitializeFrom**: the case "a lookup without a navigation property is left out" cannot be built: every lookup the probe
  table can hold has a navigation property. The cases pin InitializeFrom between two tables and to an unknown table.
- **Time of the class**: about 19 s of test time on SQL Server (`Csdl_is_todays` 12 s, `Queries_are_todays` 4 s,
  `Writes_are_todays` 1 s, the others under 1 s each) and about 11 s on PostgreSQL.
- **`metadata-read-golden/`**: no case reads `EntityDefinitions` or the organization service's metadata messages. The line
  dropped is a read of `EntityDefinitions?$select=LogicalName` to list the tables behind the entity sets:
  `metadata-read-golden/webapi-entitydefinitions.json` holds it, and `csdl.txt` pins the entity types and sets instead.

## Divergences

Per caller, the outcome on today's code:

- **`$orderby` of a lookup with null values**: SQL Server orders the null values first, PostgreSQL last. The probe's rows
  all hold an account, so the files are the same on both engines.
- **Customer `$expand`**: `$expand` of a Customer navigation answers 400 `$expand of the polymorphic lookup '…' is not
  supported yet.` (see [`docs/queries.md`](../../../docs/manuals/developer/queries.md)).
- **Navigation property as a path segment**: `GET new_f6akindss(id)/new_accountid` (and with `/$value`, and PATCH) answers 400
  `The navigation property '…' is not supported as a path segment by this server: read related records with $expand.`
- **PATCH of a party list column**: `{"to": …}` on an `email` answers 400 `'to' is a navigation property: set it with :
  "/<entityset>(<id>)".` (the bind name is empty in the text).
- **Date-only columns** are `Edm.DateTimeOffset` in `$metadata` (see `docs/known-issues.md`, date-only columns returned
  with a time).

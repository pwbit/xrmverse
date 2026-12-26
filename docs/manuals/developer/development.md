# Development

[← Developer manual](README.md)

## Dev container

The repository has a dev container in `.devcontainer/`. It has the .NET 10 SDK, Node 22, pnpm (through corepack) and
Docker. You need nothing else on your machine.

### Open it

- **GitHub Codespaces (first choice).** On GitHub, choose Code, then Codespaces, then create a codespace on the
  branch. Use a machine with 4 cores or more.
- **VS Code.** Install the Dev Containers extension and Docker, open the folder, and run "Dev Containers: Reopen in
  Container".

On the first start, `.devcontainer/post-create.sh` runs once. It follows the CI order and stops at the first error:

1. `corepack enable`
2. `pnpm install --frozen-lockfile` in `ui/` (corepack uses the pnpm version pinned there)
3. `pnpm build` in `ui/`
4. `dotnet restore`
5. `dotnet build --no-restore`

### Tests

`dotnet test` works inside the container. The container lets the `vscode` user open port 80, so the acceptance tests
that start Kestrel on port 80 can run too. They run `server init --accept-sql-server-eula`, so run them only if you accept the SQL
Server terms; otherwise use `--filter "Category!=Acceptance"`, as CI and the `devcontainer` workflow do.

The integration tests start SQL Server containers with Testcontainers, which sets `ACCEPT_EULA` for those test
containers. This is under review in issue #60.

### Run the server

The dev container does not set `ACCEPT_EULA`. Accepting the SQL Server terms is your decision.

```bash
cd docker
cp .env.example .env
```

Read the SQL Server terms ([license terms](../administrator/sql-server-editions.md#license-terms-accept_eula)). If you accept them, set
`ACCEPT_EULA=Y` in `docker/.env` yourself. Then start the server:

```bash
docker compose up -d
```

Without `ACCEPT_EULA`, `docker compose up` fails and names the terms. Ports 5000 and 5173 are forwarded.

### Why it is built this way

- **amd64 on every host.** SQL Server has no arm64 image, so the container runs as `linux/amd64`. On Apple Silicon
  this is slower, because it runs under emulation.
- **Docker inside the container.** Some tests reach the test process from other containers through
  `host.docker.internal`. With the host Docker socket, "host" would be your machine, not the dev container.
- **No C# Dev Kit.** C# Dev Kit has a proprietary Microsoft license. The container installs the C# extension
  (`ms-dotnettools.csharp`), ESLint, Docker and EditorConfig. You can install C# Dev Kit yourself under its own
  license.

### CI check

The `devcontainer` workflow builds the dev container and runs `dotnet test` inside it. It runs on pull requests that
touch `.devcontainer/**` and by hand (Actions, then devcontainer, then Run workflow).

## What the `ci` workflow runs

The `ci` workflow is kept small, because Actions minutes are limited:

| Event | Runs |
|---|---|
| Pull request | web admin, build and unit tests, integration tests in 4 parallel shards, vulnerability gate; license gate only when dependencies change |
| Push to `main` | web admin and build and unit tests only (the pull request already ran the integration tests) |
| Every night (02:30 UTC) | everything, when `main` changed in the last 25 hours; the license and vulnerability gates every night |
| By hand (Actions, ci, Run workflow) | everything |

The job `postgres` ("postgres integration tests (n/4)") runs the integration tests on PostgreSQL
(`XRMD_TEST_PROVIDER=postgres`, filter `Category!=Acceptance`, the same tests as on SQL Server) in the same 4 shards, **only** on the
nightly schedule and by hand, never on pull requests or pushes. Run the PostgreSQL tests of the area you change on your own
machine before you open a pull request (see [Tests on PostgreSQL](#tests-on-postgresql)).

- Changes to `docs/`, `site/` or `*.md` files only start no run; the nightly run covers them.
- A new push to a pull request cancels the run of the previous push.
- The web admin is built once per content of `ui/`: its `ui/dist` is cached and reused by the integration shards.
- `eng/test-shard.sh <project> <shard> <count>` prints the test filter of one shard. Classes are spread by their
  measured time in `eng/test-timings/<project>.tsv` (a class not listed there counts its test cases times the average
  time per test case); the last shard takes every test the others do not, so no test is left out.
- Each integration shard prints its seconds per test class at the end of its log (`test-timings: begin` ... `end`).
  When the shards drift apart, save those lines of the four shards and run
  `eng/test-timings.py --merge --serial xrmd --sources tests/Xrmd.Integration.Tests shard*.tsv > eng/test-timings/Xrmd.Integration.Tests.tsv`.
  A class's time includes its fixtures; classes outside the `xrmd` collection run beside it and weigh less.

## Tests on your own machine

```bash
dotnet test      # integration tests use Testcontainers (the Docker daemon is required)
dotnet test --filter "Category!=Acceptance"   # excludes the acceptance tests
```

The acceptance tests (`[Trait("Category", "Acceptance")]`) never run in CI. Two classes, `SolutionAcceptanceTests` (Kestrel's
request body limits) and `WorkflowAuthoringParityTests` (the workflow parity scenarios through the Web API), share
`KestrelHostFixture`, which starts the host on a real Kestrel at `127.0.0.1:80`: they need permission to open port 80 (root, or
`CAP_NET_BIND_SERVICE` / `net.ipv4.ip_unprivileged_port_start=80` on Linux) and the port must be free. The others start
containers or a host of their own (`HostRoutingAcceptanceTests`, `MultiOrgAcceptanceTests`, `SqlEditionAcceptanceTests`,
…). Where that is not possible, exclude them with the filter above.

## SDK-free probe

`tests/Xrmd.Integration.Tests/SdkFree/SdkFreeProbeTests.cs` starts a published host process in `Sdk:Mode` `none`, the process of
an organization on the xrmverse SDK, and runs a fixed tour; the same tour passes on a process in `Sdk:Mode` `standard`, the
process of an organization on the Microsoft SDK. On the xrmverse SDK every step of the tour must pass, and
`Xrmd.Sdk.Adapters` must be the only assembly of the published host that references the Microsoft SDK; a failure names the
failed steps or the assemblies. The shrink-only baselines the probe compared with until S.2i4 are gone. Since each organization
runs in its own process, the probe holds for every organization on the xrmverse SDK of an installation, mixed or not (see
[The SDK chosen per organization](#the-sdk-chosen-per-organization-s2m1)). See
[Organizations on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk).
`SdkFreeExtensionTests` starts the same published host in mode `none` with the asynchronous worker on and accepts webhooks there:
the three authentication types, synchronous and asynchronous steps, images, failed deliveries, the CLI, and the refusals of the
other service endpoint contracts and of a solution that carries a webhook.

The step sections below record each step as it was merged. Those before S.2r1 name the SOAP organization service among the
doors of the time; S.2r1 removed it (see [The SOAP organization service removed](#the-soap-organization-service-removed-s2r1)).
Those before S.2r2 also name the SQL (TDS) endpoint, its tests and its packages; S.2r2 removed it (see
[The SQL (TDS) endpoint removed](#the-sql-tds-endpoint-removed-s2r2)).

### SDK usage rule

`tests/Xrmd.Repository.Tests/SdkUsageTests.cs` fails for each tracked `.cs` file under `src/` outside `src/Xrmd.Sdk.Adapters/`
that uses the `Microsoft.Xrm.Sdk*`, `Microsoft.Crm.Sdk*` or `Microsoft.PowerPlatform.Dataverse*` namespaces, and names the file: a
using directive (also `global`, alias and `static`) or a fully qualified name in code (`Microsoft.Xrm.Sdk.Entity`, also after
`global::`). Comments and string literals do not count (strings hold wire-format names such as the package id or workflow XAML
namespaces). It also checks that files of the adapters do use those namespaces, so the rule cannot pass on a pattern that matches
nothing. There is no baseline: since S.2i4 the rule replaces the per-project counter of S.2b1. The test reads `git ls-files`, so a
new file must be `git add`ed before the test sees it.

### Xrmd.Model

`src/Xrmd.Model` has no references. Its metadata types (namespace `Xrmd.Model.Metadata`: tables, columns, choice sets,
relationships) have names of their own; their property and enum names are the Web API names, because they are the JSON
contract. `[WireType]` holds the Web API type name of a type, as `@odata.type` carries it. For the same input JSON, including
partial JSON with missing keys, empty objects or `null` values, `MetadataJson` writes the same JSON as `MetadataSerializer` of
`Xrmd.Metadata` (the SDK serializer): the defaults of the model types are those of the SDK types. `Privileges` and
`Keys[].AsyncJob.KeyAttributes` are the exception: the SDK serializer cannot read them at all.
`tests/Xrmd.Metadata.Tests/Golden/ModelParityTests.cs` checks this on the raw seed tables, on every variant of the complete
golden files with one key dropped, one object emptied or one value set to `null`, and on new instances of each type.

Golden files in `tests/fixtures/metadata-golden/` pin that JSON: `tables` (the seed tables) and `full` (per type a `full`, an
`.empty` and an `.omitted` file). They are regenerated only from the SDK serializer, never from `MetadataJson`. To regenerate
them, run `XRMD_UPDATE_GOLDEN=1 dotnet test tests/Xrmd.Metadata.Tests --filter FullyQualifiedName~MetadataGoldenTests`. That
run deletes the whole `tests/fixtures/metadata-golden/` folder, writes every file again, and then fails on purpose, so that the
files are reviewed before they are committed. A change of a golden file is a change of the JSON contract: review it.

`SdkMetadataBridge` (`src/Xrmd.Sdk.Adapters/Metadata/` since S.2i3c5) converts between the SDK types and the model by a JSON round trip. It is the SDK edge
that the server uses while the SDK is still in the process; a table with `Privileges` or `Keys[].AsyncJob` cannot be converted
to the SDK side (stored metadata never has them).

### SDK view of the metadata store

The metadata store (`Xrmd.Metadata`, `IMetadataStore`) holds its tables, columns, choice sets and relationships as model types.
Modules that have not moved to the model yet (Query, Security, Core, Pipeline, Web API, Solutions, Workflows and the rest) still
read the SDK types (`EntityMetadata`, `AttributeMetadata`, `OptionSetMetadata`, `RelationshipMetadataBase`). They get them through
the SDK view: extension methods with the same names in `src/Xrmd.Sdk.Adapters/Metadata/Sdk/SdkMetadataView.cs` (since S.2i3c5), plus SDK twins of the helpers
in `src/Xrmd.Sdk.Adapters/Metadata/Sdk/`. The view converts a model object to its SDK form by `SdkMetadataBridge` (a JSON round trip).

The view is cached per model instance in `SdkViewCache` (a `ConditionalWeakTable`), so the same model gives the same SDK object
for as long as the store holds it; a write replaces the model and so the view. A reverse map from view to model lets a twin find
the model of a view without converting again; for an object that is not a view, the twin converts a fresh copy.

Query (`Xrmd.Query`) is on the model since S.2c: its compilers and translators read `Xrmd.Model.Metadata` types and no longer
touch the SDK metadata types. Its SDK edge is `src/Xrmd.Sdk.Adapters/Query/Sdk/` (since S.2i3c5): the `QueryExpression` reader (SDK query to the model query),
the SDK condition values, the callback interfaces that other modules implement (`IQuerySecurity`, `IHierarchyResolver`; model-typed since S.2d), and SDK twins of the public helpers that other modules still call.

Security (`Xrmd.Security`) is on the model since S.2d: privilege and access evaluation, field security and the system-table rules
read `Xrmd.Model.Metadata` types, and its own types (privileges, access rights, field permissions and so on) live in
`Xrmd.Model.Security`. The query callbacks `IQuerySecurity` and `IHierarchyResolver` are now typed on the model, so the compilers pass
model tables and columns, not SDK views. The SDK twins of the public security helpers sit in `src/Xrmd.Security/Sdk/`
(`SdkSecurityTwins.cs`, `SdkSecurityTypes.cs`) and convert with `ToModel()` before they delegate. Records and messages
(`Entity`, `EntityReference`, `OrganizationRequest`) stay SDK types in the rules and the guard until S.2e.

The model types and converters for records and messages exist since S.2e1; the modules start using them in S.2e2 to S.2e4. `Xrmd.Model.Records` holds the record types (`Record`, `RecordReference`,
`RecordCollection` and their values) and `Xrmd.Model.Messages` holds the request and response types. Primitive values keep their
CLR types; only SDK classes have model counterparts. The converters `Xrmd.Abstractions.Sdk.SdkRecords` and
`Xrmd.Abstractions.Sdk.SdkMessages` convert both ways and the round trip is lossless for records and values, nesting and nulls included (a typed request is not, see below). A value of an SDK
type the converters do not know passes through unchanged, and a typed SDK request (for example `CreateRequest`) becomes the base
`OrganizationRequest`, so that conversion keeps the name and parameters but not the request's CLR type. The golden files under `tests/fixtures/remote-context-golden` capture the remote execution context as
today's code writes it; they are the contract that the own writer of S.2e2 must meet byte for byte. The work is split in four:
S.2e1 is the model and the converters, S.2e2 the pipeline, the SDK plug-in adapter and the own serializer, S.2e3 the Core
operations, and S.2e4 Mail, Elastic, Duplicates and Rollups. S.2e4 is itself split in four, S.2e4a Rollups and the S.2d carry-overs (done), S.2e4b Duplicates (done), S.2e4c Mail, itself split in S.2e4c1 and S.2e4c2 (both done, so S.2e4c is done), and S.2e4d Elastic, itself split in S.2e4d1 and S.2e4d2 (both done, so S.2e4d and S.2e4 are done; see [The elastic row rules on the model](#the-elastic-row-rules-on-the-model-s2e4d1) and [The elastic messages and the bulk fan-out on the model](#the-elastic-messages-and-the-bulk-fan-out-on-the-model-s2e4d2)); Solutions moved to S.2g (see [Rollups and the S.2d carry-overs on the model](#rollups-and-the-s2d-carry-overs-on-the-model-s2e4a), [Duplicates on the model](#duplicates-on-the-model-s2e4b), [Mail row rules on the model](#mail-row-rules-on-the-model-s2e4c1) and [The mail messages, the send job and incoming email on the model](#the-mail-messages-the-send-job-and-incoming-email-on-the-model-s2e4c2)). S.2f is split by subsystem: the audit writes S.2f1 (done; see [Audit writes on the model](#audit-writes-on-the-model-s2f1)), the audit reads S.2f2 (done; see [Audit reads on the model](#audit-reads-on-the-model-s2f2)), the file rows S.2f3 (done; see [File rows on the model](#file-rows-on-the-model-s2f3)), the file messages S.2f4 (done; see [File messages on the model](#file-messages-on-the-model-s2f4)) and S.2f5, itself split in S.2f5a (done; see [The seams that see nothing, one predicate and the test-only twins](#the-seams-that-see-nothing-one-predicate-and-the-test-only-twins-s2f5a)), S.2f5b (done; see [The organization service's elastic edge on the model](#the-organization-services-elastic-edge-on-the-model-s2f5b)) and S.2f5c (done; see [The `CoreSdkBridges` members on the model](#the-coresdkbridges-members-on-the-model-s2f5c)), so S.2f5 is done, then S.2f6, the Web API, itself split by kind of use: S.2f6a (done; see [The Web API's metadata reads on the model](#the-web-apis-metadata-reads-on-the-model-s2f6a)), S.2f6b, itself split in S.2f6b1 (done; see [The organization service's model door and the record JSON on the model](#the-organization-services-model-door-and-the-record-json-on-the-model-s2f6b1)) and S.2f6b2, itself split in S.2f6b2a (done; see [Relations and change pages on the organization service's model door](#relations-and-change-pages-on-the-organization-services-model-door-s2f6b2a)) and S.2f6b2b (done; see [The bulk actions on the organization service's model door](#the-bulk-actions-on-the-organization-services-model-door-s2f6b2b)), so S.2f6b2 and S.2f6b are done, then S.2f6c, itself split in S.2f6c1 (done; see [The record team, role privilege, queue, email and workflow operations on the organization service's model door](#the-record-team-role-privilege-queue-email-and-workflow-operations-on-the-organization-services-model-door-s2f6c1)) to S.2f6c5, all done, so S.2f6c is done (the last part: see [The solution actions of `ActionController` on the organization service's model door, and the file SDK-free](#the-solution-actions-of-actioncontroller-on-the-organization-services-model-door-and-the-file-sdk-free-s2f6c5c)), and S.2f6d, itself split in S.2f6d1 (done; see [the section](#the-metadata-writes-of-metadataoperations-on-the-model-s2f6d1)) and S.2f6d2 (done; see [the section](#metadatacontroller-on-the-model-s2f6d2)), so S.2f6d, S.2f6 and S.2f are done. S.2f7, the TDS endpoint, was dropped: S.2r2 removed the endpoint instead (see [The SQL (TDS) endpoint removed](#the-sql-tds-endpoint-removed-s2r2)). S.2g, solutions, is split in S.2g1 (done; see [the section](#solution-removal-on-the-model-s2g1)) and S.2g2, import and export on the model, itself split in S.2g2a (done; see [the section](#solution-import-and-export-on-the-model-part-one-s2g2a)), S.2g2b (done; see [the section](#solution-import-and-export-on-the-model-part-two-s2g2b)) and S.2g2c (done; see [the section](#solution-import-and-export-on-the-model-part-three-s2g2c)), so S.2g2 and S.2g are done. S.2h1, workflows on the model, is split in S.2h1a (done; see [the section](#calculated-formula-and-rollup-columns-on-the-model-s2h1a)), S.2h1b (done; see [the section](#workflow-authoring-on-the-model-s2h1b)), S.2h1c (done; see [the section](#workflow-rows-store-and-activation-on-the-model-s2h1c)) and S.2h1d (done; see [the section](#the-workflow-engine-hooks-and-background-jobs-on-the-model-s2h1d)), so S.2h1 is done. S.2h2, MCP, Admin and the migration import on the model, is split in S.2h2a (done; see [the section](#mcp-the-web-apis-last-sdk-shims-and-the-hierarchy-security-settings-on-the-model-s2h2a)) and S.2h2b (the migration import, and migration from Dataverse into an organization on the xrmverse SDK), itself split in S.2h2b1 (the record phases, done; see [the section](#the-migration-imports-record-phases-on-the-model-s2h2b1)) and S.2h2b2 (the schema delta, the diff solutions and migration into an organization on the xrmverse SDK, done; see [the section](#the-schema-delta-the-diff-solutions-and-migration-into-an-organization-on-the-xrmverse-sdk-s2h2b2)), so S.2h2b and S.2h2 are done. S.2h3, the CLI and `Xrmd.Schema` on the model, is split in S.2h3a (done; see [the section](#xrmdschema-the-schema-apply-and-the-clis-table-commands-on-the-model-s2h3a)) and S.2h3b, the CLI's `data` and `dev` commands (done; see [the section](#the-clis-data-and-dev-commands-on-the-model-s2h3b)), so S.2h3 and S.2h are done. S.2i, the adapters and zero, is split in S.2i1 (done; see [the section](#metadata-query-and-security-without-the-microsoft-sdk-s2i1)), S.2i2, itself split in S.2i2a and S.2i2b (both done, so S.2i2 is done; see [S.2i2a](#solution-admin-and-host-without-the-microsoft-sdk-s2i2a) and [S.2i2b](#core-down-to-the-organization-services-sdk-edge-s2i2b)), S.2i3, itself split in S.2i3a (done; see [the section](#the-sdk-halves-become-classes-of-their-own-s2i3a)), S.2i3b, itself split in S.2i3b1 (done; see [the section](#the-plug-in-step-host-and-the-request-checks-on-the-model-s2i3b1)), S.2i3b2, itself split in S.2i3b2a (done; see [the section](#the-engines-sdk-edge-and-its-model-files-s2i3b2a)) and S.2i3b2b, itself split in S.2i3b2b1 (done; see [the section](#stage-30-and-the-response-on-the-model-s2i3b2b1)) and S.2i3b2b2 (done; see [the section](#the-run-on-the-model-s2i3b2b2)), so S.2i3b2b and S.2i3b2 are done, and S.2i3b3, itself split in S.2i3b3a (done; see [the section](#the-organization-services-sdk-edge-a-class-of-its-own-s2i3b3a)) and S.2i3b3b (done; see [the section](#the-asynchronous-job-data-and-the-last-sdk-helpers-at-the-edge-s2i3b3b)), so S.2i3b3 and S.2i3b are done, and S.2i3c, itself split in S.2i3c1 to S.2i3c5 (done; see [S.2i3c1](#the-microsoft-sdk-adapters-project-and-the-hosts-sdk-registration-s2i3c1), [S.2i3c2](#the-xrmverse-sdks-own-services-and-an-organization-on-the-xrmverse-sdk-that-starts-s2i3c2), [S.2i3c3](#the-workflows-and-core-sdk-files-in-the-adapters-s2i3c3), [S.2i3c4](#the-pipeline-sdk-files-in-the-adapters-s2i3c4) and [S.2i3c5](#the-last-sdk-files-in-the-adapters-and-their-own-sdk-reference-s2i3c5)), so S.2i3c and S.2i3 are done, and S.2i4 (done; see [the section](#the-final-probe-and-the-xrmverse-sdk-out-of-experimental-s2i4)), so S.2i and S.2 are done.

Queries in messages follow the same pattern (S.2e2a). `Xrmd.Model.Query` now also holds the query definitions, our counterparts of `QueryExpression`, `QueryByAttribute`,
`FetchExpression`, `FilterExpression`, `ConditionExpression`, `LinkEntity`, `OrderExpression` and `PagingInfo` (with their own
names, `RecordQuery`, `AttributeQuery`, `FetchQuery` and so on), and the counterpart of `ColumnSet`, `ColumnSelection`, lives in
`Xrmd.Model.Records`, and `Xrmd.Abstractions.Sdk.SdkQueries` converts them both ways. The converters carry every public settable member
except `ExtensionData` and the five lazy-file members of `ColumnSet` (`HasLazyFileAttribute`, `LazyFileAttributeEntityName`,
`LazyFileAttributeKey`, `LazyFileAttributeValue`, `LazyFileAttributeSizeLimit`), which are not part of the data contract; condition
values convert like record values, and an undefined enum value survives the round trip. `QueryExpressionReader` now reads the model
definitions and produces the same `QueryModel` as before, with the same refusals and fault messages for the known value types (money, choice and record references); the SDK overloads in `src/Xrmd.Sdk.Adapters/Query/Sdk/` (since S.2i3c5) convert and
delegate, with a nesting guard. The remaining S.2e2 work is split in two: S.2e2b writes our own serializers whose output equals the
golden files, and S.2e2c moves the pipeline onto the model and adds the SDK plug-in adapter.

The remote context has its own serializers too (S.2e2b). `Xrmd.Model.Serialization` holds `ContextXml` (the XML of the remote execution context stored for async operations), `QueryXml` (the XML of a query kept in a message) and `ContextJson` (the webhook payload, UTF-8 JSON without a byte-order mark, plus `Trim` for the size rule). They use only the BCL (`System.Xml`, `System.Runtime.Serialization.Json`) and write the same bytes as the SDK serializers did: the golden files and differential tests against the SDK serializer pin this for every context and query the model can carry. The XML reader uses the same settings as before (`DtdProcessing.Prohibit`, no resolver) and never instantiates a type named in the payload; a type outside the model set is reported as unknown.

`AsyncContextSerializer` and `WebhookPayload` keep their signatures and choose per call. Writing: if the model can carry every value of the context (checked on the SDK object, before conversion), the own writer runs, otherwise the private SDK serializer does. Reading: if the own reader recognises the whole payload, the result is converted to the SDK object; otherwise the private SDK reader runs, with the allowlist unchanged, so a type outside it is still refused with `Type '...' is not allowed.`. The fallback is decided only by these two checks, never by catching an exception. A broken payload (not well-formed XML, a DTD, a wrong root, a bad value) throws `SerializationException`, as before; where the XML parser or a value conversion failed, the `XmlException` is the inner exception, and the message text may differ. Nesting is bounded the same way on both sides: the own reader stops at 256 XML levels (its stack guard) and reports the payload as unknown, and the model refuses to carry values nested deeper than that, so over the limit the old SDK serializers are used, with no behaviour change against before. S.2i removes the private SDK fallbacks together with the twins and the bridge; some shapes the writer carries (for example a null value in `FormattedValues`) are still read through the fallback today, and S.2i has to teach the own reader those shapes first.

One behaviour changes on purpose: query payloads that contain an `OptionSetValueCollection`, an `EntityReferenceCollection` or a `Relationship` value could not be read by the old reader (it failed with `SerializationException`); they are readable now.

The pipeline runs on the model since S.2e2c. `StepContext` (`Xrmd.Model.Messages`) is the execution context of a step: the 30
members of the remote context, with a `StepContext` as parent and `OwningExtension` never null, plus the members that only an
in-process plug-in sees (the per-step image collections, the caller's identity details, the environment). `PipelineExecutor.cs`
has no Microsoft SDK namespace (it still names the SDK view type `XrmdPluginExecutionContext`, which it lends to the workflow
hooks, so S.2i touches it too): the stage loop (stages 10, 20 and 40), the transactions, the steps, the real-time workflows and the async
enqueue work on `StepContext`, `Request` and `Record`.

`SdkMirror` (`src/Xrmd.Sdk.Adapters/Abstractions/Sdk/` since S.2i3c5) connects the two sides. Where `SdkRecords` and `SdkMessages` copy, the mirror gives
every SDK object one model twin and writes state into the existing twin at each crossing: `Out` writes a model object into its SDK
twin, `In` the reverse. Object identity and CLR subtypes (typed requests and responses, early-bound entities) therefore survive
any number of crossings. One mirror serves a whole execution chain, nested calls included. Its rules:

- **In before Out.** An `Out` is authoritative: it overwrites any SDK change that was not read back first, an in-place
  `OptionSetValue.Value` included. Every boundary therefore reads the SDK side in before it writes the model out.
- **Identity follows the slot.** Sharing that came from the SDK survives: one SDK value held in several slots (the same
  `OptionSetValue` in two attributes, or in every row of a CreateMultiple) is one model value and stays one SDK object, as long as
  each slot still holds the paired SDK instance. A value the model creates, or places in a slot that did not hold its twin (for
  example in an image), gets a fresh SDK instance, so the model never aliases objects that are separate on the SDK side.
  Responses follow the SDK pipeline, where the response and the steps' `OutputParameters` hold the same objects: the executor
  first places, in each result slot, the instance the steps' collection holds for that key, so the response keeps it. One case
  stays a fresh instance: an immutable value that the core put in a response (an `OptionSetValue`, `Money`, `AliasedValue` or
  `Relationship` result) is a new object in the view of the first post-operation step, and that object is the one the caller
  gets. No step has seen the core's instance, so a plug-in could tell only if the core put the same immutable instance both at the
  top level of a response and inside another result; no core message is known to do that. Keeping the core's instance there would
  mean pairing the steps' collection before any view exists.
- **Weak tables.** The pairs are held in `ConditionalWeakTable`s, so the objects of a finished nested call can be collected while
  the mirror lives.

The SDK plug-in adapter lives in `src/Xrmd.Sdk.Adapters/Pipeline/Sdk/` (since S.2i3c4), together with the other files of the Pipeline that still use the SDK
(the plug-in runner, its organization service and service provider, the tracing service, the assembly loader). Its
`PluginContextAdapter` lends a step an SDK view of its `StepContext` (`XrmdPluginExecutionContext`, up to
`IPluginExecutionContext7`) and reads the view back into the model when the step returns; around each service call of a running
plug-in it reads the view in before the call and writes it out again after. A parent level that came from an async payload is
lent as a real `RemoteExecutionContext`, as before.

`src/Xrmd.Sdk.Adapters/Pipeline/Sdk/PipelineExecutor.Sdk.cs` (since S.2i3c4) is the boundary file; since S.2i3b2b2 no part of `PipelineExecutor` is in it. It
holds the public entry on an `OrganizationRequest`, the extension `PipelineExecutorSdk.ExecuteAsync`, with `CrossOut` (the model
entry's crossing out), and `SdkChainEdge`, the chain's SDK edge, which does the work that still reads the SDK request: the crossing,
the parent's view, `SetState` as an Update, and the requests of the inner and nested runs, which are assembled as SDK requests. The
entries and the run (`PipelineExecutor.Entry.cs`), the run's state (`PipelineExecutor.Run.cs`), the window's writers, stage 30 (core
operations, bulk, upsert, actions, `ExecuteWorkflow`, custom APIs) and the nested and inner runs (`PipelineExecutor.Operation.cs`), the
response (`PipelineExecutor.Response.cs`), the stage-20 checks (`PipelineExecutor.Checks.cs`),
the images the core reads and the post images (`PipelineExecutor.Images.cs`), the real-time workflow trigger
(`PipelineExecutor.Triggers.cs`) and the webhook's model branch (`PipelineExecutor.cs`) are model files that reach the SDK side of the
chain through `IChainEdge` (see [The engine's SDK edge and its model files](#the-engines-sdk-edge-and-its-model-files-s2i3b2a),
[Stage 30 and the response on the model](#stage-30-and-the-response-on-the-model-s2i3b2b1) and
[The run on the model](#the-run-on-the-model-s2i3b2b2)).
What the stage-20 checks write to the request is part of what crosses into the model. At the boundary of stages 20 and 30 the model is written into the SDK request once, the core works on that request, and the
request is read back once.

What stays on the SDK, and the step that moves it:

| Still on the SDK | Moves in |
|---|---|
| The held window of custom actions and APIs (in `Xrmd.Sdk.Adapters/Pipeline/Sdk/` since S.2i3c4) | S.2i |
| The read of the outer SDK request before a lend of an Upsert or bulk level, and its read-back after stage 30 (in `Xrmd.Sdk.Adapters/Pipeline/Sdk/` since S.2i3c4) | S.2i |
| The organization service's SDK edge (`Xrmd.Sdk.Adapters/Core/Sdk/OrganizationService.Sdk.cs` since S.2i3c3: `OrganizationServiceSdk`, the public SDK members and the branches whose collaborators are still SDK, and `SdkOrganizationService`, the synchronous `IOrganizationService`; since S.2i3b3a, a class of its own) | S.2f, S.2i (see [the organization service on the model](#the-organization-service-on-the-model-s2e3c3b2a)) |
| `Xrmd.Core/Solutions` and `SolutionComponentMessages`, which work on `Xrmd.Solution` | S.2g1 (done) for the removal; S.2g2 (done) for the import and export |
| Workflows: the custom activity host (`Xrmd.Sdk.Adapters/Workflows/Custom/` since S.2i3c3) | S.2i (S.2h1 done: the engine, the hooks, authoring, the jobs and the computed columns on the model; S.2i3c3 done: the host is in the adapters) |
| The SDK plug-in adapter (`Xrmd.Sdk.Adapters/Pipeline/` since S.2i3c4: the plug-in sandbox, the SDK chain edge, the SDK webhook sender, the custom API checks and the asynchronous context serializer), and the SDK overloads, which are removed | S.2i (S.2i3c4 done: the adapter is in the adapters) |

Since S.2i3c5 every row is code of `Xrmd.Sdk.Adapters`, the only product project that compiles against the SDK.

The cost of a message is linear in its size:

- The request crosses once at entry (`In`), plus one `Out` and one `In` at the boundary of stages 20 and 30.
- Each step or hook writes its own parameter bags and images when it is lent, and reads the bags back on return. Around each
  service call of a running plug-in, the levels it has lent are read back and written again.
- **Lazy parent lend.** A parent level is lent only when the plug-in first reads `ParentContext`, and then stays lent until the
  view is lent again. A step that never reads its parent converts nothing of it.
- **Linear bulk.** The inner executions of a CreateMultiple or UpdateMultiple do not convert the outer request, so a step on the
  inner message costs the same per target whatever the number of targets.
- The response is returned unconverted unless something observes it: a post-operation step, an async step, a workflow trigger or
  a custom API. When it is observed, it crosses in once, its output parameters cross about twice per post-operation step, and
  it crosses out once at the end.
- **Residual.** In a bulk request, each inner step that reads `ParentContext` converts the whole outer request once, because the
  parent level holds all the targets. A step on the inner message of a large bulk request should not read its parent unless it
  needs to. An inner async step or webhook step of a bulk request also reads the whole registered outer request once, before its payload
  is written. That payload already held the whole parent chain before S.2e2c, so the order of growth does not change.

Async payloads and webhook bodies are written from the model context. The model path (`ContextXml`, `ContextJson`) is taken only
when the model can carry every value and every value has a plain SDK twin: a twin of exactly the SDK type the mirror creates, with no
`ExtensionData`. A context that holds an early-bound entity or a value read with extension data serializes the lent SDK view, as
before, so its bytes do not change. `AsyncOperationQueue.EnqueueAsync` therefore keeps its `SdkMirror` parameter, which the
twin check needs. It is internal: its caller must first read every level of the chain that the core holds, and the executor is
its only caller. The async worker rebuilds the job context with `StepContext.FromRemote` and overrides the same members as before;
it no longer uses the SDK itself: since S.2e3a it sends the core a model `Delete` request (see below). The SDK usage count of
Pipeline is 30.

The interface between the pipeline and the core is on the model since S.2e3a. S.2e3 is split in three: S.2e3a moves
`IPipelineCore` (`src/Xrmd.Pipeline/IPipelineCore.cs`), S.2e3b the CRUD handlers and S.2e3c the other core messages. In S.2e3a no
handler body changes, and every caller sees the same objects, CLR types and in-place changes as before. The response goldens in
`tests/fixtures/core-response-golden/` and the request-mutation probe pin this, and so do the plug-in context goldens of S.2e2c.

- **The interface.** `IPipelineCore` names no SDK type. `ExecuteCoreAsync(Request, CoreCall, CancellationToken)` replaces the three
  SDK overloads. `CoreCall` is a record of the caller, the session, the nested delegate and the columns the server writes on a
  Create. `NestedRequest` takes and returns model messages. `WrittenEntities` takes a `Request`, `LockExistsAsync` and
  `RetrieveImageAsync` take a `RecordReference`, and `RetrieveImageAsync` returns a `Record`. `ExecuteCoreAsync` and
  `ExecuteNonPipelineAsync` return a model `Response`.
- **The core entry adapter (removed in S.2e3c3b1).** `src/Xrmd.Core/Sdk/CoreOperations.Sdk.cs` implements the model members over the SDK handlers of
  `CoreOperations`. It converts with the request's chain mirror, so the handler gets the SDK twin of the request: the same instance
  the caller or the pipeline holds, with its CLR type, its early-bound values and the marks keyed on it. A request with no chain
  mirror gets a new mirror for that call, and both directions of the call use it. Such a caller has no mirror to read a shell
  with, so it gets the response already read in (see the read rule below). S.2e3c3b1 removed the adapter (see [The core's SDK boundary](#the-cores-sdk-boundary-s2e3c3b1)).
- **The SDK extension methods (removed in S.2e3c3b1).** The callers outside the pipeline (Workflows, Solution, Admin, Core.Solutions, the custom API
  authoring, the plug-in organization service and the tests) still hold SDK objects. They call extension methods with the old names
  and SDK signatures, in `src/Xrmd.Pipeline/Sdk/PipelineCoreSdk.cs` (namespace `Xrmd.Pipeline`, so no `using` changes).
  `SdkNestedRequest` is the SDK form of the nested delegate. Each method crosses its arguments into the model with a mirror of the
  call, registers that mirror for the model request, calls the model member and crosses the answer back with the same mirror. The
  request a caller passes is therefore the twin the core works on, and the response it gets is the core's own typed instance (a
  `CreateResponse` stays a `CreateResponse`). `RetrieveImageAsync` names the call's mirror for the image
  (`CoreHandOff.ReadImagesWith`), so the caller gets the core's own `Entity`. `LockExistsAsync` converts only the reference, and
  `WrittenEntities` only the message name and the `Relationship` parameter, because the answer depends on nothing else. S.2e3c3b1
  moved the crossing into `CoreSdkBoundary`, plain static methods the callers name, and removed the extension methods (see
  [The core's SDK boundary](#the-cores-sdk-boundary-s2e3c3b1)).

`SdkMirror` gained a registry and response shells for this:

- **The registry.** `SdkMirror.Register(Request, SdkMirror)` records the chain mirror of a model request, and `SdkMirror.For(Request)`
  returns it, or null. The table is static and weak: an entry lives as long as its request. Registering the same mirror again does
  nothing; registering another mirror for the same request throws `InvalidOperationException`. The pipeline registers its chain
  mirror right after the request crosses into the model.
- **Unread shells.** `mirror.Shell(OrganizationResponse)` pairs a new model `Response`, which carries only the name, with a typed SDK
  response, without reading its results and without counting anything in `SyncCount`. `IsUnread` is true until the twin is read in.
  While a shell is unread, its `Results` are empty and `Out` of it returns the twin unchanged. `In` of the twin fills the shell, and
  from then on it is an ordinary twin.
- **The read rule.** A model read of an unread shell cannot be detected; the shell simply reads as empty. Every model read or write
  of a core response therefore calls `mirror.In(twin)` first. Only a caller that registered the request's mirror gets a shell: when
  the core had to create the mirror, it returns the response already read in. A model write to an unread shell (a result added, the results replaced
  by a non-empty bag, or the name changed) cannot reach the twin, so the next `Out` of the shell throws `InvalidOperationException`
  rather than drop the write.

`CoreHandOff` (`src/Xrmd.Pipeline/PipelineExecutor.Operation.cs` since S.2i3b2b1) is `internal`. Only the core sees it, through
`InternalsVisibleTo Include="Xrmd.Core"` in `Xrmd.Pipeline.csproj`. It held two weak tables (both are gone: the image mirror
in S.2e3c3b1, the held request in S.2f4, when the last bridged message moved to the model; since then `CoreHandOff` holds only test
seams):

- **The held request (removed in S.2f4).** `HoldAtCoreAsync` records the run's model request with the SDK request the pipeline holds, and `ReleaseCore`
  removes the entry (it runs in a `finally`, so no entry outlives a fault). While the entry exists, `TryGetHeld` gives the adapter that
  SDK request: the handler runs on it directly, nothing is converted, and the pipeline reads it back once, as in S.2e2c.
- **The image mirror.** `ReadImagesWith(RecordReference, SdkMirror)` names the mirror into which the adapter converts one image read.
  The key is the reference instance created for that read, so two reads of the same record never collide. The pipeline passes its
  chain mirror, so the record's twin there is the core's own `Entity`.

Two `AsyncLocal` test seams, `ImageRead` and, until S.2f5a, `HandlerRequest`, follow the `AsyncOperationWorker.BeforeAutoDelete`
precedent. In production each costs one null read per call. (`ImageRead` moved to `CoreSdkBoundary` in S.2e3c3b1; since S.2f4 nothing
fired `HandlerRequest`, and S.2f5a removed it.)

The pipeline calls the model members. Stage 30 calls `ExecuteCoreAsync` inside the held window (at this step; S.2e3b removed the
window for the CRUD messages, S.2e3c2b for the messages the core answers on the model, and S.2e3c3a for standard Upsert and bulk)
and takes the SDK twin of the returned shell, which is the core's typed instance. `ResponseToContext` reads it in only when the
response is observed. The nested delegate gets the core's nested request as a model request, runs its SDK twin (the request the core
built, with `CascadeHint` and the other marks), and answers with the model twin of the nested response, so the core gets the filled
typed response back.
`StandardUpsert` locks with a `RecordReference`. The async worker sends a model `Delete` request (`Target` is the `asyncoperation`
reference) with `CoreCall(Caller.Internal, session)`, which has no nested delegate, so no step sees it, as before.

The cost of a message through the core, measured against the code before S.2e3a (`PipelineModelBoundaryTests` pins the counts):

- **Unobserved responses are free.** A response nobody observes stays an unread shell and is never converted. A RetrieveMultiple of
  1,000 rows with no observer converts 21 objects, the same as for 1 row. With one post-operation step it converts 50 objects for
  1 row and 4,046 for 1,000, as before.
- **Images are converted once.** Each pre- or post-image is converted once, into the chain mirror. An Update with a pre-image and
  a post-image converts 23 objects, as before.
- **Core-issued nested requests cost one extra small conversion each.** The adapter reads each nested request in (a small Update or
  Delete with its reference) before the pipeline's own read after the guard. A delete cascade of an email to 100 attachments converts
  806 objects instead of 606, or 2 to 3 more per child. The time stays within noise.
- **The stage-20 SDK image checks cost one conversion each.** The checks on writes of the custom API, plug-in registration, workflow
  and service endpoint tables, and the owner lookup of real-time workflows, read their image through the model member into a mirror
  of their own. Each read converts that one row in once, and the checks get the core's `Entity`. S.2e3c2b moves these
  checks to `Record`: they read the stored image through `RetrieveImageAsync` with no mirror named and convert nothing.
- **Direct SDK callers pay three conversions of the request.** An extension method converts the request in, and the adapter writes
  it out and reads it back, so a caller outside a pipeline pays three times the size of its request. That is what a message pays
  through the pipeline too (one read at entry, one write and one read at the core): an Associate of 5 objects converts 15 there, as
  before. The response crosses back unconverted as the shell's twin. The same holds for the CRUD twins: an extension caller still
  mirrors the typed response out (`mirror.Out`), which this step does not remove, so a CRUD read through an extension method pays
  that conversion of the response on top of the three of the request.
- **Direct SDK image reads convert the image once.** The `RetrieveImageAsync` extension method (used by the workflow store and
  authoring, `ExecuteWorkflow` and the solution importer) converts the target and then the image once, into the call's mirror, and
  returns the core's own `Entity`. Before S.2e3a these reads converted nothing; the cost is one conversion of one row.

What moves next is S.2e3b, below, and then S.2e3c.

### Core CRUD on the model (S.2e3b)

S.2e3b moves the eight CRUD messages of the core (Create, Retrieve, Update, Delete, RetrieveMultiple, Assign, Associate,
Disassociate) and the read path they use onto `Record`. External contracts do not change: the response goldens in
`tests/fixtures/core-response-golden/`, the row goldens in `tests/fixtures/core-row-golden/` (stored rows, activity parties,
audit rows, match codes and fault texts), the parameter goldens in `tests/fixtures/row-parameters-golden/` and the plug-in and
remote context goldens are byte-identical to the code before S.2e3b. The handlers read `TableDefinition` and `ColumnDefinition`
from the metadata store, and match model values (`ChoiceValue`, `MoneyValue`, `RecordReference`, `RecordCollection`, ...). Fault
texts that name a value type keep the SDK name they show today.

- **The moved files.** `EntityRowMapper`, `ActivityParties`, `ActivityPointerSync`, `CurrencyStamp`, `PostRules`,
  `Validation/EntityValidator` and `Query/QueryExecutor` with `ActivityRead`, `NoteBodyRead` and `UserDateFormatRead` name no SDK
  type any more. The handlers are partial files of `CoreOperations`: `CoreOperations.Read.cs`, `.Write.cs` (the shared write
  rules), `.Create.cs`, `.Update.cs`, `.Delete.cs`, `.Associate.cs` and `.Messages.cs` (the dispatch).
- **The model members and their SDK twins.** The members take and return model types. Each public member that other modules call
  keeps an SDK twin with the old name and signature in `src/Xrmd.Core/Sdk/CoreOperations.Records.Sdk.cs`; the twin leaves the
  caller's `Entity` as it did before.

  | Model member | SDK twin |
  |---|---|
  | `RetrieveRecordAsync` | `RetrieveAsync` |
  | `RetrieveRecordsAsync` | `RetrieveMultipleAsync` (the `DataSession` twin, called by tests only, was removed in S.2f5a) |
  | `CreateRecordAsync` | `CreateAsync` |
  | `UpdateRecordAsync` | `UpdateAsync` |
  | `DeleteRecordAsync` | `DeleteAsync` |
  | `AssignRecordAsync` | `AssignAsync` |
  | `AssociateRecordsAsync` | `AssociateAsync` (`associate: false` disassociates; removed in S.2h2b1 with its last caller, the migration's relationships phase) |
  | `QueryExecutor.ExecuteRecordsAsync` | `QueryExecutorSdk.ExecuteAsync` |

- **The bridges.** `src/Xrmd.Core/Sdk/CoreSdkBridges.cs` (internal) is the only place where the moved code reaches the SDK-typed
  helpers of other steps: Security row rules, Mail, Elastic, Duplicates, Rollups, Files and Audit (when this list was written; since then the Security, Rollups, Duplicates, mail row rule, elastic, audit (S.2f1) and file (S.2f3) bridges have gone, and the Mail section is gone; since S.2f5c only `JobQueryData` is left, until S.2i). The guard rule: a bridge first
  runs the helper's own guard (the table name, an elastic table, an image column, a rollup column, an audited table,
  `detectDuplicates`), copied from the helper and commented with its name. If the guard says the helper does nothing, nothing is
  converted. Otherwise the bridge converts the row with a mirror of the call, reads it in before writing it out, calls the helper
  and reads the row back into the same `Record`. A Create, Update, Retrieve or Delete of a plain custom table therefore crosses no
  bridge; `CountCrossings()` was the test seam that proved it, removed in S.2f5a (since S.2f3 no bridge converted a row, so it counted nothing). Each bridge goes away with the step
  that moves its helper (S.2e3c2a for Security, S.2e4a for Rollups, S.2e4b for Duplicates, S.2e4c1 for Mail, S.2e4d1 for Elastic, S.2f1 for the audit writes, S.2f3 for Files).
- **The mark copies.** `CascadeHint` and `AuditActionHint` have model keys (`Mark(Request)`, `IsMarked(Request)`, `Of(Request)`)
  in SDK-free files; their SDK overloads are in `src/Xrmd.Sdk.Adapters/Abstractions/Sdk/RequestHints.Sdk.cs` (in
  `src/Xrmd.Abstractions/Sdk/` until S.2i3c5). The pipeline copies the marks at its crossings: an SDK `AuditActionHint` goes onto the model request after the request crosses in, and a model `CascadeHint` goes onto
  the SDK twin of a core-issued nested request, because the stage-20 guard still reads it there. A query model that a front end
  gives is attached to the model request with `QueryModelHint.Attach` and read with `QueryModelHint.Of`.
- **Typed responses by name.** The handlers return model responses. For these eight messages the adapter pairs the model response
  with `CoreResponses.Typed(name)` (`src/Xrmd.Core/Sdk/CoreResponses.cs`), a new `CreateResponse`, `RetrieveResponse`, ... with the
  response name set, and fills it once. `CoreResponses.IsCrud` tells the adapter which names it applies to. (S.2e3c3b1 moved `CoreResponses` into `CoreSdkBoundary.cs` and removed the adapter.) The caller still gets the
  same CLR type as before.
- **No held window for CRUD.** The model request is current when the pipeline reaches the core. The model bodies do change the Target in
  place (validation strips calculated values, a write by key fills key ids and `partitionid`), and `KeepCallerTarget` copies exactly
  those changes onto the caller's `Entity`, so the SDK request is not written out for stage 30. The pipeline writes the request out and reads it back only for the tables in
  `HoldChecksMayWrite` (the custom API, registration, workflow, service endpoint and mail-secret tables), whose stage-20 checks may
  change it (until S.2e3c2b, which removed it: see Stage 20 on the model). The core no longer holds a plug-in's early-bound `Entity`: it works on the `Record`, and the stored row and the async
  payload are unchanged.

The read path shapes `Record`s, and that moves the cost of a read. A direct SDK caller (the TDS endpoint, MCP, Host and Admin
helpers, the migration verification) would pay one conversion per row, so the row shaper writes through a row sink
(`QueryRow`, `RowSink` and `QueryPage` in `src/Xrmd.Core/Query/QueryRow.cs`) with two implementations: one makes `Record` rows, the
other (in `Sdk/QueryExecutor.Sdk.cs`) makes `Entity` rows directly, building no `Record`. The per-column
logic is the same code for both. The responses of Retrieve and RetrieveMultiple copy their typed rows plainly, as the SDK handler
did before; the mirror, which keeps instance identity, is used only when a caller reads the same instance back (an observed
pipeline: a stage-40 step, a workflow or a plug-in that uses `OutputParameters`). The counts in `PipelineModelBoundaryTests` are:

- An unobserved read converts no row. A RetrieveMultiple of 1,000 rows converts 7 objects, the request, the same as for 1 row.
- An observed read (one post-operation step) converts 33 objects for 1 row and 3,030 for 1,000, at most the 50 and 4,046 of S.2e3a.

Timing is measured by `tests/Xrmd.Integration.Tests/CoreCrudTimingTests.cs` (`Category=Timing`, excluded from the CI test filters; run
it by name). The medians of 10 warm runs, main against this branch in one container, back to back, three rounds:

| Scenario | Round 1 | Round 2 | Round 3 |
|---|---|---|---|
| 2,000 Creates through the pipeline | -0.6% | +3.9% | -6.8% |
| 5,000-row RetrieveMultiple through the Web API | +2.7% | +8.0% | +4.1% |
| 5,000-row `QueryExecutor` SDK twin read | +32.0% | +2.4% | -4.5% |
| Migration import of 2,000 rows | +5.3% | +3.0% | -5.6% |

The budget is +10%. The SDK twin read is over it in one round of three, and the Web API read is within it in all three, so the
step meets the budget. Each caller that reads through the SDK twin stops paying it when its own step moves to the model (S.2f for
the Web API, S.2h for MCP and Host).

The SDK usage count of Core is 55 and that of Abstractions is 8; Pipeline stays 30. S.2e3c1 moves the other core messages, S.2e3c2a the guard and the Security row rules (S.2e3c2b the rest of stage 20, done), and
S.2e3c3b the SDK edge of the core: S.2e3c3b1 removes the core entry adapter and the SDK extension methods and puts the SDK crossing in one
explicit boundary, S.2e3c3b2a moves the organization service onto the model, S.2e3c3b2b the metadata reads.

### The other core messages on the model (S.2e3c1)

S.2e3c is split in three: S.2e3c1 moves the other core messages, S.2e3c2 moves Security (S.2e3c2a the stage-20 guard and the row rules, S.2e3c2b the rest of stage 20 and the
marks), and S.2e3c3b moves the SDK edge of the core (S.2e3c3b1 the entry adapter, the extension methods and their callers, S.2e3c3b2a
the organization service, S.2e3c3b2b `MetadataOperations` and the metadata reads). S.2e3c1 moves the core-owned messages onto `Request`, `Record` and `TableDefinition`. External contracts do not change:
the response goldens (86 files and `mutation.txt`), the row, plug-in context, remote context, metadata and row parameter goldens are
byte-identical to the code before S.2e3c1, and so are the fault texts and the CLR types a caller or a plug-in sees.

| Group | Messages | Model body |
|---|---|---|
| Access and sharing | GrantAccess, ModifyAccess, RevokeAccess, RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess | `CoreOperations.Access.cs`, `AccessMessages` |
| Record teams | AddUserToRecordTeam, RemoveUserFromRecordTeam | `RecordTeams` |
| Role privileges | AddPrivilegesRole, ReplacePrivilegesRole, RemovePrivilegeRole, RetrieveUserPrivileges | `CoreOperations.Roles.cs`, `UserPrivileges` |
| Currency, change tracking | RetrieveExchangeRate, RetrieveEntityChanges | `CurrencyMessages`, `ChangeTracker` |
| Queues | AddToQueue, RemoveFromQueue, RouteTo, AddPrincipalToQueue, PickFromQueue, ReleaseToQueue, RetrieveUserQueues | `QueueMessages` |
| Non-pipeline reads | WhoAmI, RetrieveAppComponents, RetrieveUnpublished, InitializeFrom, RetrieveFormattedImportJobResults, and the refusals of the caller-only and metadata-write messages and of ImportSolution from a plug-in | `CoreOperations.NonPipeline.cs`, `InitializeFrom` |
| Lookups | `WrittenEntities`, `RetrieveImageAsync`, `LockExistsAsync` | `CoreOperations.Messages.cs`, `CoreOperations.NonPipeline.cs` |

- **One model dispatch.** Every core message enters `ExecuteMessageAsync` (pipeline messages) or `ExecuteNonPipelineMessageAsync`
  (non-pipeline messages) in `src/Xrmd.Core/CoreOperations.Messages.cs`. The CRUD switch of S.2e3b is one branch of it. Each moved
  branch first runs today's server-values check and then reads its parameters in the order of the SDK branch it replaces, with the
  same texts (they still name the SDK types, for example "not a EntityReference" or "missing or not a RolePrivilege[]").
  ExecuteWorkflow keeps its `InvalidOperationException`, and an unknown message keeps its `NotSupportedException` text.
- **The bridged messages.** `CoreSdkMessages` (`src/Xrmd.Core/Sdk/CoreSdkMessages.cs`, removed in S.2f5a) held the SDK switches for the messages whose
  bodies belonged to later steps, and the `Enter`/`Leave` logic of the held window. `CoreSdkMessages.Bridged` held 20 names when S.2e3c3b2b2 left it (a test pins the list; S.2e4a removed CalculateRollupField and S.2e4b the four duplicate messages, S.2e4c2 the two mail messages, S.2e4d2 the elastic Upsert and ExecuteCosmosSqlQuery, S.2f2 the five audit messages and S.2f4 the six file messages, so it was empty since S.2f4 and the bridge is gone).
  No message is bridged since S.2f4 (see [File messages on the model](#file-messages-on-the-model-s2f4)); S.2f5a removed
  `CoreSdkMessages` and `CoreHandOff.HandlerRequest`, which no longer fired (see [The seams that see nothing, one predicate and the
  test-only twins](#the-seams-that-see-nothing-one-predicate-and-the-test-only-twins-s2f5a)).
- **Model values.** Values that crossed the mirror as opaque SDK objects have model twins now. `SdkRecords` and `SdkMirror` convert
  them:

  | SDK value | Model value |
  |---|---|
  | `PrincipalAccess`, `PrincipalAccess[]` | `Xrmd.Model.Security.PrincipalAccessValue(RecordReference Principal, AccessMask AccessMask)`, `PrincipalAccessValue[]` |
  | `RolePrivilege`, `RolePrivilege[]` | `PrivilegeGrant`, `PrivilegeGrant[]` |
  | `AccessRights` | `AccessMask` |
  | `AttributeAuditDetail`, `RelationshipAuditDetail`, `ShareAuditDetail`, `RolePrivilegeAuditDetail`, `AuditDetailCollection` | `AttributeAuditEntry`, `RelationshipAuditEntry`, `ShareAuditEntry`, `RolePrivilegeAuditEntry`, `AuditEntryCollection` (`Xrmd.Model.Records`) |

  Arrays convert for the exact array type only, as for `Entity[]`. The mirror pairs these values by instance, like any other value,
  so a plug-in that reads or replaces a `PrincipalAccess` or a `RolePrivilege` sees the same CLR types, values and in-place semantics
  as before. A `RolePrivilege` that goes back into the caller's own instance keeps its `RecordFilterId` and `RecordFilterUniqueName`,
  which the model does not carry. Unlike `SdkRecords`, the mirror does not range-check the privilege depth and keeps a null element,
  so a bad depth or a null privilege still reaches the core and gets today's 400.
- **Async payloads (note for S.2i).** `SdkRemoteContext.ModelCanCarry` and the model writers (`ContextXml`, `ContextJson`) do not
  know these value types: the three access values, nor the five audit twins of S.2f2. A context that holds one is serialized from the
  SDK view, as before, so the `asyncoperation.data` of an async step on GrantAccess or AddPrivilegesRole and the body of a webhook on
  those messages do not change. Before S.2i removes the SDK fallbacks, the own writer and reader must learn `PrincipalAccessValue`,
  `PrivilegeGrant` and `AccessMask`, and `AttributeAuditEntry`, `RelationshipAuditEntry`, `ShareAuditEntry`,
  `RolePrivilegeAuditEntry` and `AuditEntryCollection`, with the bytes the SDK serializer writes today.
- **Typed responses and requests.** `CoreResponses.Typed(name)` covers every moved message (`GrantAccessResponse`,
  `RetrieveUserQueuesResponse`, `WhoAmIResponse`, `InitializeFromResponse`, ...), with the class each SDK branch returned before. The
  queue messages write `queueitem` and `queuemembership` rows through the nested delegate as model `Create`, `Update`, `Delete` and
  `Associate` requests. `CoreResponses.TypedRequest(name)` pairs them with `CreateRequest`, `UpdateRequest`, `DeleteRequest` and
  `AssociateRequest`, so the pipeline, the guard and the plug-ins on those writes get today's request classes.
- **SDK twins.** A public member that another module calls keeps an SDK twin with the old name and signature in `src/Xrmd.Core/Sdk/`:
  `ShareAsync` (the migration `SharingPhase`; removed in S.2h2b1, when the phase moved to `ShareRecordAsync`), `AccessMessages.ExecuteAsync` (the Web API and
  `OrganizationService`), and `RetrieveUserPrivilegesAsync`, `InitializeFromAsync`, `RetrieveAppComponentsAsync`, `WhoAmI` and the
  import job and unpublished helpers that `OrganizationService` calls. Each twin reads the request in through a mirror of the call and
  answers with the typed response. A member that nothing outside the core called lost its SDK form: `CurrencyMessages.ExecuteAsync`,
  `ChangeTracker.ReadRequest` and `QueueMessages.ExecuteAsync` exist on the model only.
- **Security stays on the SDK.** The moved code calls `SecurityGuard` and the Security row rules through their model overloads where
  S.2d made one, and through bridges in `CoreSdkBridges` otherwise (the access checks, the share rows, the record team checks, the role
  grants, and the share and privilege audit rows). As in S.2e3b, a bridge runs the helper's guard first. S.2e3c2a removes these bridges.
  `ChangeTracker` still answers with the SDK `BusinessEntityChanges`, built by a bridge, because it has no model twin yet (until
  S.2f5c).
- **The held window.** The model request is current when the core runs a moved message, so the core no longer uses the held SDK
  request for them. The pipeline still holds a window for the moved messages that go through it, which costs one write and one read
  of the request, as before; the core ignores it. S.2e3c2b removed it for the core's model messages (see below); since S.2f4 it
  remains for custom actions and APIs, XAML actions and `ExecuteWorkflow` only.
- **Images.** `RetrieveImageAsync` reads the image on the model (`ReadImageAsync`). When the pipeline named a mirror for the read
  (`CoreHandOff.ReadImagesWith`, removed in S.2e3c3b1; its test seam is now `CoreSdkBoundary.ImageRead`), the record is written out into that mirror once, so its SDK twin there is the core's own `Entity`
  and an image still costs one conversion.

The SDK usage count of Core is 51 (55 before S.2e3c1): `RecordTeams.cs`, `AccessMessages.cs`, `CurrencyMessages.cs`,
`ChangeTracker.cs`, `QueueMessages.cs` and `InitializeFrom.cs` name no SDK type any more, and the new `CoreOperations.Access.cs`,
`CoreOperations.Roles.cs` and `CoreOperations.NonPipeline.cs` are SDK-free. Abstractions stays 8 and Pipeline 30.

### The guard and the Security rules on the model (S.2e3c2a)

S.2e3c2 is split in two. S.2e3c2a moves the stage-20 guard (`SecurityGuard`) and the Security row rules (`SystemTableRules`,
`CurrencyRules`, `DuplicateRuleRules`, `EnvironmentVariableRules`, `OrganizationSettingRules`, `RollupJobRules`, `AccessTeamRules`
and `SecurityAdministration`) onto `Request`, `Record`, `RecordReference` and `TableDefinition`, runs the guard on the pipeline's
model request and removes the Security bridges of `CoreSdkBridges`. S.2e3c2b moved the rest of stage 20 (see below).
External contracts do not change: the response, row, plug-in context, remote context, metadata and row parameter goldens are
byte-identical to the code before S.2e3c2a, and so are the new guard fault goldens in `tests/fixtures/guard-fault-golden/` (45
scenarios, written on the code before the move by `GuardFaultGoldenTests`: the fault, the request after the call and the rows written,
on SQL Server and PostgreSQL).

- **Model values.** The guard and the rules match model values, as the core does since S.2e3b: `Record`, `RecordReference`,
  `RecordReferenceCollection`, `RelationshipName`, `RecordCollection`, `ChoiceValue`, `MoneyValue`, `PrincipalAccessValue`,
  `PrivilegeGrant`, `AccessMask`, `ParameterBag` and the three model queries (a fetch query is parsed from `FetchQuery.Text`). They
  read `TableDefinition` and `ColumnDefinition` from `IMetadataStore.GetTable`. The model members:

  | Member | Model signature |
  |---|---|
  | `SecurityGuard.AuthorizeAsync` | `(Request, Caller, DataSession, ct) : Task<bool>`, `true` when the guard changed the request |
  | `SecurityGuard.DemandAccessAsync` | `(Caller, RecordReference, AccessMask, DataSession, ct)` |
  | `SecurityGuard.RetrievePrincipalAccessAsync` | `(RecordReference, RecordReference, DataSession, ct) : Task<AccessMask>` |
  | `SecurityGuard.ShareRowsAsync` | `(TableDefinition, …) : Task<IReadOnlyList<(Guid, int, AccessMask)>>` |
  | `SystemTableRules.EnforceAsync` | `(Request, Caller, Guid, SecurityCache, IMetadataStore, DataSession, ct)` |
  | `SystemTableRules.EnforceFieldSharesAsync` | `(Request, …) : Task<bool>`, `true` only when a field share Create passes |
  | `SystemTableRules.DemandValidProcessWrite` | `(string, Record, Caller)` |
  | `CurrencyRules`, `DuplicateRuleRules`, `EnvironmentVariableRules`, `OrganizationSettingRules`, `RollupJobRules` | the same members on `Request` and `Record`; `DuplicateRuleRules.IdOf` matches `RecordReference` or `Guid` |
  | `AccessTeamRules` | `DemandTemplateAsync(…, Record, …)`, `RecordTeamParameters(Request)`, `DemandRecordTeamAsync(…, RecordReference, …)`, `TeamShareMaskAsync(…) : Task<AccessMask?>`, `MarkChecked`, `DemandSameAsChecked` and `DemandTeamShareChecked` on `Request` |
  | `SecurityAdministration` | `TryGetPairs(RecordReference, RecordReferenceCollection, …)`, `AddRoleAsync`, `RemoveRoleAsync`, `AddProfileAsync`, `RemoveProfileAsync` on `RecordReference`, `RoleGrantsAsync(DataSession, Guid, ct) : Task<IReadOnlyList<PrivilegeGrant>>` |

- **SDK twins.** A public member that a caller outside Security still calls with SDK types keeps a twin with the old name and
  signature, in `src/Xrmd.Security/Sdk/SecurityGuard.Sdk.cs` and `src/Xrmd.Security/Sdk/SecurityRules.Sdk.cs` (the classes are
  `partial`). A twin reads its arguments in with a mirror of the call (`new SdkMirror()`), runs the model member and writes back into
  the caller's objects only what the model member changed. Tests count as callers. A member that nothing outside Security calls with
  SDK types lost its SDK form (`RetrievePrincipalAccessAsync`, `ShareRowsAsync`, `EnforceFieldSharesAsync`, `RecordTeamParameters`,
  `DemandRecordTeamAsync`, `TryGetPairs`, `RemoveProfileAsync`, the duplicate rule, environment variable, organization setting and
  rollup job members).

  | SDK twin | Why it stays |
  |---|---|
  | `SecurityGuard.AuthorizeAsync(OrganizationRequest, …)` | Removed in S.2g1: its last callers, the solution uninstall and cascade delete, run the model member (the pipeline's create-only Upsert guards the model request since S.2e3c2b) |
  | `SecurityGuard.AuthorizeAsync(Request, SdkMirror, …)` | The pipeline's crossing form (below) |
  | `SecurityGuard.DemandAccessAsync(Caller, EntityReference, AccessRights, …)` | Removed in S.2h1d: its last caller, `ExecuteWorkflow`, runs the model member (`WorkflowActivation` since S.2h1c, the solution uninstall and cascade delete since S.2g1, `IncomingEmailImporter` today) |
  | `SystemTableRules.EnforceAsync(OrganizationRequest, …)` | Tests (the solution import runs the model member since S.2g2a; the solution cascade delete runs the model member since S.2g1; the `DemandValidProcessWrite` twin was removed in S.2e3c2b: its only caller, the pipeline, runs the model member) |
  | `CurrencyRules.DemandRateInRange(Entity)` | Tests |
  | `AccessTeamRules.MarkChecked(OrganizationRequest, …)`, `CopyMark`, the `RecordTeamTarget(EntityMetadata, …, AccessRights, …)` constructor | The handshake test of `RecordTeamTests`, which marks an SDK request |
  | `SecurityAdministration.AddRoleAsync`, `RemoveRoleAsync`, `RolePrivilegesAsync` (`RolePrivilege`), `FromSdk` | Tests (the migration `SecurityPhase` calls the model members since S.2h2b1, which removed the SDK `AddProfileAsync` with its last caller). `RolePrivilegesAsync` keeps its SDK form because C# cannot overload on the return type; the model member is `RoleGrantsAsync` |

  A twin converts only when the model member could act: `SystemTableRules.EnforceAsync` passes an unknown message
  without converting anything.
- **Texts keep the SDK names.** `src/Xrmd.Security/SdkTypeNames.cs` (internal, SDK-free: the SDK names are string literals) keeps
  today's texts on model values:
  - `SdkTypeNames.Of(Type)` gives the SDK simple name of a model type (`RecordReference` → "EntityReference", `ChoiceValue` →
    "OptionSetValue", `MoneyValue` → "Money", arrays as `X[]`), and any other type its own `Name`: "not a EntityReference" and "got a
    Money" read as before.
  - `SdkTypeNames.Text(object)` prints what the SDK value's `ToString()` printed (the full SDK type name of a converted class, the
    schema name of a relationship).
  - `SdkValue<T>(this Record, string)` reads a column as `Record.GetValue<T>` does, and turns a wrong-typed value's
    `InvalidCastException` into the runtime's text with the SDK type names (`CastText`), as `Entity.GetAttributeValue<T>` threw it.
    That text reaches a plug-in through the sandbox gate (`0x80040216` with the exception's message). Every model read of the guard and
    the rules that replaced a `GetAttributeValue` uses it; `SdkTypeNamesTests` compares it with the SDK read, and
    `SecurityModelTests.Cast_errors_keep_todays_sdk_text` pins it through the pipeline.
- **The crossing before the guard.** `PipelineExecutor.RunAsync` crosses the request into the model (`mirror.In`, the
  `AuditActionHint` copy, `SdkMirror.Register`, the bag pairing) before the guard instead of after it, and runs the guard on the model
  request through `AuthorizeAsync(Request, SdkMirror, …)`. The crossing moves; none is added. The custom API and action validators
  that follow the guard still read the SDK request, so a custom action now crosses before its validators run; the order of the checks
  does not change.
- **The `Out` after a field share Create.** The guard changes the request only for a field share Create
  (`SystemTableRules.ShareRules`: `objectid`, `objecttypecode`, `readaccess`, `updateaccess`). Then the crossing form writes the model
  out once (`mirror.Out`), so the caller's `Entity` holds those values, with a new `objectid` instance, as before, and the validators
  and steps read them. A field share Create refused after the fill is written out too, so the caller's `Target` keeps the filled values
  as before. Nothing is written out for any other request.
- **The record team mark.** `AccessTeamRules.RecordTeamTarget` is `(TableDefinition Table, Guid RecordId, Guid UserId, Guid TemplateId,
  AccessMask Mask, Guid? OwningBusinessUnit)` and replaces the core's `RecordTeams.Target`. `MarkChecked`, `DemandSameAsChecked` and
  `DemandTeamShareChecked` key a weak table on the model request. The guard marks the pipeline's model request, which is the one the
  core gets, so `RecordTeams` finds the mark with no bridge. The SDK `MarkChecked(OrganizationRequest, …)` keeps its own table, and
  `CoreSdkBoundary` (S.2e3c3b1; `PipelineCoreSdk` before) copies a mark from it onto the model request at its crossing (`AccessTeamRules.CopyMark`), as `RunAsync` copies
  `AuditActionHint`.
- **The cascade mark.** `PipelineExecutor.CoreNestedAsync` no longer copies `CascadeHint` onto the SDK twin of a core-issued nested
  request: the guard and `IsCoreCascade` read the mark on the model request. The copy in `CoreOperations.CrudNested` and the SDK
  `CascadeHint` overloads stay, for the SDK callers of the core's boundary (S.2e3c3b1: `CoreSdkBoundary`).
- **The bridges removed.** From `CoreSdkBridges`: `EnforceCurrencyRulesAsync`, `DemandRateInRange`, `DemandAccessTeamTemplateAsync`,
  `ApplyDuplicateRuleColumnsAsync`, `ApplyEnvironmentVariableRowAsync`, `ApplyOrganizationSettingRowAsync`, `SecurityPairs`,
  `AddRoleAsync`, `RemoveRoleAsync`, `AddProfileAsync`, `RemoveProfileAsync`, `DemandAccessAsync`, `RetrievePrincipalAccessAsync`,
  `ShareRowsAsync`, `DemandRecordTeamAsync`, `DemandSameAsChecked`, `TeamShareMaskAsync`, `DemandTeamShareChecked`, `CheckedRequest`,
  `RoleGrantsAsync` and the private `Sdk(RecordTeams.Target)`. The core calls the model members directly. Their bridge tests in
  `CoreSdkBridgeTests` became tests of the model members in `SecurityModelTests`, which also prove that the row rules on a plain table
  cross no bridge. The change tracking answer and the Files bridges stay
  (the share and role privilege audit bridges went in S.2f1, the Rollups bridges in S.2e4a, the Duplicates bridges in S.2e4b, the mail row rule bridges in S.2e4c1, the mail messages left the bridge in S.2e4c2, the elastic bridges went in S.2e4d1 and the file bridges in S.2f3).

The pipeline path converts nothing more: the counts of `PipelineModelBoundaryTests` do not change. The SDK twins convert one small
request (a Delete of one reference, a Create of one target) for the solution uninstall callers, and the
workflow Target for `DemandValidProcessWrite` (until S.2e3c2b, which removed that twin). Three more twin conversions are new on callers that ran the SDK rules
without one before: `SystemTableRules.EnforceAsync(OrganizationRequest, …)` reads in each request of a known message, once per imported
row in `SolutionImporter` and, together with the `AuthorizeAsync` twin, twice per delete in `SolutionCascadeDeleter` (until S.2g1), and the
`DemandAccessAsync` twin reads in one reference for Workflows and incoming mail (until S.2h1d, which removed that twin).

The SDK usage count of Security is 6 (13 before S.2e3c2a): `PrivilegeCatalog` and `SecurityCache` (the SDK-typed metadata hooks),
`Sdk/SdkSecurityTwins.cs`, `Sdk/SdkSecurityTypes.cs`, `Sdk/SecurityRules.Sdk.cs` and `Sdk/SecurityGuard.Sdk.cs`. Core stays 51,
Abstractions 8 and Pipeline 30.

### Stage 20 on the model (S.2e3c2b)

S.2e3c2b moves the rest of stage 20 onto the model request: the custom API authoring, the registration validation, the process
writes, the service endpoint checks and the mail secrets run on `Request`, `Record`, `RecordReference` and `ChoiceValue`, as the
guard has since S.2e3c2a, and the held window of the core's model messages is gone. External contracts do not change: the Web API,
SOAP, webhook and `asyncoperation.data` bytes, the stored rows, the audit rows, the fault codes and texts and the in-place changes to
the caller's request are the same as before. The response, row, plug-in context, remote context, metadata, row parameter and guard
fault goldens are byte-identical, and 33 new goldens in `tests/fixtures/stage20-golden/` (`Stage20GoldenTests`, written on the code
before the step) pin each check's request after, rows, secrets and fault. They cover the custom API, registration, process, service
endpoint and mail scenarios and the real-time workflow owner.

- **Model members.** Every check reads and sets model values. A read that replaced a `GetAttributeValue<T>` uses
  `SdkValue<T>(this Record, string)` (see S.2e3c2a), so a wrong-typed value keeps the `InvalidCastException` text with the SDK type
  names that reaches a plug-in through the sandbox gate. A member that answers `bool` answers true when it changed its Target.

  | Check | Model member |
  |---|---|
  | Custom API authoring | `CustomApiAuthoring.BeforeCreateAsync(Request, Record, DataSession, …) : Task<bool>`, `BeforeUpdateAsync(Record, Record, …) : Task<bool>`, `BeforeDeleteAsync(RecordReference, …) : Task<Guid?>`; its own writes are model requests through `ExecuteCoreAsync` with `CoreCall(Caller.Internal, …)` |
  | Registration validation | `RegistrationValidator.ValidateAsync(string, Record, Record?, DataSession, …) : Task<bool>`, `DemandNotEventHandlerAssociate(Request)` |
  | Process writes | `SystemTableRules.DemandValidProcessWrite(string, Record, Caller)`, the workflow `type` default as `ChoiceValue(1)`, the Workflows hook (below) |
  | Service endpoints | `ServiceEndpointRules.ValidateAsync(Record, Record?, bool, WebhookSecrets, DataSession, …)`, `EndpointProblem(Record, bool)`; `WebhookSecrets.TakeAsync(Record, DataSession, …) : Task<Guid?>` (a non-null answer means the Target changed) |
  | Mail secrets | `PendingMailSecrets.Extract(Record, TableDefinition)`, `Strip(Record, TableDefinition) : bool`, `StripRequest(Request, TableDefinition) : bool`, `Claim(Record)`, `Carry(Record, Record)`, `Carries(Record)` |

  The stored images the checks read, and the owner lookup of real-time workflows, come from `RetrieveImageAsync` with no mirror named
  and convert nothing. `SdkImageAsync` is removed.
- **SDK twins.** The classes are `partial` and their SDK twins are in `src/Xrmd.Pipeline/Sdk/StageChecks.Sdk.cs`. A twin keeps the
  old name and signature, reads its arguments in with a mirror of its own, calls the model member and writes back into the caller's
  objects what the member changed. Twins stay only for callers outside the pipeline:

  | Twin | Callers |
  |---|---|
  | `RegistrationValidator.ValidateAsync(string, Entity, Entity?, …)` | Removed in S.2g2a: its last caller, the solution import, runs the model member |
  | `ServiceEndpointRules.EndpointProblem(Entity, bool)` | `ServiceEndpointRulesTests` |
  | `WebhookSecrets.TakeAsync(Entity, …)` | `UpsertInterleavingTests` (PostgreSQL) |

  The twins only the pipeline called are removed, including the SDK `DemandValidProcessWrite` and the SDK forms of the custom API
  `Before*` members. `CustomApiAuthoring.AfterDeleteAsync` sends model requests and has no twin.
- **Write-back after the checks.** `HoldChecksMayWrite`, which wrote the request out before the checks of its tables and read it back
  after them, is removed. The checks run on `run.Request`; when one answers true, the pipeline writes the model request out once
  (`mirror.Out`), so the caller's Target holds what it held before: the custom API defaults and `sdkmessageid`, the registration
  fills, a workflow's `type` 1, an endpoint's id and `isauthvalueset` without `authvalue`, and the Targets without their mail
  secrets. When a check refuses, the model is written out if the table is one a check writes (the private `StageCheckTables`: the
  custom API and registration tables, `workflow`, `processtrigger`, `serviceendpoint` and the tables with mail secret columns), so a
  refusal after a partial change leaves the caller's Target as before. Nothing is written out for another table, and a check that
  changed nothing crosses nothing, except on a Create or Update of `workflow`, whose Workflows hook is always
  called through its lent view. The write-out keeps the caller's column order: `SdkRecords.Refill` of a `DataCollection` removes the
  keys the model lacks and sets the others in the model's order, so kept columns stay where they were and a new column takes a freed
  slot, as a direct write on the `Entity` did (`Checks_keep_the_caller_column_order` pins it).
- **The Workflows hook behind its lent view.** `IWorkflowPipelineHook` keeps its SDK signatures (S.2h). The pipeline calls
  `ValidateWriteAsync` through a lend of the context (`LentAsync`) with the view's `Target`: the caller's own `Entity`, written from
  the model by the lend and read back on return, as for every other hook. `OnSetStateAsync` and `OnAssignedAsync` take ids and are
  called directly. The lend is new on `workflow` writes only.
- **Mail secrets keyed on the `Record`.** `PendingMailSecrets` keys its pending values on the model Target. The core claims them with
  `PendingMailSecrets.Claim(Record)` in its model Create and Update (`CoreOperations.Messages.cs`); only the pipeline strips, and it
  strips the model request (`StripRequest`) after the other checks of stage 20. `MailSecrets.Take` calls the model `Extract` without
  crossing. The SDK twins `CoreOperations.CreateAsync` and `UpdateAsync` no longer claim. The secrets are carried at the crossing: a
  bulk inner execution's Target is the same `Record` the outer Targets held, and an Upsert's inner Create or Update gets the outer
  Target's values when its request crosses in (`PendingMailSecrets.Carry`), not in `StandardUpsert.Copy`. A write of a mail table
  that carries no secret no longer crosses at all.
- **Marks on the model request.** `InnerExecution.Mark(Request, InnerKind)` and `KindOf(Request)` and
  `StandardUpsert.MarkCreateOnly(Request)` and `IsCreateOnly(Request)` key the model request; `InnerExecution.cs` names no SDK type.
  `RunInnerAsync` passes an `InnerRun(Kind, SecretsFrom)` to a private `ExecuteAsync`, and `RunAsync` marks the model request right
  after the crossing. The SDK form of the create-only mark was removed in S.2e3c3b2a (the organization service marks the model request, see
  [the organization service on the model](#the-organization-service-on-the-model-s2e3c3b2a)). The create-only guard of an Upsert runs
  `AuthorizeAsync(Request, …)` on the model Target after the stage-20 checks and writes that Target out when the guard changed it.
- **`IsCoreMessage`.** `IPipelineCore.IsCoreMessage(string messageName)` is the predicate since S.2f5a: the core answers every
  core message on the model (`CoreOperations`, case-insensitive). `AnswersOnModel` was its second name from S.2e3c2b to S.2f5a
  (true for one not in `CoreSdkMessages.Bridged`, and for every core message since S.2f4).
  `Run.CoreOnModel` is computed once in
  `RunAsync`: it is false for a custom action or API, an Upsert, a bulk message and `ExecuteWorkflow`, whose stage 30 is not the core's
  model dispatch. The checks run first, then the held window opens (one `Out`) only when `CoreOnModel` is false: the window carries
  what the checks wrote, and a message the core answers on the model has no window at all, so the SDK request is no longer written and
  read for it. This was the rule at S.2e3c2b. Since S.2e3c3a, standard Upsert and the bulk messages open no window either
  (`Run.MergeOnModel`), and since S.2f4 no message is bridged, so the window remains for custom actions and APIs, XAML actions and
  `ExecuteWorkflow` only (see the S.2e3c3a section below).
- **Conversions removed.** A message the core answers on the model loses the window's `Out` and `In` of its request. A write of a
  check table loses the `Out` before the checks and the `In` after them; one `Out` remains when a check wrote. Each stage-20 image and
  the real-time owner lookup convert nothing. The counts of `PipelineModelBoundaryTests` do not change.
- **Other changes.** `SecurityGuard.MayChange` is internal and shared with the create-only guard, which runs on the model Target after the
  checks, as the SDK guard read the SDK Target after them before. `Xrmd.Security` gives `InternalsVisibleTo` to `Xrmd.Pipeline` for `SdkValue<T>`.

The SDK usage counts are Core 51, Abstractions 8, Pipeline 25 (30 before S.2e3c2b: `InnerExecution.cs`, `CustomApiAuthoring.cs`,
`RegistrationValidator.cs`, `ServiceEndpointRules.cs`, `WebhookSecrets.cs` and `PendingMailSecrets.cs` name no SDK type any more, and
the twins are the new `Sdk/StageChecks.Sdk.cs`) and Security 6.

The view is transitional. The other modules move to the model in S.2d to S.2h, and S.2i removes the view, the twins and the bridge.

### Standard Upsert and bulk on the model (S.2e3c3a)

S.2e3c3 is split in two. S.2e3c3a (this section) moves stage 30 of standard Upsert and of the bulk messages onto the model, which
S.2e3c2b left on the held window. S.2e3c3b moves the SDK edge of the core and is split in two (see [The core's SDK boundary](#the-cores-sdk-boundary-s2e3c3b1)):
S.2e3c3b1 the core entry adapter and the SDK extension methods (removed, their callers moved), S.2e3c3b2a `OrganizationService`
(done), S.2e3c3b2b `MetadataOperations` and the metadata reads in `CoreSdkMessages.Bridged` (S.2e3c3b2b1, the bodies, and S.2e3c3b2b2, the edge, are done). S.2e3c3a and S.2e3c3b do not depend on each other. External contracts do not
change: the responses (CLR types included), faults (codes, texts and order), stored rows, plug-in contexts, asynchronous payloads and the
in-place changes to the caller's request (column order and shared instances included) are the same as before. The goldens of earlier
steps are byte-identical, and 25 new goldens in `tests/fixtures/merge-golden/` (`MergeGoldenTests`, written on the code before the step)
pin the Upsert, CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple scenarios: the caller's request after the call, the
stage-40 contexts and images, the stored rows, the async operations and the faults.

- **What exists.** The standard-table bulk messages the pipeline runs are `CreateMultiple`, `UpdateMultiple` and `UpsertMultiple`
  (`BulkStage.Handles`). `DeleteMultiple` never reaches the pipeline as a bulk message: on a standard table `OrganizationService`
  refuses it with Dataverse's text, and on an elastic table it runs each target as a single Delete. The elastic Upsert and the elastic
  bulk path moved in S.2e4d2.
- **Model members.** `BulkTargets` and `StandardUpsert` are `partial`; `BulkStage` has no SDK half. The model half is SDK-free: no
  `Microsoft.*` using and no SDK type name, also not in a cref. Every fault text is the text of the SDK member, through private
  helpers that both halves share.

  | Class | Model members |
  |---|---|
  | `BulkTargets` | the constants, `MessageOf`, `IsRepeated`; `RecordTargetList` and `Read(Request)` (the `Record` targets of the four bulk messages, the `RecordReference` targets of DeleteMultiple); `DemandOneTable(RecordTargetList, string?)`; `IdOf(TableDefinition, object?)`; `TargetIds(Request, TableDefinition, Guid[]?)` |
  | `StandardUpsert` | `Applies(string?, TableDefinition?)`; `ExecuteAsync(Record, TableDefinition, IPipelineCore, DataSession, Func<Request, Task<Response>>, bool, ct) : Task<(bool Created, Guid Id)>`; `CarryParameters(Request, Request)`; `MarkCreateOnly(Request)`, `IsCreateOnly(Request)`; the private `Copy`, which copies `LogicalName`, the new `Id`, `RowVersion`, the attributes in source order (without the computed values: `ComputedColumnRules.IsComputed` and `RollupColumns.IsRollupValue` over `TableDefinition.Attributes`) and `KeyAttributes`, and nothing else |
  | `BulkStage` | `Handles(string?)`, `FromPluginMessage(string)`; `Applies(string?, TableDefinition?)`; `ExecuteAsync(Request, TableDefinition, Func<Request, Task<Response>>, ct) : Task<Response?[]>`, the model response of each target in order, null for a repeated UpdateMultiple target that did not run |

- **SDK halves.** One file, `src/Xrmd.Pipeline/Sdk/MergeStages.Sdk.cs`, holds what callers outside the pipeline still call with SDK types:

  | SDK member | Callers |
  |---|---|
  | `BulkTargets.TargetList`, `Read(OrganizationRequest)`, `TableOf`, `DemandOneTable(TargetList, …)`, `TableNameOf`, `IdOf(EntityMetadata, …)`, `DemandDistinctIds`, `Prepare`, `Response` | the organization service's SDK edge (S.2f; it still reads and prepares the elastic bulk request, whose fan-out is on the model since S.2e4d2), and the pipeline's primary entity and bulk response |

  The SDK members that only stage 30 called are removed: `StandardUpsert.ExecuteAsync`, `Applies` and `Copy` on SDK types,
  `BulkStage.ExecuteAsync` and `Applies` on SDK types, and `BulkTargets.TargetIds(OrganizationRequest, …)`. One rule remains for the
  parameters of an inner request, the model `StandardUpsert.CarryParameters(Request, Request)`, shared by the Upsert and bulk.
- **Typed responses.** The pipeline's public entry still returns an `OrganizationResponse` until S.2i, so the response is the typed SDK
  object of today. The Upsert branch builds the `UpsertResponse` (`ResponseName` "Upsert", `RecordCreated`, `Target` as a new
  `EntityReference`) from the `(Created, Id)` of `StandardUpsert.ExecuteAsync`. The bulk branch (`BulkAsync`) builds the response with
  the SDK `BulkTargets.Response` from the SDK twins of the model singles, so an `UpsertMultipleResponse` holds the inner runs' own
  `UpsertResponse` instances. A single without its own SDK twin is a server bug and throws `InvalidOperationException`; it cannot
  happen today, because `RunInnerAsync` always answers with the paired model response or a shell, which pairs. Both are built in
  `PipelineExecutor.Sdk.cs` (by `SdkChainEdge.UpsertResponse` and `SdkChainEdge.BulkResponse` since S.2i3b2b1).
- **Inner requests from twins.** `RunInnerAsync(Request, InnerKind, Run, ct)` pairs (through `IChainEdge.InnerEntry` since
  S.2i3b2b2) the model inner request with today's typed SDK request (`CreateRequest`, `UpdateRequest` or `UpsertRequest`) and fills its `Parameters` by assignment, never by writing a `Record`
  out: each model value takes its existing SDK twin from the chain mirror, and a value without one is written out. The only `Record`
  without a twin is the Upsert's copy. `PairUpsertCopy` gives it a new `Entity` whose attributes and key attributes are, key by key in
  the copy's order, the instances the outer Target's SDK twin holds. That twin holds every key of the copy, because the Target crossed
  in from the caller's request and every change before stage 30 is written out, so a missing twin or key throws
  `InvalidOperationException` (a server bug) instead of a silent written-out value. So an inner step sees the same instances in the
  same order as before, the inner Create's or Update's Target is the caller's own `Entity` for a bulk row, and the inner crossing
  pays the same one `In` as before. The answer is the model twin of the inner response, and the Upsert reads it in only when it is an
  unread shell (the read rule of S.2e3a). The test seam `SdkChainEdge.InnerRequest` (`AsyncLocal`, internal; on `PipelineExecutor`
  until S.2i3b2b2) lets a test see each inner SDK request.
- **No window at the core.** `Run.MergeOnModel` is true when `UpsertTable` or `BulkTable` is set. It joins `CoreOnModel` in
  `StageChecksAsync`, which writes the request out once when a check changed it. `HoldAtCoreAsync` of a merge run neither writes the
  model out nor calls the `CoreHandOff.Held` seam: the SDK request is already current, because the guard, the checks and the create-only guard
  write out what they change. The held window now opens for custom actions and APIs, XAML actions and `ExecuteWorkflow` (S.2h) only
  (it also opened for the bridged messages until S.2f4 moved the last of them). Two reads of the outer SDK request stay until S.2i: the read before a lend of the
  level (`HeldLevels`, `SyncBoundaries`, members of `SdkChainEdge` since S.2i3b2a), and the read-back in `ReleaseCore` after
  stage 30 (`SdkChainEdge.ReleaseLevel` since S.2i3b2b1). The merge level is registered in `SdkChainEdge.AtCore` for them
  (`HeldAtCore`, `OwnsAtCore`; `AtCore` is private to the edge and written by `HoldLevel` since S.2i3b2b1).
  They keep today's semantics for SDK instances the caller shares: an inner step that changes in
  place an `OptionSetValue` held by several rows (or by the caller's Upsert Target and the copy) changes the caller's objects as before,
  the next inner crossing reads it, and the outer stage 40 sees what the inner runs did. A model-authoritative outer level would write
  stale values over the caller's shared instances, so it is not an option without a recorded divergence.
- **Images and ids on the model.** The pre and post image collections of a bulk run take their ids from the model request
  (`BulkTargets.TargetIds(run.Request, run.BulkTable, created)`, with `created` the `Ids` of the SDK response of a CreateMultiple,
  read through `IChainEdge.CreatedIds` since S.2i3b2b1), and
  `Run.UpsertTable` and `Run.BulkTable` are `TableDefinition`s read with `IMetadataStore.GetTable`. `Run.StandardTable` and
  `CommitsPerStage` keep their `EntityMetadata`. A missing Upsert Target keeps its text: "Required parameter 'Target' of request
  'Upsert' is missing or not a Entity." (`SdkTypeNames.Of(typeof(Record))`).
- **Conversions removed.** A merge run loses the window's opening `Out` of its whole request, and an inner request costs what it cost
  before (its Target is assigned, not written, and read in once at the inner crossing). The probes in `MergeGoldenTests` count
  `SyncCount` of one run each on a fresh mirror:

  | Probe | Before | Task 3 | Task 4 |
  |---|---|---|---|
  | Upsert that creates | 18 | 16 (−2, the `Out` of the Upsert request) | 16 |
  | CreateMultiple of 10 | 156 | 156 | 144 (−12, the `Out` of the CreateMultiple request) |
  | UpsertMultiple of 2, one existing | 39 | 35 (−4, the window `Out` of the two inner Upserts) | 31 (−4, the `Out` of the UpsertMultiple request) |

  A bulk run of T targets of size S now pays about 2·T·S (each inner `In` and the closing `In`) instead of 3·T·S. `MergeModelTests`
  asserts these counts and that no merge run fires `CoreHandOff.Held`. The counts of `PipelineModelBoundaryTests` only go down.

The SDK usage counts are Core 51, Abstractions 8, Pipeline 23 (25 before S.2e3c3a: `StandardUpsert.cs` and `BulkStage.cs` name no SDK
type any more, and `BulkTargets.cs` became SDK-free as its SDK half moved into `Sdk/MergeStages.Sdk.cs`, which counts) and Security 6.

### The core's SDK boundary (S.2e3c3b1)

S.2e3c3b is split in two. S.2e3c3b1 (this section) takes the SDK out of the core's entry and puts the crossing in one explicit class.
S.2e3c3b2 moves what is left of the core's SDK edge, in two parts: S.2e3c3b2a (done, see [The organization service on the model](#the-organization-service-on-the-model-s2e3c3b2a))
`OrganizationService`, `RetrieveMultipleModelRequest` and the `StandardUpsert` SDK create-only mark, and S.2e3c3b2b the metadata reads
(the six metadata reads; the bodies moved to the model in S.2e3c3b2b1 and the messages left the bridged list in S.2e3c3b2b2). S.2e3c3b2a builds on S.2e3c3b1. External contracts do not change: the responses (CLR types included), faults, stored rows, plug-in contexts and
the in-place changes to the caller's request and its `Entity` are the same as before; the goldens are byte-identical.

- **The split.** Before, the core's entry adapter (`src/Xrmd.Core/Sdk/CoreOperations.Sdk.cs`) and the `PipelineCoreSdk` extension methods
  together did the crossing, half inside the core. Now the core has no entry adapter and the extension methods are gone. The crossing is
  `CoreSdkBoundary` (`src/Xrmd.Pipeline/Sdk/CoreSdkBoundary.cs`, namespace `Xrmd.Pipeline`), and the pipeline and every SDK caller
  name it. `SdkNestedRequest` (the SDK form of the nested delegate) and `CoreResponses` (the typed SDK response of a model response,
  internal) moved into the same file; `src/Xrmd.Core/Sdk/CoreResponses.cs` is deleted.
- **The core answers on the model only.** `CoreOperations.ExecuteCoreAsync`, `ExecuteNonPipelineAsync` and `RetrieveImageAsync`
  (`CoreOperations.Messages.cs`) are plain calls of the model handlers after the canonical name lookup. They register no mirror, pair
  nothing and write nothing out, so a model caller converts less than before: no registration, no pairing, no write-out. What still
  crosses in the core is the bridge (`CoreSdkMessages`, unchanged: a bridged message crosses with the request's chain mirror, and a
  caller without a mirror still gets the response read in; gone since S.2f4, the class removed in S.2f5a) and the SDK twins that `OrganizationService` and the Web API call
  (`CoreOperations.Records.Sdk.cs`, `AccessMessages.Sdk.cs`; S.2f). The model contract tests
  (`PipelineCoreModelTests.Model_path_*` and the model part of `Nested_request_from_the_core_keeps_the_cascade_mark`) were rewritten
  to this contract; no SDK caller sees a difference.
- **The boundary.** Two layers:

  | Member | What it does |
  |---|---|
  | `internal CoreAsync(core, Request, SdkMirror, CoreCall, ct)` | For a message on the model (`IsCoreMessage`): the nested delegate through `CrudNested` (typed request, SDK cascade mark), the server values read in as model values, the caller's Target kept in step in `finally`, then the model response paired with today's typed SDK response (`CoreResponses.Typed`) in the mirror and either filled with plain copies of the rows of a Retrieve or RetrieveMultiple or written out once. Since S.2f4 every core message is on the model: a name the core does not answer on the model is no core message, and the core refuses it, with nothing paired. `CoreCall.ServerSetValues` holds SDK values here, as `InvocationContext.ServerSetValues` does. The pipeline's stage 30 calls it with its chain mirror |
  | `internal NonPipelineAsync(core, Request, SdkMirror, Caller, DataSession, ct)` | For a message on the model: pair with the typed response and write out once |
  | `internal ImageAsync(core, RecordReference, attributes, DataSession, SdkMirror, ct)` and `ImageRead` | The record from the core, written out into the mirror once, so the step's image and the SDK callers read the core's own `Entity`. `ImageRead` is the test seam `CoreHandOff.ImageRead` was (moved; `ReadImagesWith` and `ImageMirror` are removed) |
  | `public ExecuteCoreAsync(core, OrganizationRequest, Caller, DataSession, SdkNestedRequest?, serverSetValues?, ct)` | New mirror, the request crossed in and registered for the model request (with the access team mark copied), `CoreAsync`, the response crossed back with the same mirror. The request a caller passes is the twin the core works on, and the response is the core's typed instance |
  | `public ExecuteNonPipelineAsync(...)`, `RetrieveImageAsync(...)` | The same, with `NonPipelineAsync` and `ImageAsync`; `RetrieveImageAsync` returns the core's own `Entity` |
  | `public LockExistsAsync(...)`, `WrittenEntities(core, OrganizationRequest)` | Unchanged bodies: only the reference or the message name and the `Relationship` parameter cross |
  | `private ModelResponse(SdkMirror, OrganizationResponse)` | The model twin of a nested response, read by the boundary's nested delegate only (public until S.2f5a) |

  The public members are plain static methods, not extensions: a caller names the boundary, so the SDK crossing is visible at the call.
- **The elastic mark.** Keeping the caller's `Entity` in step needs one fact only the core has: whether the table is elastic. The core
  records it on the model Target before the Create or Update body runs, with `CoreTargetMarks.MarkElastic(Record)`
  (`src/Xrmd.Pipeline/CoreTargetMarks.cs`, SDK-free, a `ConditionalWeakTable` beside the record as `CascadeHint` is beside a request). The
  boundary reads `CoreTargetMarks.IsElastic(Record)` after the call instead of the metadata store: an elastic table or a write by key
  writes the model Target out into the caller's `Entity`, and otherwise the names the core dropped (calculated values) are removed. The
  Assign-by-key rule stays in the boundary unchanged.
- **The query model hint.** The adapter attached the Web API's query model when the RetrieveMultiple's SDK twin was a
  `RetrieveMultipleModelRequest` still on its placeholder. That class is internal to the core, so the check moved next to it:
  `RetrieveMultipleModelRequest.AttachHint(Request)`, called by the core's `ExecuteCoreAsync` for a canonical RetrieveMultiple. The class and `AttachHint`
  were removed in S.2e3c3b2a: the Web API's query is a model request with `QueryModelHint` attached (see
  [the organization service on the model](#the-organization-service-on-the-model-s2e3c3b2a)).
- **The callers.** A caller that only issues a request it builds itself moved to the model; a caller whose request is made of SDK objects
  it holds for other reasons calls the boundary (the converter at its module's edge, until its own step):

  | Caller | After |
  |---|---|
  | `SolutionImporter` (every row write and the registration image, since S.2g2a), `SolutionPromoter` (Delete, Update), `SolutionUninstaller.DeleteSolutionRowAsync`, `ComponentRemover` (Delete), `SolutionCascadeDeleter` (Delete), `ActionMessages` (two Creates, one Update, two Deletes), `ExecuteWorkflowMessage` (the existence image) | Model `Request`, `Record`, `RecordReference` and `new CoreCall(caller, s)` |
  | `ArchiveSchema`, `WorkflowStore`, `WorkflowAuthoring`, `WorkflowActivityServices`, `PluginOrganizationService` | `CoreSdkBoundary.*` with the same arguments |
  | The integration tests | Unchanged: `tests/Xrmd.Integration.Tests/PipelineCoreSdk.cs` is a test-side `internal static class PipelineCoreSdk` with the old extension names, each one line over `CoreSdkBoundary` |

  A model value is the plain twin of the SDK value (`bool`, `string` and `Guid` stay; `EntityReference` becomes `RecordReference` with
  the same logical name and id).
- **Counts and cost.** The boundary runs the adapter's code in the same order with the same mirror, so no message converts more than
  before. The SDK usage count of Core is 48 (from 51: the entry adapter, `CoreResponses` and `SolutionPromoter` left it, the
  boundary file counts in Pipeline) and that of Pipeline stays 23, because the boundary file holds what the extension methods held;
  Workflows is 28 (from 29: `ActionMessages` no longer names the SDK); Admin 20, Solution 20, Abstractions 8 and Security 6 do not change. The budget is the CI integration shards
  within 10% of the nearest comparable green run on `main` (sum and slowest shard).

### The organization service on the model (S.2e3c3b2a)

S.2e3c3b2 is split in two. S.2e3c3b2a (this section) moves the organization service's pipeline edge, S.2e3c3b2b (next) the metadata reads.
External contracts do not change: the responses (the same instances and CLR types), faults (codes, texts and order), stored rows,
plug-in contexts, asynchronous payloads and the in-place changes to the caller's `Entity` and request are the same as before; the
goldens are byte-identical.

- **The split.** `OrganizationService` is a partial class in two parts, so that what is not SDK crosses once and no part both reads
  and writes the SDK by accident (since S.2i3b3a the SDK part is a class of its own, `OrganizationServiceSdk`, with
  `SdkOrganizationService`; see [the section](#the-organization-services-sdk-edge-a-class-of-its-own-s2i3b3a)):

  | Part | Holds |
  |---|---|
  | `src/Xrmd.Core/OrganizationService.cs` (names no SDK type) | the migration lock rules (`LockFreeMessages`, `DemandNotLocked`, `OwnTransactionMessages`), `UnreadableColumnsAsync`, the caller and organization id, the change-set rule for elastic tables, `QueryRequest(QueryModel)` and the run of a model request: `RunAsync(Request, ct)` resolves the caller and runs the request: it takes the change-set session and calls `PipelineExecutor.ExecuteModelAsync` |
  | `src/Xrmd.Core/Sdk/OrganizationService.Sdk.cs` (`: IOrganizationService`) | every public SDK member with its signature; the SDK preparation in its old order (parameter reads and their texts, `ValidateWrite`, `EntityOf`, the rollup, unmasked-data and duplicate-detection rules, the elastic parameters, `BulkTargets.Prepare`, the elastic bulk fan-out); the branches whose collaborators are still SDK (solutions, audit, auto-numbers, metadata writes and reads, time zones, access, WhoAmI, InitializeFrom and others); the shaping of the response on the typed SDK response; and the private `RunAsync(OrganizationRequest, bool createOnly, ct)` |

  The SDK request each branch builds is the one it built before (the caller's own request in the default branch), so the pipeline's
  SDK request and every view's `InputParameters` are the same objects as before. The mirror's read of a request raises no fault (a
  `RolePrivilege` depth is cast by value, not range checked, and a null element stays null; the core refuses them with today's
  400), so the request crosses with no new fault. A request the pipeline refuses (an unknown message) has been read in once, with
  no visible effect.
- **The model entry.** `PipelineExecutor.ExecuteModelAsync(Request, InvocationContext, ct) : Task<Response>`
  (`src/Xrmd.Pipeline/PipelineExecutor.Entry.cs` since S.2i3b2b2, its signature names no SDK type) takes a request that is already a model request. A
  call with a parent context (from a running plug-in or workflow, S.2h1d) needs the chain's mirror (`InvocationContext.Mirror`), else
  `InvalidOperationException`.
  The mirror is the invocation's, else the one registered for the request, else a new one; the SDK request is the request's twin in
  that mirror, or a typed request paired and written out once. The run continues with the crossed request (the private `ExecuteAsync`
  takes it, so it is not read in twice and the marks on it survive). The answer is the model response paired with the typed SDK
  response, or the pipeline's own shell of it. The SDK `ExecuteAsync` is unchanged for its other callers.
- **Responses.** The SDK edge answers with the SDK twin of the model response, never a write-out: an unread shell gives the pipeline's
  own typed response unconverted, and a paired model response is not written over its twin. A response without a twin is a server bug
  (`InvalidOperationException`). The shaping (`(Guid)response.Results["id"]`, `(Entity)response.Results["Entity"]`, the session token)
  stays on that typed response, so a Retrieve or RetrieveMultiple converts no row more than before. Shaping on the model would read
  every row in and write it out again; it moves with the callers that read model records (S.2f).
- **The create-only mark.** `UpsertAsync(target, createOnly, ...)` passes the flag as a parameter, and the SDK `RunAsync` marks the
  crossed model request with `StandardUpsert.MarkCreateOnly(Request)`. The SDK members `MarkCreateOnly(OrganizationRequest)`,
  `IsCreateOnly(OrganizationRequest)` and `CopyCreateOnly` and their table are removed. The elastic refusal in a change set now runs on
  the model request (`RefuseElasticInChangeSet(Request)`, over its `Target` or `Targets`); an elastic bulk message fans out at the edge
  first, so its `Targets` branch is defensive.
- **The Web API's query.** `RetrieveMultipleAsync(QueryModel, ct)` keeps its signature. The SDK-free
  `OrganizationService.QueryRequest(QueryModel)` (internal, so the integration tests build the same request) makes a model
  RetrieveMultiple whose `Query` is a placeholder `RecordQuery` naming the entity (what a plug-in sees) and attaches the query model
  beside it with `QueryModelHint.Attach(Request, QueryModel, RecordQuery)`; the SDK edge registers a mirror for it and runs it. The
  core runs the model query only while `Query` is still that placeholder instance (`QueryModelHint.Of`, a reference check): a plug-in
  that replaces `Query` wins, one that edits the placeholder in place is ignored, as before. `RetrieveMultipleModelRequest` and
  `AttachHint` are removed.
- **Counts and cost.** Each call reads the caller's request in once, as the pipeline did, and writes nothing more out; a Web API
  query writes its placeholder out instead of reading it in. SetState is one read more than before: the edge reads the caller's
  `SetStateRequest` in, and the pipeline then reads its rebuilt Update in, with no visible effect. No response is converted. The SDK
  usage count of Core is 47 (from 48: `RetrieveMultipleModelRequest.cs` left it; `OrganizationService.cs` left it and `Sdk/OrganizationService.Sdk.cs` entered it) and that of
  Pipeline stays 23; Admin 20, Solution 20, Workflows 28, Abstractions 8 and Security 6 do not change. The budget is the CI
  integration shards within 10% of the S.2e3c3b1 run (sum 121:24, slowest shard 37:47). S.2e3c3b2b1 (the bodies of the metadata reads) and S.2e3c3b2b2 (their edge) are done.

### The metadata reads on the model (S.2e3c3b2b1)

S.2e3c3b2b is split in two. S.2e3c3b2b1 (this section) moves the bodies of the metadata reads onto the model, behind
today's SDK edge; S.2e3c3b2b2 (done, [next section](#the-edge-of-the-metadata-reads-s2e3c3b2b2)) moved the edge: metadata twins in the mirror, the six messages leaving
`CoreSdkMessages.Bridged`, the organization service's metadata branches. The edge
needed a route for the nulls described below first. External contracts do not change: the outcome of every kept setting is pinned by
`tests/fixtures/metadata-read-golden/exported-settings-outcomes.txt`.

#### Round trip and the gap kept at the SDK edge: an emptied setting with a constructor default

The probe `Published_metadata_round_trips_through_the_model` compares every stored definition (2778 definitions: tables with and
without attributes, columns, global choices, many-to-many and one-to-many relationships) as the SDK copy a read hands out and as
`SdkMetadataBridge.ToSdk(SdkMetadataBridge.ToModel(copy))`: 0 differences. That count is over stored definitions. The one gap, kept at
the SDK edge (approved by the owner), is below: only the nulls a kept empty element produces on the copy a read hands out, which the
stored-definition comparison does not cover.

A kept empty element makes its property null on the copy a read hands out. `SdkMetadataBridge.ToSdk` writes no null, so for a
property the SDK type's constructor sets, the bridged copy would get that default instead of null: `AttributeType` and
`AttributeTypeName` of 19 column types (every concrete column type except the base `AttributeMetadata`; the 40 lines of the outcome
golden are 19 x 2 plus these two on `FileAttributeMetadata`), `IsValidForCreate` and `IsValidForUpdate` of a file column. The model copy is
right; the edge fix is in the SDK twins: the model body reports the properties a kept empty element made null (and that stay null),
and the twin sets exactly those back to null on the bridged copy. No general "null means null" rule: a stored null comes back as
the constructor default, as it always did. The SDK wrappers of the reads (RetrieveEntity, RetrieveAttribute, RetrieveAllEntities)
carried the same fix: `MetadataReads` reported, for its SDK edge only (an internal overload of `Execute`), what the model body of
`ExportedSettings` reported for each table or column it filled, and the wrapper (`MetadataOperations.ReadSdk`) set exactly those
properties back to null on the bridged copies (`ExportedSettings.RestoreNulls`; `Xrmd.Solution` made its internals visible to
`Xrmd.Core` for this). A model caller of `MetadataReads.Execute` gets the model copies, which hold the
nulls themselves. This gap is closed in S.2e3c3b2b2 (`EmptiedSettings`, below), and the wrapper, `RestoreNulls` and the internals access are gone. **S.2e3c3b2b1 kept RetrieveEntity, RetrieveAttribute and RetrieveAllEntities on the bridged SDK path until S.2e3c3b2b2.**

The six reads have one body, on the model: `MetadataReads.Execute(IMetadataStore, Request)` (`src/Xrmd.Core/MetadataReads.cs`,
SDK-free) answers RetrieveEntity, RetrieveAttribute, RetrieveRelationship, RetrieveOptionSet, RetrieveAllOptionSets and
RetrieveAllEntities with `TableDefinition`, `ColumnDefinition`, `RelationshipDefinition`, `ChoiceSetBase` and their arrays, and reads
`EntityFilters` as the model's `MetadataFilters` (the SDK's values). In S.2e3c3b2b1 `CoreOperations.RetrieveEntity`/`RetrieveAttribute` and
`MetadataOperations.Retrieve` kept their signatures and responses: they built the model request (an SDK filters value cast by value),
ran the model body and converted its results with `SdkMetadataBridge.ToSdkResult` (the arrays keep the SDK element types); S.2e3c3b2b2
removed them.

- **`ExportedSettings` on the model.** One body on `TableDefinition`/`ColumnDefinition` (`Entity`, `Attribute`, `AttributeDefaults`),
  filled on `MetadataJson.Options` with the server-owned steps on their model twins in today's order. A setting is shown when the
  SDK type has the property: the names the SDK type has and the model type lacks are the fixed set `SdkOnlySettings`
  (`ExtensionData`), and the fault text keeps the SDK type name (`BooleanManagedProperty`, `Label`, `Nullable`1`, ...) through a fixed
  map. An empty kept element on a non-nullable property still surfaces as a raw `JsonException` (today's behaviour, pinned by the
  outcome golden). The `JsonException` raised for a malformed kept setting keeps today's type, message and `Path`, but no longer
  carries the reader's " | LineNumber: ... | BytePositionInLine: ..." suffix (that position was an offset into the SDK copy's JSON).
- **`MetadataReads` and `MetadataFilters`.** `MetadataReads` (`src/Xrmd.Core/MetadataReads.cs`) holds the six bodies with today's
  keys, fault texts and check order; `MetadataFilters` (`src/Xrmd.Model/Metadata/Enums.cs`) has the values of the SDK's
  `EntityFilters`.
- **Wrappers and `ToSdkResult`.** The SDK handlers became wrappers over `MetadataReads` (removed in S.2e3c3b2b2).
  `SdkMetadataBridge.ToSdkResult` converts a model result to its SDK twin (`TableDefinition` to `EntityMetadata`, arrays with the exact
  SDK element types); the mirror's metadata twins of S.2e3c3b2b2 call it. The SDK twins of `ExportedSettings` keep every public signature, so
  `MetadataController`, `MetadataOperations`' updates and `MetadataRequestRules` do not change.
- **Counts and cost.** The SDK usage count of Core stays 47 (`MetadataReads.cs` is SDK-free) and that of Solution 20
  (`ExportedSettings.cs` left, `Sdk/ExportedSettings.Sdk.cs` entered); `MetadataFilters` is in `Xrmd.Model`. An SDK copy is now the
  model copy plus one bridge (two more JSON passes per definition) on the Web API `EntityDefinitions`, RetrieveEntity and
  RetrieveAllEntities; RetrieveRelationship and RetrieveOptionSet were one clone and become a clone and a bridge. The budget is the
  CI integration shards within 10% of the nearest comparable green run on `main` (S.2e3c3b2a runs: sum 111:19, slowest 29:26 and sum
  134:15, slowest 36:36). Pull request #387.

### The edge of the metadata reads (S.2e3c3b2b2)

S.2e3c3b2b2 moves the edge of the six metadata reads onto the model: the mirror carries the model metadata values, the six messages
leave `CoreSdkMessages.Bridged`, and the organization service answers them on the model. External contracts do not change: the
responses (the same typed CLR types, `EntityMetadata[]` and `OptionSetMetadataBase[]` included, `ResponseName` canonical), faults
(codes, texts and order), a fresh copy per call, the request unchanged in place; the goldens are byte-identical. Pull request #389.

- **`EmptiedSettings`.** `src/Xrmd.Model/Metadata/EmptiedSettings.cs` (BCL only) is a side channel on the model copy, a
  `ConditionalWeakTable` of the properties a kept empty element made null. `ExportedSettings` marks the copies it hands out (the
  table copy and each column copy, with what stays null after the server-owned steps), and `SdkMetadataBridge.ToSdk` reads the mark
  and sets exactly those properties back to null on the SDK copy (the columns by index, in the order of the one JSON array). The mark
  is not JSON and a clone (`MetadataJson.Clone`, a bridge, a JSON round trip) drops it, so a stored null still comes back as the SDK
  constructor default (no general "null means null" rule). The mark survives where it must: `ExportedSettings` to `MetadataReads`
  (which changes the instance in place) to the response, to the mirror's `Out`, to `ToSdkResult`, to `ToSdk`, and in the SDK twins of
  `ExportedSettings` and `SchemaApplier`. `ExportedSettings.RestoreNulls`, `NulledSettings`, the `out` overloads, the
  `MetadataReads.Execute` overload that reported them and the `InternalsVisibleTo Xrmd.Core` of `Xrmd.Solution` are removed; the
  public signatures stay.
- **The mirror's metadata twins.** `SdkMirror` (`src/Xrmd.Abstractions/Sdk/`) converts the model metadata values (`TableDefinition`,
  `ColumnDefinition`, `RelationshipDefinition`, `ChoiceSetBase` and the arrays of exactly `TableDefinition[]` and `ChoiceSetBase[]`)
  through a hook, `MetadataTwins.Install`, that a module initializer in `SdkMetadataBridge` (`Xrmd.Metadata`) installs.
  `MetadataTwins` is an internal class of its own (visible to `Xrmd.Metadata`) that names no SDK type and holds only BCL statics, so
  the initializer never runs `SdkMirror`'s static constructor and loading `Xrmd.Metadata` does not need the SDK (pinned by tests). The
  by-name fallback also runs that initializer (pinned by a test), so a mirror that meets a metadata value before the assembly has
  loaded still finds the hook. The mirror refuses (`InvalidOperationException`, "no metadata converter is installed") only when the
  assembly is absent or the twins are suspended (the test seam `MetadataTwins.Suspend`); it never builds a twin of its own. A paired
  value gives its paired SDK value as it is (one bridge per value); an SDK metadata value that is paired gives its model, and an
  unpaired one stays its own twin, so the metadata write requests cross unchanged. `EntityFilters` and `MetadataFilters` cross by value.
- **The six off the bridge.** `CoreSdkMessages.Bridged` goes from 26 names to 20: RetrieveEntity, RetrieveAttribute and the four other
  metadata reads leave it. `ExecuteNonPipelineMessageAsync` answers them with `MetadataReads.Execute`, and `CoreResponses.Typed`
  (`CoreSdkBoundary`) types their six responses. RetrieveEntity through the pipeline is no core message and keeps its
  `NotSupportedException`.
- **The organization service.** It resolves the caller first (the 403 of a non-member before any parameter fault) and then runs
  `MetadataReads.Execute`; at the SDK edge a new `SdkMirror` reads the request in, the response is paired with
  `CoreResponses.Typed` and written out once. The cases keep today's matching: the service still matches RetrieveEntity and
  RetrieveAttribute by exact case (another casing still goes to the pipeline) and the four other reads in any casing, and the response
  is named with the canonical name, as before. The
  change-set rule is as it was: the four reads (`IsMetadataMessage`) are refused in a change set, RetrieveEntity and
  RetrieveAttribute are allowed. The metadata writes stay on `MetadataOperations`.
- **`SchemaApplier` and the removed wrappers.** `SchemaApplier.Published()` reads through `MetadataReads.Execute` and
  `SdkMetadataBridge.ToSdkResult`. `CoreOperations.RetrieveEntity`/`RetrieveAttribute`, `MetadataOperations.Retrieve` and the generic
  `ReadSdk<T>` are removed. `MetadataOperations.ExecuteAsync` is public and documented to answer the reads, so its read arm keeps one
  private non-generic `ReadSdk` (mirror in, `MetadataReads.Execute`, `CoreResponses.Typed`, mirror out); no caller in the server sends
  it a read.
- **A difference that stays.** RetrieveEntity ignores `EntityFilters`: it always returns the table's attributes and relationships,
  where Dataverse returns attributes only with `Attributes` or `All` and relationships only with `Relationships` or `All`. This is
  older than this item, is kept as it was and is listed in [Known issues](../../known-issues.md).
- **Counts and cost.** The SDK usage counts do not change: Core 47, Admin 20, Abstractions 8, Metadata 26, Solution 20 (Pipeline 23,
  Workflows 28, Security 6 as before). A read through the organization service or a plug-in reads the request in once and writes
  the response out once (one bridge per definition, as before); the bridged path's write-out and read-back of the request go away;
  `ToSdk` adds one weak-table lookup per definition. The budget is the CI integration shards within 10% of the S.2e3c3b2b1 pull
  request run 46283416947 (sum 122:03, slowest shard 33:56).

### Rollups and the S.2d carry-overs on the model (S.2e4a)

S.2e4a moves rollups onto the model and lands the carry-overs of S.2d. External contracts do not change: the responses
(`CalculateRollupFieldResponse`, `ResponseName`, the `Entity`'s columns in order and their CLR types: `Money` for Currency and
`_base`, UTC `DateTime`, `int` state), faults (codes, texts and order), stored rows, the `asyncoperation.data` of the rollup jobs
and the access-denied text are the same as before; the goldens of earlier steps are byte-identical. Pull request #391.

- **The split of S.2e4.** S.2e4 covered 26 SDK files of Core and 9 of the bridged messages, too much for one plan. It is four
  sub-steps, each one subsystem with its own probes: S.2e4a (this section) Rollups and the carry-overs, S.2e4b Duplicates, S.2e4c Mail (done: S.2e4c1, the row rules, and S.2e4c2, the messages),
  S.2e4d Elastic (done: S.2e4d1 and S.2e4d2; last, because the other bodies call elastic bridges, such as `NormalizeElasticReference` below). After S.2e4d
  `CoreSdkMessages.Bridged` holds the S.2f names only (files, audit; empty since S.2f4).
- **Where Solutions went.** `src/Xrmd.Core/Solutions/` (`ComponentRemover`, `DataLossGuard`, `SolutionUninstaller`) and
  `SolutionComponentMessages.cs` work on `Xrmd.Solution` and are called by Admin; the organization service's solution branches were
  already assigned to S.2g. They move with S.2g and are no longer part of S.2e4.
- **Model entries in Xrmd.Metadata.** `RollupColumnRules.Definition(rollups, store, table, column)` gives the published
  `RollupDefinition`; since S.2h1a (2026-12-10) it calls `Translate` with the store's own published objects, with no cached view in
  between, and the translator's cache by (entity, attribute, text) behaves as before. `RollupColumns.EmptySetValue(column, definition)` is null for
  MIN and MAX and otherwise `0`, `0m` or `MoneyValue(0m)` by column type; the SDK twin delegates to it and gives `Money`.
  `RollupJobData.Stamp` takes a `ColumnDefinition`; the `AttributeMetadata` overload is removed. `RollupJobScheduler`,
  `CalculateRollupJob` and `MassCalculateRollupJob` read `store.GetTable` and are SDK-free.
- **The calculator and its test-side twin.** `RollupCalculator` (`src/Xrmd.Core/Rollups/`) is SDK-free: `CalculateOneAsync` takes a
  `RecordReference` and answers a `Record` (with an overload that takes the caller's `DataSession`) and `ApplyInitialValues` works on
  the `Record` with the same removes and sets in the same order. The values are `int`, `decimal`, `MoneyValue` (value and `_base`)
  and UTC `DateTime`, in the old column order (value, `_base`, `_date`, `_state`). A Create calls `ApplyInitialValues` directly
  under the old guard (a calculator and a table with a rollup column), so a Create converts no row and crosses no bridge;
  `CoreSdkBridges.ApplyRollupInitialValues` is removed and its two tests became tests of the model member. A row that already had
  removed keys can order a new key into a freed slot instead of at the end; only a Create's INSERT column list shows it, which no
  caller sees. The integration tests that call the SDK form use `RollupCalculatorSdk` (`tests/Xrmd.Integration.Tests`), a test-side
  twin that reads the reference in and writes the record out with an `SdkMirror`, as `PipelineCoreSdk` does for the pipeline.
- **`CalculateRollupField` leaves the bridge.** `CoreOperations.Rollups.cs` (SDK-free) answers it on the model, in today's order:
  server values (`InvalidOperationException`), `Target`, `FieldName` (a model `StringParameter`, same text), `NormalizeRollupTarget`,
  the calculator (without one, the same 500), masking with `AuditFieldSecurity.HiddenAsync` (the value is set to null in place, so
  the key order is kept), and the `Entity`. `ExecuteMessageAsync` dispatches it before the CRUD fallback, `CoreResponses.Typed`
  types the response, and the SDK body is removed. `NormalizeRollupTarget(RecordReference)` reads the table and calls the elastic
  reference bridge `CoreSdkBridges.NormalizeElasticReference`, which does nothing for a standard table without key attributes and
  otherwise counts one crossing, runs `ElasticRecordKey` on the SDK twin and copies the id back; S.2e4d1 removed it. The in-place id
  fill of a Target by key keeps today's behaviour at the SDK boundary through the `KeepCallerTarget` rule: for
  `CalculateRollupField` with a `Target` `RecordReference` that has key attributes and an SDK twin, `CoreSdkBoundary` writes the
  model Target back to the caller's twin (`mirror.Out`), also when the core fails (it runs in `finally`). The organization service
  kept its SDK `NormalizeRollupTarget(EntityReference)`; since S.2f5b it reads the request into the model and normalises the Target
  with the model `NormalizeRollupTarget(RecordReference)` on its model twin, then the request runs as usual, and the SDK member is
  removed.
  `CoreSdkMessages.Bridged` goes from 20 names to 19.
- **The path through `PipelineExecutor`.** The probes of Task 1 pin this as it is today, and it did not change: a
  `CalculateRollupField` whose Target is given by key is not filled in place on that path, and a standard table by key answers 404
  (`account With Id = {empty} Does Not Exist`) because the pipeline's security check reads the Target before the core's key refusal;
  the service and the SDK boundary fill the id (elastic table) or refuse the key (standard table, 0x80040203). The Web API function
  takes an id only (`accounts(<guid>)`) and the SOAP endpoint goes through the organization service, so neither shows the
  difference; plug-ins (`PluginOrganizationService`) and custom workflow activities (`WorkflowActivityService`) send their requests
  through `PipelineExecutor`, so they do. It is listed in [Known issues](../../known-issues.md#known-issues). The cases are in
  `tests/fixtures/rollup-edge-golden/faults.txt`.
- **The handlers and `AccessDenied`.** `IEntityCreatedHandler`, `IEntityDeletedHandler` and `IAttributeDeletedHandler` take
  `TableDefinition` and `ColumnDefinition`; `MetadataStore` passes its models and builds no SDK view for them. The implementers
  are `SdkMessageCatalog` (the two handler members moved from `Sdk/SdkSdkMessageCatalog.cs`), `PrivilegeCatalog`, `SecurityCache`,
  `StepRegistry`, `FileColumnService` (which keeps an SDK twin of `OnAttributeDeletingAsync` over `ToModel()` for one test) and the two
  lazy handlers of `OrganizationDatabase`. The only edited lines of existing tests are the parameter types of two test fakes
  (`SystemSeedTests.CatalogHolder`, `MetadataTransactionTests.ReentrantHandler`). A test session that commits must call
  `session.Committed()` or the store's lock is not released.
  `XrmdFaultException.AccessDenied(…, AccessRights, …)` had no caller and is removed; its text moved into the `AccessMask`
  overload (403 `ErrorCodes.AccessDenied`). `AccessMask` is `[Flags]` with the SDK's member names and values, so `ToString()` gives
  the same text for any value, combinations and undefined bits included (pinned by `AccessDeniedTextTests`). `RecordTeamTarget`
  was already a model record (S.2e3c2a), and `DemandOneRowId` moved with S.2e4d1.
- **Counts and cost.** The SDK usage counts are Core 46 (from 47: `Rollups/RollupCalculator.cs`), Pipeline 21 (from 23: 22 after the
  rollup jobs and scheduler, 21 after `StepRegistry`), Abstractions 6 (from 8: `IEntityCreatedHandler.cs`, `XrmdFaultException.cs`),
  Security 4 (from 6: `PrivilegeCatalog.cs`, `SecurityCache.cs`) and Admin 19 (from 20: `OrganizationDatabase.cs`); Metadata 26,
  Solution 20, Files 3 and Workflows 28 do not change. A `CalculateRollupField` writes its response out once (the bridge wrote the
  request out and read it back), a Create on a table with rollups converts no row, and the handlers build no SDK view. The budget is
  the CI integration shards within 10% of the S.2e3c3b2b2 pull request run (#389), sum and slowest shard.

### Duplicates on the model (S.2e4b)

S.2e4b moves duplicate detection onto the model. External contracts do not change: the responses
(`PublishDuplicateRuleResponse`, `UnpublishDuplicateRuleResponse`, `RetrieveDuplicatesResponse`, `BulkDetectDuplicatesResponse`,
`ResponseName`, `JobId` a `Guid`, `DuplicateCollection` an `EntityCollection` with its rows' CLR types, `EntityName`, `MoreRecords`),
faults (codes, texts and order), the request after the call, stored rows (`duplicaterule`, `asyncoperation`, `duplicaterecord`),
the stored match codes, `meta.matchcode_table` and the `asyncoperation.data` of a bulk job are the same as before; the goldens of
earlier steps are byte-identical. Pull request #394.

- **Scope.** The four messages leave `CoreSdkMessages.Bridged` (19 names to 15); `DuplicateFinder`, `DuplicateRulePublisher`,
  `BulkDetectDuplicatesJob`, `MatchCode` and `MatchCodeStore` work on the model; the four duplicate bridges of `CoreSdkBridges`
  (`DemandNoDuplicateAsync`, `RefreshMatchCodesAsync`, `RowsReferencingAsync`, `RefreshManyMatchCodesAsync`) are removed. What stays in
  other steps, because it reaches duplicates only through the SDK request or a constant: the Web API actions and `EntitySetController`
  (S.2f), the CLI commands (S.2h) and the settings upgrade of `Xrmd.Solution` (S.2g). `DuplicateRuleRules` was already on the model.
- **Match codes.** `MatchCode` (`src/Xrmd.Core/Duplicates/`) is SDK-free: `Compute(rule, side, value, column)` and
  `Normalize(value, column, condition, caseSensitive)` take model values (`RecordReference`, `ChoiceValue`, `MoneyValue`, `decimal`,
  `DateTime`) and `ColumnDefinition`, and run the old switch in the same order. A single-target lookup still accepts a bare `Guid`, a
  customer, owner or other polymorphic lookup refuses it with today's 400, and `RoundToStoredScale` takes the precision from the
  column (`DecimalColumn.Precision`, else the default; Currency uses the money scale). The text, the separator, the blank token and
  SHA-256 are unchanged, so a match code stored before the upgrade equals the code computed after it: no rule has to be republished.
  The unit tests keep their SDK inputs through a test-side twin, `MatchCodeSdk` in `tests/Xrmd.Core.Tests`, and compare against the
  golden `tests/fixtures/duplicate-edge-golden/normalize.txt`, which was captured on the SDK code and is never regenerated.
- **The store and the lookups.** `MatchCodeStore` refreshes, reads and finds rows with a `TableDefinition` and model values (its
  reader calls the model `EntityRowMapper.ReadValue`); `DuplicateRuleCache` reads `store.GetTable`; `DuplicateFinder.FindAsync`,
  `HasDuplicateAsync`, `DemandNoDuplicateAsync` and `RetrieveAsync` take model records and read the matches with
  `core.RetrieveRecordsAsync`. `DemandNoDuplicateAsync` checks the table's duplicate detection flag before anything else, which is the
  guard the bridge had. `EntityOf` keeps its own text ("... was not found in the MetadataCache."). A Create, Update or Delete calls
  the finder and the match code store directly, so a row of a table with duplicate detection crosses one bridge less and a match code
  refresh builds no SDK view.
- **The bridges removed and `EntityRowMapper.Sdk.cs`.** The four duplicate bridges are gone from `CoreSdkBridges` (the only counted
  one was `DemandNoDuplicateAsync`, so a Create or Update on such a table converts no row). `src/Xrmd.Core/Sdk/EntityRowMapper.Sdk.cs`
  is deleted: its `ReadValue` twin had one caller (`MatchCodeStore`) and its `IsReadable` twin none; its `ToParameters` twin moved
  unchanged to `tests/Xrmd.Core.Tests/EntityRowMapperSdk.cs`, which the three tests that still need the SDK form call.
- **The publisher and the job.** `DuplicateRulePublisher` reads the matching table's state options from `TableDefinition`
  (`HasOtherStates`); `DuplicateRulePublishJob` is SDK-free too. `BulkDetectDuplicatesJob.RunAsync` reads its job data with the new
  model entry `AsyncContextSerializer.DeserializeQueryDefinition` (the model reader first, the SDK deserializer as the fallback, the
  same two branches and fallback count as `DeserializeQuery`; since S.2i3b3b `AsyncJobData.ReadJobQuery`, its SDK fallback on the
  chain's edge), turns it into a query with `CoreOperations.ReadQuery(QueryDefinition)`
  (`RecordQuery`, `AttributeQuery` and `FetchQuery`; a validation exception is today's 400), pages with `core.RetrieveRecordsAsync`
  and writes each `duplicaterecord` with `core.CreateRecordAsync`, with the same values in the same order.
- **The messages off the bridge.** `CoreOperations.Duplicates.cs` (SDK-free) answers the four messages in the order of the old SDK
  cases: server values (`InvalidOperationException`), then `DuplicateRuleId`, or for RetrieveDuplicates `UnMaskedData`,
  `BusinessEntity`, `MatchingEntityName` and the paging, or for BulkDetectDuplicates the query. The parameter faults still name the SDK
  types ("missing or not a Entity"). `ExecuteMessageAsync` dispatches them before the CRUD fallback, `CoreResponses.Typed` types their
  responses, and `ExecuteCoreSdkAsync` loses the four cases. The job data of a bulk job must stay byte-identical, including for the
  queries the model writer cannot carry, which the SDK serializer writes today. `CoreSdkBridges.JobQueryData` therefore serializes the
  caller's own SDK query when the request's mirror holds one, and otherwise a new model entry,
  `AsyncContextSerializer.SerializeQuery(QueryDefinition)`. It passes the request's own twin and is not counted; S.2i removes it with the
  SDK serializer fallback. The top-level `PagingInfo` of RetrieveDuplicates reaches the core as the caller's SDK object (the mirror
  twins paging only inside a query), so the core reads it with `paging as QueryPaging ?? CoreSdkBridges.Paging(paging)`: one uncounted
  bridge call stays until S.2f5c, when the mirror learned the top-level `PagingInfo` pair, as for the `PageInfo` of
  RetrieveEntityChanges.
- **The rows as plain copies.** `CoreSdkBoundary` treats RetrieveDuplicates as it treats Retrieve and RetrieveMultiple: the rows of
  `DuplicateCollection` are copied once through `SdkRecords.ValueToSdk` (the same converter as `CopyReadResults`), so an SDK caller
  gets plain `Entity` rows with their CLR types and the observed pipeline still gets mirror twins. None of the four messages changes its
  request in place (`mutation.txt` says unchanged), so no `KeepCallerTarget` rule is needed.
- **Behaviour per path.** The probes of Task 1 (`DuplicateEdgeProbeTests`, goldens in `tests/fixtures/duplicate-edge-golden/`) pin the
  answers, faults, match codes, job data and publish rows on today's code, through the organization service, `PipelineExecutor`, the
  core's SDK boundary and the Web API. They found no difference between paths. Four things are recorded as they are: steps on
  RetrieveDuplicates and BulkDetectDuplicates cannot be registered (there is no `sdkmessage` row for them, and the refusal is in
  `steps.txt`); a `Money[]` condition value in a bulk query is refused at enqueue by the job data serializer; publishing a rule for a
  matching table without duplicate detection is refused earlier, when the rule is created; a table name in another case ("Contact")
  is not found. No Dataverse-visible difference was recorded, so [Known issues](../../known-issues.md#known-issues) does not change.
- **Counts and cost.** The SDK usage counts are Core 40 (from 46: `Duplicates/MatchCode.cs`, `Duplicates/MatchCodeStore.cs`,
  `Duplicates/DuplicateFinder.cs` and `Sdk/EntityRowMapper.Sdk.cs` in one step, then `Duplicates/DuplicateRulePublisher.cs` and
  `Duplicates/BulkDetectDuplicatesJob.cs`); Pipeline 21 does not change; `CoreSdkMessages.Bridged` goes from 19 names to 15. A Create
  or Update on a table with duplicate detection converts no row, a match code refresh builds no SDK view, a RetrieveDuplicates copies
  its rows once at the boundary (before, the reader shaped them as SDK entities and the request was written out and read back), and
  the other three write their response out once. The budget is the CI integration shards within 10% of the S.2e4a pull request run
  (#391), sum and slowest shard.

### Mail row rules on the model (S.2e4c1)

S.2e4c1 moves the mail row rules onto the model. External contracts do not change: the fault codes, texts and order (the profile
refusals "Email server profile '...': ...", Outlook and Forward Mailbox on mailboxes, queues and users, the mailbox server
columns, the approval, the address and the owner, `trackingtokenidbase`, the attachment's email, the mail setup texts of a test
job), the stored rows (`emailserverprofile`, `mailbox`, `systemuser`, `queue`, `organization`, `activitymimeattachment`,
`email.attachmentcount`, the mailbox sync state), the values the rules settle on, the `asyncoperation` rows of a mailbox test and
the resolved `MailConnection` are the same as before; the goldens of earlier steps are byte-identical. Pull request #397.

- **The split of S.2e4c.** The mail code was 12 SDK files of Core, two messages and an importer that runs SDK requests through the
  pipeline: too much for one plan. S.2e4c1 (this section) takes the row rules that the Create, Update, Write and Delete bodies reach
  through the bridges: `ProfileRules`, `MailConnections`, `TrackingTokens`, `Mailboxes`, `EmailAttachments` and `MailboxTestJob`.
  S.2e4c2 keeps the mail messages, the send job and incoming email: SendEmail and GetTrackingTokenEmail leave
  `CoreSdkMessages.Bridged` (15 names to 13), and `EmailMessages`, `EmailSendJob`, `EmailSendPolicy`, `EmailCorrelator`,
  `IncomingParties` and `IncomingEmailImporter` move to the model with the SDK files `ActivityParties.Sdk.cs` and the
  `UpdateForMessageAsync` twin. The Web API actions (S.2f), the workflow step (S.2h) and the settings upgrade of `Xrmd.Solution`
  (S.2g) reach mail only through the SDK request or a constant and stay in their steps.
- **The profile rules and the connections.** `ProfileRules.Validate` takes the merged model `Record`; a choice is read as
  `ChoiceValue`, and a row without a name names its id in the refusal (an empty id on a Create or Update; the profile's id when a connection is resolved). The new `ProfileRules.Apply(row,
  stored)` is the body of the old bridge: it merges the stored values with the row's, validates, and writes the three settled
  columns (`outgoingauthenticationprotocol`, `incomingauthenticationprotocol`, `incomingcredentialretrieval`) as `ChoiceValue`
  only when they differ from the stored ones; nothing is written when the validation refuses. `MailConnections.LoadAsync` reads the
  profile as a model record (the same 19 columns in the same order) after the validation, so an SMTP profile with Auto Detect still
  connects with Basic. `TrackingTokens.DemandSupportedOrganizationColumns(row, table)` takes the validated row. The core calls
  these directly.
- **The mailbox rules.** `Mailboxes` has no SDK type: `InsertForAsync` and `ResolveSenderAsync` take a `RecordReference`, the delivery
  method, address, incoming change and sync rules take the `Record` (`ChoiceValue` for a choice, `RecordReference` for a lookup; the
  owner's object type code comes from `store.GetTable`, with the same fallback for a user or team). The new
  `Mailboxes.DemandWritable(row, stored, caller)` is the old bridge `DemandMailboxWritable`. A client that sends a row back as
  stored (an address in another case, an empty string for null, the stored approval or `regardingobjectid`) is still no write: no
  fault, no approval reset, no overwrite of a mailbox delivery method. Each helper has the guard the bridge copied, so a Create or
  Update of a user, queue, mailbox or organization row converts no row and crosses up to five bridges less.
- **The attachments, the test job and the secrets.** `EmailAttachments` takes the `TableDefinition` of `email` or
  `activitymimeattachment` and a `RecordReference` instead of SDK views; the faults (no email, another table, not open, 404, moved
  or detached), `attachmentnumber` and `attachmentcount` are today's, and a reference without a table name still prints `''`.
  `MailboxTestJob.EnqueueIfScheduledAsync` reads the scheduling flag from the `Record`, and `PrepareAsync` reads the mailbox with
  `core.RetrieveRecordAsync`. `MailSecrets.Take(table, ref record, claimed)` replaces `CoreSdkBridges.TakeMailSecrets` (the body
  moved without change, in an SDK-free file). `CoreSdkBridges` has no mail section any more. One call stayed for S.2e4c2: the
  `EmailSendJob` (then still an SDK file) passed `sender.ToModel()` to `Mailboxes.ResolveSenderAsync`. S.2e4c2 removed it.
- **The bridge tests became model tests.** The 20 mail tests of `CoreSdkBridgeTests` (TakeMailSecrets, EnqueueMailboxTest,
  SyncMailbox, ApplyProfileRules, DemandSupportedDeliveryMethods, DemandSupportedOrganizationColumns, DemandMailboxWritable,
  ApplyIncomingChange, ApplyAddressChange and ChangedDeliveryColumns) are tests of the model members in `MailEdgeProbeTests`. A
  "skips" case runs the member on a session whose connection is closed, which proves it reads nothing. Further tests prove that the
  profile, organization, mailbox, attachment and job writes cross no bridge, and that the six files are SDK-free.
- **Behaviour per path.** The probes of Task 1 (`MailEdgeProbeTests`, goldens in `tests/fixtures/mail-edge-golden/`) pin the answers,
  faults, rows, connections, attachments and test jobs on today's code, through the organization service, `PipelineExecutor`, the
  core's SDK boundary and the Web API. They found: no SDK type reaches the core on any path (a choice is a `ChoiceValue`, a lookup
  a `RecordReference`); an `int` in a choice column is refused by the entity validator before any mail rule; some option values
  are refused by the option metadata before the mail rule (Outlook on a queue; Forward Mailbox on the outgoing side for a queue,
  mailbox or user); and no difference between paths. One behaviour is recorded as it is: an Update that sends Auto Detect (0) to a
  stored Basic SMTP profile keeps 0 stored, as today (issue #398). No Dataverse-visible difference was recorded, so
  [Known issues](../../known-issues.md#known-issues) does not change.
- **Counts and cost.** The SDK usage counts are Core 34 (from 40: `Mail/ProfileRules.cs`, `Mail/MailConnections.cs` and
  `Mail/TrackingTokens.cs` in the first step, 37; `Mail/Mailboxes.cs`, 36; `Mail/EmailAttachments.cs` and `Mail/MailboxTestJob.cs`,
  34); Pipeline 21 does not change; `CoreSdkMessages.Bridged` stays at 15 names until S.2e4c2. A write of a profile, mailbox, user,
  queue or organization row converts no row, an attachment write builds no SDK view, and a mail job reads its profile and mailbox as
  model records. The budget is the CI integration shards within 10% of the S.2e4b pull request run (#394), sum and slowest shard.

### The mail messages, the send job and incoming email on the model (S.2e4c2)

S.2e4c2 moves the rest of the mail code onto the model, and S.2e4c is done with it. External contracts do not change: SendEmail and
GetTrackingTokenEmail answer with the same fault codes, texts and order and the same response (`Subject`, `TrackingToken`), the send
job keeps its messages and the rows it writes (`email` state, status and `senton`, `activityparty`, `asyncoperation`, `queueitem`,
the `mailbox` outgoing status), and an incoming email writes the same email, parties, attachments, note and queue item. What steps
and webhooks see is the same. The goldens of earlier steps are byte-identical, and the new goldens in
`tests/fixtures/mail-message-golden/` were captured on the code before the move. Pull request #401.

- **Scope, and one plan.** Seven SDK files of Core (`EmailMessages`, `EmailSendJob`, `EmailSendPolicy`, `EmailCorrelator`,
  `IncomingParties`, `IncomingEmailImporter` and `ActivityParties.Sdk.cs`) and the `UpdateForMessageAsync` twin were about the size of
  S.2e4c1, so one plan took them. No SDK value reaches the core on SendEmail or GetTrackingTokenEmail (`EmailId`, `IssueSend`,
  `TrackingToken` and `Subject` are plain values on both sides of the mirror), so no bridge call stays. The Web API actions (S.2f),
  the workflow step (S.2h) and the settings upgrade (S.2g) still reach mail only through the SDK request or a constant.
- **Incoming email.** `Correlation.Regarding` and `AddressMatch.Records` are `RecordReference`s. `IncomingParties.Build` returns
  `RecordCollection`s of `activityparty` records (`partyid`, `addressused`, `participationtypemask` as a `ChoiceValue`, in that
  order) and a `RecordReference` for the sender. `IncomingEmailImporter` builds model `Request`s (Create for the email, each
  attachment and the note, and AddToQueue) and runs them with `pipeline.ExecuteModelAsync`. Its access checks call the model
  `guard.DemandAccessAsync(Caller, RecordReference, AccessMask, ...)`, and it cuts a value to the `MaxLength` of the `TextColumn` or
  `MemoColumn` of the model table. A party the delivery user cannot read, a regarding record or parent email it cannot append to, an
  ambiguous sender and a value that is too long are handled as before.
- **Server values as model values.** `InvocationContext.ServerSetValues` takes SDK or model values: the importer passes `senton` as a
  `DateTime`, `correlationmethod` as a `ChoiceValue` and `emailsender` as a `RecordReference`, and the core reads them as it did
  the SDK ones. Only the documentation of `Xrmd.Pipeline` changed for this. The AddToQueue twin keeps its CLR type:
  `CoreResponses.TypedRequest` answers `"AddToQueue"` with an `AddToQueueRequest`, so a step sees the same typed request.
- **One mirror for a chain of requests.** `Xrmd.Pipeline` gained `ModelRequestChain` (on `InvocationContext.Chain`, an SDK-free public
  type). Several model requests run on one chain share one SDK mirror at the edge, so the steps see one instance for a reference
  that those requests share. The incoming email import runs all its requests on one chain: the attachment, the note and AddToQueue
  still see the same target instance, as they did when the importer built SDK requests. A caller without a chain keeps the previous
  mirror choice. Since S.2f5b, `ModelRequestChain.Over(SdkMirror)` (in `Sdk/ModelRequestChain.Sdk.cs`; since S.2i3b3a
  `ModelRequestChainSdk.Over`, since S.2i3b3b in `Sdk/PipelineExecutor.Sdk.cs`)
  builds a chain over a mirror the edge already holds; the organization service's elastic bulk fan-out runs its singles on such a chain, over the mirror it read
  the bulk request with.
- **The sender policy and the send job.** `EmailSendPolicy.QueueOnlyRefusal(Guid, RecordReference?)` words the refusal as before
  ("empty" for no sender). `EmailSendJob` reads the email table from `core.Store` and the parties as model records through
  `core.Parties.ReadAsync`; the sender is a `RecordReference` that `Mailboxes.ResolveSenderAsync` takes directly, so the interim
  `sender.ToModel()` of S.2e4c1 is gone. `EmailMessages.CompleteSendAsync` writes the outcome as a model `Record` with
  `UpdateRecordForMessageAsync`: audited as an Update, and no Update step fires, as before.
- **The two messages left the bridge.** `CoreOperations.Mail.cs` (new, SDK-free) answers SendEmail and GetTrackingTokenEmail on the
  model: the server-values check first, then `EmailMessages.ExecuteAsync` or `GetTrackingTokenAsync`, with the parameter checks in
  today's order and with today's texts. The subject limit is read from the model `TextColumn`. `CoreSdkMessages.Bridged` has 13
  names now (Elastic, Files and Audit). `CoreResponses.Typed` writes the two answers out as `SendEmailResponse` and
  `GetTrackingTokenEmailResponse`. `ActivityParties.Sdk.cs` and the `UpdateForMessageAsync` twin are removed.
- **The tests moved to the model.** `IncomingPartiesTests` builds `AddressMatch` with `RecordReference`s and checks the lists as
  `RecordCollection`s. The pinned lists of bridged messages say 13 (`CoreMessagesModelTests`, `RollupEdgeProbeTests`,
  `MetadataEdgeProbeTests`, `DuplicateEdgeProbeTests`). `Stage20ModelTests` lists SendEmail among the moved messages and uses
  `InitializeFileBlocksUpload` as its still-bridged control. New probes (`MailMessageProbeTests`) pin the messages, the send job and
  the import, and check that the mail files are SDK-free.
- **Behaviour per path.** SendEmail and GetTrackingTokenEmail were pinned through the organization service, `PipelineExecutor`, the
  core's SDK boundary and the Web API; the send job through `EmailSendJob.RunAsync`; incoming email through
  `IncomingEmailImporter.ImportAsync` as `MailboxSyncJob` calls it. The probes found no SDK type reaching the core on any path. No
  Dataverse-visible difference was recorded, so [Known issues](../../known-issues.md#known-issues) does not change.
- **Counts and cost.** The SDK usage counts are Core 27 (from 34: the correlator, the parties and the importer, 31; the policy and
  the send job, 29; `EmailMessages.cs` and `ActivityParties.Sdk.cs`, 27); Pipeline 21 and Security 4 do not change;
  `CoreSdkMessages.Bridged` has 13 names. SendEmail and GetTrackingTokenEmail no longer cross the bridge, the send job and SendEmail
  read the parties as model records, and an import builds model requests that are written out once for the steps. The budget is the
  CI integration shards within 10% of the S.2e4c1 pull request run (#397), sum and slowest shard.

### The elastic row rules on the model (S.2e4d1)

S.2e4d1 moves the elastic keys, write rules, record steps, query rules, the time-to-live sweep and the per-stage commit onto the
model. External contracts do not change: the same fault codes, texts and order, the same responses (the session token result and
header, `RecordCreated`, retrieved rows), the same stored rows (`partitionid`, `ttlinseconds`, `{lookup}pid`, `versionnumber`), the
same default page size 500, the same sweep deletions, audit and change tracking, and the same view for steps and webhooks. The goldens
of earlier steps are byte-identical, and the new goldens in `tests/fixtures/elastic-edge-golden/` were captured on the code before the
move. Pull request #403.

- **Scope, and the split of S.2e4d.** The Elastic folder of Core (8 SDK files, 1,240 lines), 11 elastic members of `CoreSdkBridges`, the
  two bridged messages, the elastic bulk fan-out, `ElasticStages` and a `DemandOneRowId` twin were too much for one plan (8 or 9 tasks,
  about 700 lines; earlier items split above about 5 tasks or 500 lines). It splits as S.2e4c did, rules first, messages second.
  S.2e4d1 (this section) takes `ElasticRecordKey`, `ElasticWriteRules`, `ElasticRecords`, `ElasticQueryRules`, `ElasticTtl` and
  `ElasticStages`, and removes the 11 elastic bridge members and the `DemandOneRowId` SDK twin. S.2e4d2 takes `ElasticUpsert`,
  `ElasticCosmosQuery` (off the bridge) and `ElasticBulkMessages`.
- **Keys.** `ElasticRecordKey` is SDK-free: `From(TableDefinition, Guid, IDictionary<string, object?>?, Request?, Record?)`,
  `Of(TableDefinition, RecordReference, Request?)`, `Normalize(TableDefinition, Record, bool, Func<string, TableDefinition?>)` and
  `Normalize(TableDefinition, RecordReference)`. The order of checks and the texts are as before: the one-row-id rule, key attributes,
  the `partitionId` parameter (matched ignoring case, the last non-null one wins), the Target's `partitionid` value, then the partition
  rule. A lookup value that carries key attributes is normalised with the table the core reads from the store.
- **Write rules.** `ElasticWriteRules` is SDK-free (`DemandWrite`, `DemandCreate`, `DemandUpdate`, `DemandNoRelatedEntities`,
  `DemandShareable`, `DemandValidJsonColumns`), and `ValidateRecord` calls it directly, so a write no longer converts its Target out
  and back for the keys, the write rules and the lookup partitions. The Web API deep-insert refusal builds a model `Record`. A JSON
  check applies to a `TextColumn` with the Json format; a memo column is not checked, as before.
- **Record steps.** `ElasticRecords` is SDK-free: `BeforeUpdateAsync`, `BeforeDeleteAsync`, `LockInPartitionAsync`, `FindAsync`,
  `ApplyLookupPartitionsAsync`, `StoredPartitionAsync` and `SessionTokenAsync`. SQL, parameters, lock hints and the key lock order are
  unchanged. The core's Update, Delete, Retrieve, Create and the session token of a write call them on the model.
- **The SDK half kept for the edge.** `Sdk/Elastic.Sdk.cs` holds the members that still have an SDK caller, each one reading the SDK
  values and calling the model member with no value conversion. They go with the step that removes the caller:
  the callers `ElasticUpsert` and `ElasticBulkMessages` went in S.2e4d2 (the SDK `ElasticRecordKey.From`, `ElasticRecords.FindAsync`
  and the `ElasticTables.UpsertClearedColumns` twin with them; `WithSessionTokenAsync` stayed for `CoreCrudModelTests`
  until S.2f5a); `Sdk/OrganizationService.Sdk.cs` (`StoredPartitionAsync`, `CarryParameters`,
  `CarrySessionToken`, `NeedsKey`), `CoreOperations.NormalizeRollupTarget(EntityReference)` (`ElasticRecordKey.Of` and
  `Normalize` on an `EntityReference`) and the file messages' update (`FileUpdateAsync`) in S.2f. The SDK `WithSessionTokenAsync`,
  which `CoreCrudModelTests` called, was removed in S.2f5a (its test calls the model `SessionTokenAsync`). The SDK
  `Normalize(EntityMetadata, Entity, ...)` and the `DemandOneRowId` twin had no caller left and are removed. `Sdk/Elastic.Sdk.cs` was
  removed in S.2f5b: the edge's helpers are private to `OrganizationService.Sdk.cs`, the rest called the model members.
- **Queries, the sweep and the per-stage commit.** `ElasticQueryRules` is SDK-free: `Demand` and `WithDefaultPageSize` read the table
  from the store, a sort on a lookup is refused, a distinct query is refused on a user-owned table, and
  `ApplyRequest(QueryModel, Request, IMetadataStore)` replaces the SDK overload. `ElasticTtl.PurgeAsync` iterates
  `CoreOperations.ElasticTableDefinitions()` (the order of the metadata store) and deletes an expired row with the core's model delete;
  `ElasticStages.CommitPerStage` takes the model `TableDefinition`, so the pipeline passes the model table.
- **The tests moved to the model.** The six elastic bridge tests of `CoreSdkBridgeTests` became model tests in `ElasticEdgeProbeTests`
  (same inputs, same outcomes, no crossing). `RollupEdgeProbeTests` now expects no crossing for an elastic reference normalised by key,
  and `ElasticTtlTests` passes the model table to `DeleteIfExpiredAsync`. New probes (`ElasticEdgeProbeTests`) pin keys, rows, lookups,
  queries, the sweep and the steps, and check that the moved files are SDK-free.
- **Behaviour per path.** The probes pinned each path as it answers today: the organization service, `PipelineExecutor`, the core's SDK
  boundary, the Web API and the sweep. Some pre-existing per-path differences and divergences are pinned as they are, tracked as
  follow-ups: issue #406 (elastic per-path differences) and #404 (the organization service Create drops `RelatedEntities` silently). No SDK type reaches the core on any path. The one
  Dataverse-visible difference, the deep insert of #404, is now listed in [Known issues](../../known-issues.md#known-issues).
- **Counts and cost.** The SDK usage counts are Core 23 (from 27: `ElasticRecordKey.cs` and `ElasticWriteRules.cs` out and
  `Sdk/Elastic.Sdk.cs` in, 26; `ElasticRecords.cs`, 25; `ElasticQueryRules.cs` and `ElasticTtl.cs`, 23) and Pipeline 20 (from 21:
  `ElasticStages.cs`); Metadata 26 and WebApi 28 do not change; `CoreSdkMessages.Bridged` still has 13 names. An elastic Create or Update
  no longer writes its Target out and reads it back up to three times, a Retrieve, Update or Delete by key no longer converts its
  reference and its `partitionId` request, a write's session token no longer builds an SDK response, and the sweep and the per-stage
  commit read the model table. The budget is the CI integration shards within 10% of the S.2e4c2 pull request run (#401), sum and
  slowest shard.

### The elastic messages and the bulk fan-out on the model (S.2e4d2)

S.2e4d2 moves ExecuteCosmosSqlQuery, the elastic Upsert and the elastic bulk fan-out onto the model; with it S.2e4d and S.2e4 are
done. External contracts do not change: the same fault codes, texts and order (the six Cosmos parameters, the unknown and the
standard table, the translator's refusals, an invalid paging cookie; the Upsert's missing Target, create-only on elastic, the write
rules, the "partitionid value … differs" 400, the 412 in another partition, server values; the bulk texts), the same responses (the
plain `OrganizationResponse` of the query with its `expando` `Result`: `HasMore`, the `Result` JSON and `PagingCookie`;
`UpsertResponse` with `RecordCreated`, `Target` and the session token; `CreateMultipleResponse` and `UpsertMultipleResponse` with the
session token of the last write), the same stored rows, the same caller's objects after the call and the same view for steps and
webhooks. The goldens of earlier steps are byte-identical, and the new goldens in `tests/fixtures/elastic-message-golden/` were
captured on the code before the move; afterwards two internal seam lines of `parameters.txt` were edited by hand (they print
the boundary's throwaway model request, which now carries the id and partition after a fault; see The tests), and `cosmos.txt`
gained cases captured on the code before the move as well. Pull request #409.

- **Scope.** Three SDK files of Core (`Elastic/ElasticCosmosQuery.cs`, `Elastic/ElasticUpsert.cs`, `Elastic/ElasticBulkMessages.cs`,
  436 lines), the last two cases of `CoreOperations.ExecuteCoreSdkAsync`, and the SDK members only they called: the SDK
  `ElasticRecordKey.From`, `ElasticRecords.FindAsync` and `ElasticTables.UpsertClearedColumns(EntityMetadata, Entity)`, which are
  removed. Four tasks of code and one of docs, so no further split. What stays, with its step: `Sdk/Elastic.Sdk.cs` for the
  organization service's SDK edge, the rollup target and the file messages (S.2f; the file was removed in S.2f5b: the edge's
  helpers are private to `OrganizationService.Sdk.cs`, the rest called the model members); the SDK `WithSessionTokenAsync`, whose only
  caller was the test `CoreCrudModelTests` (S.2f; it was removed in S.2f5a, its test calls the model `SessionTokenAsync`); the SDK twins of `CosmosQueryTranslator.Translate` and `JsonPaths.IsJson` used by
  the query tests (S.2i). The Web API endpoints that build SDK requests for the organization service (S.2f) and the pipeline's
  primary entity of ExecuteCosmosSqlQuery (S.2i) are not in scope.
- **The query.** `ElasticCosmosQuery` is SDK-free. `ExecuteAsync(CoreOperations, DataSession, Caller, Request, CancellationToken)`
  runs the checks in the same order with the same texts, reads the table with `core.TableOf`, translates with the model
  `CosmosQueryTranslator.Translate(…, TableDefinition, …)`, adds the partition (`ElasticQueryRules.WithPartition`) and reads the rows
  as model records (`core.RetrieveRecordsAsync`). It answers a model `Response` whose `Result` is a `Record("expando")` with the same
  keys in the same order. `WriteResult` writes a model row's values (`RecordReference` as its id, `ChoiceValue` and `MoneyValue` as
  numbers, `ChoiceValues` as an array, the primitives as before), so the JSON is the same.
  - `QueryParameters` is a `ParameterBag` on the model. The mirror's value set now converts a nested `ParameterCollection` (a
    subclass included, as the handler accepted one before) to a `ParameterBag` and back, recursively and with the depth bound of the remote context, so the core sees
    model values only. A plain dictionary is still refused with "QueryParameters must be a ParameterCollection.".
  - The refusal of an unsupported value still names the SDK type the caller sent, never a model name: `SdkTypeNames.FullName`
    (`src/Xrmd.Security/SdkTypeNames.cs`) gives the SDK full name of every value the mirror reads in (arrays by their element), and
    the CLR name of anything else. An early-bound `Entity` subclass sent by an in-process caller is now named
    `Microsoft.Xrm.Sdk.Entity`, which is the type a wire caller sends; the code, status and wording of the refusal do not change.
  - `CoreOperations.Elastic.cs` (new, SDK-free) holds `ElasticMessages` and `ExecuteElasticAsync`: the server-values check first,
    then `UnmaskedData.Refuse` and the query. `ExecuteMessageAsync` dispatches the elastic messages before the CRUD fallback, and
    `CoreResponses.Typed` pairs the query with a plain `OrganizationResponse`.
- **The Upsert and the caller's Target.** `ElasticUpsert` is SDK-free. `ExecuteAsync(DataSession, Caller, Record, Request,
  CancellationToken)` reads the table, refuses a standard table with `NotSupportedException` ("Request 'Upsert' is not supported
  yet.", reached only at the core's SDK boundary: the organization service and the pipeline answer a standard Upsert in the merge
  stage), validates the Target in place (`ValidateRecord`), builds the key with the model `ElasticRecordKey.From`, locks the row with
  the model `ElasticRecords.FindAsync`, then creates the row (the Target's columns in order, then `partitionid`) or replaces it (the
  columns `ElasticTables.UpsertClearedColumns` names set to null first, then the Target's values except the id and `partitionid`).
  It answers `RecordCreated` and `Target` with the session token of the write.
  - The Upsert changes the caller's own Target as before: its id comes from the key, `partitionid` is appended, also when a later
    check fails. On the model the core marks an elastic Target first (`MarkElastic`, as for a Create or an Update), and
    `CoreSdkBoundary.KeepCallerTarget`, in a `finally`, applies to Upsert the rule it applies to Create and Update. The pipeline
    reaches it through its core operation, the organization service fills the Target before the pipeline as before.
  - `CoreResponses.Typed` pairs the Upsert with an `UpsertResponse`. `ExecuteCoreSdkAsync` has no elastic case left, and
    `CoreSdkMessages.Bridged` holds the S.2f names only: the six file messages and the five audit messages.
- **The bulk fan-out.** `ElasticBulkMessages` is SDK-free. `ExecuteAsync(Request, Func<Request, int, Task<Response>>,
  IMetadataStore, CancellationToken)` reads the targets (`BulkTargets.Read`), the table (the new model `BulkTargets.TableOf`), keeps
  the two standard-table outcomes, checks distinct ids for UpsertMultiple (the new model `BulkTargets.DemandDistinctIds`), and runs
  each target in order: cancellation is checked between targets, a repeated UpdateMultiple id is skipped (its entry stays null), each
  target runs with the bulk request's `partitionId` parameters only (the new model `ElasticRecords.CarryParameters`), a fault or a
  validation failure is recorded, and the first fault is rethrown with `Plugin.BulkApiErrorDetails`. It answers the model response of
  each target in order. The texts of `TableOf` and `DemandDistinctIds` live in private helpers of the model half of `BulkTargets`,
  which the SDK half calls too, so each text has one source.
  - The organization service's SDK edge (`ElasticBulkAsync`, S.2f) reads the bulk request into the model once and never writes it
    out. Each single still runs as today's SDK single through the edge's own single-record branches (their validation, key and
    parameter handling are S.2f), so a value shared by several rows stays one instance and a step's in-place change to it is seen by
    the later rows, as before. The edge builds the typed bulk response from the singles' SDK responses and carries the session token
    of the last write.
  - No request chain is needed until the singles run as model requests through the model entry (S.2f); the probes pin the identity
    across rows, so that step cannot change it silently.
  - Since S.2f5b the edge keeps the one mirror it read the bulk request with, and each single runs as the model single
    `ElasticBulkMessages` hands it, through the pipeline's model entry on one request chain over that mirror (see
    [The organization service's elastic edge on the model](#the-organization-services-elastic-edge-on-the-model-s2f5b)); the
    identity across rows and the typed bulk response are as before.
- **The tests.** New probes (`ElasticMessageProbeTests`) pin the Upsert, the query, the bulk fan-out, the parameters each path hands
  the core and the steps and webhooks, each on the organization service, the pipeline, the core's SDK boundary and the Web API, and
  check that the moved files are SDK-free and that the two messages hold no window and reach no SDK handler. Model tests replace the
  SDK-input tests: `Cosmos_query_is_on_the_model`, `Upsert_keeps_the_callers_target`, `Bulk_fan_out_is_on_the_model`. The pinned
  bridged lists and counts drop to 11, and the concurrent Upsert test of `ElasticRecordTests` calls the model `ExecuteAsync`. One
  internal line pair of `parameters.txt` was edited by hand: it prints the boundary's own model request after a failed Upsert, which
  now carries the id and `partitionid` from the key; the golden README explains it, and nothing a caller, step or webhook sees
  changed.
- **Behaviour per path.** The probes pin each path as it answers today, with its own guard order: the organization service (also
  `UpsertAsync` with and without create-only), `PipelineExecutor`, the core's SDK boundary (also from a running plug-in) and the Web
  API (`PATCH` upsert, `GET ExecuteCosmosSqlQuery(…)`, the bulk actions). Examples: an Upsert by the Web API is update-only and
  ignores `?partitionId`; a bulk message on the pipeline at depth 1 is refused because the organization service routes it; server
  values on Upsert or ExecuteCosmosSqlQuery are an `InvalidOperationException`; the pipeline answers a lookup by key on a standard
  table with a 404 where the other paths give a 400 (issue #406, as in S.2e4d1). Every Dataverse-visible difference the probes met
  was already documented, in [Elastic tables](elastic-tables.md) or the [Dataverse comparison](../../dataverse-comparison.md) (change sets
  refuse elastic tables), so [Known issues](../../known-issues.md#known-issues) does not change.
- **Counts and cost.** The SDK usage counts are Core 20 (from 23: one per moved file); Pipeline 20 and Metadata 26 do not change;
  `CoreSdkMessages.Bridged` has 11 names (from 13). The two messages no longer cross the bridge (no held window at the pipeline, no
  write-out and read-back at the boundary); the Cosmos rows are read as model records, no longer converted to SDK entities; the
  Upsert validates its Target once instead of twice through a mirror. The elastic bulk pays one more read of its targets (the read
  of the bulk request into the model) and nothing else. The budget is the CI integration shards within 10% of the S.2e4d1 pull
  request run (#403), sum and slowest shard.

### Audit writes on the model (S.2f1)

S.2f1 moves the audit writes onto the model: the change records, the change data codec, the audit policy and the audit writer
work on the server's own types, and the core calls them with no bridge. It is the first part of S.2f. External contracts do not
change: the same stored `changedata` text byte for byte (key order, tags, number and date formats, the 5,000-character cap and its
surrogate pair rule, `"name":null`), the same audit rows (action, operation, object, type code, user and calling user), the same
rules for when a row is written and when not, the same fault texts, and the same audit answers. The goldens of earlier steps are
byte-identical, and the new goldens in `tests/fixtures/audit-write-golden/` were captured on the code before the move. Pull
request #410.

- **Scope, and the split of S.2f.** S.2f covers the Web API, files, audit and the TDS endpoint, too much for one step, so it is
  split by subsystem, the smallest self-contained one first:

  | Part | Scope |
  |---|---|
  | S.2f1 (done) | The audit writes: the change records and `ChangeData` on model values; `AuditPolicy` and `AuditWriter` on `TableDefinition`, `Record` and `RecordReference`; the six audit bridges removed; `AuditReader` converts the model changes to its SDK answers at its edge |
  | S.2f2 | The audit reads: the five audit messages leave the bridge; model twins of the audit answers; `AuditReader`, `AuditMessages` and `AuditFieldSecurity` on the model |
  | S.2f3 | The file row helpers of `FileColumnService`, `AnnotationBodies` and `AttachmentBodies` on the model; the four file bridges removed |
  | S.2f4 | The six file messages leave the bridge, so no bridged message is left |
  | S.2f5 | The organization service's SDK edge: the elastic bulk singles as model requests through the model entry, `Sdk/Elastic.Sdk.cs`, and the `CoreSdkBridges` members left after S.2f4 |
  | Later parts | The Web API, then the TDS endpoint |

  Each later part is measured again when it is planned and may split again. Not in S.2f1: `AuditReader` apart from its edge,
  `AuditMessages`, `AuditFieldSecurity` (it works on `AuditChange` and `AttributeChange` without reading a value) and the Web API's
  `AuditEndpoints`, which reads the organization service's SDK answers.
- **The change records and the codec.** `AuditChange.cs` and `ChangeData.cs` are SDK-free. `RelationshipChange` holds its targets as
  `RecordReference`s, `ShareChange` its principal as a `RecordReference` and its masks as `AccessMask`, `RolePrivilegesChange` its
  grants as `PrivilegeGrant`s; `AttributeChange` keeps its shape and holds model values. `ChangeData.Serialize` writes a
  `RecordReference` as `$lookup` (`id`, `logicalName`, `name` capped or null), `ChoiceValues` as `$options` in list order,
  `ChoiceValue` as `$option` and `MoneyValue` as `$money`, the primitives as before and in the same order; share masks as numbers;
  privileges with `id`, `depth` and `businessUnitId`. `Deserialize` gives the same model values back, reads the members in the same
  order and throws the same `FormatException` texts. The refusal of a value it cannot store ("The value of '…' (…) cannot be stored
  in the audit change data.") still names the SDK type a caller would have seen: a private `SdkName` maps each model twin to its SDK
  short name (`RecordReference` to `EntityReference`, `MoneyValue` to `Money`, `Record` to `Entity`, arrays by their element), and
  any other value keeps its CLR name (`Byte[]`).
- **The reader's edge until S.2f2.** `AuditReader` stays an SDK file. It converts each model value of a change to its SDK value
  (`SdkRecords.ValueToSdk`) before typing and formatting it, the relationship targets and the share principal to
  `EntityReference`s, the masks to `AccessRights` and each grant to a `RolePrivilege` (with today's constructor, so a stored depth
  that is not defined reads as before). The public `AttributeDetail` keeps its signature. `AuditFieldSecurity.WithoutColumns` keeps
  its code; its round trip through the codec now runs on model values and gives the same text.
- **The policy and the writer.** `AuditPolicy.cs` and `AuditWriter.cs` are SDK-free; their SDK overloads are removed.
  `AuditPolicy.IsAudited(TableDefinition)` and `IsAudited(OrganizationAuditSettings, TableDefinition)` read the table's switch;
  `AuditedAttributes(TableDefinition)` returns the audited `ColumnDefinition`s in the table's order with today's filter (the column's
  switch on, not a companion column, not a file or image column, not a base currency column, not a rollup column, stored in at least
  one database column); `SameValue` compares model values (a `RecordReference` by id and logical name, `ChoiceValues` as sorted
  lists (duplicates count), `ChoiceValue`, a `MoneyValue` by value, so `1.0` equals `1.00`). `AuditWriter.IsAuditedAsync(DataSession, TableDefinition,
  …)`, `WriteAsync(…, RecordReference record, AuditChange change, …)` and `AttributeChange(TableDefinition, Record?, Record?)` work on
  the images as the core reads them, with no conversion.
  - The core calls them directly. Create, Update and Delete use a private `WriteAttributeAuditAsync` in `CoreOperations.Write.cs`
    (`AttributeChange` of the images, which gives none when the table is not audited or there is no image, then `WriteAsync`); Associate, the share messages and the role privilege
    messages build the records above and call `WriteAsync`. A relationship target, a share's target and principal are written with
    their table and id only, never the caller's name or keys, as before.
  - Removed from `CoreSdkBridges`: `IsAuditedAsync`, `AuditedColumns`, both `WriteAuditAsync` overloads,
    `WriteRelationshipAuditAsync`, `WriteShareAuditAsync` and `WriteRolePrivilegesAuditAsync`. What stays in it is the file, query,
    nested response and change tracking members.
- **The tests.** New probes (`AuditWriteProbeTests`, captured before the move) pin the stored audit rows of every audited column
  type in a Create, an Update and a Delete, the no-change rules and the switches, Assign and SetState, Associate and Disassociate,
  the share messages and the role privilege messages; the answers of `RetrieveAuditDetails`, `RetrieveRecordChangeHistory` and
  `RetrieveAttributeChangeHistory` through the organization service and the Web API, a reader without the profile of a secured
  column included; and the codec on stored text written in other ways. Model tests then check that model values give the same
  bytes (`Attribute_change_is_on_the_model`, `Event_changes_are_on_the_model`, `Codec_is_on_the_model`), that the reader answers the
  same from model changes (`Reader_answers_from_model_changes`), that the audited writes cross no bridge
  (`Audit_writes_cross_no_bridge`) and that the moved files are SDK-free. `ChangeDataTests`, `AuditReaderTests` and
  `AuditPolicyTests` take model inputs with the same expectations. The integration tests that decode stored change data read it
  through a test-side twin with today's SDK shapes (`AuditChangeSdk`), with no assertion changed. The pinned crossing counts of an
  audited Create, Update and Delete in `CoreCrudModelTests` drop to 0, and the two bridge tests of the audit write in
  `CoreSdkBridgeTests` are removed with their bridge.
- **What the probes pinned.** The organization service and the Web API store the same change data for the same values, since the
  core reads the audit images from the database. A lookup stores its target's name as read from the database; relationship targets
  and share principals are stored with `"name":null`. The Web API `audit` entity has no `changedata`, as
  [Auditing](../administrator/auditing.md) documents. The grants of a role privilege change are stored in the order the database sorts privilege ids,
  which differs between SQL Server and PostgreSQL (issue #411): this is a difference between the two engines of xrmverse, not one a
  client of an organization sees, and the probes use privileges both engines sort alike. No difference from Dataverse was found
  that is not documented already, so [Known issues](../../known-issues.md#known-issues) does not change.
- **Counts and cost.** The SDK usage count of Audit is 1 (from 5: `AuditChange.cs`, `ChangeData.cs`, `AuditPolicy.cs` and
  `AuditWriter.cs` are SDK-free; `AuditReader.cs` stays for S.2f2); Core stays 20, and every other project is unchanged;
  `CoreSdkMessages.Bridged` still has 11 names. An audited write no longer writes its images out to SDK entities (one crossing per
  audited Create, Update or Delete before, none now); the audit read path converts each stored value once more (model, then SDK)
  until S.2f2 removes the SDK answer; nothing else changes. The budget is the CI integration shards within 10% of the S.2e4d2 pull
  request run (#409), sum and slowest shard.

### Audit reads on the model (S.2f2)

S.2f2 moves the audit reads onto the model: the audit reader, field security on audit data and the five audit messages
(RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory and
DeleteAuditData) work on the server's own types, and the messages no longer cross the bridge. It is the second part of S.2f.
External contracts do not change: every door gives the same answers (the same detail classes, every public member, values,
formatted values, `DeletedAttributes` positions, paging, cookie and total count), the same faults (type, code, status, text and
which check comes first), the same deletes (counts, rows left, quarter rules, transactions and sessions) and the same response
classes and `ResponseName`s. The doors are the organization service (and through it SOAP, the Web API, MCP and the CLI), the core
boundary `CoreSdkBoundary.ExecuteNonPipelineAsync` (what the plug-in service and the custom workflow activity service call, in the
caller's session), a real plug-in, and the model entry `IPipelineCore.ExecuteNonPipelineAsync`. The goldens of earlier steps are
byte-identical, and the new goldens in `tests/fixtures/audit-read-golden/` were captured on the code before the move. Pull
request #413.

- **The model twins.** `src/Xrmd.Model/Records/AuditEntries.cs` holds the server's own audit answers, with our own class names and
  the SDK's public member names: an abstract `AuditEntry` (`AuditRecord`, a `Record`), `AttributeAuditEntry` (`OldValue`,
  `NewValue`, `DeletedAttributes`), `RelationshipAuditEntry` (`RelationshipName`, `TargetRecords` as `RecordReference`s),
  `ShareAuditEntry` (`Principal`, `OldPrivileges` and `NewPrivileges` as `AccessMask`s), `RolePrivilegeAuditEntry`
  (`OldRolePrivileges` and `NewRolePrivileges` as `PrivilegeGrant` arrays) and `AuditEntryCollection` (`AuditDetails`,
  `MoreRecords`, `PagingCookie`, `TotalRecordCount`). Each carries exactly the members the reader sets; the collections are never
  null and keep their order. The SDK members the reader never sets (`InvalidNewValueAttributes`, `LocLabelLanguageCode`,
  `InvalidNewPrivileges`) are not carried.
- **The SDK pairs.** `SdkRecords` (`ValueToSdk`, `ValueToModel`) and `SdkMirror` convert each twin to and from its SDK class
  (`AttributeAuditDetail`, `RelationshipAuditDetail`, `ShareAuditDetail`, `RolePrivilegeAuditDetail`, `AuditDetailCollection`); the
  mirror pairs them by instance, like a `Record`. A conversion writes only the members the twin carries: a new SDK object keeps its
  constructor's values for the others (empty `InvalidNewValueAttributes` and `InvalidNewPrivileges`, `LocLabelLanguageCode` 0), and
  a caller's own object keeps what it holds. The grants of a role privilege entry are written as the reader wrote them before:
  each `PrivilegeGrant` becomes a `RolePrivilege` built with its depth, privilege id and business unit, and gets its
  `PrivilegeName` only when the grant has one, so a fresh grant keeps the constructor's `""` for `PrivilegeName` and
  `RecordFilterUniqueName`. When a caller's own role privilege detail is written back with grant arrays of the same length, its
  `RolePrivilege` elements are updated in place and keep their record filter members. A grant is read back with its depth as stored,
  unchecked, and a null element stays null. Every map that gives a model value its SDK name in a fault text (`SdkTypeNames.FullNames`,
  `EntityValidator`, `ChangeData` and the query condition texts of `ConditionValues`) knows the five twins, so a caller who sends an
  SDK audit answer as a column value, a condition value or a parameter gets the same text, naming the SDK type. An SDK audit detail
  the converters cannot take (a relationship detail without a target, a collection holding a null or an unknown kind) stays its own
  twin, as before. `SdkRemoteContext.ModelCanCarry` and the model context writers do not learn the twins (see the S.2i note on
  [async payloads](#the-other-core-messages-on-the-model-s2e3c1)).
- **The reader and field security on the model.** `AuditReader` (`src/Xrmd.Audit`) is SDK-free: `DetailAsync` answers an
  `AuditEntry`, `HistoryAsync` takes a `RecordReference` and a `QueryPaging` and answers an `AuditEntryCollection`,
  `DeleteRecordAsync` takes a `RecordReference`, and the public `AttributeDetail` takes a `TableDefinition` and answers an
  `AttributeAuditEntry`. The values are the model values the change data codec reads, typed by the model column and formatted with
  the model `FormattedValues.Format`; the `audit` record is a model `Record` with its choices, references (the user with its name)
  and formatted values. The paging, cookie, unknown kind, unreadable change data and not-found texts do not change, and the deletes
  (`DeleteUntilAsync`, the quarter rules, the batches) are untouched. `AuditFieldSecurity` (`src/Xrmd.Core`) is SDK-free: `Hide`
  makes the same removals on an `AttributeAuditEntry` as before on the SDK detail, and `HiddenAsync` and `WithoutColumns` are
  unchanged, so what is hidden, when and from whom does not change.
- **The messages off the bridge.** `AuditMessages` (`src/Xrmd.Core`) is SDK-free. `ExecuteAsync(Request, Caller, DataSession?,
  CancellationToken)` reads `AuditId`, `Target`, `AttributeLogicalName`, `PagingInfo` and `EndDate` from the model request in the
  same order, with the same checks and texts (the wrong-type text still names `PagingInfo`), and answers a model `Response` with
  today's result names (`AuditDetail`, `AuditDetailCollection`, `DeletedEntriesCount`, `PartitionsDeleted`). An SDK caller's
  `PagingInfo` crosses the mirror as the caller's own object, as the top-level paging of RetrieveDuplicates does, so it is read with
  `paging as QueryPaging ?? CoreSdkBridges.Paging(paging)`: one uncounted bridge call stays until S.2f5c, when the mirror learned the
  top-level `PagingInfo` pair.
  `ExecuteNonPipelineMessageAsync` answers the five messages in the caller's session and refuses any other name that is no
  non-pipeline message with the same `NotSupportedException` as before. `CoreSdkMessages.Bridged` loses the five names, and
  `CoreSdkMessages.ExecuteNonPipelineAsync` and `CoreOperations.ExecuteNonPipelineSdkAsync` are removed. `CoreResponses.Typed`
  types the five responses (`RetrieveAuditDetailsResponse`, …, `DeleteAuditDataResponse`), and `CoreSdkBoundary.NonPipelineAsync`
  no longer has a branch for a bridged response, since no non-pipeline message is bridged.
- **The organization service's edge.** `Sdk/OrganizationService.Sdk.cs` answers the audit messages with a private
  `ExecuteAuditSdkAsync`: it resolves the caller first, as before, then reads the SDK request into the model, runs `AuditMessages`,
  pairs the response with its typed SDK class and writes it out. The refusal of an audit message inside a change set of the service is unchanged. A model
  caller without a mirror got the SDK answer inside its model response before and gets the model twin now; this is in-process
  only.
- **The tests.** `AuditReadProbeTests` holds the probes captured before the move (`Audit_messages_are_todays`,
  `Audit_doors_are_todays`) and the model tests: the twins written out as today's details and read in from SDK details
  (`Audit_entries_write_out_as_todays_details`, `Audit_entries_read_in_from_sdk_details`,
  `Audit_role_privileges_written_back_keep_the_callers_grants`), their SDK names in faults (`Audit_twins_keep_sdk_names`), the
  reader and field security on the model (`Reader_answers_on_the_model`, `Field_security_hides_on_the_model`), the messages off the
  bridge (`Audit_messages_left_the_bridge`, `Audit_parameters_are_read_on_the_model`, `Plugin_session_is_kept`,
  `Model_caller_gets_model_entries`) and the SDK-free files (`Reader_files_are_sdk_free`, `Message_files_are_sdk_free`).
  `AuditReaderTests` and `AuditWriteProbeTests.Reader_answers_from_model_changes` take model inputs and assert on the SDK twin of
  the answer, with no assertion changed. The pinned bridged counts drop from 11 to 6 (`CoreMessagesModelTests` and the
  `left_the_bridge` tests of the mail, rollup, elastic, metadata and duplicate probes), and `Xrmd.Audit` leaves
  the list of assemblies that still reference the SDK (`referenceSdk` in `tests/fixtures/sdk-free-assemblies.json`).
- **What the probes pinned.** The answers are the same through the organization service, SOAP, the core boundary in and out of a
  transaction, the Web API and a real plug-in. From the boundary in a transaction, a history sees an uncommitted audited update and
  a DeleteRecordChangeHistory rolls back with the transaction; without a session each delete commits on its own. A message name in
  a fault is printed as the caller wrote it; a parameter name must be written as documented. In the Web API, DeleteRecordChangeHistory
  and DeleteAuditData are refused inside a `$batch` change set with a 400, now listed in
  [Known issues](../../known-issues.md#columns-queries-and-the-web-api). A role privilege row whose stored depth is not a defined
  depth (only possible through SQL) is answered with that depth by the organization service, the boundary and the Web API, while
  SOAP cannot serialize it and answers 500; no message can write such a row.
- **Counts and cost.** The SDK usage count of Audit is 0 (from 1: `AuditReader.cs` is SDK-free, so the project leaves the baseline);
  Core is 18 (from 20: `AuditFieldSecurity.cs` and `AuditMessages.cs`; `CoreOperations.cs`, `CoreSdkMessages.cs` and
  `OrganizationService.Sdk.cs` stay for the file messages and the service's edge); every other project is unchanged.
  `CoreSdkMessages.Bridged` has 6 names (from 11), the six file messages. An audit answer is built on the model and written out once
  at the edge (one copy of each entry's records), in place of S.2f1's conversion of each value inside the reader; the organization
  service reads the small audit request into the model once; the bridge's crossing of the request goes. The budget is the CI
  integration shards within 10% of the S.2f1 pull request run (#410), sum and slowest shard.
- **The split of S.2f.** As planned in [S.2f1](#audit-writes-on-the-model-s2f1), each part measured again when it is planned:

  | Part | Scope |
  |---|---|
  | S.2f1 (done) | The audit writes on the model; the six audit bridges removed |
  | S.2f2 (done) | The audit reads: model twins of the audit answers with their SDK pairs; `AuditReader`, `AuditFieldSecurity` and `AuditMessages` on the model; the five audit messages leave the bridge (`Bridged` 11 → 6) |
  | S.2f3 | The file row helpers on the model; the four file bridges removed |
  | S.2f4 | The six file messages leave the bridge (`Bridged` 6 → 0), so no bridged message is left |
  | S.2f5 | The organization service's SDK edge and the `CoreSdkBridges` members left after S.2f4 |
  | Later parts | The Web API (its `AuditEndpoints` read the organization service's SDK answers until then), then the TDS endpoint |

### File rows on the model (S.2f3)

S.2f3 moves the file row helpers onto the model: the image and file values a Create or an Update writes, the files a Delete
takes, and the note and email attachment bodies work on the server's own types, and the core calls them directly instead of
through a bridge. It is the third part of S.2f. External contracts do not change: every door (the organization service and
through it SOAP, the Web API, MCP and the CLI; the core boundary a plug-in calls, in the caller's transaction) gives the same
rows (thumbnail, image id and timestamp, file id and `_name`), the same `fileattachment` rows (each column), the same blobs
(written, kept or deleted after the commit, on rollback and by the deletion queue), the same note and attachment bodies (bytes,
MIME type, file name, sizes, the read cap and its text) and the same faults (type, code, status, text and which check comes
first). The goldens of earlier steps are byte-identical, and the new goldens in `tests/fixtures/file-row-golden/` were captured
on the code before the move. Pull request #414.

- **The table key and the bodies.** The helpers that the row members share with the file messages, `ColumnValueAsync` and
  `InsertAttachmentAsync`, take a `RowTable` (`src/Xrmd.Files/FileColumnService.cs`): the table's logical name, primary id
  name and object type code, built with `RowTable.Of(TableDefinition)` or, until S.2f4, `RowTable.Of(EntityMetadata)` for the
  message members. The `fileattachment` columns come from the store's `TableDefinition`, with the same text when the table is
  missing. `AnnotationBodies` and `AttachmentBodies` read the note and attachment tables with `GetTable` (same texts), and their
  public signatures do not change; both files are SDK-free. The store's definition and its SDK view were checked to agree on
  every member these helpers read, so the model read gives the values the SDK view gave.
- **The row members and the direct calls.** `PendingCommit(DataSession, string logicalName, Guid id)`,
  `ApplyOnUpdateAsync(DataSession, TableDefinition, Guid, Record, FileCommitGrant?, CancellationToken)`,
  `ApplyImagesAsync(DataSession, TableDefinition, Guid, Record, bool isCreate, CancellationToken)` and
  `DeleteRecordFilesAsync(DataSession, TableDefinition, Guid, CancellationToken)` keep their bodies on the model columns
  (`FileColumn`, `ImageColumn`), with the same order of reads, releases, writes and faults, and model twins of `MaxBytes` and
  `TooBig`. `ApplyImagesAsync` returns at once for a table with no image column, and `ApplyOnUpdateAsync` for a table with no
  file or image column when there is no commit: in both cases nothing could apply. The SDK `OnAttributeDeletingAsync` overload
  is removed (the model one handles a dropped column). The core's Create, Update and Delete (`CoreOperations.Create.cs`,
  `Update.cs`, `Delete.cs`) call these members directly; the guards the bridges ran before them were the helpers' own, so
  nothing changes.
- **The crossing seam.** The four file bridges (`ApplyImagesAsync`, `ApplyFilesOnUpdateAsync`, `DeleteRecordFilesAsync`,
  `PendingFileCommit`) were the last members of `CoreSdkBridges` that converted a row, so the crossing machinery goes with them
  (`CrossAsync`, the counter and `Crossings`). `CountCrossings()` and `CrossingCount` stay as the seam of the "crosses no bridge"
  assertions of other tests: since S.2f3 nothing counts, so a count is always 0. S.2f5 removes the seam with the class or rules on
  it (removed in S.2f5a). The members left (`ReadQuery`, `JobQueryData`, `NestedResponse`, `Paging`, `EntityChanges`) stay for S.2f5 and S.2i.
- **The tests.** `FileRowProbeTests` holds the probes captured before the move (`File_rows_are_todays`, `File_bodies_are_todays`,
  `File_messages_are_todays`) and the model tests: the bodies (`Bodies_are_sdk_free`, `Bodies_read_the_model`), the row
  members (`Image_helper_runs_on_the_model`, `File_helper_runs_on_the_model`), the bridges gone and the goldens unchanged
  (`File_rows_cross_no_bridge`) and the core's call sites (`Row_call_sites_are_sdk_free`). The four bridge facts of
  `CoreSdkBridgeTests` go with their bridges, replaced by the two row member tests with the same rows and assertions; the class
  keeps its nested `Session`. `FileUploadTests` reads the table's definition from the store instead of its SDK view, with no
  assertion changed.
- **What the probes pinned.** The image checks come in this order: a non-primary image on Create, then the size, then the
  format, on Create and on Update. A full image set with a byte[] is named after its column with the extension of its type; one
  set by a commit keeps the commit's file name and MIME type. Released files lose their `fileattachment` row in the transaction
  and their blob after the commit; a blob written in a transaction that rolls back is deleted. The service and the Web API leave
  the same rows and blobs in every case both run; the Web API's texts for a string in an image column and an id in a file column
  are its own conversion texts, with the same code and status. The image too-large fault gives both sizes in whole MB, rounded
  down, now listed in [Known issues](../../known-issues.md#columns-queries-and-the-web-api). Renaming a body by file name alone keeps
  its stored MIME type, and clearing a body keeps the note's `filename` and `mimetype`. The send reads the attachments in
  `attachmentnumber` order.
- **Counts and cost.** The SDK usage count of Files is 1 (from 3: `AnnotationBodies.cs` and `AttachmentBodies.cs` are SDK-free;
  `FileColumnService.cs` keeps its message members for S.2f4); Core stays 18 (`CoreSdkBridges.cs` keeps its query, nested response
  and change tracking members); every other project is unchanged. `CoreSdkMessages.Bridged` stays 6, the file messages. A Create
  or Update that writes an image or a file column, or carries a file commit, no longer writes its row out to an SDK entity and
  reads it back (one mirror `Out` and `In` of the whole row each); a Delete and the bodies read the same cached definitions as
  before. The budget is the CI integration shards within 10% of the S.2f2 pull request run (#413), sum and slowest shard.
- **The split of S.2f.** As planned in [S.2f1](#audit-writes-on-the-model-s2f1), each part measured again when it is planned:

  | Part | Scope |
  |---|---|
  | S.2f1 (done) | The audit writes on the model; the six audit bridges removed |
  | S.2f2 (done) | The audit reads on the model; the five audit messages leave the bridge (`Bridged` 11 → 6) |
  | S.2f3 (done) | The file row helpers of `FileColumnService`, `AnnotationBodies` and `AttachmentBodies` on the model, on a table key; the four file bridges and the crossing machinery removed (Files 3 → 1) |
  | S.2f4 | The six file messages leave the bridge (`Bridged` 6 → 0): `FileColumnService`'s message members, so no bridged message is left |
  | S.2f5 | The organization service's SDK edge, the `CoreSdkBridges` members left and the `CountCrossings` seam |
  | Later parts | The Web API, then the TDS endpoint |

### File messages on the model (S.2f4)

S.2f4 moves the six file messages onto the model: InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload, DeleteFile,
InitializeFileBlocksDownload and DownloadBlock are answered by the core's model dispatch, `FileColumnService`'s message members
work on the server's own types, and the message bridge and the held window of bridged messages are gone. It is the fourth part
of S.2f. External contracts do not change: every door (the organization service and through it SOAP, the Web API's actions and
its file endpoints, MCP and the CLI; `/Image/download.aspx`; the core boundary a plug-in or a custom workflow activity calls, in
the caller's transaction; the Admin migration phases, which call the members directly) gives the same responses (CLR types,
`ResponseName`, each result's name, value and type), the same upload and download sessions, the same `fileattachment` rows, the
same blobs (written, kept or deleted after the commit, on rollback and by the deletion queue), the same inner Update (its message,
Target, partition, the steps it fires and their contexts) and the same faults (type, code, status, text and which check comes
first: server values, then the parameters and the nested delegate in the order the message reads them). The caller's request is
the same after the call. The goldens of earlier steps are byte-identical, and the new goldens in `tests/fixtures/file-message-golden/`
were captured on the code before the move. Pull request #415.

- **The members on the model.** `FileColumnService` (`src/Xrmd.Files/FileColumnService.cs`) is SDK-free. The delegate the
  commit and the delete run their Update through is `RecordUpdate(Record target, CancellationToken)`.
  `InitializeUploadAsync` and `InitializeDownloadAsync` take a `RecordReference` and read only its table name and id;
  `CommitAsync`, `UploadBlockAsync`, `DeleteAsync`, `DownloadBlockAsync`, `FindImageRecordAsync`, `DescribeUploadAsync` and
  `DownloadMimeTypeAsync` keep their signatures. Every table read goes through the store's `TableDefinition`, with the same
  "was not found in the MetadataCache." text; the private helpers (the upload, download and session columns, the image id column,
  the stored file, the record check and the image commit) keep their bodies and texts on the model columns, and the model
  `MaxBytes` and `TooBig` of S.2f3 serve the messages too. The SDK pair of `MaxBytes` and `TooBig` and `RowTable.Of(EntityMetadata)`
  are removed. The three Updates the members run are model records with the same table, id, one column and value: the image bytes
  (an image commit), the file id (a file commit), null (DeleteFile). The Admin migration (which stays on the SDK) passes a
  `RecordReference` and converts the record it gets once, before `KeepModifiedAsync` and its Update, as before.
- **The messages on the model.** `CoreOperations.Files.cs` (new, SDK-free) holds `FileMessages`, the six canonical names, and
  `ExecuteFilesAsync`: today's server-values check first, then the parameters read from the model request in the order of the
  old SDK branch, with today's texts (they still name the SDK types: "missing or not a EntityReference", "Byte[]", "String[]",
  "Guid", "not a number"). An `Offset` or `BlockLength` is an `int` or a `long`, as before. CommitFileBlocksUpload and DeleteFile
  build their Update last, after the parameters read before it: without a nested delegate they keep today's
  `InvalidOperationException`; with one, the Update is built on the model by `ElasticRecords.FileUpdateAsync(DataSession,
  TableDefinition, Record, …)`, which adds the row's `partitionId` on an elastic table, and runs through the nested delegate.
  Through the pipeline the boundary's `CrudNested` pairs it with an `UpdateRequest`, so a step on the inner Update sees today's
  request class, depth and context. The responses are model responses named with the canonical name and carry today's result names
  and values; `CoreResponses.Typed` pairs them with `InitializeFileBlocksUploadResponse`, `UploadBlockResponse`,
  `CommitFileBlocksUploadResponse`, `DeleteFileResponse`, `InitializeFileBlocksDownloadResponse` and `DownloadBlockResponse`.
  `ExecuteMessageAsync` refuses a name that is no core message before anything is converted, in today's order (server values
  first, then "is not supported yet"). `ExecuteCoreSdkAsync`, the SDK `FileUpdateAsync` and the SDK parameter readers it used are
  removed.
- **The bridge and the held window go.** Every core message is now answered on the model (`IPipelineCore.AnswersOnModel` is
  true for every core message; removed in S.2f5a, `IsCoreMessage` is the one predicate), so the bridge has nothing left:
  `CoreSdkMessages` loses its crossing of the request and of the nested delegate, and `CoreHandOff` its map of held SDK requests. The pipeline opens the held window (one `Out` and one `In` of
  the request) only for a stage 30 that is not the core's dispatch: custom actions and APIs, XAML actions and `ExecuteWorkflow`.
  That window stays until S.2h, with its `AtCore` registration.
- **Seams left for S.2f5.** As `CountCrossings` in S.2f3, two test seams stay although they see nothing any more:
  `CoreSdkMessages.Bridged` is empty and nothing fires `CoreHandOff.HandlerRequest`, so the "never reaches an SDK handler" checks
  of the earlier probes keep their assertions. S.2f5 removes them with `CountCrossings` or rules on them (removed in S.2f5a).
- **The tests.** `FileMessageProbeTests` holds the probes captured before the move (`File_messages_are_todays`,
  `File_doors_are_todays`, `File_steps_are_todays`) and the model tests: the members (`Members_run_on_the_model`,
  `Files_are_sdk_free`), the messages off the bridge (`File_messages_left_the_bridge`, `File_parameters_are_read_on_the_model`,
  `Inner_update_runs_on_the_model`, `Model_caller_gets_model_responses`, `Message_files_are_sdk_free`) and the window
  (`Held_window_is_only_for_custom_stage_30`, which replaces `CoreHandOffTests`, removed with the held map). The pinned bridged
  counts drop from 6 to 0 (`CoreMessagesModelTests` and the `left_the_bridge` tests of the mail, rollup, elastic, audit, metadata
  and duplicate probes). `Stage20ModelTests.Moved_messages_hold_no_window` counts InitializeFileBlocksUpload among the moved messages
  and takes `ExecuteWorkflow` of a saved Draft process as the control that still opens a window (it reaches stage 30, where it is
  refused); `PipelineCoreModelTests` pins that a file message from a model caller answers on the model, and
  `CoreRequestMarksTests` takes `NoSuchMessage` as the name the core does not answer. `FileUploadTests` and `FileLargeWebApiTests`
  pass a `RecordReference` to the members, with no assertion changed.
- **What the probes pinned.** The order of the checks: UploadBlock reads BlockData before BlockId and before the token;
  DownloadBlock reads Offset and BlockLength before the token and checks the token before their values; CommitFileBlocksUpload
  reads BlockList, then checks the nested delegate, then FileName, MimeType, the token and the blocks named; DeleteFile reads
  FileId before the nested delegate; server values are refused before anything else, an unknown message name included. A
  `Target` that is an `Entity` or a string is refused with "missing or not a EntityReference", and a number given for a string
  parameter is read as missing. A `BlockLength` past the end returns the bytes left (an `Offset` at the end is refused, as
  [Files and images](files-and-images.md) says). The staged blocks of an upload whose transaction rolls back stay in the store until
  the sweep, and a commit whose inner Update a step refuses keeps its session and blocks. The inner Update runs at depth 2, after
  the message's stage 20 and before its stage 40, and carries `partitionId` on an elastic row. `/Image/download.aspx` answers 404 for
  a replaced or unknown image id and 400 for a column that is no image column or an unknown table. The Admin files phase records a
  file over its column's `MaxSizeInKB` as an issue and still writes the row's image, and keeps the row's `modifiedon` and
  `modifiedby`. Every door leaves the same rows, sessions and blobs in a call that commits; their responses differ only in form (SOAP hands no request
  object, the Web API's DeleteFile answers 204). A model caller without a mirror got the bridge's response read in and a mirror
  registered for its request; it now gets the core's model response and no mirror (in-process only).
- **Counts and cost.** The SDK usage count of Files is 0 (from 1: `FileColumnService.cs` is SDK-free, so the project leaves the
  baseline, and `Xrmd.Files` leaves the list of assemblies that still reference the SDK in `tests/fixtures/sdk-free-assemblies.json`);
  Core is 17 (from 18: `CoreSdkMessages.cs` names no SDK type); Admin stays 19, Pipeline 20; every other project is unchanged.
  `CoreSdkMessages.Bridged` is empty (from 6). A file message through the pipeline loses the window's `Out` and `In` of its request
  and the bridge's crossing; its response is paired and written out once, as for every moved message; the inner Update of a commit or
  a delete is built on the model and written out once by `CrudNested` instead of being read in by the bridge. The budget is the CI
  integration shards within 10% of the S.2f3 pull request run (#414), sum and slowest shard.
- **The split of S.2f.** As planned in [S.2f1](#audit-writes-on-the-model-s2f1), each part measured again when it is planned:

  | Part | Scope |
  |---|---|
  | S.2f1 (done) | The audit writes on the model; the six audit bridges removed |
  | S.2f2 (done) | The audit reads on the model; the five audit messages leave the bridge (`Bridged` 11 → 6) |
  | S.2f3 (done) | The file row helpers on the model, on a table key; the four file bridges and the crossing machinery removed (Files 3 → 1) |
  | S.2f4 (done) | The six file messages on the model (`Bridged` 6 → 0): `FileColumnService`'s message members, the model branch and the inner Update; the message bridge and the held window of bridged messages removed (Files 1 → 0, Core 18 → 17) |
  | S.2f5 | The organization service's SDK edge, the `CoreSdkBridges` members left (`ReadQuery`, `JobQueryData`, `NestedResponse`, `Paging`, `EntityChanges`) and the test seams that no longer see anything (`CountCrossings`, `CoreSdkMessages.Bridged`, `CoreHandOff.HandlerRequest`), and the visibility of `CoreSdkBoundary.ModelResponse` (public, used only inside the boundary) |
  | Later parts | The Web API, then the TDS endpoint |

### The seams that see nothing, one predicate and the test-only twins (S.2f5a)

S.2f5a removes what the earlier steps left behind although nothing on a product path used it any more: the three test seams
that see nothing since S.2f3 and S.2f4, the second name of the core-message predicate, the public visibility of a member used
only inside the core's SDK boundary, and two SDK twins that only tests called. It is the first part of S.2f5. No behaviour
changes: every response (CLR type, `ResponseName`, each result's name, value and type), every fault (type, code, status, text and
which check comes first), every held window (whether it opens, and with which request), every stored row and every plug-in context
stays as it was, through every door (the organization service and through it SOAP, the Web API, MCP and the CLI; the core boundary
a plug-in's service or a custom workflow activity calls). The goldens of earlier steps are byte-identical, and the new golden
`tests/fixtures/sdk-seam-golden/dispatch.txt` was captured on the code before the change. Pull request #417.

- **One predicate.** `IPipelineCore.AnswersOnModel(string)` is removed; `IsCoreMessage(string)` is the one predicate. The two
  were already the same set (`CoreOperations.AnswersOnModel` returned whether `CoreMessages` holds the name, which is
  `IsCoreMessage`, both in any case), so no answer changes. `IsCoreMessage`'s summary now says what `AnswersOnModel`'s said: the
  core answers every such message on the model request, and the pipeline holds no window at the core for it. Its two users
  name it: the pipeline's `Run.CoreOnModel` (whether stage 30 is the core's model dispatch, so whether the held window opens) and
  the core's SDK boundary (`CoreSdkBoundary.CoreAsync`, which a name that is no core message passes to `ExecuteCoreAsync`
  unchanged, so the core refuses it). In the core, the private `IsOnModel` is removed and `ExecuteMessageAsync` tests
  `CoreMessages` directly; the list of the moved messages and the canonical-name invariant moved to the `CoreMessages` summary.
  `CoreOperations` is the only implementation of `IPipelineCore`; the two test wrappers that delegated `AnswersOnModel` lose that
  line.
- **`ModelResponse` is private.** `CoreSdkBoundary.ModelResponse(SdkMirror, OrganizationResponse)` was public but called only by
  the boundary's own nested delegate (`Nested`), which reads a nested response a plug-in's service gets back. It is
  `private static` now; its body and summary are unchanged, and no other assembly named it.
- **The three seams go.** Each saw nothing any more, and nothing in `src/` read it at run time:
  - `CoreSdkBridges.CountCrossings()` and `CrossingCount` counted the rows a bridge converted; since S.2f3 no bridge converts a row,
    so every count was 0. The seam, its `AsyncLocal` scope and the "not counted in `CountCrossings`" sentences of the members left
    are removed.
  - `CoreSdkMessages` (`src/Xrmd.Core/Sdk/CoreSdkMessages.cs`) held only `Bridged`, the list of the messages the core answered on
    the SDK; it is empty since S.2f4, and the file is deleted.
  - `CoreHandOff.HandlerRequest` fired when an SDK handler of the core ran; since S.2f4 nothing fires it. It is removed;
    `CoreHandOff` keeps `Held`, the held window.

  The replacement is structural, not a seam: `SdkSeamProbeTests.Seams_are_gone` checks by reflection that `Xrmd.Core` has no type
  `CoreSdkMessages`, `CoreSdkBridges` no `CountCrossings` or `CrossingCount`, `CoreHandOff` no `HandlerRequest`, `IPipelineCore`
  no `AnswersOnModel` and `CoreSdkBoundary` no public `ModelResponse`, and that no `.cs` file under `src/` names one of the four
  removed names. That no SDK handler of the core runs is now true by construction: no core code path takes an SDK request.
- **The tests.** A test that used a seam keeps everything else: the seam line is removed, a block that only counted crossings keeps
  its body, a `finally` that only reset a seam keeps its `try` body, a local only the removed lines used goes, and a summary
  sentence about the seam is removed or reworded to the assertion that stays. No test is renamed, so the `*_cross_no_bridge`,
  `*_cross_nothing` and `*_left_the_bridge` names stay. This touches the mail, rollup, elastic, duplicate, audit, metadata and file
  probes, `CoreCrudModelTests`, `CoreMessagesModelTests`, `Stage20ModelTests` and `SecurityModelTests`; the two
  `SecurityModelTests` tests whose only assertion was the count now assert real outcomes (`Row_rules_on_a_plain_table_cross_nothing`
  reads back each row it wrote, `Guard_crosses_no_security_bridge` checks the guard's outcome per scenario against a table). Two
  tests are removed with their subject: `CoreMessagesModelTests.Bridged_messages_are_exactly_the_later_steps_ones` (it pinned the
  bridged list; `Seams_are_gone` pins the type's absence) and `MailEdgeProbeTests.Mail_writes_cross_no_bridge` (it ran three mail
  probes again only to count crossings between them; those three still run and check their goldens). The sentence on the handler
  names in `tests/fixtures/elastic-message-golden/README.md` now says the seam was removed; no golden data file changes.
- **The test-only twins go.** Two SDK members had test callers only:

  | Removed SDK member | What its callers use now |
  |---|---|
  | `ElasticRecords.WithSessionTokenAsync<T>(DataSession, EntityMetadata, Guid, T, CancellationToken)` (`Sdk/Elastic.Sdk.cs`) | The model `ElasticRecords.SessionTokenAsync(DataSession, TableDefinition, Guid, …)`, its result set as `ElasticRecords.SessionToken` on the same typed response (`CoreCrudModelTests`, which writes the same golden rows) |
  | `CoreOperations.RetrieveMultipleAsync(DataSession, Caller, QueryModel, CancellationToken)` (`Sdk/CoreOperations.Records.Sdk.cs`) | `QueryExecutorSdk.ExecuteAsync` (the same reader with the SDK row sink; `CoreCrudModelTests`, `ElasticMessageProbeTests`) or the model `RetrieveRecordsAsync` (`CoreOperationsTests`) |

  `SdkSeamProbeTests.Test_only_twins_are_gone` checks that both are absent. Both files stay SDK files for their other members:
  `Elastic.Sdk.cs` for the organization service's elastic edge (until S.2f5b removed it), `CoreOperations.Records.Sdk.cs` for the twins product code still
  calls.
- **What the probes pinned.** `SdkSeamProbeTests` (`Names_are_todays`, `Windows_are_todays`, `Boundary_names_are_todays`, then
  `One_predicate_for_every_name`, `Seams_are_gone` and `Test_only_twins_are_gone`) and `dispatch.txt`, in three sections:
  - `names`: for 95 names, whether each is a core message (44) or a non-pipeline message (47); no name is both. A core name in
    another case (`create`, `RETRIEVEMULTIPLE`, `initializefileblocksupload`) is a core message, as its canonical name;
    `CreateMultiple` (a bulk name), a custom API name, `NoSuchMessage` and the empty name are neither. `ExecuteWorkflow` and
    `Upsert` are core names. Before the merge, `AnswersOnModel` and `IsCoreMessage` agreed on every name.
  - `windows`: through the pipeline, a Create (also named `create`, which answers the typed `CreateResponse` named `Create`), a
    standard Upsert and a standard CreateMultiple hold no window; a custom API without a plug-in holds one window with its own
    request and answers an `OrganizationResponse` named for the API; `ExecuteWorkflow` of a Draft process holds one window and is
    refused at stage 30 (400 `0x80040203`); `NoSuchMessage` is refused before any window.
  - `boundary`: through `CoreSdkBoundary.ExecuteCoreAsync`, `NoSuchMessage` is refused with `NotSupportedException`, but with
    server values with the server-values `InvalidOperationException` first; `create` answers the typed `CreateResponse` named
    `Create`; `WhoAmI` (answered outside the pipeline) is refused as not supported; `ExecuteWorkflow` gets the core's refusal (it
    runs through the pipeline).

  No divergence was found.
- **Counts and cost.** No SDK usage count changes (Core 17, Pipeline 20, every other project as before), and
  `tests/fixtures/sdk-free-assemblies.json` is unchanged: `CoreSdkMessages.cs` named no SDK type, and the other files touched keep
  other SDK members. Nothing removed ran on a product path (the seams were unset `AsyncLocal`s outside tests, the twins had no
  product caller), so there is no run-time cost; one interface call fewer per pipeline run is not measurable. The tests lose
  `Mail_writes_cross_no_bridge` and gain `SdkSeamProbeTests`. The budget is the CI integration shards within 10% of the S.2f4 pull
  request run (#415), sum and slowest shard.
- **The split of S.2f5.** Measured, S.2f5 touches about 650 lines of src in eleven or more tasks, over the ~500 lines and ~5 tasks at which
  earlier items were split, so it is split by risk, the part that changes no behaviour first; each later part is measured again when it is planned:

  | Part | Scope |
  |---|---|
  | S.2f5a (done) | The three seams removed (`CountCrossings`, `CoreSdkMessages` with `Bridged`, `HandlerRequest`), `AnswersOnModel` merged into `IsCoreMessage`, `CoreSdkBoundary.ModelResponse` private, the test-only SDK `WithSessionTokenAsync` and `RetrieveMultipleAsync(DataSession, …)` removed. No count changes (Core 17, Pipeline 20) |
  | S.2f5b (done) | The organization service's elastic edge: the elastic bulk singles run as model requests through the model entry, in a request chain; the SDK `StoredPartitionAsync(EntityMetadata)`, `ElasticRecordKey.Of`/`Normalize` and `CoreOperations.NormalizeRollupTarget(EntityReference)` replaced by their model members at the edge; `CarryParameters`, `CarrySessionToken` and `NeedsKey` leave `Sdk/Elastic.Sdk.cs`, which is removed (Core 17 → 16) |
  | S.2f5c (done) | The `CoreSdkBridges` members `ReadQuery`, `NestedResponse`, `Paging` and `EntityChanges`; `JobQueryData` stays as the last member until S.2i |
  | S.2f6 and later | The Web API, then the TDS endpoint |

  Of the items carried from earlier steps: S.2f5a took the SDK `RetrieveMultipleAsync(DataSession, …)` and the SDK
  `WithSessionTokenAsync`; S.2f5b takes the elastic bulk singles and `StoredPartitionAsync(EntityMetadata)`; S.2f5c takes
  `CoreSdkBridges.Paging` for its three callers at once (RetrieveEntityChanges, RetrieveDuplicates and the audit reads): the SDK
  mirror learns a top-level `PagingInfo` pair, as it learned the nested `ParameterCollection` in S.2e4d2, and the caller's
  `PagingInfo` stays the SDK twin, so a step's `InputParameters` does not change. Two stay for S.2i: `CoreSdkBridges.JobQueryData`
  (the `asyncoperation.data` of a BulkDetectDuplicates job, written by the SDK serializer fallback byte for byte; it goes when S.2i
  removes that fallback) and `SdkFormattedValues.Format(AttributeMetadata, …)` (no src caller since S.2f2; only its unit tests
  call it, and S.2i removes it with the SDK view of the metadata).

### The organization service's elastic edge on the model (S.2f5b)

S.2f5b moves the organization service's elastic edge onto the model: the singles of an elastic bulk message, the stored partition
of a row, the `Target` of `CalculateRollupField` and the key routing of Retrieve and Delete. It is the second part of S.2f5. No
behaviour changes: every response (CLR type, `ResponseName`, each result's name, value and type), every fault (type, code, status,
text, `Plugin.BulkApiErrorDetails`), every stored row, every plug-in context and webhook delivery, and every change to the caller's
own objects stays as it was, through every door that reaches the edge (the SDK clients, SOAP, the Web API's bulk actions and file
routes, MCP and the CLI). The pipeline and the core's SDK boundary refuse an elastic bulk request before any target, as before, and
never call these edge members. The goldens of earlier steps are byte-identical, and the new goldens in
`tests/fixtures/org-elastic-golden/` were captured on the code before the change. Pull request #419.

- **The bulk singles on the model entry, in a request chain.** Until now the edge's `ElasticBulkAsync` read the bulk request into a
  mirror of its own, set aside the model single that `ElasticBulkMessages.ExecuteAsync` handed it, and ran each target as an SDK
  single through the edge's own message switch, with a new mirror per single. Now it reads the request into one mirror, builds one
  chain over it (`ModelRequestChain.Over(SdkMirror)`, new in `Xrmd.Pipeline`'s `Sdk/ModelRequestChain.Sdk.cs`, since S.2i3b3a
  `ModelRequestChainSdk.Over`, since S.2i3b3b in `Sdk/PipelineExecutor.Sdk.cs`; a null mirror is an `ArgumentNullException`), and
  for each target:
  1. reads the caller's target in again (`mirror.In`): a step of an earlier target may have changed in place a value this target
     shares after the bulk was read, and the mirror's rule is "always `In` before `Out`", so the model is current, as the fresh
     read of each SDK single made it;
  2. runs the single's checks on the model (`OrganizationService.ValidateBulkSingle`, SDK-free: the migration lock, then for a
     Create, an Update or an Upsert the validation of its `Target` in place, as a Create for an Upsert; nothing more for a Delete),
     the checks the switch made for a single, with the same texts, and writes the target out after them in a `finally`
     (`mirror.Out`), so the validation's in-place changes (an id filled from a key, a `partitionid` appended, calculated values
     removed) land in the caller's object also when it throws, as before;
  3. runs the model single through the pipeline's model entry on the chain (`RunAsync(Request, ModelRequestChain?, …)`): the entry
     pairs it with today's typed request (`CreateRequest`, `UpdateRequest`, `UpsertRequest`, `DeleteRequest`) and writes its
     `Target` out into the caller's own `Entity` or `EntityReference`.

  The chain, rather than registering the mirror on each single, is the pipeline's documented mechanism for consecutive model
  requests that share SDK objects (S.2e4c2), and it keeps the sharing visible on `InvocationContext.Chain`. A value several rows share
  stays one instance, and a step's in-place change to it is seen by the later rows, as before. The edge reads the responses back as
  before (the SDK twin of each model answer, the typed bulk response from `BulkTargets.Response`, the session token of the last
  write); the singles' SDK responses are now the pipeline's own typed responses instead of the switch's rebuilt ones, and the bulk
  response reads only their id, their session token and, for UpsertMultiple, `RecordCreated` and `Target`. The model single carries
  `Target` and the `partitionId` parameters only, as the SDK single did.
- **The stored partition.** `OrganizationService.StoredPartitionAsync(string, Guid, …)`, public, moved to the SDK-free
  `OrganizationService.cs`: it reads the model table (`CoreOperations.TableOf`, with the same texts as before), answers null for a
  standard table, and otherwise reads the partition with the model `ElasticRecords.StoredPartitionAsync`.
- **The rollup `Target`.** The edge reads a `CalculateRollupField` request into a mirror of its own, normalises a `RecordReference`
  `Target` with the model `CoreOperations.NormalizeRollupTarget(RecordReference)` and writes it out, so the caller's
  `EntityReference` gets the id filled from a key as before; then it runs the request it read (`RunCrossedAsync`, split out of
  `RunAsync(OrganizationRequest, …)`). The model member changes the reference only after every check, so a refused key leaves the
  caller's reference as it is. The SDK `CoreOperations.NormalizeRollupTarget(EntityReference)` is removed.
- **The edge's helpers.** `CarryParameters`, `CarrySessionToken` and `NeedsKey` are private members of `OrganizationService.Sdk.cs`,
  with their bodies; `NeedsKey` takes the model table. `Sdk/Elastic.Sdk.cs` is removed with the SDK `ElasticRecordKey.Of` and
  `Normalize`, the SDK `ElasticRecords.StoredPartitionAsync(DataSession, EntityMetadata, …)` and the three helpers, and
  `ElasticRecordKey` and `ElasticRecords` are no longer `partial`.
- **The tests.** No existing assertion changes and no golden is regenerated. `ElasticMessageProbeTests.EnsureCosmosTableAsync`
  became `internal` so that the new probes reuse the table. New: `OrgElasticEdgeProbeTests` (`Bulk_singles_are_todays`,
  `Rollup_targets_are_todays`, `Stored_partitions_are_todays`, `Key_references_are_todays`, then
  `Bulk_singles_share_one_model_value`, which checks that the rows of a bulk request share one model value, and
  `Elastic_sdk_half_is_gone`, which checks by reflection that the SDK members and the file are gone) and
  `ModelRequestChainTests.A_chain_over_a_mirror_crosses_out_with_it`.
- **What the probes pinned.** `tests/fixtures/org-elastic-golden/` holds four files, each case as the administrator or as a caller
  who is no member of the organization:
  - `bulk.txt`: a shared choice changed in place by a post-operation step of the first row (the first row is stored with the old
    value, the second with the new one, and the caller's entities still hold one instance); an invalid first target with a valid
    second one; an UpdateMultiple by key whose first target is invalid (the caller's `Entity` holds the id from its key after the call,
    but no `partitionid` attribute: an Update by key keeps the partition as a key attribute only); a DeleteMultiple by key; the bulk
    request's optional parameters (a single's step sees `Target` and `partitionId` only); a null target (refused before any
    single); and the bulk request in a change set.
  - `rollup.txt`: a standard table by key and by id, an elastic primary-id key with and without a stored row, a key whose id
    differs from the id given, a key attribute that is not a key, an unknown table, upper-case table names (refused as unknown:
    table names are logical names, which are lower case) and a `Target` that is an `Entity`.
  - `partition.txt`: a standard table, a missing row, rows in two partitions and without one, an unknown table and upper-case names.
  - `keys.txt`: Retrieve and Delete by id with the `partitionId` parameter, by key, of an unknown table and of upper-case names.

  One difference from Dataverse is pinned as it is: through the organization service, a Delete by alternate key of a standard
  table's row answers 404 (`<table> With Id = 00000000-… Does Not Exist`) instead of the explicit key refusal a Retrieve by key
  gives; it is now listed in [Known issues](../../known-issues.md#known-issues). No other divergence was found.
- **Counts and cost.** The SDK usage count of Core goes from 17 to 16 (`Sdk/Elastic.Sdk.cs` removed); Pipeline stays 20
  (`ModelRequestChain.Sdk.cs` was already an SDK file) and every other project as before; `tests/fixtures/sdk-free-assemblies.json`
  is unchanged. An elastic bulk target is read in once more and written out twice (after its validation and at the model entry)
  instead of being read into two fresh mirrors (validation and run), about the same work; a `CalculateRollupField` through the
  service reads its `Target` into one mirror instead of converting it twice. The tests gain `OrgElasticEdgeProbeTests`.
  The budget is the CI integration shards within 10% of the S.2f5a pull request run (#417), sum and slowest shard.

### The `CoreSdkBridges` members on the model (S.2f5c)

S.2f5c removes four of the five members of `CoreSdkBridges` (`src/Xrmd.Core/Sdk/CoreSdkBridges.cs`): `Paging`, `EntityChanges`,
`NestedResponse` and `ReadQuery`. `JobQueryData` stays as the last member until S.2i. It is the third and last part of S.2f5, so
S.2f5 is done. Nothing changes for an SDK caller: every response (CLR type, `ResponseName`, each result's name, value and type, the
instances it shares with the request), every fault (type, code, status, text and which check comes first), every stored row, every
plug-in step context, every webhook body and queued job context, and every change to the caller's own objects stays as it was. This
holds through every door that reaches the four members: the SDK clients, SOAP, the Web API (the audit functions,
RetrieveDuplicates, the delta queries), MCP and the CLI through the organization service, a plug-in's own service call and the
core's public boundary (`CoreSdkBoundary.ExecuteCoreAsync`). The goldens of earlier steps are byte-identical, and the new goldens in
`tests/fixtures/sdk-bridge-golden/` were captured on the code before the change. Pull request #420.

- **The top-level rule.** Until now a `PagingInfo` held directly as a request parameter crossed the mirror as its own twin (the
  mirror twinned paging only inside a query), so the three readers (RetrieveEntityChanges, RetrieveDuplicates and the two audit
  history reads) made a model copy of it with `CoreSdkBridges.Paging`. Now a *top-level value*, a value directly in a request's
  `Parameters`, a response's `Results` or a context bag (`InputParameters`, `OutputParameters`, `SharedVariables`) crossed as a
  whole, that is a *top-level part* (`SdkMessages.IsTopLevelPart`: a `PagingInfo` or `QueryPaging`, a `BusinessEntityChanges` or
  `RecordChanges`) crosses as a query part does. The mirror twins it by instance and writes the caller's own `PagingInfo` in place
  on the way out; the converters copy it (the new public `SdkMessages.TopValueToModel` and `TopValueToSdk`, which the copy
  overloads of `SdkRemoteContext` use for their three parameter bags). `SdkMessages.Fill` of a bag is the top-level fill; the new
  `FillNested` keeps the former rule for a bag held as a value. The readers take the twin as it is: RetrieveEntityChanges
  `p as QueryPaging` (any other value is no paging, as before), RetrieveDuplicates `paging as QueryPaging`, the audit reads
  `value as QueryPaging` or the same "must be a PagingInfo" 400 as before. `SdkTypeNames` maps `QueryPaging` to
  `Microsoft.Xrm.Sdk.Query.PagingInfo` (and the change page types to their SDK names), so a fault text that prints a value through
  it prints the same name.

  Only the top level changes. A `PagingInfo` anywhere else (an attribute value, a condition value, a value inside a
  `ParameterCollection` held as a value, a query's own `PageInfo`, which is already a query part) keeps its rule, so no record,
  query or nested-bag value changes, and no fault text that prints such a value changes. A step's `InputParameters` still hold the
  caller's own `PagingInfo` (the twin is that instance), and after the call the caller's `PagingInfo` holds its five members as sent
  (`QueryPaging` carries all five, and none of the readers writes them). A webhook body or a queued job context that holds a
  top-level `QueryPaging` or `RecordChanges` is outside what the model writers carry (`ModelSet.CanCarry` is false), so the SDK
  serializer writes it from the mirror's view, which lends the caller's instance, as before.
- **The change page twin.** RetrieveEntityChanges used to answer with an SDK `BusinessEntityChanges` that
  `CoreSdkBridges.EntityChanges` built and that crossed the mirror as its own twin. The model now has its twin,
  `Xrmd.Model.Records.RecordChanges` (SDK-free; `Changes`, `DataToken`, `MoreRecords`, `PagingCookie`, `GlobalMetadataVersion`),
  with the items `ChangedRecord` (`NewOrUpdatedEntity`, the twin of `NewOrUpdatedItem`) and `RemovedRecord` (`RemovedItem`, a
  `RecordReference`, the twin of `RemovedOrDeletedItem`) of the abstract `RecordChange`. `ChangeTracker.ToResponse` builds it: a
  `ChangedRecord` per new or updated record, then a `RemovedRecord` per deletion (the table name and the id), and the four scalars.
  The mirror pairs the page as a top-level part and its items as its children, by instance; out, each item's `Type` is set to its
  kind. A page the model cannot carry whole stays its own twin, so nothing is lost: `SdkRecords.HasChangesTwin` requires exactly a
  `BusinessEntityChanges` with `Changes` set, `RecordCountLessThanMarv` 0 and no `ExtensionData`, whose every item is exactly a
  `NewOrUpdatedItem` of type `NewOrUpdated` with an entity or a `RemovedOrDeletedItem` of type `RemoveOrDeleted` with a reference,
  with no `ExtensionData`. A page held in an attribute or in a nested bag also stays its own twin.

  The rows stay copies. `CoreSdkBoundary.CopyReadResults` now takes RetrieveEntityChanges, as it takes Retrieve,
  RetrieveMultiple and RetrieveDuplicates, and copies each result with `SdkMessages.TopValueToSdk` (the same as
  `SdkRecords.ValueToSdk` for every other result). An SDK caller that only reads the page (the organization service, the Web API's
  delta queries, a plug-in's own call) gets plain `Entity` rows and `EntityReference`s, as the bridge built them, for one copy per
  row and no mirror pairing. A reader that needs the instances (a stage 40 step, a workflow, `FinishResponse`) writes the model page
  out through the mirror, which replaces the copy with the twin, so a step's in-place change or replacement page reaches the
  caller, the webhook body and the queued context as before.
- **The nested answer.** `QueueMessages` (AddToQueue) read the answer of its nested `queueitem` Create through
  `CoreSdkBridges.NestedResponse`, which read the SDK twin in when the mirror paired one. That rule now lives in
  `CoreSdkBoundary.CrudNested`, the one place every nested call of a core message passes (the pipeline's nested call and the
  public boundary's SDK delegate): after the nested call, when the mirror holds the answer's SDK twin (an unread shell, or the
  response the pipeline answered after its steps, which a post-operation step may have changed), that twin is read in and returned;
  otherwise the answer is returned as it is. The answer the core gets is therefore current (the `NestedRequest` summary says so), and
  `QueueMessages` reads `Results["id"]` directly. AddToQueue still answers the queue item id a post-operation step on the nested
  Create sets.
- **The query read.** The core reads the `Query` of a RetrieveMultiple only as a model query definition (`RecordQuery`,
  `AttributeQuery`, `FetchQuery`); any other value, a missing one included, is the 400 "Required parameter 'Query' of request
  'RetrieveMultiple' is missing or not a QueryBase." it was before. Every SDK door crosses its query through a mirror, which twins
  `QueryExpression`, `QueryByAttribute` and `FetchExpression`, and the Web API and the TDS endpoint attach a model query.
  `CoreSdkBridges.ReadQuery` is removed, and `CoreSdkBridges` holds `JobQueryData` only.
- **What changes for a model caller.** Four outcomes change for an in-process model caller only (a model request built by
  xrmverse's own code or a test, run through the pipeline's model entry or `IPipelineCore`). They are xrmverse's in-process API, not
  Dataverse-visible, and no public door produces them:
  - a top-level `QueryPaging` reaches a step's `InputParameters` as its `PagingInfo` twin (before, the model object itself); the
    core still gets the caller's own `QueryPaging`;
  - the RetrieveEntityChanges answer's `EntityChanges` is a `RecordChanges`, with or without a step (before, the SDK
    `BusinessEntityChanges`), and carries what a step changed; a page a step replaced with one the model cannot carry whole stays
    that SDK page;
  - an SDK query object (a `QueryExpression`, for example) in a model RetrieveMultiple that reaches the core as it is (through
    `IPipelineCore.ExecuteCoreAsync`, or the model entry without a step) is refused with the 400 above (before, the SDK reader
    answered it);
  - a model query definition of the caller's own class gets the 400 "Query type '<class>' is not supported." (before, the
    "missing or not a QueryBase" 400).

  Fault texts that print a parameter value are unchanged: `DetectDuplicates` (the `SuppressDuplicateDetection` of a Create, which
  printed the value itself) prints `SdkTypeNames.FullName` of a `QueryPaging` or `RecordChanges`, the name the SDK value printed;
  the other sites print a fixed name or go through `SdkTypeNames`.
- **The tests.** No golden is regenerated. Two assertions that pinned a top-level `PagingInfo` as its own twin follow the new rule:
  `SdkMirrorIdentityTests.Values_the_converters_pass_through_are_their_own_twin` (the model holds a `QueryPaging`; the SDK side
  gets the same instance back) and `DuplicateEdgeProbeTests.Duplicate_messages_left_the_bridge` (the core sees a `QueryPaging` with
  `Count` 1 and `PageNumber` 1). `AuditReadProbeTests.EnsureTableAsync` became `internal`, so that the probes reuse its table. New:
  `SdkBridgeProbeTests` (the five golden probes `Paging_is_todays`, `Change_pages_are_todays`, `Nested_answers_are_todays`,
  `Queries_are_todays` and `Misplaced_values_are_todays`; then `Top_level_paging_is_one_instance`,
  `Paging_reaches_the_core_as_a_model_value`, `Change_page_is_one_instance`, `Nested_answers_are_current`,
  `Queries_are_model_definitions` and `Core_sdk_bridges_are_gone`, which also check by reflection that the removed members are
  gone), `SdkMirrorTopLevelTests` (the top-level rule, paging elsewhere, the copies, the change page twin and the pages that stay
  their own twin) and the test plug-in `BridgeProbePlugin`.
- **What the probes pinned.** `tests/fixtures/sdk-bridge-golden/` holds five files:
  - `paging.txt`: a stage 20 step on RetrieveEntityChanges that leaves `PageInfo`, sets `Count` in place, replaces it with a new
    `PagingInfo` or with a string (the core reads what the step left; any other value is no paging); page 2 of RetrieveEntityChanges,
    RetrieveDuplicates and both audit history reads with every paging member set, alike on every door and the model entry, the
    caller's `PagingInfo` being its own instance with the five members as sent. RetrieveDuplicates and the two audit reads take no
    step (404 `sdkmessage With Id = … Does Not Exist`).
  - `changes.txt`: the public members of the three SDK page types; stage 40 steps that leave the page, change it in place, replace
    it or append an item with a null entity, each followed by a capturing step, a webhook step or a queued asynchronous step: the
    caller's page, the webhook body and the queued context hold the page as the steps left it.
  - `nested.txt`: AddToQueue through the organization service, the pipeline and the public boundary, with and without a
    post-operation step on the nested Create that sets the id, and with a delegate that answers a fixed id and writes nothing.
  - `query.txt`: a RetrieveMultiple whose `Query` is absent, null or a string: the 400 above.
  - `misplaced.txt`: a `PagingInfo` and a `BusinessEntityChanges` held where another value is read (a Create's
    `SuppressDuplicateDetection`, `Target` and attribute value, AddUserToRecordTeam's `Record`, RetrieveMultiple's `Query`,
    RetrieveEntityChanges' and RetrieveRecordChangeHistory's paging, ExecuteCosmosSqlQuery's `QueryParameters`), and a parameter a
    Create does not read, replaced or captured by a step.

  Three outcomes are pinned as they are and not yet verified against Dataverse (issue #422): RetrieveDuplicates answers
  `TotalRecordCount` 0 when `ReturnTotalRecordCount` is true; an organization service Create carries only the parameters a Create
  reads, so a parameter the caller adds does not reach a step; AddToQueue answers the queue item id a post-operation step on the
  nested Create sets. No other divergence was found.
- **Counts and cost.** No SDK usage count changes (Core 16: `CoreSdkBridges.cs` keeps `JobQueryData`; Abstractions 6, Security 4,
  Pipeline 20, every other project as before), and `tests/fixtures/sdk-free-assemblies.json` is unchanged (`RecordChanges.cs` names
  no SDK type). At run time a top-level paging is twinned instead of copied (one pairing per request); a change page's rows are
  still copied once, and written out through the mirror only when observed; each nested call reads one small response in (a
  cascaded Delete's empty answer included), against a pipeline run per call. The tests gain `SdkBridgeProbeTests` (about 30
  seconds) and `SdkMirrorTopLevelTests`. The budget is the CI integration shards within 10% of the S.2f5b pull request run (#419),
  sum and slowest shard.

### The Web API's metadata reads on the model (S.2f6a)

S.2f6a moves every read of a table, column or relationship definition in `src/Xrmd.WebApi`, except those of
`MetadataController.cs`, from the SDK view of the metadata store to the model the store holds. It is the first part of S.2f6. Nothing
changes for a caller: every Web API answer (status, the headers a route sets, the body bytes, `$batch` included), the `$metadata`
document, every fault (code, status, text and which check comes first), every MCP tool answer, every stored row and every
golden of earlier steps stays as it was. The new goldens in `tests/fixtures/webapi-meta-golden/` were captured on the code before
the change. Pull request #423.

- **The split of S.2f6.** Measured before the plan, `src/Xrmd.WebApi` has 46 `.cs` files (11,203 lines), 28 of them SDK files.
  One, `OrganizationSoapEndpoint.cs`, is the SOAP endpoint, which stays SDK-based and moves out of the Web API in S.2i (S.2r1
  removed it instead). The other
  27 hold about 685 lines that name an SDK type or read the SDK view, in three kinds of use that change for different reasons and
  carry different risks:

  | Use | Where | Lines | Risk |
  |---|---|---|---|
  | Metadata reads (the SDK view of the store) | 24 files: the OData layer, the entity-set routes, the action and function files | ~190 | `$metadata`, and the JSON wherever a type switch picks the EDM type or the value reader |
  | Records and messages (`Entity`, `OrganizationRequest`, the typed requests and responses, through the SDK members of `OrganizationService`) | about 25 files | ~420 | the organization service has no public model door yet; the record JSON |
  | Metadata definitions as JSON (`EntityDefinitions`, the metadata writes) | `MetadataController.cs` | ~80 | the metadata JSON of the Web API, which the SDK serializer writes today |

  That is well over the ~500 lines and ~5 tasks at which earlier items were split, so S.2f6 is split by kind of use, the lowest
  risk first; each later part is measured again when it is planned:

  | Part | Scope |
  |---|---|
  | S.2f6a (done) | The metadata reads of every Web API file but `MetadataController.cs`; the OData layer names no SDK type (Web API 28 → 24) |
  | S.2f6b | A public model door of the organization service, the record JSON on `Record`, and the entity-set routes (`EntitySetController`, `RefController`, `DeltaQuery`, `ElasticEndpoints`, `EntityCollectionJson`, `ODataJson`) |
  | S.2f6c | The file routes and the actions and functions (`FileEndpoints`, `FileDownloads`, `ActionController`, `FunctionController`, the custom API files, the `*Actions` files, `AuditEndpoints`, `CosmosQueryFunction`, `ExecuteWorkflowAction`); may be split again |
  | S.2f6d (done) | `EntityDefinitions` and the metadata writes (`MetadataController.cs`) (S.2f6d1: the writes of `MetadataOperations` on the model; S.2f6d2: `MetadataController.cs`) |
  | S.2f7 | The TDS endpoint |

  Not in S.2f6a: records and messages anywhere; `MetadataController.cs`; MCP's own metadata reads (S.2h; only its calls into the
  OData layer change, below); the SDK view itself (`Xrmd.Metadata/Sdk/SdkMetadataView.cs`), which other modules use until S.2i.
- **The rule: the same definitions, read without the view.** Until now each read went from the store to its SDK view
  (`SdkMetadataView`, a JSON round trip cached per model instance). The view's properties carry the model's values one to one (the
  converter pairs the classes by the stored `@odata.type`, S.2b1), so a read on the model gives the same answer when each SDK view
  read is replaced by the store's model read and each SDK class test by the test of its model class:

  | SDK view read | Model read |
  |---|---|
  | `GetEntity(name)`, `GetEntity(session, name)`, `GetEntityBySetName(set)` | `GetTable(name)`, `GetTable(session, name)`, `GetTableBySetName(set)` |
  | `GetAllEntities()` | `GetAllTables()` (the same instances in the same order; the view mapped that list) |
  | `GetOneToManyRelationships()`, `GetManyToManyRelationships()`, `GetRelationship(name)` | `GetOneToManyDefinitions()`, `GetManyToManyDefinitions()`, `GetRelationshipDefinition(name)` |

  | SDK class | Model class |
  |---|---|
  | `StringAttributeMetadata`, `MemoAttributeMetadata` | `TextColumn`, `MemoColumn` |
  | `IntegerAttributeMetadata`, `BigIntAttributeMetadata`, `DecimalAttributeMetadata`, `DoubleAttributeMetadata`, `MoneyAttributeMetadata` | `IntegerColumn`, `BigIntColumn`, `DecimalColumn`, `DoubleColumn`, `MoneyColumn` |
  | `BooleanAttributeMetadata`, `DateTimeAttributeMetadata`, `UniqueIdentifierAttributeMetadata` | `BooleanColumn`, `DateTimeColumn`, `UniqueIdentifierColumn` |
  | `ImageAttributeMetadata`, `FileAttributeMetadata`, `LookupAttributeMetadata` | `ImageColumn`, `FileColumn`, `LookupColumn` |
  | `EnumAttributeMetadata` (the subtree) | `ChoiceColumnBase` (the subtree) |
  | `PicklistAttributeMetadata`, `StateAttributeMetadata`, `StatusAttributeMetadata`, `MultiSelectPicklistAttributeMetadata`, `EntityNameAttributeMetadata` | `ChoiceColumn`, `StateColumn`, `StatusColumn`, `MultiChoiceColumn`, `EntityNameColumn` |
  | any other (`ManagedPropertyAttributeMetadata`, the base for Virtual or CalendarRules) | `ManagedPropertyColumn`, the base `ColumnDefinition` |
  | `EntityMetadata`, `OneToManyRelationshipMetadata`, `ManyToManyRelationshipMetadata` | `TableDefinition`, `OneToManyRelationship`, `ManyToManyRelationship` |

  A switch keeps its arm order, so the subtree test (`ChoiceColumnBase`) still comes after the arms of its subclasses
  (`MultiChoiceColumn`, `EntityNameColumn`). Arrays become lists (`Targets is { Count: > 1 }`). A helper the Web API called on SDK
  definitions is replaced by its model overload in the same class (`ActivitySchema`, `CustomerColumns`, `FileColumns`,
  `TypeMapping`, `SystemAttributes`, `ElasticTables`, `EntityMetadataExtensions`). A fault text that prints a column's type prints
  `ColumnDefinition.AttributeType`, whose names equal the SDK `AttributeTypeCode` names (a null prints empty, as before).
- **The signatures.** The parameter, return and property types change from the SDK classes to their model classes; the member
  names, the parameter order and every other type stay. This covers `ODataEdmModelBuilder` (`Build` reads `GetAllTables` and
  `GetOneToManyDefinitions`; `NavigationName`, `NavigationNames` and `FindNavigation` take a `TableDefinition`, a `LookupColumn`
  and the one-to-many definitions; `IsExposed` and `EdmType` take a `ColumnDefinition`), `ODataExpand` (its `Target` is a
  `TableDefinition`), `WebApiHiddenAttributes` (`VisibleColumns(TableDefinition)`), `ODataQueryParser` (`Parse`, `ParseSingle`,
  `ReadPartyExpand` and `ParseFetchXml` take a `TableDefinition`), `ODataJson` and `EntityCollectionJson` (`ToJson`,
  `ToRecordJson`, `FromJson` and `NavigationOf` take a `TableDefinition` and the one-to-many definitions), `EntitySetController`
  (`Resolve` answers a `TableDefinition`), `DeltaQuery`, `ElasticEndpoints`, `RefController` (it switches on
  `GetRelationshipDefinition`: a `ManyToManyRelationship` or a `OneToManyRelationship`) and `FileEndpoints`
  (`IsNavigationProperty`, `IsImage`). The values the JSON writer and reader handle stay SDK record values (`Entity`, `Money`,
  `OptionSetValue`, …) until S.2f6b. The 13 action and function files (`AccessActions`, `ActionController`, `AuditEndpoints`,
  `CustomApiEndpoints`, `CustomApiJson`, `DuplicateDetectionActions`, `EmailActions`, `ExecuteWorkflowAction`,
  `FunctionController`, `QueueActions`, `RecordTeamActions`, `RolePrivilegeActions`, `RollupActions`) read the model too:
  `QueueActions.Definition` answers a `TableDefinition`, `CustomApiJson.PrimaryKey` takes one, and `FunctionController` reads
  the lookups of a table as `LookupColumn`. MCP keeps its own SDK view until S.2h; where it calls a changed member
  (`McpCall.RecordsAsync`, the query tool and the two `FromJson` calls of the record tools) it passes `view.ToModel()`, which for a
  view of the store's cache is the store's own instance, and `GetOneToManyDefinitions()`.
- **Why nothing changes.** The EDM model is built from the same definitions, in the same order, with the same type arms, so
  `$metadata` is byte-identical; the snapshot is still cached by `store.VersionStamp`, with the custom APIs and the activated
  actions in the same key. The JSON writer and reader see the same column for the same name and pick the same arm, so record JSON,
  binds, party lists and every 400 text stay, and the query parser builds the same `QueryModel`. No member of the organization
  service changes, so no SDK caller, plug-in context, stored row or webhook body is involved. At run time the Web API no longer
  asks for SDK views; on the first `$metadata` after a metadata change it no longer builds the view of every table, so it does
  less work, not more.
- **The tests.** No golden is regenerated and no assertion changes but four, in two tests of `ElasticRoutingTests`. The unit tests that passed an SDK fixture to a changed
  member (`ODataJsonTests`, `ODataQueryParserTests`, `CustomerNavigationTests`, `ElasticRoutingTests`) and the integration test
  `ElasticWebApiTests.Bind_by_elastic_key_sets_the_lookup_and_its_partition` pass the store's model table
  (`store.GetTable(fixture.LogicalName)!`) and `GetOneToManyDefinitions()`; their SDK fixtures and the `FakeStore` stay as they
  are. Those four assertions checked that `EntitySetController.Resolve` answers the fixture; they now compare
  with the store's model table, the instance `Resolve` reads, so they keep their meaning. New:
  - `WebApiMetadataProbeTests` (integration): the seven golden probes `Csdl_is_todays` (on an organization of its own),
    `Records_are_todays`, `Writes_are_todays`, `Queries_are_todays`, `Routes_are_todays`, `Operations_are_todays` and
    `Mcp_answers_are_todays`; `Metadata_helpers_answer_alike`, which checks on every column of the live store that the model class
    and the SDK view's class are a pair of the table above, that their `AttributeType` names are equal and that each helper answers
    alike on both; and `Odata_layer_names_no_sdk_metadata_type`, which checks by reflection that the 11 types of the OData layer and
    the entity-set routes name no SDK metadata type in any member.
  - `ODataModelLayerTests` (`Xrmd.WebApi.Tests`): `Model_layer_reads_each_column_kind` and
    `Navigations_follow_the_model_relationships`.
  - `WebApiMetadataViewTests` (`Xrmd.Repository.Tests`): `Web_api_reads_metadata_on_the_model` (no tracked `.cs` file of
    `src/Xrmd.WebApi` other than `MetadataController.cs` and `OrganizationSoapEndpoint.cs` (removed in S.2r1) names an SDK metadata class or calls an SDK
    view read, and the four OData layer files use no SDK namespace at all) and `Only_the_metadata_endpoints_use_the_view` (no other such file names `Xrmd.Metadata.Sdk`).
- **What the probes pinned.** `tests/fixtures/webapi-meta-golden/` holds seven files (its README lists every case):
  - `csdl.txt`: every `EntityType` and `EntitySet` of `$metadata` on a fresh organization with the probe table `new_f6akinds`,
    which has one column per kind, a Customer column and a self lookup with the schema name `new_ParentId`: the EDM type per kind,
    the navigation names that depend on relationships (one per Customer target, the schema name of the self lookup, the activity
    lookups `regardingobjectid_account_email` and `partyid_contact`, the per-target navigations of
    `sdkmessageprocessingstep.eventhandler`, `queueitem.objectid`); then the same elements after a text column and a lookup are
    added (only the `new_f6akinds` elements change), and a POST and a GET that use them.
  - `records.txt`: a row of every kind by an all-columns GET (with and without the annotations) and by `$select` of each column;
    `$expand` one and two levels deep; paging; an `email` with its parties and a `queueitem`.
  - `writes.txt`: per kind a POST with a valid value and one with a value of the wrong JSON type (the 400 names the column's
    type); the binds of lookups, Customer navigations, the self lookup and the activity parties, and their 400s; the elastic POST,
    PATCH, GET and DELETE by key and partition, and `CreateMultiple`.
  - `queries.txt`: `$select`, `$filter`, `$orderby`, `$apply`, `$expand` and FetchXML on the probe table; the hidden column
    `audit.changedata` and the party list columns of `email` refused in `$select` and in every part of a FetchXML query, and absent
    from an all-columns GET.
  - `routes.txt`: `$ref` on one-to-many and many-to-many relationships, the file and image routes, a delta query, the elastic GET
    by key and partition, and an unknown entity set.
  - `operations.txt`: the operations that resolve a table by name: an entity-reference parameter, the entity parameter of
    `CreateMultiple` on an elastic table, a custom API's output `Entity`, InitializeFrom, AddToQueue, AddUserToRecordTeam,
    CalculateRollupField, RetrieveDuplicates and RetrieveRecordChangeHistory with a known and an unknown table, and a bound action
    per actions file on an unknown entity set.
  - `mcp.txt`: MCP's `query` and `create_record` on the same tables.

  Found while probing: a single-valued navigation property used as a path segment (`GET accounts(<id>)/primarycontactid`) answers
  400, where Dataverse reads the related record (pinned in `routes.txt`), and an ascending `$orderby` puts empty values first on
  SQL Server and last on PostgreSQL (the probe's ordered rows all hold a value, so the files are the same on both engines); both
  are now listed in [Known issues and limitations](../../known-issues.md). A PATCH of a party list column of an `email` answers a 400
  whose text leaves the bind name empty (tracked in issue #424). `$expand` of a Customer navigation (400, see
  [Supported queries](queries.md)) and date-only columns as `Edm.DateTimeOffset` were already documented.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 28 → 24 (`ODataEdmModelBuilder.cs`, `ODataExpand.cs`, `ODataQueryParser.cs`
  and `WebApiHiddenAttributes.cs` name no SDK namespace any more); the action and function files keep record and message types, so
  their count does not change; `Xrmd.Mcp` stays 8 and every other project as before. `tests/fixtures/sdk-free-assemblies.json` is
  unchanged: the Web API still references the SDK. At run time the Web API reads the model the store already holds instead of
  asking for SDK views, so it does less work. The tests gain `WebApiMetadataProbeTests` (about 20 seconds on SQL Server, 12 of them
  for the own-database `$metadata` case), `ODataModelLayerTests` and `WebApiMetadataViewTests`. The budget is the CI integration
  shards within 10% of the S.2f5c pull request run (#420), sum and slowest shard.

### The organization service's model door and the record JSON on the model (S.2f6b1)

S.2f6b1 gives the organization service a public door that takes and answers the model's own requests for the record
messages, moves the Web API's record JSON (`ODataJson`, `EntityCollectionJson`) to the model records, and puts the
entity-set routes (`EntitySetController`) on that door. It is the first part of S.2f6b. Nothing changes for a caller: every
Web API answer (status, the headers a route sets, the body bytes, `$batch` included), every fault (code, status, text and
which check comes first), every plug-in context, webhook body and queued job context, every MCP tool answer, every stored
row and every golden of earlier steps stays as it was. The new goldens in `tests/fixtures/webapi-record-golden/` were
captured on the code before the change. Pull request #425.

- **The split of S.2f6b.** Measured before the plan, the six files of S.2f6b hold 1,939 lines, about 120 of them naming an
  SDK record or message type: `EntitySetController.cs` 743 (31), `ODataJson.cs` 544 (42), `DeltaQuery.cs` 262 (13),
  `ElasticEndpoints.cs` 198 (17), `RefController.cs` 143 (13) and `EntityCollectionJson.cs` 49 (2). They reach the
  organization service through its SDK members on nine message paths (Create, Retrieve, Update, Upsert, Delete, the Web API
  query, Associate and Disassociate, RetrieveEntityChanges, the four bulk messages), and each path needs a model door that
  repeats the SDK edge's checks. The JSON writer and reader have 13 call sites outside the six files (MCP 3, the action and
  function files 10), and the flow connector calls 3 internals of `EntitySetController`. That is well over the ~500 lines
  and ~5 tasks at which earlier items were split, so S.2f6b is split by message path, the most used and simplest first:

  | Part | Scope |
  |---|---|
  | S.2f6b1 (done) | The model door for Create, Retrieve, Update, Upsert, Delete and the query; `ODataJson` and `EntityCollectionJson` on the model records, with SDK shims for the callers not moved; `EntitySetController` on the door and the model JSON (Web API 24 → 22) |
  | S.2f6b2 | The door for Associate, Disassociate, RetrieveEntityChanges and the four bulk messages (the elastic fan-out on the model); `RefController`, `DeltaQuery` and `ElasticEndpoints` on the door |

  The single-record messages and the query share one shape (one request, one pipeline run, the SDK edge's checks, then the
  run), carry every row the Web API writes and need the record JSON. The S.2f6b2 paths each carry rules of their own (the
  relationship forms, the change pages, the bulk chain) and none of them needs more of the JSON than S.2f6b1 moves. Not in
  S.2f6b1: the SDK members of `OrganizationService` (unchanged: SOAP, MCP, the CLI and the action and function files keep
  calling them); `RefController`, `DeltaQuery` and `ElasticEndpoints`, except two model overloads added to `ElasticEndpoints`
  (below); `MetadataController.cs` (S.2f6d).
- **The door.** It lives in the SDK-free `src/Xrmd.Core/OrganizationService.cs`. For each message it answers with the same
  faults as the SDK edge's branch for that message, with the same texts, and runs the request as every SDK member does (the
  change-set session, the pipeline's model entry). Without a mirror registered for the request, the model entry
  pairs it with today's typed SDK request of its name, so a step sees the same typed request (`CreateRequest`,
  `RetrieveRequest`, …) with the same parameters as through the SDK edge; the door builds each request with its parameters in
  the order the SDK edge sets them, so `InputParameters` keep their order:

  | Message | What the door reads (as the SDK edge) | Request built | Answer |
  |---|---|---|---|
  | Create | `Target` (a `Record`) and its values, as for a create; `SolutionUniqueName`; `SuppressDuplicateDetection`; `partitionId` | `Target`; `SolutionUniqueName` when a non-empty string; `SuppressDuplicateDetection` when present; `partitionId` when present | `id` and, when the run answered one, the session token |
  | Retrieve | `Target` (a `RecordReference`, by key or by id); `ColumnSet` (a `ColumnSelection`); `UnMaskedData` (refused when true); `partitionId` (key path) | `Target`, `ColumnSet`, then `partitionId` when present (key path) | `Entity`, the model record |
  | Update | `Target` and its values, as for an update; `SuppressDuplicateDetection`; `partitionId` | `Target`, `SuppressDuplicateDetection`, `partitionId` | the session token when answered |
  | Upsert | `Target`; on an elastic table the create-only refusal and the values as for a create; `SuppressDuplicateDetection` (standard tables); `partitionId` | `Target`, `SuppressDuplicateDetection` (standard tables), `partitionId`; marked create-only when asked | `RecordCreated` and `Target` |
  | Delete | `Target`, by key or by id; by id, the uninstall of a managed solution when the row is one (as before) | `Target`, `partitionId` (key path) | none |
  | Query | a null query | as before | the `RecordCollection` |

  The migration lock and the change-set rules apply to each message as at the SDK edge.

  Any other message name is refused with `NotSupportedException` ("The model door of the organization service does not take
  '<name>' yet: use the SDK member.") before any check; S.2f6b2 adds its messages. Only in-process callers reach the door, and
  the entity-set routes send only the door's names (below), so no public route reaches that refusal. The checks the door
  shares with the SDK edge became SDK-free private members of `OrganizationService.cs` that the SDK edge calls too, with their
  bodies unchanged (the change-set refusal by request name, the key test, the copy of `partitionId`). The door's public members:
  - `ExecuteAsync(Request, CancellationToken)`: the switch of the table above; names are compared ordinal, as the SDK switch
    compares them.
  - `UpsertAsync(Record target, bool createOnly, bool? suppressDuplicateDetection, CancellationToken)`: an `Upsert` with
    `Target` and, when not null, `SuppressDuplicateDetection`, create-only when asked (the Web API's PATCH).
  - `RetrieveRecordsAsync(QueryModel, CancellationToken)`: the model twin of the SDK `RetrieveMultipleAsync(QueryModel)`,
    which stays; it answers the `RecordCollection`.
  - `DeleteRecordAsync(string entityName, Guid id, CancellationToken)`: the Delete by id, the body the SDK
    `DeleteAsync(string, Guid)` had, on a model request; the SDK member now calls it, and its callers do not change.

  Answers read after a post-operation step are current: the model entry answers the model response the pipeline pairs with
  its typed SDK response, refilled from the steps' `OutputParameters` when a step read it, and the rows of a read are the
  core's own records. One exception, until S.2i: the pipeline builds the answer of a standard `Upsert` as a typed SDK response
  and leaves the model response unread, so the door reads that answer in through a private helper in the SDK half of
  `OrganizationService` (`Sdk/OrganizationService.Sdk.cs`), with the mirror the model entry registered for the request, the
  same way the pipeline's own standard Upsert does. `OrganizationService.cs` names no SDK type; the door depends on that helper,
  as its run already depends on the pipeline's SDK half.
- **The record JSON on the model, and its shims.** `ODataJson` and `EntityCollectionJson` are now `public static partial`
  classes. `src/Xrmd.WebApi/ODataJson.cs` and `EntityCollectionJson.cs` name no SDK type; `src/Xrmd.WebApi/Sdk/RecordJson.Sdk.cs`
  held the SDK half of both until S.2h2a removed it with its last caller (see [the section](#mcp-the-web-apis-last-sdk-shims-and-the-hierarchy-security-settings-on-the-model-s2h2a)). The writer and the reader keep their arms and their order; each SDK value test became the test of
  its model twin:

  | SDK value | Model value |
  |---|---|
  | `Entity`, `EntityReference`, `EntityCollection` | `Record`, `RecordReference`, `RecordCollection` |
  | `AliasedValue` (`EntityLogicalName`, `AttributeLogicalName`, `Value`) | `AliasedColumnValue` (the same names) |
  | `Money`, `OptionSetValue`, `OptionSetValueCollection` | `MoneyValue`, `ChoiceValue`, `ChoiceValues` |
  | `KeyAttributeCollection` | `Dictionary<string, object?>` (`RecordReference.KeyAttributes`, `Record.KeyAttributes`) |
  | `Entity.RowVersion`, `FormattedValues`, `GetAttributeValue<T>` | `Record.RowVersion`, `FormattedValues`, `GetValue<T>` |

  The model members are `ToJson(Record, …)` and the internal `ToRecordJson(Record, …)` (the same parameters as before),
  `ReadRecord(JsonObject, TableDefinition, IMetadataStore, bool replacePartyLists)`, which answers a `Record` (party lists as a
  `RecordCollection` of `activityparty`, an elastic bind as a `RecordReference` with its id and key attributes), the internal
  value switch `ValueJson`, and `EntityCollectionJson.ToJson(RecordCollection, …)`. The SDK shims keep their signatures, so no
  caller and no test changes: `ToJson(Entity, …)`, `ToRecordJson(Entity, …)` and `EntityCollectionJson.ToJson(EntityCollection,
  …)` convert with `SdkRecords.ToModel` and call their model twin, `FromJson(…)` answers `ReadRecord(…).ToSdk()`, and
  `ToJsonValue(object?)` keeps its body on SDK values. Who still calls them, and until when: `DeltaQuery` (S.2f6b2), the
  action and function files, including `ActionController`, `QueueActions`, `DuplicateDetectionActions`, `AuditEndpoints` and the
  three callers of `ToJsonValue` (`CustomApiJson`, `FunctionController`, `RollupActions`) (S.2f6c), and MCP's query and record tools (S.2h). Each shim goes with its last caller.
- **The entity-set routes on the door.** Every route of `EntitySetController` keeps its checks, texts and order; only the
  types and the calls change, and the file names no SDK type:
  - POST reads the body with `ReadRecord` and sends a `Create` (with `SolutionUniqueName` and `SuppressDuplicateDetection` as
    before) through `ExecuteAsync`; the session token is set by a new model overload `ElasticEndpoints.SetSessionToken(HttpContext,
    Response)`.
  - PATCH reads with `replacePartyLists: true`; an elastic key is set as `Record.KeyAttributes` by the new
    `ElasticEndpoints.RecordKey` (the primary key, then `partitionid`); the standard upsert goes through `UpsertAsync`, the
    elastic and `If-Match` update as an `Update` through `ExecuteAsync`.
  - DELETE sends an elastic `Delete` by key through `ExecuteAsync`, and a standard one through `DeleteRecordAsync`.
  - GET runs queries and FetchXML through `RetrieveRecordsAsync` and reads one row with a `Retrieve` (a `ColumnSelection`,
    with `versionnumber` appended last as `ColumnSet.AddColumn` appended it). A standard GET by id now goes through the door's
    Retrieve branch where it called the SDK `RetrieveAsync(string, Guid, ColumnSet)`; the branch's extra checks do nothing for
    this request (it carries no `UnMaskedData`, a Retrieve passes the migration lock and is no own-transaction message).
  - The requests the file builds are made in one place, from a private enumeration of the door's names (`Create`,
    `Retrieve`, `Update`, `Delete`), so a route can never send a name the door refuses.
  - The flow connector's internals (`CreateInternalRowAsync`, `DeleteInternalRowAsync`, `SnapshotAsync`) run a model `Create`
    or `Delete` through the pipeline's model entry with the same invocation context, and read a row with the core's
    `RetrieveRecordAsync` and the model writer. Their signatures name no SDK type and do not change, so the connector does not
    change.
- **Why nothing changes.** The door answers with the same faults as the SDK edge, with the same texts, and the model entry hands
  the steps the same typed request with the same parameters, so faults, plug-in contexts, webhook bodies and queued contexts
  stay; the core runs the same code on the same model request. The writer and the reader see the same column and pick the
  same arm on the twin of the same value, so every JSON body, 400 text and stored row stays; attribute order is the record's
  (the SDK copy of a read is made in the record's order, so the JSON written from the record has the order written from the
  copy before). No SDK member of the organization service changes its behaviour, so SOAP, MCP, the CLI and every SDK caller
  are untouched. At run time a Web API write builds a model request instead of an SDK request the edge read in, and a read
  writes the core's records instead of the SDK copies the boundary still makes for the steps: the same work; the JSON writer
  itself costs the same.
- **The tests.** No golden is regenerated and no existing test changes. New:
  - `WebApiRecordProbeTests` (integration): the six golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays`, `Values_are_todays`, `Queries_are_todays` and `Internal_rows_are_todays`, captured before any change;
    `Entity_set_routes_name_no_sdk_type`, which checks by reflection that no member of `EntitySetController` and of its nested
    and compiler-made types (closures, state machines) names an SDK type; and `Entity_set_routes_send_only_door_messages`,
    which checks that the names the routes send are exactly the four door names and that each passes the door's name filter.
  - `OrganizationModelDoorTests` (integration): `Door_answers_like_the_sdk_edge` runs each case through the door and through
    the SDK member and compares the outcome, the dumps of steps at 10, 20 and 40, the webhook bodies and the stored rows (the
    contexts, faults and steps cases, and the migration-lock cases on an organization of its own); `Door_takes_only_its_messages`
    and `Door_names_no_sdk_type`.
  - `RecordJsonTests` (`Xrmd.WebApi.Tests`): `Writer_writes_each_model_value` and `Reader_reads_the_model_twins`, against the
    JSON of `values.txt` and of today's SDK writer.
  - `WebApiRecordModelTests` (`Xrmd.Repository.Tests`): `Record_json_is_sdk_free` (`ODataJson.cs`, `EntityCollectionJson.cs`
    and `EntitySetController.cs` use no SDK namespace) and `Entity_set_routes_build_only_door_requests`.
- **What the probes pinned.** `tests/fixtures/webapi-record-golden/` holds six files (its README lists every case):
  - `contexts.txt`: the whole context at stages 10, 20 and 40, the webhook body and, for an asynchronous step, the queued
    context of each message the routes send: POST with `MSCRM.SolutionUniqueName` and `MSCRM.SuppressDuplicateDetection`,
    PATCH as upsert (creating, updating, `If-Match: *`, `If-None-Match: *`), GET by id, of the collection and with FetchXML,
    DELETE; on the elastic table POST, PATCH, GET and DELETE by key and partition.
  - `steps.txt`: a pre-operation step that sets a column on Create and Update, and a post-operation step that adds a column
    to the answer of Retrieve and RetrieveMultiple (with `$select`, `$expand` and FetchXML) or replaces it.
  - `faults.txt`: pairs of inputs that differ by one, each answered by the check that comes first; a change set with an
    elastic write; the same inputs through the organization service's SDK members.
  - `values.txt`: every arm of the JSON writer's value switch, the record writer, the collection writer and the reader.
  - `queries.txt`: FetchXML with a link and with aggregates, `$apply`, `$expand` with a secured column, paging and counts.
  - `internal.txt`: the flow connector's subscription rows, notifications and snapshots, and the DELETE of an unmanaged
    `solution` row.

  Found while probing, and now listed in [Known issues and limitations](../../known-issues.md): an elastic write in a `$batch`
  change set answers 400 and nothing of the change set is kept; `partitionId` on a standard table is a 400 on a Web API GET or
  DELETE of a row, while the organization service's `Retrieve` and `Create` accept it and ignore it. Three refusals that the
  topic pages already described are listed there too: `UnMaskedData` (see [Field-level security](../administrator/field-security.md#known-limits)),
  `If-None-Match: *` on an elastic table (see [Elastic tables](elastic-tables.md#writes)) and a step on `Upsert` that names a
  standard table (see [Plug-ins](plugins.md#steps-on-createmultiple-and-updatemultiple)). Three answers are not yet checked
  against Dataverse (tracked in issue #426): `If-Match` together with `If-None-Match` answers 400, FetchXML records carry no
  `@odata.etag`, and a PATCH as upsert that creates answers without `OData-EntityId` or `Location`.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 24 → 22 (`ODataJson.cs`, `EntityCollectionJson.cs` and
  `EntitySetController.cs` name no SDK namespace any more; `Sdk/RecordJson.Sdk.cs` is new); `Xrmd.Core` stays 16
  (`OrganizationService.cs` stays SDK-free) and every other project as before. `tests/fixtures/sdk-free-assemblies.json` is
  unchanged: the Web API still references the SDK. At run time the routes do the same work (above). The tests gain
  `WebApiRecordProbeTests` (about 9 seconds on SQL Server, 7.5 on PostgreSQL, no organization of its own),
  `OrganizationModelDoorTests` (about 15 to 18 seconds on SQL Server, with one organization of its own for the migration-lock
  cases), `RecordJsonTests` and `WebApiRecordModelTests`. The budget is the CI integration shards within 10% of the S.2f6a
  pull request run (#423), sum and slowest shard.

### Relations and change pages on the organization service's model door (S.2f6b2a)

S.2f6b2a lets the organization service's model door take Associate, Disassociate and RetrieveEntityChanges, and puts the
Web API's `$ref` routes (`RefController`) and its delta queries (`DeltaQuery`) on that door. It is the first part of S.2f6b2.
Nothing changes for a caller: every Web API answer (status, the headers a route sets, the body bytes, `$batch` included),
every fault (code, status, text and which check comes first), every plug-in context, webhook body and queued job context,
every MCP tool answer, every stored row and every golden of earlier steps stays as it was. The new goldens in
`tests/fixtures/webapi-relation-golden/` were captured on the code before the change. Pull request #427.

- **The split of S.2f6b2.** Measured before the plan, the three Web API files of S.2f6b2 hold 623 lines, 37 of them naming
  an SDK record or message type: `ElasticEndpoints.cs` 218 (14), `DeltaQuery.cs` 262 (10) and `RefController.cs` 143 (13).
  They reach the organization service on paths of different weight. Associate, Disassociate and RetrieveEntityChanges take
  the SDK edge's default branch, one pipeline run of the caller's own request, and the model already has every value they
  carry (`RecordReference`, `RecordReferenceCollection`, `RelationshipName`, `ColumnSelection`, `QueryPaging`,
  `RecordChanges`). The four bulk messages take two paths: the standard path (the targets prepared, each target validated,
  then one run) and the elastic fan-out (a loop of single requests on a request chain, whose answer is built from the singles'
  responses). Neither the preparation of the targets nor that answer has a model twin yet, and `ElasticEndpoints.ToRequest` is
  a public reader that answers typed SDK requests. So S.2f6b2 is split by path, the single-run messages first:

  | Part | Scope |
  |---|---|
  | S.2f6b2a (done) | The door takes Associate, Disassociate and RetrieveEntityChanges; `RefController` and `DeltaQuery` on the door (Web API 22 → 21) |
  | S.2f6b2b | The door takes the four bulk messages (the standard path and the elastic fan-out on the model, with model twins of the target preparation and of the fan-out's answer); `ElasticEndpoints` on the door, `ToRequest` kept as an SDK shim for its tests |

  The three messages of S.2f6b2a have the S.2f6b1 shape (the SDK edge's checks, then one run of one request) and need no new
  model member. The bulk path carries rules of its own (two branches, a request chain, per-target faults, two missing model
  twins, a public SDK-typed reader), so it gets a plan, probes and a gate of its own. Not in S.2f6b2a: `ElasticEndpoints` and
  the bulk messages of the door (S.2f6b2b); the SDK members of `OrganizationService` (unchanged: SOAP, MCP, the CLI and the
  action and function files keep calling them); `MetadataController.cs` (S.2f6d).
- **The door's three new messages.** On the code before the change, the SDK edge sends all three names to its default
  branch: the migration lock and the change-set rules, and one run of the caller's request. The door copies that branch. It
  adds the three names to its name filter (compared ordinal, as the S.2f6b1 names) and to its switch:

  | Message | Checks | Request run | Answer |
  |---|---|---|---|
  | Associate, Disassociate | the migration lock and the change-set rules, as for every door message | the caller's model request itself, with its parameters in the caller's order | the model entry's response as it is (no result) |
  | RetrieveEntityChanges | the same | the same | the model entry's response as it is: `EntityChanges` holds the page, a `RecordChanges` whose rows are the core's own records, refilled from the steps' `OutputParameters` when a step read it; a page a step left with no model twin stays the SDK object it is (below) |

  The door runs these requests as it runs every other message (the change-set session, the pipeline's model entry), so a
  step sees the same typed request with the same parameters as through the SDK edge, and the faults are the same, with the
  same texts, in the same order. Any other name keeps the S.2f6b1 `NotSupportedException` with its text unchanged; S.2f6b2b
  adds the bulk names. The door's XML documentation lists the eight names it takes. No public member is added:
  `OrganizationService.ExecuteAsync(Request, CancellationToken)` takes the three names, and nothing else in `src/Xrmd.Core`
  changes.
- **The `$ref` routes on the door.** Every check, text and order of `RefController` stays; only the types and the call
  change, and the file names no SDK type:
  - the target, the `@odata.id` reference and the related reference of a DELETE by key are `RecordReference`s;
    `RefController.ParseReference(IMetadataStore, string)` answers a `RecordReference` (its callers read `LogicalName` and
    `Id`, which the model type has, so `RefRoutingTests` does not change);
  - the requests are made in one place, from a private enumeration of the door's names (`Associate`, `Disassociate`), with
    `Target`, `Relationship` (a `RelationshipName`) and `RelatedEntities` (a `RecordReferenceCollection`) in the order the SDK
    request set them, and sent through `ExecuteAsync(Request, CancellationToken)`; the answer is not read, as before.
- **The delta queries on the door, and the page reader.** Every check, text, header and link of `DeltaQuery` stays:
  - the request is made in one place, from a private enumeration with the one name `RetrieveEntityChanges`, with
    `EntityName`, `DataVersion` (present, null on a first sync), `PageInfo` (a `QueryPaging` with the page size, the page
    number and the paging cookie) and `Columns`, in the order a step sees them today;
  - the columns are a `ColumnSelection` (the `$select` columns, the visible columns, or all columns), and `/$count` reads the
    primary id column only, as before;
  - the updated rows are written by the model `EntityCollectionJson.ToJson(RecordCollection, …)` of S.2f6b1, and the
    deletions are read from the removed items' ids.

  `DeltaQuery` is now an `internal static partial` class. `DeltaQuery.cs` names no SDK type; its SDK half,
  `src/Xrmd.WebApi/Sdk/DeltaQuery.Sdk.cs`, held one member, `PageOf(object?)` (since S.2h2a `PageOf` is in `DeltaQuery.cs`
  and the SDK copy is the converter's `SdkRecords.CopyChanges`; see [the section](#mcp-the-web-apis-last-sdk-shims-and-the-hierarchy-security-settings-on-the-model-s2h2a)), which reads the change page the door
  answers: a `RecordChanges` as it is; an SDK change page, which a post-operation step can leave with no model twin (an item
  with a null record, a value the model page does not carry, a type of the step's own), copied into a new `RecordChanges` item
  by item with its token, paging cookie and `MoreRecords`; a page whose list of changes is null fails, as before, with the
  same 500. The rest of the route runs on the model page as it ran on the SDK page, so such a page answers what it answered
  before in every case the probes pin. A shim rather than a refusal, because those pages are reachable today through a
  step, and refusing them would turn some of today's answers into errors. The shim goes with S.2i, when a step can no
  longer leave an SDK page (S.2h2a moved its SDK arm into the converter, which S.2i moves to the adapters).
- **Why nothing changes.** The door runs the SDK edge's branch for these names, with the same checks in the same order, and
  runs the caller's request itself, so the steps see the same typed request with the same parameters, and faults, plug-in
  contexts, webhook bodies and queued contexts stay. The routes build the same request with the same parameters in the same
  order, and write the same JSON from the twin of the same page (the model writer was shown equal to the SDK writer in
  S.2f6b1). No SDK member of the organization service changes, so SOAP, MCP, the CLI and every SDK caller are untouched. At
  run time a route builds a model request instead of an SDK request the edge read in, and the delta writes the core's
  records instead of the copies the boundary still makes for the steps: the same work.
- **The tests.** No golden is regenerated. One existing line changes: `OrganizationModelDoorTests.Door_takes_only_its_messages`
  named `Associate` among the names the door refuses; it now names `Assign`, which the door still refuses, and its summary
  lists the eight names the door takes. The test plug-in `BridgeProbePlugin` gains two modes, `related|add` and
  `relationship|replace`, for steps at stage 20 of Associate; no existing mode changes. New:
  - `WebApiRelationProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Pages_are_todays`, captured before any change; `Ref_and_delta_routes_name_no_sdk_type`, which
    checks by reflection that no member of `RefController` and `DeltaQuery` (and of their nested and compiler-made types)
    names an SDK type, `PageOf` excepted; and `Ref_and_delta_routes_send_only_door_messages`, which checks that the names the
    routes send pass the door's name filter and that the door answers each with the 400 of a missing parameter, never the
    refusal of a name it does not take.
  - `OrganizationRelationDoorTests` (integration): runs each case through the door and through the SDK member and compares
    the outcome, the request after the call, the dumps of steps at 10, 20 and 40, the webhook bodies, the queued jobs and the
    stored links and lookups (the contexts, faults and steps cases, and the migration-lock cases on an organization of its own).
  - `DeltaPageTests` (`Xrmd.WebApi.Tests`): `PageOf` on a model page, on an SDK page, on an item of no known kind, on a page
    with no list of changes and on a value that is no change page.
  - `WebApiRelationModelTests` (`Xrmd.Repository.Tests`): `RefController.cs` and `DeltaQuery.cs` use no SDK namespace and
    build only door requests, and the shim file declares only `PageOf`.
- **What the probes pinned.** `tests/fixtures/webapi-relation-golden/` holds four files (its README lists every case):
  - `contexts.txt`: the whole context at stages 10, 20 and 40, the webhook body and, for an asynchronous step, the queued
    context of each message the routes send: the `$ref` POST and DELETE (by key and with `$id=`) on an N:N, a 1:N, and the
    `systemuserroles_association` and `teammembership_association` relationships; a first sync, a delta with an update and a
    deletion, both pages of a delta read one row at a time, and `/$count` of a delta. It shows the parameters of each message
    in the order a step sees them: `Target`, `Relationship`, `RelatedEntities`; `EntityName`, `DataVersion`, `PageInfo`,
    `Columns`.
  - `steps.txt`: a pre-operation step that appends a related record or replaces the relationship of an Associate, and a
    post-operation step that changes, drops, replaces or extends the change page of RetrieveEntityChanges, each read by a
    delta with and without `$select` and by `/$count`.
  - `faults.txt`: pairs of inputs that differ by one, each answered by the check that comes first; a `$batch` change set
    with a `$ref` POST; the same messages through the organization service's SDK members under the migration lock and in a
    change set.
  - `pages.txt`: a secured column, a `$select` naming the party list column `to` of `email` or a column the table does not
    have, a row created and deleted between two tokens, rows whose primary column is null, formatted values, and
    `$count=true` on a delta and a first sync.

  Found while probing: the row "Elastic table writes in a change set" of [Known issues and limitations](../../known-issues.md)
  now says which requests the refusal looks at: a `$ref` POST on a 1:N relationship from a standard table to an elastic table
  is not refused in a change set. Three answers are not yet checked against Dataverse (tracked in issue #428, to be
  verified against Dataverse): a `$ref` DELETE of a pair that is not linked answers 204, the messages registered steps see
  for a `$ref` on a 1:N relationship, and that `$ref` POST in a change set.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 22 → 21 (`RefController.cs` and `DeltaQuery.cs` name no SDK
  namespace any more; `Sdk/DeltaQuery.Sdk.cs` is new); `Xrmd.Core` stays 16 (`OrganizationService.cs` stays SDK-free) and
  every other project as before. `tests/fixtures/sdk-free-assemblies.json` is unchanged. At run time the routes do the same
  work (above). The tests gain `WebApiRelationProbeTests` (about 10 to 15 seconds on SQL Server on a fresh database, most of
  it making its tracked table, and about 3 seconds once the table exists; about 8 to 10 seconds on PostgreSQL; no
  organization of its own), `OrganizationRelationDoorTests` (one organization of its own for the migration-lock cases),
  `DeltaPageTests` and `WebApiRelationModelTests`. The budget is the CI integration shards within 10% of the S.2f6b1 pull
  request run (#425), sum and slowest shard.

### The bulk actions on the organization service's model door (S.2f6b2b)

S.2f6b2b lets the organization service's model door take CreateMultiple, UpdateMultiple, UpsertMultiple and DeleteMultiple,
and puts the Web API's bulk actions bound to an entity set (`ElasticEndpoints`) on that door. It is the second and last part
of S.2f6b2, so S.2f6b2 and S.2f6b are done. Nothing changes for a caller: every Web API answer (status, the headers a route
sets, `x-ms-session-token` included, the body bytes, `$batch` included), every fault (code, status, text, error details and
their annotation), every plug-in context, webhook body and queued job context, every MCP tool answer, every stored row and
every golden of earlier steps stays as it was. The new goldens in `tests/fixtures/webapi-bulk-golden/` were captured on the
code before the change. Pull request #429.

- **The scope, and why there is no split.** Measured before the plan, `Xrmd.WebApi` counted 21 files that name an SDK type.
  Of these, only `ElasticEndpoints.cs` (218 lines, 14 of them naming an SDK type) belongs to the record routes: the four bulk
  actions bound to an entity set are its only routes, and no other Web API file maps a bulk message. The others are actions,
  functions and files (S.2f6c), metadata (S.2f6d), SOAP (S.2h) and the two shims of S.2f6b (S.2i). The work, about the size
  of S.2f6b2a with one set of probes, is one item: no split. Not in S.2f6b2b: the SDK members of `OrganizationService` and
  the SDK edge's bulk branch (unchanged: SOAP, MCP, the CLI and the action and function files keep calling them);
  `ActionController.cs` beyond one model reader (below; the file moves with S.2f6c); `CosmosQueryFunction.cs` (a function,
  S.2f6c).
- **The door's four new messages.** The door adds the four canonical names to its name filter (compared ordinal, as every
  door name, so a name in another casing such as `createMultiple` keeps the `NotSupportedException`) and runs the SDK edge's
  bulk branch on the model, with the same checks, the same texts and the same order. The migration lock applies as for every
  door message; the targets are prepared (`BulkTargets.Prepare`: `Targets` read, one known table, an UpsertMultiple naming an
  id twice refused, an UpdateMultiple's repeated ids dropped); then one of two paths runs. In an open change set, each single
  of the fan-out on an elastic table is refused as any elastic write is, and the failures are listed in the error details:

  | Path | When | What runs | Answer |
  |---|---|---|---|
  | Standard | CreateMultiple, UpdateMultiple and UpsertMultiple on a standard table | each target of a CreateMultiple or an UpdateMultiple validated in place, `SuppressDuplicateDetection` and `partitionId` carried, then one pipeline run of the prepared request, all or nothing | the model entry's response: CreateMultiple `Ids`, a `Guid` array in target order; none for the other two |
  | Fan-out | the four messages on an elastic table, and DeleteMultiple on any table | each target as its single-record message (`ElasticBulkMessages.ExecuteAsync`), checked (`ValidateBulkSingle`) and run on one request chain; a failed target does not stop the others, and the first failure answers with `Plugin.BulkApiErrorDetails` listing every failed target | the model `BulkTargets.Response` of the singles' answers, with the session token of the last write (none for DeleteMultiple) |

  On a standard table DeleteMultiple keeps its refusal, unchanged. The singles of the fan-out hold the caller's own model
  targets, so the checks' in-place changes are the caller's, as the SDK edge changes the caller's entities. The request
  chain of the fan-out has one SDK-side helper, `DoorBulkTwins` in the SDK half of `OrganizationService`
  (`src/Xrmd.Core/Sdk/OrganizationService.Sdk.cs`): it keeps the caller's targets sharing values as at the SDK edge, so a
  value several targets hold is one value on the chain, and a step's change to it in place reaches every target that holds
  it, as it reaches every target of an SDK caller. It stays until S.2i. Any other name keeps the S.2f6b1
  `NotSupportedException` with its text unchanged. The door's XML documentation lists the twelve names it takes and the two
  paths. No public member is added: `OrganizationService.ExecuteAsync(Request, CancellationToken)` takes the four names.
- **Model twins in `BulkTargets`.** `src/Xrmd.Pipeline/Bulk/BulkTargets.cs` gains the model half of the preparation and of
  the fan-out's answer; the SDK half's code (`Sdk/MergeStages.Sdk.cs`) does not change (only a sentence of its XML documentation is
  corrected), and both halves use the same private texts,
  so they fault alike:
  - `Prepare(Request, IMetadataStore, out TableDefinition)`: the SDK body line for line on the model. It answers a request of
    the canonical name with the caller's `RequestId` and a new `RecordCollection` named after the table that holds the kept
    targets (the caller's instances), or the caller's request itself for DeleteMultiple. Every other member of that
    collection has the value a new SDK collection has (`TotalRecordCount` 0, `MoreRecords` false, no paging cookie), so a step
    sees the same `Targets`.
  - `Response(string, IReadOnlyList<Response?>)`: CreateMultiple `Ids` (the singles' `id` in order); UpsertMultiple
    `Results`, one `Upsert` response per single; UpdateMultiple and DeleteMultiple an empty response; the name is the
    canonical one.
- **The route on the door, and its reader.** Every check, text and order of `ElasticEndpoints` stays; only the types and the
  call change, and the file names no SDK type:
  - the requests are made in one place, `DoorRequest`, from a private enumeration of the four door names (`DoorMessage`),
    and sent through `ExecuteAsync(Request, CancellationToken)`; the session token is set by the model overload
    `SetSessionToken(HttpContext, Response)` of S.2f6b1, and CreateMultiple's ids are read from `Ids`;
  - the private `ReadTargets` reads the body as before, on the model: each target with `ActionController.ReadRecord`, an
    UpdateMultiple target with an id and a `partitionid` named by its key (`RecordKey`, the primary key then `partitionid`),
    DeleteMultiple's targets as a `RecordReferenceCollection`, the others as a `RecordCollection` named after the table;
  - `ToRequest(string, TableDefinition, JsonObject, IMetadataStore)` now answers that model request; an action that is none
    of the four keeps its `ArgumentOutOfRangeException` ("Not a bulk action."), thrown after the targets are read, as before;
  - the SDK members `Key` and `SetSessionToken(HttpContext, OrganizationResponse)` are removed (no caller is left).

  The S.2f6b2a table above says `ToRequest` would be kept as an SDK shim for its tests. That changed: its only callers are
  four tests of `ElasticRoutingTests`, and a public SDK member kept alive by tests alone would keep `ElasticEndpoints.cs` an
  SDK file, and the counter at 21, with no product caller. The four tests read the same values on the model request. The
  S.2f6b2a section is left as written, as the record of that plan.

  `ActionController.ReadRecord(string, string, JsonNode, IMetadataStore, string?)` is the new internal model reader of one
  record of an action's body: the body of `ReadEntity` on the model, with the same texts, `ODataJson.ReadRecord` instead of
  `FromJson`, and the primary key copied to `Record.Id`. `ReadEntity` is now its one-line SDK shim, so `ReadEntities` and
  `CustomApiJson` do not change. `ActionController.cs` stays an SDK file until S.2f6c.
- **Why nothing changes.** The door runs the SDK edge's bulk branch with the same checks in the same order, on model twins
  whose texts are the shared ones. On the standard path the pipeline's model entry pairs the prepared request with the same
  request type (a plain request named after the message), and the steps see the same `Targets` members; the singles of the
  fan-out are the same model singles the S.2f5b loop builds, on a request chain of the same kind. The route reads the same
  targets with the same reader and builds the same values (the key in the same order, the same table name). No SDK member of
  the organization service changes, so SOAP, MCP, the CLI and every SDK caller are untouched. At run time the route builds
  model targets instead of SDK targets the edge read in, and the fan-out crosses each target once on its chain: the same work
  or less.
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values:
  - `OrganizationModelDoorTests.Door_takes_only_its_messages` named `CreateMultiple` among the names the door refuses; it now
    names `createMultiple`, which the door still refuses (names are compared ordinal), and its summary lists the twelve names.
  - `WebApiRelationModelTests.DoorNames` gains the four bulk names, its reason says "twelve", and it is `internal` so
    `WebApiBulkModelTests` reuses it.
  - `ElasticRoutingTests`: `CreateMultiple_reads_typed_targets`, `UpdateMultiple_names_each_row_by_id_and_partition`,
    `UpsertMultiple_keeps_the_partition_value` and `DeleteMultiple_reads_references_by_key` read the model request (`Name`,
    `RecordCollection.EntityName` and `Records`, `Record.Id`, `KeyAttributes` and `Attributes`,
    `RecordReferenceCollection`) with the same expected values; `Invalid_bulk_body_is_400` does not change.

  New:
  - `WebApiBulkProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Answers_are_todays`, captured before any change; `Bulk_routes_name_no_sdk_type`, which checks by
    reflection that no member of `ElasticEndpoints` (and of its nested and compiler-made types) names an SDK type; and
    `Bulk_routes_send_only_door_messages`, which checks that the names the route sends pass the door's name filter.
  - `OrganizationBulkDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_bulk` runs each case through the door and
    through the SDK member and compares the outcome, the error details, the session token, the caller's targets after the
    call, the dumps of steps at 10, 20 and 40, the webhook bodies, the queued jobs and the stored rows (the contexts, steps,
    faults and answers cases, and the migration-lock cases on an organization of its own); `Bulk_names_pass_the_door_filter`;
    and `Elastic_singles_answer_as_the_bulk_answer_reads_them`, which pins the singles' answers the model `Response` reads.
  - `BulkTargetsModelTests` (`Xrmd.Pipeline.Tests`): `Prepare_matches_the_sdk_prepare` and
    `Response_matches_the_sdk_response`, which compare the model twins with the SDK half on every case, member by member.
  - `ActionRecordReaderTests` (`Xrmd.WebApi.Tests`): `Read_record_is_the_model_twin_of_read_entity`, 23 bodies (12 read, 11
    refused), against the reading before the change.
  - `WebApiBulkModelTests` (`Xrmd.Repository.Tests`): `Bulk_routes_are_sdk_free` (`ElasticEndpoints.cs` uses no SDK
    namespace) and `Bulk_routes_build_only_door_requests`.
- **What the probes pinned.** `tests/fixtures/webapi-bulk-golden/` holds four files (its README lists every case):
  - `contexts.txt`: the whole context at stages 10, 20 and 40, the webhook body and, for an asynchronous step, the queued
    context of each action: CreateMultiple, UpdateMultiple and UpsertMultiple on a standard table; the four actions on an
    elastic table, with and without `partitionid`, and an UpdateMultiple by key.
  - `steps.txt`: a pre-operation step of a standard CreateMultiple and UpdateMultiple that empties `Targets`, adds a target,
    repeats one, removes one or gives one another id; on an elastic table a step that changes a choice in place and a step that sets a
    column; through the organization service, the caller's targets after the call.
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each action in a `$batch` change
    set; the same actions through the organization service's SDK member under the migration lock and in a change set.
  - `answers.txt`: CreateMultiple `Ids` in target order, the session token of the last write, and the answers of
    UpdateMultiple, UpsertMultiple and DeleteMultiple.

  Found while probing: a bound bulk action in a `$batch` change set is refused by the batch with 400 ("cannot run in a
  change set"), on standard and elastic tables alike, for the four actions. [Bulk operations](bulk-operations.md#web-api-batch)
  now says so, where it said a change set can hold actions, and the row "Elastic table writes in a change set" of
  [Known issues and limitations](../../known-issues.md) is restated with that outcome. That answer and others the probes pinned
  (an UpdateMultiple or an UpsertMultiple naming one id twice, the error details of an elastic CreateMultiple with a refused
  target, a key on the bound route, among others) are not yet checked against Dataverse (tracked in issue #430, to be
  verified against Dataverse).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 21 → 20 (`ElasticEndpoints.cs` names no SDK namespace any more; no
  file enters); `Xrmd.Pipeline` stays 20 (`BulkTargets.cs` stays SDK-free); `Xrmd.Core` stays 16 (`OrganizationService.cs`
  stays SDK-free) and every other project as before. `tests/fixtures/sdk-free-assemblies.json` is unchanged. The source
  change is about 300 lines added and 70 removed in five files. At run time the route does the same work or less (above). The
  tests gain `WebApiBulkProbeTests` (about 11 seconds on SQL Server on a fresh database, most of it making its probe tables,
  and about 5 seconds once they exist; about 10 seconds on PostgreSQL; no organization of its own),
  `OrganizationBulkDoorTests` (about 16 to 18 seconds on SQL Server and 8 to 10 on PostgreSQL, with one organization of its
  own for the migration-lock cases), `BulkTargetsModelTests`' two cases, `ActionRecordReaderTests` and
  `WebApiBulkModelTests`. The budget is the CI integration shards within 10% of the S.2f6b2a pull request run (#427), sum
  and slowest shard.

### The record team, role privilege, queue, email and workflow operations on the organization service's model door (S.2f6c1)

S.2f6c1 lets the organization service's model door take thirteen more messages and puts five Web API action files on that
door: AddUserToRecordTeam and RemoveUserFromRecordTeam (`RecordTeamActions`), AddPrivilegesRole and RemovePrivilegeRole
(`RolePrivilegeActions`), AddToQueue, RemoveFromQueue, RouteTo, AddPrincipalToQueue, PickFromQueue, ReleaseToQueue and the
function RetrieveUserQueues (`QueueActions`), SendEmail (`EmailActions`) and ExecuteWorkflow (`ExecuteWorkflowAction`). It is
the first part of S.2f6c. Nothing changes for a caller: every Web API answer (status, the headers a route sets, the body
bytes, `$batch` included), every fault (code, status and text), every plug-in context, webhook body and queued job context,
every workflow run, every stored row and every golden of earlier steps stays as it was. The new goldens in
`tests/fixtures/webapi-action-golden/` were captured on the code before the change. Pull request #434.

- **The scope, and the split of S.2f6c.** Measured before the plan, `Xrmd.WebApi` counted 20 files that name an SDK type.
  Four are not S.2f6c's: `MetadataController.cs` (S.2f6d), `OrganizationSoapEndpoint.cs` (SOAP, S.2h/S.2i; removed in S.2r1) and the two
  shims of S.2f6b, `Sdk/DeltaQuery.Sdk.cs` and `Sdk/RecordJson.Sdk.cs` (planned for S.2i, removed in S.2h2a). The other 16 are the files, actions and
  functions: about 6,100 lines, about 290 of them naming an SDK type, about five times S.2f6b2b. They reach the organization
  service on four kinds of branch of its SDK edge, and each kind needs different work at the door:

  | Kind of branch at the SDK edge | Messages the Web API sends | What the door needs |
  |---|---|---|
  | Default: one pipeline run of the caller's request | the record team, role privilege and queue messages, SendEmail, ExecuteWorkflow; GrantAccess, ModifyAccess, RevokeAccess; the file block messages; the duplicate detection messages; ExecuteCosmosSqlQuery; RetrieveExchangeRate, GetTrackingTokenEmail, DeleteFile; custom APIs (any name the catalog knows) | the names, on the branch the door already runs for Associate; custom APIs need a rule for names the door cannot list |
  | A branch of its own on collaborators that take model requests | CalculateRollupField, WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom, RetrieveUnpublished, the access reads, the audit messages, RetrieveFormattedImportJobResults | the branch copied on the model |
  | A branch of its own on collaborators that take SDK requests only | the time zone messages, the autonumber messages, the solution messages, the metadata writes (InsertOptionValue, PublishXml, AddSolutionComponent, …) | model twins of those collaborators first |
  | Door messages already | Retrieve and Update of the file routes | none |

  So S.2f6c is split by branch, the default branch first; each later part is measured again when it is planned:

  | Part | Web API files | Door work | `Xrmd.WebApi` counter |
  |---|---|---|---|
  | S.2f6c1 (this section) | `RecordTeamActions`, `RolePrivilegeActions`, `QueueActions`, `EmailActions`, `ExecuteWorkflowAction` | thirteen names on the default branch | 20 → 15 |
  | S.2f6c2 | `FileEndpoints`, `FileDownloads` | the file block messages on the default branch | 15 → 13 |
  | S.2f6c3 | `RollupActions`, `CosmosQueryFunction`, `DuplicateDetectionActions`, `CustomApiEndpoints`, `CustomApiJson` | the CalculateRollupField branch; the duplicate messages and ExecuteCosmosSqlQuery on the default branch; a rule for custom API names | 13 → 8 |
  | S.2f6c4 | `FunctionController`, `AuditEndpoints`, `AccessActions` | the read branches, the access reads and the audit branch; GrantAccess, ModifyAccess and RevokeAccess on the default branch; the time zone twin | 8 → 5 |
  | S.2f6c5 | `ActionController` | the solution, autonumber and metadata-write branches on new model twins; may be split again | 5 → 3 (S.2r1 removed one file; S.2f6c5c the other) |

  These five files come first because their thirteen messages all take the SDK edge's default branch (none is a bulk,
  rollup, time zone, access-read, audit, autonumber, metadata, solution or other named message, and none runs in a
  transaction of its own), so the door needs no new branch, only names; their values all have model twins
  (`RecordReference`, `Record`, `RecordCollection`, `PrivilegeGrant` and `PrivilegeScope`, `Guid`, `bool`, `string`); and
  they share no helper with another S.2f6c file (`QueueActions` calls `AuditEndpoints.SplitTopLevel`, a string splitter
  that names no SDK type). Not in S.2f6c1: the SDK members of `OrganizationService` and its default branch (unchanged: SOAP,
  MCP, the CLI and the other action files keep calling them); `CoreResponses.TypedRequest` (below); the record JSON shims
  (`Sdk/RecordJson.Sdk.cs` keeps every member; only its comment's list of callers loses `QueueActions`; S.2h2a removed the
  file).
- **The door's thirteen new names: the default branch it already has.** The SDK edge runs each of the thirteen names on its
  `default:` branch: the shared checks (the migration lock, which RetrieveUserQueues, a read, passes; the change-set check,
  which refuses none of them by name), then one pipeline run of the caller's request read in, answered with the SDK twin
  of the model response. The door already ran Associate, Disassociate and RetrieveEntityChanges that way (S.2f6b2a). These
  three names and the thirteen new ones are now one set, `DefaultBranchMessages` in `src/Xrmd.Core/OrganizationService.cs`
  (compared ordinal), and the door runs every name of the set on that branch: the same checks and the same run as through
  the SDK edge, the caller's request itself through the pipeline's model entry, answered with the model entry's response as
  it is (read in when it is an unread shell, so ExecuteWorkflow's answer holds `Id`). The pipeline's refusal of an elastic
  `Target` in a change set runs inside that run, on both paths alike. The name filter takes the nine names of their own
  branch (Create, Retrieve, Update, Delete, Upsert and the four bulk names) or a name of the set; any other name, and any of
  these in another casing (`addToQueue`), keeps the S.2f6b1 `NotSupportedException` with its text unchanged. The door's XML
  documentation lists the 25 names it takes. No public member is added, and `OrganizationService.cs` stays SDK-free.
- **The request type a step is handed.** The SDK edge hands the pipeline the caller's typed request (`AddToQueueRequest`,
  …). The door's model request has no typed twin, so the model entry pairs it with `CoreResponses.TypedRequest(name)`:
  `AddToQueueRequest` for AddToQueue and a plain request of the name for the other twelve. A step, a webhook and a queued
  job read only the parameters, and the on-demand workflow reads only the request's parameters, so the type is not seen.
  The probes confirmed it before any change: each name run through the pipeline's model entry with a model request and
  through the SDK member gave the same contexts at stages 10, 20 and 40, the same webhook body, the same queued context
  and, for ExecuteWorkflow, the same job and the same workflow writes. `CoreResponses.TypedRequest` also serves requests the
  core issues itself, so it is not changed.
- **The parameters keep their order.** The request each route built was a typed SDK request whose constructor sets some
  parameters itself, in an order the route does not choose; a step's `InputParameters` and a webhook body list them in that
  order. Each route's model request carries the same parameters, in the same order, with values whose SDK twins are the old
  values, as observed on the code before the change (the constructor's parameters first, then those the route adds):

  | Message | Parameters, in order |
  |---|---|
  | AddUserToRecordTeam, RemoveUserFromRecordTeam | `Record`, `TeamTemplateId`, `SystemUserId` |
  | AddPrivilegesRole | `RoleId`, `Privileges` |
  | RemovePrivilegeRole | `RoleId`, `PrivilegeId` |
  | SendEmail | `EmailId`, `IssueSend`, then `TrackingToken` when given |
  | ExecuteWorkflow | `EntityId`, `WorkflowId` |
  | AddToQueue | `Target`, `DestinationQueueId`, then `SourceQueueId` and `QueueItemProperties` when given |
  | RemoveFromQueue, ReleaseToQueue | `QueueItemId` |
  | RouteTo | `Target`, `QueueItemId` |
  | AddPrincipalToQueue | `QueueId`, `Principal` |
  | PickFromQueue | `QueueItemId`, `WorkerId`, `RemoveQueueItem` |
  | RetrieveUserQueues | `UserId`, `IncludePublic` |

  The values: an `EntityReference` is a `RecordReference` with the same name and id; AddPrincipalToQueue's `Principal` a
  `Record` with no column; each `RolePrivilege` a `PrivilegeGrant` (the privilege id, no name, the business unit,
  `Guid.Empty` when none is given, and the depth); a `PrivilegeDepth` a `PrivilegeScope` (the same member names and
  numbers, 0 to 3, so the accepted `Depth` values and the texts do not change); `QueueItemProperties` the record that
  `ODataJson.ReadRecord` reads from the body, as before without the conversion to an SDK entity.
- **The five files on the door.** Every check, text and order stays; only the types and the call change, and the five
  files name no SDK type. In each file:
  - the requests are made in one place, `DoorRequest`, from a private enumeration of the file's door names
    (`DoorMessage`), and sent through `OrganizationService.ExecuteAsync(Request, CancellationToken)`;
  - the part of each handler after the bound id and the body are read is an internal builder that answers the model
    request, so the handler's order (bound segment, body, parameter checks, request) is unchanged:
    `RecordTeamActions.ToRequest(string, Guid, JsonObject, IMetadataStore)` (an action that is none of its two throws
    `ArgumentOutOfRangeException`), `RolePrivilegeActions.ToRequest(string, Guid, JsonObject)`,
    `EmailActions.ToSendEmail(Guid, JsonObject)` and `ExecuteWorkflowAction.ToRequest(Guid, JsonObject)`; `QueueActions`'
    seven public `Parse*` members keep their names and parameters and answer the model request;
  - the answer is read from the model response: `AccessTeamId`, `QueueItemId` and `Id` as a `Guid`, `Subject` as a
    `string`, RetrieveUserQueues' `EntityCollection` as a `RecordCollection` written by the model
    `EntityCollectionJson.ToJson` with the same arguments (shown equal to the SDK writer in S.2f6b1), the test for columns
    the caller cannot read on its `Records`;
  - the readers of a reference answer a `RecordReference`, the reader of `Privileges` a `PrivilegeGrant` array, the reader
    of `Depth` a `PrivilegeScope`;
  - `ExecuteWorkflowAction`'s constant `Name` is now `Action`, so the only `Name =` of the file is `DoorRequest`'s.
- **Why nothing changes.** The door runs the SDK edge's default branch for these names with the same shared checks in the
  same order, and runs the caller's request itself through the same model entry; the request carries the same parameters in
  the same order with values whose SDK twins are the old values; the request type is not read. The routes read the same
  body with the same checks and texts, and write the same JSON from the twin of the same answer. No SDK member of the
  organization service changes, so SOAP, MCP, the CLI and every SDK caller are untouched. At run time the route builds a
  model request instead of an SDK request the edge read in: the same work or less.
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values:
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary lists the 25 names; the names it checks the door
    refuses (`Assign`, `WhoAmI`, `RetrieveMultiple`, `create`, `createMultiple`) are all still refused.
  - `WebApiRelationModelTests.DoorNames` gains the thirteen names, and the reason "the door takes these twelve names"
    there and in `WebApiBulkModelTests.Bulk_routes_build_only_door_requests` is now "the door takes these names".
  - `QueueActionTests` (`Xrmd.WebApi.Tests`): each test that read a typed SDK request reads the model request's parameter of
    the same name (`(RecordReference)request["Target"]`, `(Guid)request["QueueItemId"]`, …) with the same expected value;
    the fault tests do not change. The public `Parse*` members answer the model request rather than staying SDK shims
    because their only callers outside the file are these tests (as `ElasticEndpoints.ToRequest` in S.2f6b2b).

  New:
  - `WebApiActionProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Answers_are_todays`, captured before any change; `Action_routes_name_no_sdk_type`, which
    checks by reflection that no member of the five classes (and of their nested and compiler-made types) names an SDK type;
    and `Action_routes_send_only_door_messages`, which checks that the names each route sends pass the door's name filter.
  - `OrganizationActionDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_actions` runs each case through the
    door and through the SDK member and compares the answer or the fault, the caller's request after the call, the dumps of
    steps at 10, 20 and 40, the webhook bodies, the queued jobs and the stored rows (the contexts, faults and steps cases,
    the thirteen messages in an open change set, AddToQueue of an elastic row there, and the thirteen under the migration
    lock, held by an organization service of the test's own so the shared organization is never locked);
    `Action_names_pass_the_door_filter`, which also checks that each name in another casing keeps the
    `NotSupportedException`.
  - `ActionDoorRequestTests` (`Xrmd.WebApi.Tests`): `Requests_are_the_model_twins_of_todays` and
    `Queue_requests_are_the_model_twins_of_todays` compare each builder's request, for accepted and refused bodies, with
    `SdkMessages.ToModel` of the typed request built as before, key by key in order, and the fault code and text of each
    refused body; `Record_team_builder_takes_only_its_actions`.
  - `WebApiActionModelTests` (`Xrmd.Repository.Tests`): `Action_routes_are_sdk_free` (the five files use no SDK namespace)
    and `Action_routes_build_only_door_requests`.
- **What the probes pinned.** `tests/fixtures/webapi-action-golden/` holds four files (its README lists every case):
  - `contexts.txt`: the whole context at stages 10, 20 and 40, the webhook body and the queued context of an asynchronous
    step for the operations: with and without each optional input (`BusinessUnitId`, `SourceQueue`, `QueueItemProperties`
    with a choice, a lookup and a date, `TrackingToken`, `IncludePublic` inline and as a parameter alias), SendEmail with
    `IssueSend` false and true, ExecuteWorkflow of a background workflow (the queued job) and of a real-time one;
  - `steps.txt`: a pre-operation step that replaces an input and a post-operation step that replaces an output or sets a
    column on each row of RetrieveUserQueues' answer: what is stored and what the route answers;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each operation in a `$batch`
    change set followed by a request that fails, and alone in a change set; through the organization service's SDK member,
    the operations under the migration lock and in a change set;
  - `answers.txt`: `AccessTeamId`, `QueueItemId`, `Subject` (set and null), `Id` (the job, and the empty id of a real-time
    workflow), the 204 of the no-content operations, and RetrieveUserQueues' rows (private and public queues, with a column
    the caller cannot read).

  Found while probing, all as before the change (the administrator's outcomes; each other caller's is in `faults.txt`):
  ten of the operations run in a `$batch` change set and are rolled back with it (the two record team, the two role
  privilege and the six queue writes); SendEmail and ExecuteWorkflow are refused there by the batch with 400 ("… cannot run
  in a change set: only record writes, $ref and actions can.") and run outside a change set, and RetrieveUserQueues, a
  function, is refused there as every GET is. RouteTo a user routes to the user's
  default queue, and a user without one answers 400. AddPrivilegesRole accepts `Depth` as a member name in any casing
  (`"local"`) or as a number from 0 to 3, and refuses a combined value (`"Local,Deep"`) and a number out of range.
  RemovePrivilegeRole's `Privilege` and PickFromQueue's `SystemUser` are taken without `@odata.type`. These answers are not
  yet checked against Dataverse (#435).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 20 → 15 (`RecordTeamActions.cs`, `RolePrivilegeActions.cs`,
  `EmailActions.cs`, `ExecuteWorkflowAction.cs` and `QueueActions.cs` name no SDK namespace any more; no file enters);
  `Xrmd.Core` stays 16 (`OrganizationService.cs` stays SDK-free) and every other project as before.
  `tests/fixtures/sdk-free-assemblies.json` is unchanged. The source change is about 270 lines added and 120 removed in seven
  files. At run time the routes do the same work or less (above). The tests gain `WebApiActionProbeTests` (about 18 seconds
  on SQL Server, about 21 when it makes the elastic probe table, and about 12 seconds on PostgreSQL; no organization of its
  own), `OrganizationActionDoorTests` (about 39 seconds on SQL Server and 27 on PostgreSQL, no organization of its own),
  `ActionDoorRequestTests` and `WebApiActionModelTests`. The budget is the CI integration shards within 10% of the S.2f6b2b
  pull request run (#429), sum and slowest shard.

### The file operations on the organization service's model door (S.2f6c2)

S.2f6c2 lets the organization service's model door take the five file block messages and puts the Web API's file routes
and the image download on that door: `FileEndpoints` (`PATCH` of a file or image column as a single request and as a
chunked upload, `GET` of the property, `DELETE`), `FileDownloads` with `BlockDownload` (`GET $value`, the thumbnail) and
the host's `/Image/download.aspx` (`ImageDownloadEndpoint`). It is the second part of S.2f6c. Nothing changes for a
caller: every Web API and `/Image/download.aspx` answer (status, the headers a route sets, the body bytes, `$batch`
included), every fault (code, status and text), every upload and download session, every blob and `fileattachment` row,
every plug-in context, webhook body and queued job context, every stored row and every golden of earlier steps stays as it
was. The new goldens in `tests/fixtures/webapi-file-golden/` were captured on the code before the change. Pull request
#436.

- **The scope, measured.** Before the change `Xrmd.WebApi` counted 15 files that name an SDK type and `Xrmd.Host` 5. The
  two Web API files of this step have 746 lines, about 20 of them naming an SDK type:

  | File | Lines | Requests sent |
  |---|---|---|
  | `FileEndpoints.cs` | 563 | InitializeFileBlocksUpload, UploadBlock, CommitFileBlocksUpload; Retrieve (the property read) and Update (the delete) |
  | `FileDownloads.cs` (with `BlockDownload`) | 183 | InitializeFileBlocksDownload, DownloadBlock; the thumbnail through the SDK member `RetrieveAsync(string, Guid, ColumnSet)` |

  The five file block messages all take the SDK edge's default branch (none is a bulk, rollup, time zone, access-read,
  audit, autonumber, metadata or solution message, and none runs in a transaction of its own), so the door needs no new
  branch, only names; their values all have model twins (`RecordReference`, `string`, `string[]`, `byte[]`, `long`).
  Retrieve and Update are door members since S.2f6b1. DeleteFile is not sent by these files (the Web API's DeleteFile
  action is `ActionController`'s, S.2f6c5). `ImageDownloadEndpoint` passed an `EntityReference` to `FileDownloads` and
  named no other SDK type, so it moves with them: `Xrmd.WebApi` 15 → 13 and `Xrmd.Host` 5 → 4. Not in S.2f6c2: the SDK
  members of `OrganizationService` (unchanged: SOAP, MCP, the CLI and the other action files keep calling them,
  `RetrieveAsync` included); `CoreResponses.TypedRequest` (below); `FileColumnService`, SDK-free since S.2f4, which the
  routes keep calling directly where they did (the upload's description and abort, the download's MIME type and end, the
  image download's record lookup).
- **The door's five new names: the default branch it already has.** The SDK edge runs InitializeFileBlocksUpload,
  UploadBlock, CommitFileBlocksUpload, InitializeFileBlocksDownload and DownloadBlock on its `default:` branch: the shared
  checks (the migration lock, which all five demand; the change-set check, which refuses none of them by name), then one
  pipeline run of the caller's request read in (the core's file messages of S.2f4), answered with the SDK twin of the
  model response. The five names join `DefaultBranchMessages` in `src/Xrmd.Core/OrganizationService.cs` (literals, compared
  ordinal), and the door runs them on that branch as it runs the S.2f6c1 names: the same checks and the same run as through
  the SDK edge, the caller's request itself through the pipeline's model entry, answered with the model entry's response as
  it is (read in when it is an unread shell, so an output a post-operation step replaced reaches the caller). The
  pipeline's refusal of an elastic `Target` in a change set runs inside that run, on both paths alike. Any other name, any
  of the five in another casing (`uploadBlock`) and DeleteFile keep the S.2f6b1 `NotSupportedException` with its text
  unchanged. The door's XML documentation lists the 30 names it takes. No public member is added, and
  `OrganizationService.cs` stays SDK-free. The thumbnail, which the SDK member `RetrieveAsync(string, Guid, ColumnSet)`
  read, is now the door's Retrieve by id of a reference of its own: the probes showed the two give the same attributes and
  types, the same 404 for a record that does not exist and the same 400 for an unknown column.
- **The request type a step is handed.** The SDK edge hands the pipeline the caller's typed request
  (`InitializeFileBlocksUploadRequest`, …). The door's model request has no typed twin, so the model entry pairs it with
  `CoreResponses.TypedRequest(name)`, a plain request of the name for all five. A step, a webhook and a queued job read only
  the parameters, so the type is not seen. The probes confirmed it before any change: each name run through the pipeline's
  model entry with a model request and through the SDK member gave the same contexts at stages 10, 20 and 40, the same
  webhook body and the same queued context (CommitFileBlocksUpload with those of the Update it runs).
  `CoreResponses.TypedRequest` also serves requests the core issues itself, so it is not changed.
- **The parameters keep their order.** Each typed request's constructor sets every parameter of the message itself, null
  or 0 until the route sets it, in an order the route does not choose; a step's `InputParameters` and a webhook body list
  them in that order. Each route's model request carries the same parameters, in the same order, with values whose SDK
  twins are the old values, as observed on the code before the change:

  | Message | Parameters, in order |
  |---|---|
  | InitializeFileBlocksUpload | `Target`, `FileName`, `FileAttributeName` |
  | UploadBlock | `BlockId`, `BlockData`, `FileContinuationToken` |
  | CommitFileBlocksUpload | `FileName`, `MimeType`, `BlockList`, `FileContinuationToken` |
  | InitializeFileBlocksDownload | `Target`, `FileAttributeName` |
  | DownloadBlock | `Offset`, `BlockLength`, `FileContinuationToken` |
  | Retrieve (the property read, the thumbnail) | `Target`, `ColumnSet`, then `partitionId` when the row has a stored partition (the property read only) |
  | Update (the delete) | `Target`, then `partitionId` when the row has a stored partition |

  The values: an `EntityReference` is a `RecordReference` with the same name and id; `BlockData` the block's bytes, copied
  as before; `BlockList` a `string` array in offset order; `Offset` and `BlockLength` `long`; the delete's `Target` a
  `Record` with the column set to null; a `ColumnSet` of one column a `ColumnSelection` of that column.
- **The two files and the host on the door.** Every check, text and order stays; only the types and the call change, and
  the three files name no SDK type. In each Web API file:
  - the requests are made in one place, `DoorRequest`, from a private enumeration of the file's door names
    (`DoorMessage`), and sent through `OrganizationService.ExecuteAsync(Request, CancellationToken)`;
  - one internal builder per request answers the model request: `FileEndpoints.ToInitializeUpload`, `ToUploadBlock`,
    `ToCommit`, `ToRetrieveColumn` and `ToClearColumn`; `FileDownloads.ToInitializeDownload`, `ToDownloadBlock` (which
    `BlockDownload` also calls) and `ToRetrieveThumbnail`;
  - the stored partition of the row is read first and passed to `ToRetrieveColumn` and `ToClearColumn`, where the
    request was built before the lookup: the same calls in the same order;
  - the answer is read from the model response: `FileContinuationToken` and `FileName` as a `string`, `FileSizeInBytes` as
    a `long`, `Data` as a `byte` array, Retrieve's `Entity` as a `Record` (a file column holds a `Guid`, an image column a
    `byte` array; any other value keeps the same `InvalidOperationException` text);
  - a record a route names is a `RecordReference`; `FileDownloads.StartAsync` and `ThumbnailAsync` take one (same names,
    parameter order, answers and faults), and `ImageDownloadEndpoint` builds it from the `Entity` and `Id` query values as
    given.
- **Why nothing changes.** The door runs the SDK edge's default branch for these names with the same shared checks in the
  same order, and runs the caller's request itself through the same model entry; the request carries the same parameters
  in the same order with values whose SDK twins are the old values; the request type is not read; Retrieve and Update are
  the door's members proven equal to the SDK edge's in S.2f6b1. The routes read the same headers, query and body with the
  same checks and texts, call `FileColumnService` directly where they did, and write the same headers and bytes. No SDK
  member of the organization service changes, so SOAP, MCP, the CLI and every SDK caller are untouched. At run time the
  route builds a model request instead of an SDK request the edge read in: the same work or less (one copy of each block,
  as before).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values:
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary lists the 30 names; the names it checks the door
    refuses are all still refused.
  - `WebApiRelationModelTests.DoorNames` gains the five names.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.WebApi` 15 → 13, `Xrmd.Host` 5 → 4.
  - Visibility only, no assertion changes: `FileMessageProbeTests` makes `EnsureTablesAsync`, `ForgetAsync`, `Row`,
    `StateAsync`, `SessionsAsync` and `BlobsAsync` `internal` so the new probes reuse them, and `WebApiActionModelTests` makes
    `BuilderAnswersDoorRequest` and `ForwardedParameterIsDoorRequest` `internal`.
  - `BridgeProbePlugin` (test plug-ins) gains two value kinds, additive only: `long` (an invariant-culture `long`) and `bytes`
    (a `byte[]` from base64).

  New:
  - `WebApiFileProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Answers_are_todays`, captured before any change; `File_routes_name_no_sdk_type`, which checks
    by reflection that no member of `FileEndpoints`, `FileDownloads` and `BlockDownload` (and of their nested and
    compiler-made types) names an SDK type; and `File_routes_send_only_door_messages`, which checks that the names the
    routes send pass the door's name filter.
  - `OrganizationFileDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_files` runs each case through the door
    and through the SDK member (the thumbnail through `RetrieveAsync`) and compares the answer or the fault, the caller's
    request after the call, the dumps of steps at 10, 20 and 40, the webhook bodies, the queued jobs and the stored rows with
    their sessions, `fileattachment` rows and blobs (the contexts, faults and steps cases, the five messages and the
    thumbnail in an open change set, InitializeFileBlocksUpload and InitializeFileBlocksDownload of an elastic row there, and
    the same six under the migration lock, held by an organization service of the test's own so the shared organization is
    never locked); `File_names_pass_the_door_filter`, which also checks that each name in another casing and DeleteFile keep
    the `NotSupportedException`.
  - `FileDoorRequestTests` (`Xrmd.WebApi.Tests`): `Requests_are_the_model_twins_of_todays` compares each builder's request
    (a file and an image column, blocks of 0 bytes, 1 byte and 4 MB, no, one and three block ids, a non-ASCII and an empty
    file name, offsets and lengths up to 5,000,000,000, with and without a partition) with `SdkMessages.ToModel` of the typed
    request built as before, key by key in order; `Thumbnail_request_names_a_reference_of_its_own`.
  - `WebApiFileModelTests` (`Xrmd.Repository.Tests`): `File_routes_are_sdk_free` (the three files use no SDK namespace)
    and `File_routes_build_only_door_requests`.
- **What the probes pinned.** `tests/fixtures/webapi-file-golden/` holds four files (its README lists every case):
  - `contexts.txt`: the whole context at stages 10, 20 and 40, the webhook body and the queued context of an asynchronous
    step for the five messages and for the Retrieve and Update the routes send: single-request uploads of 0 bytes, of one
    block and of more than one block, a chunked upload of two chunks, downloads with and without a `Range`, an image with
    `size=full` and its thumbnail, `/Image/download.aspx`, the property read and the delete on a standard and an elastic
    table;
  - `steps.txt`: a pre-operation step that replaces an input (`FileName`, `BlockData`, `MimeType`, `BlockLength`) and a
    post-operation step that replaces an output (`FileContinuationToken`, `FileName`, `FileSizeInBytes`, `Data`, the
    column a Retrieve answers): what is stored and what the route answers;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each route in a `$batch`
    change set and outside one; through the organization service's SDK member, the five messages and the thumbnail under
    the migration lock and in a change set;
  - `answers.txt`: the 204 of an upload and a delete, the chunked start's `Location`, `x-ms-chunk-size` and
    `Accept-Ranges`, `$value` with every header (`x-ms-file-size`, `x-ms-file-name`, `mimetype`, `Content-Range`) and the
    bytes as length and hash, the thumbnail and the full image of a PNG and of a JPEG, the property of a file and of an
    image, empty columns, and `/Image/download.aspx`.

  Found while probing, all as before the change (the administrator's outcomes; each other caller's is in `faults.txt`): in
  a `$batch` change set the file routes are refused with 400 (`PATCH` and `DELETE`: "… cannot run in a change set: only
  record writes, $ref and actions can."; `GET`: "A GET request is not allowed in a change set.") and outside one each
  runs; `GET $value` in a `$batch` answers the file's bytes read as UTF-8 text, a known issue (#437, see
  [Known issues](../../known-issues.md)). Through the organization service, InitializeFileBlocksDownload and DownloadBlock are
  refused with 503 under the migration lock like the upload messages, while the thumbnail's Retrieve answers; after an
  upload committed in an open change set, DownloadBlock answers 404. The routes accept `$select` on `$value` and on the
  property and `size=FULL`; `/Image/download.aspx` accepts `Full=True` and refuses `Entity` in upper case; a body announced
  over 128 MB by `Content-Length` is answered 413 from the header alone; a non-ASCII `x-ms-file-name` header is refused
  even when the query holds a name, while a non-ASCII name in the query is accepted; `Range: bytes=0-` on an empty file
  answers 200 with no body and `bytes=1-` 400. These answers are not yet checked against Dataverse (#438).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 15 → 13 (`FileEndpoints.cs` and `FileDownloads.cs` name no SDK
  namespace any more) and `Xrmd.Host` 5 → 4 (`ImageDownloadEndpoint.cs`); no file enters; `Xrmd.Core` stays 16
  (`OrganizationService.cs` stays SDK-free) and every other project as before. `tests/fixtures/sdk-free-assemblies.json`
  and `tests/fixtures/sdk-free-baseline.json` are unchanged. The source change is about 150 lines added and 75 removed in
  four files. At run time the routes do the same work or less (above). The tests gain `WebApiFileProbeTests` (about 43
  seconds on SQL Server, most of it the upload of more than one block, and about 14 seconds on PostgreSQL; no organization
  of its own), `OrganizationFileDoorTests` (about 36 seconds on SQL Server and 14 on PostgreSQL, no organization of its
  own), `FileDoorRequestTests` and `WebApiFileModelTests`. The budget is the CI integration shards within 10% of the
  S.2f6c1 pull request run (#434), sum and slowest shard.

### The rollup, elastic query and duplicate detection operations on the organization service's model door (S.2f6c3a)

S.2f6c3a lets the organization service's model door take the six messages of the Web API's rollup, elastic query and
duplicate detection routes and puts those routes on that door: `RollupActions` (`GET CalculateRollupField(…)`),
`CosmosQueryFunction` (`GET ExecuteCosmosSqlQuery(…)`) and `DuplicateDetectionActions`
(`POST duplicaterules({id})/Microsoft.Dynamics.CRM.PublishDuplicateRule`, `POST UnpublishDuplicateRule`,
`GET RetrieveDuplicates(…)`, `POST BulkDetectDuplicates`). It is the first half of the third part of S.2f6c. Nothing
changes for a caller: every Web API answer (status, the headers a route sets, the body, `$batch` included), every fault
(code, status and text), every plug-in context, webhook body and queued job context, every stored row, rule and match
code, and every golden of earlier steps stays as it was. The new goldens in `tests/fixtures/webapi-compute-golden/` were
captured on the code before the change. Pull request #439.

- **The scope, measured; the split.** Before the change `Xrmd.WebApi` counted 13 files that name an SDK type. The third
  part of S.2f6c had five Web API files of 1,165 lines, about 68 of them naming an SDK type:

  | File | Lines | Requests sent |
  |---|---|---|
  | `RollupActions.cs` | 131 | CalculateRollupField (a typed request) |
  | `CosmosQueryFunction.cs` | 204 | ExecuteCosmosSqlQuery |
  | `DuplicateDetectionActions.cs` | 342 | PublishDuplicateRule, UnpublishDuplicateRule, RetrieveDuplicates, BulkDetectDuplicates |
  | `CustomApiEndpoints.cs` | 168 | any custom API or activated action |
  | `CustomApiJson.cs` | 320 | (reads and writes the custom API values) |

  The two custom API files need door work of a kind no earlier part had: a name the door cannot list in advance (any
  custom API or activated action the catalog knows), and custom API values whose texts differ between the SDK and the
  model types. So the part is split: S.2f6c3a moves the first three files (677 lines, `Xrmd.WebApi` 13 → 10) and S.2f6c3b
  carries the two custom API files, measured again when it is planned (S.2f6c3a, Decision 1). Not in S.2f6c3a: the SDK
  members of `OrganizationService` and their CalculateRollupField branch (unchanged: SOAP, MCP, the CLI and the other
  files keep calling them); `CoreResponses.TypedRequest` (below); `ActionController.ReadEntity` and the SDK record JSON
  shims.
- **The door's rollup branch and five new names.** Of the six messages only CalculateRollupField has a branch of its own at
  the SDK edge: after the shared checks (the migration lock, which CalculateRollupField, ExecuteCosmosSqlQuery,
  PublishDuplicateRule, UnpublishDuplicateRule and BulkDetectDuplicates demand and RetrieveDuplicates does not; the
  change-set check, which refuses none of them by name), the caller's `Target` is normalised in place (a key resolved or
  refused; on an elastic table a primary-id key fills an empty id), then the request runs through the pipeline's model
  entry. The other five take the `default:` branch, one pipeline run of the caller's request read in. In
  `src/Xrmd.Core/OrganizationService.cs`, ExecuteCosmosSqlQuery and the four duplicate detection messages join
  `DefaultBranchMessages` (the core's public constants, compared ordinal), and the door gains a CalculateRollupField case
  before that arm: when `Target` is a `RecordReference`, `NormalizeRollupTarget` runs on the caller's model reference, then
  the request runs as the other names do; a `Target` of another type is left to the core's fault, as at the SDK edge. The
  door runs each name with the same checks and the same run as through the SDK edge, the caller's request itself through
  the pipeline's model entry, answered with the model entry's response as it is (read in when it is an unread shell, so an
  output a post-operation step replaced reaches the caller) (S.2f6c3a, Decisions 2 and 3). The pipeline's refusal of an
  elastic `Target` in a change set runs inside that run, on both paths alike. Any other name and any of the six in another
  casing (`calculateRollupField`, `retrieveDuplicates`) keep the `NotSupportedException` with its text unchanged. The
  door's XML documentation lists the 36 names it takes. No public member is added, and `OrganizationService.cs` stays
  SDK-free.
- **The request type a step is handed.** The SDK edge hands the pipeline the caller's request: a
  `CalculateRollupFieldRequest` for the rollup, a plain request of the name for the other five. The door's model request
  has no typed twin, so the model entry pairs it with `CoreResponses.TypedRequest(name)`, a plain request of the name for
  all six. A step, a webhook and a queued job read only the parameters, so the type is not seen. The probes confirmed it
  before any change: CalculateRollupField and ExecuteCosmosSqlQuery run through the pipeline's model entry with a model
  request and through the SDK member gave the same contexts at stages 10, 20 and 40, the same webhook body and the same
  queued context; PublishDuplicateRule and BulkDetectDuplicates queued the same job, and RetrieveDuplicates and
  UnpublishDuplicateRule gave the same outcome. `CoreResponses.TypedRequest` also serves requests the core issues itself,
  so it is not changed (S.2f6c3a, Decision 4).
- **The parameters keep their order.** The rollup's typed request sets `Target` and `FieldName` itself, in an order the
  route does not choose; the five plain requests are filled in the order the route reads them. A step's `InputParameters`
  and a webhook body list them in that order. Each route's model request carries the same parameters, in the same order,
  with values whose SDK twins are the old values, as observed on the code before the change (S.2f6c3a, Decision 5):

  | Message | Parameters, in order |
  |---|---|
  | CalculateRollupField | `Target`, `FieldName` (the typed request's order, whatever order the URL gives them) |
  | ExecuteCosmosSqlQuery | the URL's order among `QueryText`, `EntityLogicalName`, `PagingCookie`, `PartitionId`, `PageSize`, `QueryParameters`; a `null` value left out |
  | PublishDuplicateRule | `DuplicateRuleId` |
  | UnpublishDuplicateRule | `DuplicateRuleId`, when the body gives it |
  | RetrieveDuplicates | the URL's order among `BusinessEntity`, `MatchingEntityName`, `PagingInfo`; a `null` `PagingInfo` left out |
  | BulkDetectDuplicates | the body's order among `Query`, `JobName`, `SendEmailNotification`, `TemplateId`, `ToRecipients`, `CCRecipients`, `RecurrencePattern`, `RecurrenceStartTime`; a `null` value left out |

  The values: the rollup's `Target` a `RecordReference` with the same name and id; `PageSize` a `long`; `QueryParameters` a
  `ParameterBag` (ordinal) filled in `Keys` order with `string`, `int`, `long`, `double`, `decimal` or `bool` values, so two
  keys that differ only in case are both kept and a key given twice fails as before (#440); `DuplicateRuleId` and
  `TemplateId` a `Guid`; `BusinessEntity` a `Record` (its key also as a column when given); `PagingInfo` a `QueryPaging`;
  `Query` a `RecordQuery` of the table (`QueryExpression`) or a `FetchQuery` of the text (`FetchExpression`), which the
  probes showed equal, property by property, to the old queries read in; `ToRecipients` and `CCRecipients` a `Guid` array
  (an `activityparty` object is read and left out, as before); `RecurrenceStartTime` a `DateTime` in UTC.
- **The three files on the door.** Every check, text and order stays; only the types and the call change, and the three
  files name no SDK type (S.2f6c3a, Decision 6). In each file:
  - the requests are made in one place, `DoorRequest`, from a private enumeration of the file's door names
    (`DoorMessage`), and sent through `OrganizationService.ExecuteAsync(Request, CancellationToken)`;
  - one builder per request answers the model request: `RollupActions.ParseRequest` and `CosmosQueryFunction.ToRequest`
    (public, the same names, parameters, checks and texts, now answering a `Request`);
    `DuplicateDetectionActions.ToPublishRequest`, `ToUnpublishRequest`, `ToRetrieveRequest` and `ToBulkRequest` (internal);
  - `BusinessEntity` is read by `ActionController.ReadRecord`, the model twin of the reader the route used, and
    `PagingInfo` by the new `AuditEndpoints.ReadQueryPaging`: the old reader's body on a `QueryPaging`, with the same
    checks, texts and property order. `AuditEndpoints.ReadPagingInfo`, which the audit routes call until their own step,
    is now its shim (`ReadQueryPaging(…).ToSdk()`): the tests show the two equal for every accepted input and alike for
    every refused one;
  - the answer is read from the model response: the rollup's `Entity` as a `Record`; ExecuteCosmosSqlQuery's `Result` as a
    `Record` (`HasMore` a `bool`, false when missing; `PagingCookie` and `Result` a `string`); RetrieveDuplicates'
    `DuplicateCollection` as a `RecordCollection`, written by the model `EntityCollectionJson.ToJson` with the same
    arguments; `JobId` as a `Guid`. Any other value keeps the same fault. RetrieveDuplicates reads `MatchingEntityName`
    back from the caller's request after the run, as before;
  - the rollup row is written column by column through `RowValueJson`, which answers the model writer's
    `ODataJson.ValueJson` except for the value types whose text differs between the two writers. A column value that is
    not a primitive, a choice, a choice collection or a Currency value, placed in the answered row by a post-operation
    step, was written as its SDK type's name; the model writer would write the model type's. For the nine types the probes
    pinned (a lookup, a lookup collection, an aliased value, a record, a record collection, and arrays of records,
    lookups, choices and Currency values), `RowValueJson` writes the old text (`"Microsoft.Xrm.Sdk.EntityReference"`, …).
    Other value types a step could place there (a column set, a query, a relationship name, an access or privilege value,
    an audit entry) now show the server's own type name. Neither text is meaningful JSON; Dataverse's answer is still to
    be checked (#441, see [Known issues](../../known-issues.md)).
- **Why nothing changes.** The door runs the SDK edge's branches for these names with the same shared checks in the same
  order through the same model entry, and the rollup's target is normalised by the same member before the run; the
  requests carry the same parameters in the same order with values whose SDK twins are the old values; the request type
  is not read. The routes read the same URL, query and body with the same checks and texts, and write the same JSON: the
  model writers are the ones the SDK shims called, and `RowValueJson` keeps the rollup's pinned texts (S.2f6c3a,
  Decision 8). No SDK member of the organization service changes, so SOAP, MCP, the CLI and every SDK caller are
  untouched. At run time the route builds a model request instead of an SDK request the edge read in, and each answer is
  converted once less: the same work or less.
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values (S.2f6c3a, Decision 7):
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary lists the 36 names; the names it checks the door
    refuses are all still refused.
  - `WebApiRelationModelTests.DoorNames` gains the six names.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.WebApi` 13 → 11 (the rollup and the elastic query) → 10 (duplicate
    detection).
  - `RollupWebApiTests`: the two reads of the request become `((RecordReference)request["Target"]!).LogicalName`, `.Id`
    and `(string)request["FieldName"]!`.
  - `CosmosQueryFunctionTests`: `OrganizationRequest` → `Request`, `RequestName` → `Name`, `ParameterCollection` →
    `ParameterBag`.
  - Visibility only, no assertion changes: `WebApiFileProbeTests.OutcomeAsync` is `internal` so the new probes reuse it.
  - `BridgeProbePlugin` (test plug-ins) gains two value kinds, additive only: `record:{table},{guid},{column kind},…` (a row
    with one column per value kind) and `expando:{HasMore};{PagingCookie or -};{Result}` (an elastic query result).

  New:
  - `WebApiComputeProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Answers_are_todays`, captured before any change, on tables of their own (`new_f6c3secure`,
    with five rollup columns and duplicate detection, and `new_f6c3order`) so that no column is added to `account` on the
    shared organization; `Compute_routes_name_no_sdk_type`, which checks by reflection that no member of the three
    classes (and of their nested and compiler-made types) names an SDK type; and `Compute_routes_send_only_door_messages`,
    which checks that the names the routes send pass the door's name filter.
  - `OrganizationComputeDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_compute` runs each case through the
    door and through the SDK member (the rollup as its typed request) and compares the answer or the fault, the caller's
    request after the call (the rollup's `Target` normalised in place, by key on an elastic row), the dumps of steps at 10,
    20 and 40, the webhook bodies, the queued jobs, the stored rollup rows and each rule with its match codes, and checks
    that an output a post-operation step replaced is in the door's answer; the six messages in an open change set (with
    the rollup of an elastic row there) and under the migration lock, held by an organization service of the test's own so
    the shared organization is never locked. `Compute_names_pass_the_door_filter` also checks that each name in another
    casing keeps the `NotSupportedException`.
  - `ComputeDoorRequestTests` (`Xrmd.WebApi.Tests`): `Rollup_request_is_the_model_twin_of_todays`,
    `Cosmos_request_is_the_model_twin_of_todays` and `Duplicate_requests_are_the_model_twins_of_todays` compare each
    builder's request (aliased and inline values, either order, single and double quotes, a full URL, every
    `QueryParameters` type, keys that differ in case, every `PagingInfo` property, both query kinds, recipients as ids and
    as `activityparty` objects, a start time with an offset) with `SdkMessages.ToModel` of the request built as before,
    key by key in order; `Cosmos_repeated_key_fails_as_today`; `Paging_reader_twins_agree` and
    `Paging_reader_twins_refuse_alike`, which compare `ReadQueryPaging(…).ToSdk()` and `ReadPagingInfo` with a
    written-out copy of the old reader.
  - `WebApiComputeModelTests` (`Xrmd.Repository.Tests`): `Compute_routes_are_sdk_free` (the three files use no SDK
    namespace) and `Compute_routes_build_only_door_requests`.
- **What the probes pinned.** `tests/fixtures/webapi-compute-golden/` holds four files (its README lists every case):
  - `contexts.txt`: for each case, the dumps, webhook bodies and queued jobs it gives: a count, a decimal sum, a Currency
    sum and a hierarchical sum, and the rollup of an elastic row; the elastic query with every parameter, with the two
    required ones inline, and a first and a second page; the publish, RetrieveDuplicates with and without `PagingInfo` and
    its key, BulkDetectDuplicates with a `QueryExpression` and with a `FetchExpression`, and the unpublish;
  - `steps.txt`: a pre-operation step that replaces an input (`FieldName`, `QueryText`, among others) and a post-operation
    step that replaces an output (the rollup's `Entity` with each kind of column value, the elastic query's `Result`,
    among others): what is stored, what is queued and what the route answers;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each route in a `$batch`
    change set and outside one; through the organization service's SDK member, the six messages under the migration lock
    and in a change set;
  - `answers.txt`: the rollup's `$metadata#{set}/$entity` row with its `_date`, `_state` and `_base`, the elastic query's
    `expando` of each column type with its pages and an empty result, the publish's job, RetrieveDuplicates' pages with
    `@Microsoft.Dynamics.CRM.morerecords`, the bulk detection's `JobId` and the unpublish's 204.

  Found while probing, all as before the change (the administrator's outcomes; each other caller's is in `faults.txt`): in
  a `$batch` change set the three `GET` routes are refused with 400 ("A GET request is not allowed in a change set.") and
  the three `POST` routes with 400 ("… cannot run in a change set: only record writes, $ref and actions can."), and
  outside one each runs. Through the organization service, CalculateRollupField of an elastic row in an open change set is
  refused with 400 ("The elastic table 'new_crgelastic' does not support transactions: it cannot be written in a change
  set."). A table holds at most five published duplicate rules, and PublishDuplicateRule of a published rule puts it back
  in publishing until its job runs. Two answers are wrong, a known issue (#440, see [Known issues](../../known-issues.md)):
  `QueryParameters` naming a key twice answers 500 with the generic text, and RetrieveDuplicates answers
  `"@odata.count":0` while it lists matches. These answers are not yet checked against Dataverse (#441): two
  `QueryParameters` keys that differ only in case are both kept and a key without `@` is accepted; `SELECT VALUE` is
  refused; ExecuteCosmosSqlQuery is refused with 503 under the migration lock although it reads; the rollup's fallback
  texts (above); a republish, and an unpublish of a rule that is not published, are accepted; a `PagingInfo` with `Count`
  0 or `PageNumber` 0 is accepted. An elastic query `Result` that is not an `expando` answers 500 with the generic text,
  and a row of it that is not a JSON object is written as an empty `expando`.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 13 → 10 (`RollupActions.cs`, `CosmosQueryFunction.cs` and
  `DuplicateDetectionActions.cs` name no SDK namespace any more); no file enters (`AuditEndpoints.cs` and
  `ActionController.cs` counted already); `Xrmd.Host` stays 4, `Xrmd.Core` 16 (`OrganizationService.cs` stays SDK-free)
  and every other project as before. `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json`
  are unchanged. The source change is about 200 lines added and 90 removed in six files. At run time the routes do the
  same work or less (above). The tests gain `WebApiComputeProbeTests` (about 14 seconds of test time on SQL Server, most of
  it `Faults_are_todays`, and about 10 seconds on PostgreSQL; no organization of its own), `OrganizationComputeDoorTests`
  (about 22 seconds on SQL Server and 17 on PostgreSQL, no organization of its own), `ComputeDoorRequestTests` and
  `WebApiComputeModelTests`. The budget is the CI integration shards within 10% of the S.2f6c2 pull request run (#436),
  sum and slowest shard (S.2f6c3a, Decision 10).

### The custom API operations on the organization service's model door (S.2f6c3b)

S.2f6c3b lets the organization service's model door take the names of the custom API catalog and puts the Web API's
custom API routes on that door: `CustomApiEndpoints` (`POST {name}`, `GET {name}(…)` and `GET {name}`, each also with the
`Microsoft.Dynamics.CRM.` prefix; bound to a record, `POST` and `GET {set}({id})/Microsoft.Dynamics.CRM.{name}`; bound to
a collection, `POST` and `GET {set}/Microsoft.Dynamics.CRM.{name}`) and `CustomApiJson`, which reads the parameters and
writes the answer. An activated XAML action is called through the same routes, as the custom API it stands for. It is the
second half of the third part of S.2f6c, so S.2f6c3 is done. Nothing changes for a caller: every Web API answer (status,
the headers a route sets, the body, `$batch` included), every fault (code, status and text), every plug-in context,
webhook body and queued job context, every stored row, and every golden of earlier steps stays as it was. The new goldens
in `tests/fixtures/webapi-customapi-golden/` were captured on the code before the change. Pull request #442.

- **The scope, measured; no split.** Before the change `Xrmd.WebApi` counted 10 files that name an SDK type, among them
  the two custom API files:

  | File | Lines | Lines naming an SDK type (about) | Requests sent |
  |---|---|---|---|
  | `CustomApiEndpoints.cs` | 168 | 4 | the catalog definition's unique name (a custom API, or an activated action as the custom API it stands for) |
  | `CustomApiJson.cs` | 320 | 23 | (reads the request parameters, writes the response) |

  488 lines, about 27 of them naming an SDK type. The door work is one rule, the readers are three small twins, and the
  two files move together because the route passes the parameters and the answer of `CustomApiJson` through: one step,
  no split (S.2f6c3b, Decision 1). Not in S.2f6c3b: the SDK members of `OrganizationService` (unchanged: SOAP, MCP, the
  CLI and the other files keep calling them); `CoreResponses.TypedRequest` (below); `CustomApiTypes.SdkType` (the
  validator and `Xrmd.Metadata` keep it); `ActionController.ReadEntity`; `CustomApiOperations` and the `$metadata`
  declarations.
- **The door's catalog rule.** At the SDK edge a custom API or activated action name has no branch of its own: after the
  shared checks (the migration lock; the change-set check, which refuses no catalog name by name), the `default:` branch
  reads the caller's request in and runs it through the pipeline's model entry, which finds the definition (a custom API
  first, then an activated action), validates the request, runs the main operation and completes the response. The
  pipeline's refusal of an elastic `Target` in a change set runs inside that run, on both paths alike (S.2f6c3b,
  Decision 2). In `src/Xrmd.Core/OrganizationService.cs` the primary constructor gains two optional parameters after
  `migrationLock`, `CustomApiRegistry? customApis` and `IActivatedActions? activatedActions`, which the host resolves; a
  service built without them takes no catalog name. A name outside the door's fixed set is looked up once by the private
  `IsCatalogNameAsync`: never a name the server handles itself (`PipelineExecutor.IsReservedMessageName`) or one of
  `DefaultBranchMessages`; a custom API whose unique name equals it, compared ordinal, else an activated action whose
  message equals it, compared ordinal; it raises no fault of its own. A name it admits takes a new arm after the
  default-branch arm, the same `RunDoorAsync` as the SDK member's default branch: the same checks and the same run as
  through the SDK edge, answered with the model entry's response as it is (read in when it is an unread shell). Another
  casing of a catalog name keeps the `NotSupportedException` with its text unchanged, as for the 36 fixed names
  (S.2f6c3b, Decision 3). The route finds the API ignoring case and then compares its unique name ordinal, so it only ever
  sends a name the door admits. Four names the SDK member handles itself (`CloneAsPatch`, `CloneAsSolution`,
  `LocalTimeFromUtcTime`, `UtcTimeFromLocalTime`) are not reserved names, but none can be a catalog name: a custom API name
  must start with an existing publisher's prefix and `_`, and an activated action's message is `{prefix}_{name}`; a test
  pins that the catalog knows none of them and that the door refuses each. No public member is added, and
  `OrganizationService.cs` stays SDK-free.
- **The request type a step is handed.** The SDK edge hands the pipeline the caller's plain request of the name. The door's
  model request has no typed twin, so the model entry pairs it with `CoreResponses.TypedRequest(name)`, also a plain
  request of the name for every catalog name. The probes confirmed it before any change: a global, an entity-bound and a
  collection-bound API, the action-echo and Recalculate run through the pipeline's model entry with a model request and
  through the SDK member gave the same contexts at stages 10, 20 and 40, the same webhook bodies, the same queued
  contexts and the same validator faults. `CoreResponses.TypedRequest` also serves requests the core issues itself, so it
  is not changed (S.2f6c3b, Decision 4).
- **The request is built in one place.** The earlier route files name their door messages in a private enumeration
  (`DoorMessage`); a custom API name cannot be listed in advance. `CustomApiEndpoints` keeps the rule's intent instead:
  its one builder is `private static Request DoorRequest(CustomApiDefinition api, ParameterBag parameters) => new Request
  { Name = api.UniqueName, Parameters = parameters };`, the name taken only from the catalog definition the route found
  (`registry.FindAsync(…) ?? FindActionAsync(…)`, checked by the ordinal comparison), never from text of the URL; the only
  other `CustomApiDefinition` made in the file is the one `AsCustomApi` makes of an activated action. The file has no
  `DoorMessage`, and `WebApiRelationModelTests.DoorNames` does not change: the door's catalog rule is what admits the
  names (S.2f6c3b, Decision 5).
- **The parameters keep their order.** A step's `InputParameters` and a webhook body list the request's parameters in
  order. The model request carries the same parameters, in the same order, with values whose SDK twins are the old values,
  as observed on the code before the change (S.2f6c3b, Decision 6): the body's order (instance annotations `@…` skipped)
  or the parameter list's order with the aliases resolved, each declared and each undeclared parameter where it stands;
  then `tag` when the query gives it; then `Target` last for a call bound to a record. A `null` of an optional parameter
  is left out, of a required one kept as `null`. The bag is ordinal, so two names that differ only in case are both kept,
  and a parameter given twice in the list fails with the same text. The values:

  | Type | Value before | Value now |
  |---|---|---|
  | Boolean | `bool` | `bool` |
  | DateTime | `DateTime` (UTC) | `DateTime` (UTC) |
  | Decimal | `decimal` (its scale kept: `1.50`) | `decimal` (its scale kept: `1.50`) |
  | Entity | `Entity` (its key also as its `Id`) | `Record` (`ActionController.ReadRecord`) |
  | EntityCollection | `EntityCollection` | `RecordCollection` (`ActionController.ReadRecords`) |
  | EntityReference | `EntityReference` | `RecordReference` (`AuditEndpoints.ReadRecordReference`) |
  | Float | `double` | `double` |
  | Integer | `int` | `int` |
  | Money | `Money` | `MoneyValue` |
  | Picklist | `OptionSetValue` | `ChoiceValue` |
  | String | `string` | `string` |
  | StringArray | `string[]` | `string[]` |
  | Guid | `Guid` | `Guid` |
  | an undeclared parameter | its raw text, a `string` | the same |
  | `tag` | `string` | `string` |
  | `Target` | `EntityReference` of the set's table and the key | `RecordReference` of the same |

  An EntityCollection's `EntityName` follows one rule for a body and for a function alias alike: the table of its records
  when they are all of one table, else `null`.
- **The two files on the door.** Every check, text and order stays; only the types and the call change, and the two files
  name no SDK type (S.2f6c3b, Decision 7):
  - `CustomApiJson.ReadBody` and `ReadFunctionParameters` answer a `ParameterBag`, and `ReadTag` takes one (public, the
    same names, checks and texts). `Read` switches on the parameter's `CustomApiType` instead of comparing the SDK type
    `CustomApiTypes.SdkType` gives it, with the same arms in the same order and the same texts;
  - the readers are model twins of the old ones, each the old body on a model type with the SDK reader its shim:
    `ActionController.ReadRecords` (`ReadEntities` is now `SdkRecords.ToSdk(ReadRecords(…))`) and
    `AuditEndpoints.ReadRecordReference` (`ReadReference`, which other routes still call, is now its shim);
    `ActionController.ReadRecord` is reused as it is. The tests show each twin and its shim equal, property by property,
    to a written-out copy of the old reader for every accepted input, and alike for every refused one;
  - `CustomApiEndpoints.InvokeAsync` (signature unchanged) reads the bag, then `tag`, sets `Target` last when the call is
    bound to a record, and sends `DoorRequest(api, parameters)` through
    `OrganizationService.ExecuteAsync(Request, CancellationToken)`;
  - `CustomApiJson.WriteResponse` reads the model response: the single Entity property as a `Record` (else 204), the single
    EntityCollection property as a `RecordCollection` (else empty), references as `RecordReference`, the records written
    by the model `ODataJson.ToRecordJson`, the writer the SDK shim called. A column value that is not a primitive, placed
    in a record of an unknown table by a post-operation step, was written as its SDK type's name, and the model writer
    would write the model type's. The answer keeps the old text for every such value: a column set, the three query kinds,
    a relationship name (its schema name and role, `account_tasks.Referencing`), a parameter collection, an access or a
    privilege value and their arrays, and the four audit entries and their collection each have an arm that writes the
    old text (`"Microsoft.Xrm.Sdk.Query.ColumnSet"`, …); then `RollupActions.RowValueJson`, now `internal`, keeps the old
    text of the nine types the rollup pinned, and writes every other value with `ODataJson.ValueJson`. Unlike the rollup
    row (S.2f6c3a), these values keep their old text in a custom API answer.
- **Why nothing changes.** The door runs the SDK edge's default branch for catalog names, with the same shared checks in
  the same order, through the same model entry; the requests carry the same parameters in the same order with values
  whose SDK twins are the old values; the request type is not read. The routes read the same URL, query and body with the
  same checks and texts, and write the same JSON: the model writers are the ones the SDK shims called, and the fallback
  keeps every old text (S.2f6c3b, Decision 9). No SDK member of the organization service changes, so SOAP, MCP, the CLI and
  every SDK caller are untouched. At run time the door adds one in-memory catalog lookup (the snapshot the route and the
  pipeline read), the route builds a model request instead of an SDK request the edge read in, and each answer is
  converted once less.
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values (S.2f6c3b, Decision 8):
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary adds the names of the custom API catalog; the
    names it checks the door refuses are all still refused, and none is a catalog name.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.WebApi` 10 → 8.
  - Visibility only, no assertion changes, so the new tests reuse them: `ActionWebApiTests.Recalculate` and `Action`,
    `WebApiComputeProbeTests.Dump`, `ActionRecordReaderTests.Entity`, `Sensor` and `Project` are `internal`.
  - `BridgeProbePlugin` (test plug-ins) gains value kinds, additive only: `int`, `decimal`, `double`, `datetime`, `money`,
    `option`, `reference:{table},{guid}`, `records:{table},{guid},…` and `strings:{a},{b}`.

  New:
  - `WebApiCustomApiProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Steps_are_todays`,
    `Faults_are_todays` and `Answers_are_todays`, captured before any change, with custom APIs and activated actions of
    their own (`xt_f6c3b…`, `new_f6c3bEcho`, `new_f6c3bRecalc`); `Custom_api_routes_name_no_sdk_type`, which checks by
    reflection that no member of the two classes (and of their nested and compiler-made types) names an SDK type; and
    `Custom_api_routes_send_only_door_names`, which checks that the request `DoorRequest` builds for each probe API and
    action passes the door's name filter.
  - `OrganizationCustomApiDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_custom_apis` runs each of 222
    cases through the door and through the SDK member and compares the answer or the fault, the caller's request after the
    call, the dumps of steps at 10, 20 and 40, the webhook bodies, the queued jobs and the orders and tasks read back, and
    checks that an output a post-operation step replaced is in the door's answer; each API and action in an open change
    set (with the elastic-bound API there) and under the migration lock, held by an organization service of the test's own
    so the shared organization is never locked. `Catalog_names_pass_the_door_filter` also checks that each catalog name in
    another casing, a name of no catalog entry, every name on a service built without the catalog, and the name of an API
    removed after one call keep the `NotSupportedException`; `Sdk_edge_names_are_not_catalog_names` pins the four names
    above.
  - `CustomApiReaderTwinTests` (`Xrmd.WebApi.Tests`): `Record_collection_reader_twins_agree` and `…_refuse_alike`,
    `Record_collection_entity_name_follows_one_rule`, `Reference_reader_twins_agree` and `…_refuse_alike`, which compare
    each twin, its shim and a written-out copy of the old reader.
  - `CustomApiDoorRequestTests` (`Xrmd.WebApi.Tests`): `Body_parameters_are_the_model_twins_of_todays` and
    `Function_parameters_are_the_model_twins_of_todays` compare each bag (each type given, inline, as an alias, quoted and
    bare, optional ones left out and `null`, undeclared parameters, names that differ in case, IEEE754 strings, records of
    one and of two tables) with `SdkMessages.ToModel` of the request built as before, key by key in order;
    `Tag_comes_after_the_parameters`; `Response_values_keep_todays_text`, which checks for 43 values that the answer
    writes, in a record of an unknown table, the text the old writer gave its SDK twin.
  - `WebApiCustomApiModelTests` (`Xrmd.Repository.Tests`): `Custom_api_routes_are_sdk_free` (the two files use no SDK
    namespace) and `Custom_api_routes_build_only_door_requests` (every check of `Compute_routes_build_only_door_requests`,
    the `DoorRequest` above, the single assignment of `api`, the single `new CustomApiDefinition(` inside `AsCustomApi`, and
    no request made in `CustomApiJson.cs`).
- **What the probes pinned.** `tests/fixtures/webapi-customapi-golden/` holds four files (its README lists every case):
  - `contexts.txt`: what a step, a webhook and a queued job see of the global, entity-bound and collection-bound actions
    and functions (inline values, aliases, the prefix), of an API declaring one parameter of each of the thirteen types
    (each given, only the required one, the required one `null`, undeclared parameters, `?tag=`), and of the two activated
    actions;
  - `steps.txt`: a pre-operation step that replaces an input (a String, an EntityReference and an Entity parameter, the
    actions' inputs) and a post-operation step that replaces an output (the single Entity property with a row of a known
    table and of a table that does not exist, the single EntityCollection property, a property of each type, a value of
    the wrong type): what is stored, what is queued and what the route answers; and the caller's request after a call;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each route in a `$batch`
    change set and outside one; through the organization service's SDK member, each API and action under the migration
    lock and in a change set; and the names (`names`);
  - `answers.txt`: the 204 of an API without response properties, the single Entity property (`$metadata#{set}/$entity`,
    the `crmbaseentity` context of an unknown table, 204 when unset), the single EntityCollection property, the
    `{name}Response` with one property of each type and with each property unset, references with and without
    `@odata.type`, and the activated actions' outputs.

  Found while probing, all as before the change (the administrator's outcomes; each other caller's is in `faults.txt`):
  in a `$batch` change set each action form runs and each function form is refused with 400 ("A GET request is not
  allowed in a change set."); outside one each runs; an action followed in the same change set by a request that fails is
  rolled back with it. The door's and the pipeline's `NotSupportedException` are both answered 500 with the generic text.
  One answer is wrong, a known issue (#443, see [Known issues](../../known-issues.md)): a function alias given twice in the
  query is joined into one value instead of being refused. These answers are not yet checked against Dataverse (#444):
  unset response properties hold the .NET defaults; a response property set by a step to a value of another type answers
  500 `0x80040224`; a row of a table that does not exist in an Entity output; the IEEE754 strings, a date only and a date
  without a zone; `tag`; a catalog name in another casing (404 on the Web API, run through the SDK member); the migration
  lock on functions; bare and quoted GUIDs in a function.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 10 → 8 (`CustomApiEndpoints.cs` and `CustomApiJson.cs` name no SDK
  namespace any more); no file enters (`ActionController.cs` and `AuditEndpoints.cs` counted already, `RollupActions.cs`
  names no SDK namespace); `Xrmd.Core` stays 16 (`OrganizationService.cs` stays SDK-free) and every other project as
  before. `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The source
  change is about 170 lines added and 80 removed in seven files. At run time the routes do the same work or less (above).
  The tests gain `WebApiCustomApiProbeTests` (about 11 seconds of test time on SQL Server, and about 8 seconds on
  PostgreSQL; no organization of its own), `OrganizationCustomApiDoorTests` (about 20 seconds on SQL Server and 16 on
  PostgreSQL, no organization of its own), `CustomApiReaderTwinTests`, `CustomApiDoorRequestTests` and
  `WebApiCustomApiModelTests`. The budget is the CI integration shards within 10% of the S.2f6c3a pull request run
  (#439), sum and slowest shard (S.2f6c3b, Decision 11).

### The audit and access operations on the organization service's model door (S.2f6c4a)

S.2f6c4a lets the organization service's model door take the five audit messages and the five access messages, and puts
the Web API's audit and access routes on that door: `AuditEndpoints` (`GET
audits({id})/Microsoft.Dynamics.CRM.RetrieveAuditDetails`, `GET RetrieveRecordChangeHistory(…)`, `GET
RetrieveAttributeChangeHistory(…)`, `POST DeleteRecordChangeHistory`, `POST DeleteAuditData`) and `AccessActions` (`GET
systemusers({id})/` and `teams({id})/Microsoft.Dynamics.CRM.RetrievePrincipalAccess(…)`, `GET
RetrieveSharedPrincipalsAndAccess(…)`, `POST GrantAccess`, `POST ModifyAccess`, `POST RevokeAccess`). MCP's
`get_audit_history` now writes its details with the same model writer. It is the first half of the fourth part of
S.2f6c; S.2f6c4b carries `FunctionController`. Nothing changes for a caller: every Web API answer (status, the headers a
route sets, the body, `$batch` included), every fault (code, status and text), every plug-in context, webhook body and
queued job context, every stored row, every MCP answer, and every golden of earlier steps stays as it was. The new
goldens in `tests/fixtures/webapi-access-golden/` were captured on the code before the change. Pull request #445.

- **The scope, measured; the split.** Before the change `Xrmd.WebApi` counted 8 files that name an SDK type, among them
  the three files of S.2f6c4:

  | File | Lines | Lines naming an SDK type (about) | Requests sent |
  |---|---|---|---|
  | `AuditEndpoints.cs` | 559 | 42 | RetrieveAuditDetails, RetrieveRecordChangeHistory, RetrieveAttributeChangeHistory, DeleteRecordChangeHistory, DeleteAuditData |
  | `AccessActions.cs` | 311 | 35 | RetrievePrincipalAccess, RetrieveSharedPrincipalsAndAccess, GrantAccess, ModifyAccess, RevokeAccess |
  | `FunctionController.cs` | 497 | 31 | WhoAmI, RetrieveUserPrivileges, RetrieveAppComponents, InitializeFrom, LocalTimeFromUtcTime, a read of the organization row |

  1,367 lines, about 108 of them naming an SDK type. Unlike the earlier parts of S.2f6c, seven of the ten audit and access
  names, and every name `FunctionController` sends, take an arm of their own at the SDK edge rather than its default
  branch, so each needs a door arm of its own; `FunctionController` also needs model twins the core does not have yet.
  `AuditEndpoints` and `AccessActions` share readers and a writer and move together: S.2f6c4a moves them (`Xrmd.WebApi`
  8 → 6), and S.2f6c4b carries `FunctionController` (S.2f6c4a, Decision 1). Not in S.2f6c4a: the SDK members of
  `OrganizationService` (unchanged: SOAP, MCP, the CLI and the other files keep calling them); `CoreResponses.TypedRequest`
  (below); `ActionController.ReadEntityReference`, `ReadEntity` and `ReadEntities`, which stayed as shims until S.2f6c5c removed them; the
  `$metadata` declarations other than the `AccessRights` enumeration.
- **The door's ten names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes the ten names, compared ordinal, so
  it now takes 46 fixed names and then the custom API catalog (S.2f6c4a, Decision 3). Each runs as the SDK member runs it,
  with the same checks and the same run as through the SDK edge (S.2f6c4a, Decision 2):
  - the five audit names take a new arm: the SDK member's audit arm without the mirror, `AuditMessages.ExecuteAsync` on
    the caller's model request without a session, the model response returned as it is;
  - RetrievePrincipalAccess and RetrieveSharedPrincipalsAndAccess take a new arm: the SDK member's access arm without the
    mirror, `AccessMessages.ExecuteAsync` on the caller's model request in a connection of its own, the model response
    returned as it is;
  - GrantAccess, ModifyAccess and RevokeAccess join `DefaultBranchMessages`: one pipeline run of the caller's request
    through the pipeline's model entry, as the SDK member's default branch runs the caller's request read in.

  The SDK edge's audit and access arms match their names ignoring case; the routes only send the canonical names, and
  another casing keeps the door's `NotSupportedException` with its text unchanged, as for every fixed name. The catalog
  rule (S.2f6c3b) is not consulted for a fixed name, so it is unchanged. No public member is added, and
  `OrganizationService.cs` stays SDK-free.
- **The request type a step is handed.** For the audit and access reads the handler gets the same model request on both
  paths, since the SDK edge reads the caller's request in first. The three share actions run through the pipeline's model
  entry: the SDK edge handed it the caller's typed request read in (`GrantAccessRequest`, …); the door's model request has
  no typed twin, so the model entry pairs it with `CoreResponses.TypedRequest(name)`, a plain request of the name for the
  three. The probes confirmed it before any change: each of the three, for a user and a team principal, with one right,
  several rights, `None` and `CreateAccess`, run through the pipeline's model entry with a model request and through the
  SDK member gave the same contexts at stages 10, 20 and 40, the same webhook bodies, the same queued contexts, the same
  share rows and the same faults, on both providers. `CoreResponses.TypedRequest` also serves requests the core issues
  itself, so it is not changed (S.2f6c4a, Decision 4).
- **The request is built in one place.** Each file has the standing form of the route files: a private `enum
  DoorMessage` naming its five messages and one `private static Request DoorRequest(DoorMessage message, ParameterBag
  parameters) => new Request { Name = message.ToString(), Parameters = parameters };`. `AuditEndpoints.ToFunctionRequest`
  and `ToActionRequest` map their `string` argument to the member in the switch that checked it before, with the same
  `ArgumentException` texts. `WebApiRelationModelTests.DoorNames` gains the ten names (S.2f6c4a, Decision 5).
- **The parameters keep their order.** A step's `InputParameters` and a webhook body list the request's parameters in
  order. The model request carries the same parameters, in the same order, with values whose SDK twins are the old
  values, as observed on the code before the change (S.2f6c4a, Decision 6):

  | Message | Parameters, in order | Values now (before) |
  |---|---|---|
  | RetrieveAuditDetails | `AuditId` | `Guid` (the same) |
  | RetrieveRecordChangeHistory | the order of the URL's parameter list among `Target` and `PagingInfo`; a `null` left out | `RecordReference` (`EntityReference`), `QueryPaging` (`PagingInfo`) |
  | RetrieveAttributeChangeHistory | the order of the URL's parameter list among `Target`, `AttributeLogicalName` and `PagingInfo`; a `null` left out | as above, `AttributeLogicalName` a `string` |
  | DeleteRecordChangeHistory | `Target` (instance annotations `@…` skipped; the entity form only) | `RecordReference` (`EntityReference`) |
  | DeleteAuditData | `EndDate` | `DateTime` in UTC, an offset applied (the same) |
  | RetrievePrincipalAccess | `Target`, then `Principal` (the bound user or team), whatever the URL's order | `RecordReference` (`EntityReference`) |
  | RetrieveSharedPrincipalsAndAccess | `Target` | `RecordReference` (`EntityReference`) |
  | GrantAccess, ModifyAccess | `Target`, then `PrincipalAccess`, whatever the body's order | `RecordReference`, `PrincipalAccessValue` (`EntityReference`, `PrincipalAccess`) |
  | RevokeAccess | `Target`, then `Revokee`, whatever the body's order | `RecordReference` (`EntityReference`) |

  The values are read in the old order, so the first fault is the old one: `AccessMask` before `Principal`, `Target`
  before the second parameter. A parameter given twice in a function's parameter list fails with the same text (the bag
  is ordinal, as the SDK collection).
- **The readers and writers, and the two files on the door.** Each reader and writer is a model twin with the old body
  (S.2f6c4a, Decision 7):
  - `ActionController.ReadRecordReference` (internal, new) holds the old `ReadEntityReference` body on a
    `RecordReference`; both `ReadEntityReference` overloads are now `SdkRecords.ToSdk(ReadRecordReference(…))` shims, as
    `ActionController` keeps SDK callers until S.2f6c5. `AuditEndpoints.ReadRecordReference` reads the entity form through
    it;
  - `AuditEndpoints.ToJson(AuditEntry, IMetadataStore, string, bool)` (public, new) is the old writer's body on the model
    audit entries. `@odata.type` comes from a map of the four kinds to `AttributeAuditDetail`, `RelationshipAuditDetail`,
    `ShareAuditDetail` and `RolePrivilegeAuditDetail`, the type names `$metadata` declares. The three members the model
    entries do not carry are written as the constants the old writer always wrote on every path a route reaches:
    `InvalidNewValueAttributes` `[]`, `LocLabelLanguageCode` `0` and `InvalidNewPrivileges` `[]`. A privilege's
    `PrivilegeName` is not written, as before. The depth and access texts are the same for every value, so no literal table
    is needed;
  - `AccessActions` reads and writes `AccessMask` for the SDK's `AccessRights` (`ReadAccessRights`, `FormatRights`,
    `ToJson`) and `PrincipalAccessValue` for `PrincipalAccess`; `AuditEndpoints.AddOperations` declares the `AccessRights`
    EDM enumeration from `Enum.GetValues<AccessMask>()`. The tests show the two enumerations have the same names, values,
    order and texts;
  - `get_audit_history` (`src/Xrmd.Mcp/Tools/DiagnosticsTools.cs`) writes each detail through the internal
    `AuditDetailJson`: the detail crosses into the model once and the model writer writes it; the tool's other lines are
    unchanged. A relationship audit detail with no target now raises the same `InvalidOperationException` ("The audit
    detail type '…' has no Web API form in xrmverse.") as a plain detail; it used to fail with a null reference. No path
    reaches either: the core's details always have a model twin;
  - the SDK writer `ToJson(AuditDetail, …)` and its helpers, and the SDK shims `AuditEndpoints.ReadPagingInfo` and
    `ReadReference`, are removed with their last caller;
  - both files send their requests through `OrganizationService.ExecuteAsync(Request, CancellationToken)`, read the
    answers as `AuditEntry`, `AuditEntryCollection`, `int`, `AccessMask` and `PrincipalAccessValue[]`, and name no SDK
    type. The `$metadata` navigation properties the two files declare are built by a new internal
    `ODataEdmModelBuilder.Navigation`, which makes the same object, so each file keeps a single request initializer.
- **Why nothing changes.** The door runs the SDK edge's arms for these names with the same checks and the same run,
  through the same handlers; the requests carry the same parameters in the same order with values whose SDK twins are the
  old values; the request type is not read. The routes read the same URL, query and body with the same checks and texts,
  and write the same JSON: the model writers are the old bodies on the model types, with the same texts. MCP answers the
  same: its details cross into the model once, and the writer is the same (S.2f6c4a, Decision 9). No SDK member of the
  organization service changes, so SOAP, the CLI and every SDK caller are untouched. At run time each Web API answer is
  converted once less; `get_audit_history` converts each detail once more (SDK to model).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values (S.2f6c4a, Decision 8):
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary adds the ten names; the names it checks the
    door refuses are all still refused, and none is one of the ten.
  - `WebApiRelationModelTests.DoorNames`: the ten names.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.WebApi` 8 → 6.
  - `AuditRoutingTests` and `AccessActionsJsonTests`: the model request's `Name` instead of the typed request's type, and
    `RecordReference`, `QueryPaging`, `PrincipalAccessValue`, `AccessMask` and the model audit entries with the same
    values; every asserted JSON value unchanged.
  - `ComputeDoorRequestTests.Paging_reader_twins_agree` and `…_refuse_alike`,
    `CustomApiReaderTwinTests.Reference_reader_twins_agree` and `…_refuse_alike`, and
    `AccessAuditTwinTests.Audit_writer_twins_agree`: only the leg that called a removed shim or the removed SDK writer is
    gone; the comparison with the written-out copy of the old reader or writer stays.
  - Visibility only, so the new tests reuse them: helpers of `AuditReadProbeTests` (`Stamper` among them) and
    `WebApiAccessAuditProbeTests` are `internal`.

  New:
  - `WebApiAccessAuditProbeTests` (integration): the four golden probes `Contexts_are_todays`, `Answers_are_todays`,
    `Faults_are_todays` and `Metadata_is_todays`, captured before any change, with tables of their own
    (`new_f6c4audited`, `new_f6c4shared`); `Access_and_audit_routes_name_no_sdk_type`, which checks by reflection that no
    member of the two classes (and of their nested and compiler-made types) names an SDK type;
    `Access_and_audit_routes_send_only_door_messages`; and
    `Mcp_audit_detail_without_a_model_twin_is_refused_with_the_base_detail_text`.
  - `OrganizationAccessAuditDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_access_and_audit` runs each case
    through the door and through the SDK member and compares the answer or the fault, the caller's request after the
    call, the dumps of steps at 10, 20 and 40, the webhook bodies, the queued jobs, the share rows and the audit rows
    left; each of the ten names in an open change set and under the migration lock, held by an organization service of
    the test's own. A role privilege grant's `PrivilegeName` is `""` read in from the SDK answer and `null` in the model
    answer; no route and no MCP tool writes it, so the test reads both as `null`.
    `Access_and_audit_names_pass_the_door_filter` checks that each of the ten names in another casing, and `WhoAmI`, keep
    the `NotSupportedException`, and that a custom API still passes the catalog rule.
  - `AccessAuditTwinTests` (`Xrmd.WebApi.Tests`): the reference reader twins agree and refuse alike with a written-out
    copy of the old reader; the audit writer twins agree, for 63 entries of the four kinds with and without formatted
    values, with a written-out copy of the old writer and through a round trip; `Access_rights_twins_agree`.
  - `AccessAuditDoorRequestTests` (`Xrmd.WebApi.Tests`): `Audit_requests_are_the_model_twins_of_todays` (164 cases) and
    `Access_requests_are_the_model_twins_of_todays` (250 cases) compare each built request with `SdkMessages.ToModel` of
    the request built as before, key by key in order; `First_fault_is_todays`.
  - `WebApiAccessAuditModelTests` (`Xrmd.Repository.Tests`): `Access_and_audit_routes_are_sdk_free` and
    `Access_and_audit_routes_build_only_door_requests` (every check of `Compute_routes_build_only_door_requests`).
- **What the probes pinned.** `tests/fixtures/webapi-access-golden/` holds four files (its README lists every case):
  - `contexts.txt`: what a step, a webhook and a queued job see of GrantAccess, ModifyAccess and RevokeAccess, for a user
    and a team, with one right, several rights and `None`, with `Target` as `@odata.id`, as a full URL and in the entity
    form, and the share rows stored after each call;
  - `answers.txt`: RetrieveAuditDetails and both histories for each audit entry kind (each column kind, a column and a
    table deleted after the change, an associate and a disassociate, shares and share changes, role privileges with each
    depth), with and without `Prefer: odata.include-annotations`, paged over two pages with the total and the cookie; the
    two deletes and the rows left; the access reads for a user and a team; and `get_audit_history`;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets, per caller; each route in a `$batch`
    change set and outside one; through the organization service's SDK member, the ten messages under the migration lock
    and in a change set;
  - `metadata.txt`: the `$metadata` elements the two files declare.

  Found while probing, all as before the change: in a `$batch` change set each GET route is refused with 400, the two
  deletes with 400, and GrantAccess, ModifyAccess and RevokeAccess run and are rolled back with the change set; outside
  one each route runs. Through the organization service, under the migration lock the audit and access reads run and
  the two deletes and the three share actions are refused with 503; in an open change set the five audit messages are
  refused with 400 and the other five run. Some answers are wrong, a known issue (#446, see
  [Known issues](../../known-issues.md)): the order of role privileges in an audit detail depends on the database, a few
  texts differ between routes for the same input, and a body that repeats a key answers the raw .NET text. Some answers
  are not yet checked against Dataverse (#447): operation names in another casing, a column or a table that does not
  exist in a history, DeleteRecordChangeHistory's `Target` form, DeleteAuditData's `EndDate` forms, the access masks
  GrantAccess and ModifyAccess refuse, RevokeAccess of a principal without a share, the texts of role privilege depths,
  paging limits and the `$metadata` declarations.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 8 → 6 (`AuditEndpoints.cs` and `AccessActions.cs` name no SDK
  namespace any more); no file enters (`ActionController.cs` counted already, and so did `DiagnosticsTools.cs` in
  `Xrmd.Mcp`, which stays 8); `Xrmd.Core` stays 16 (`OrganizationService.cs` stays SDK-free) and every other project as
  before. `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The source
  change is about 250 lines added and 140 removed in seven files. At run time the routes do the same work or less (above).
  The tests gain `WebApiAccessAuditProbeTests` (about 12 seconds of test time on SQL Server, and about 9 on
  PostgreSQL; no organization of its own), `OrganizationAccessAuditDoorTests` (about 33 seconds on SQL Server and
  20 on PostgreSQL, no organization of its own), `AccessAuditTwinTests`, `AccessAuditDoorRequestTests` and
  `WebApiAccessAuditModelTests`. The budget is the CI integration shards within 10% of the S.2f6c3b pull request run
  (#442), sum and slowest shard; that run's fourth shard ran much longer than the other three, so the shard timings in
  `eng/test-timings/` are refreshed (S.2f6c4a, Decision 11).

### The Web API functions on the organization service's model door (S.2f6c4b)

S.2f6c4b lets the organization service's model door take five more names (`WhoAmI`, `RetrieveUserPrivileges`,
`RetrieveAppComponents`, `InitializeFrom` and `LocalTimeFromUtcTime`) and puts the Web API's function routes on that door:
`FunctionController` (`GET WhoAmI`, `GET RetrieveCurrentOrganization(…)`, `GET
systemusers({id})/Microsoft.Dynamics.CRM.RetrieveUserPrivileges` with and without `()`, `GET RetrieveAppComponents(…)`, `GET
InitializeFrom(…)` and `GET LocalTimeFromUtcTime(…)`). It is the second half of the fourth part of S.2f6c, so S.2f6c4 and
the third part of S.2f6c are done. Nothing changes for a caller: every Web API answer (status, the headers a route sets,
the body, `$batch` included), every fault (code, status and text), every plug-in context, webhook body and queued job
context, every stored row, every MCP answer, and every golden of earlier steps stays as it was, apart from the two lines of
the custom API golden named under "The tests". The new goldens in `tests/fixtures/webapi-function-golden/` were captured on
the code before the change. Pull request #448.

- **The scope, measured; no split.** Before the change `Xrmd.WebApi` counted 6 files that name an SDK type
  (`ActionController.cs`, `FunctionController.cs`, `MetadataController.cs`, `OrganizationSoapEndpoint.cs` (removed in S.2r1),
  `Sdk/DeltaQuery.Sdk.cs` and `Sdk/RecordJson.Sdk.cs`). The file of S.2f6c4b is `FunctionController.cs` (497 lines, about 23
  of them naming an SDK type):

  | Route | Sent before the change | Answer read as before |
  |---|---|---|
  | `GET WhoAmI` | `WhoAmIRequest` | `WhoAmIResponse` |
  | `GET RetrieveCurrentOrganization(…)` | `WhoAmIRequest`, then a read of the `organization` row | `WhoAmIResponse`, `Entity` |
  | `GET systemusers({id})/…RetrieveUserPrivileges` | `RetrieveUserPrivilegesRequest` | `RolePrivilege[]` |
  | `GET RetrieveAppComponents(…)` | `RetrieveAppComponentsRequest` | `EntityCollection` |
  | `GET InitializeFrom(…)` | `InitializeFromRequest` | `Entity` |
  | `GET LocalTimeFromUtcTime(…)` | `OrganizationRequest("LocalTimeFromUtcTime")` | `DateTime` |

  `RetrieveUnpublished` is on the door since S.2f6b1 and does not change. Not in S.2f6c4b: the SDK members of
  `OrganizationService` (unchanged: SOAP, MCP, the CLI and the other files keep calling them); `CoreResponses.TypedRequest`
  (below); `ODataJson.ToRecordJson(Entity, …)`, which MCP still calls; the `$metadata` declarations, which name no SDK type;
  `UtcTimeFromLocalTime` on the door (below). The plan is five tasks and about the size of S.2f6c4a's (a smaller source
  change, fewer goldens), so it is not split (S.2f6c4b, Decision 1).
- **The time zone twin.** Of the five names, four had a model member in the core already (`CoreOperations.WhoAmIOf` and the
  model members of `RetrieveUserPrivileges`, `RetrieveAppComponents` and `InitializeFrom`; the SDK edge calls their SDK
  twins). Only `TimeZoneMessages.Execute` answered SDK types only. `TimeZoneMessages` is now `static partial`: `Execute(Request)
  → Response` (public, model) holds the old body on the model request, with the old fault texts, and answers a response
  named after the message with `LocalTime` (a `DateTime` of unspecified kind) or `UtcTime` (a UTC `DateTime`).
  `Execute(OrganizationRequest) → OrganizationResponse` moves to the new `src/Xrmd.Core/Sdk/TimeZoneMessages.Sdk.cs` as a
  shim: the request read into the model, the model `Execute`, then the old typed response (`LocalTimeFromUtcTimeResponse` or
  `UtcTimeFromLocalTimeResponse`, with its `ResponseName` and its one result). `TimeZoneMessages.cs` is SDK-free and the shim
  file enters, so `Xrmd.Core` stays at 16 (S.2f6c4b, Decision 2).
- **The door's five names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes the five names, compared ordinal, so it
  now takes 51 fixed names and then the custom API catalog (S.2f6c4b, Decision 3). Each runs as the SDK member runs it,
  with the same checks and the same run as through the SDK edge:
  - `WhoAmI` answers `CoreOperations.WhoAmIOf` for the caller and the organization;
  - `RetrieveUserPrivileges`, `RetrieveAppComponents` and `InitializeFrom` take the core's model member on the caller's model
    request, in a connection of its own;
  - `LocalTimeFromUtcTime` takes `TimeZoneMessages.Execute` on the caller's model request;
  - each answers the model response as it is.

  The SDK edge compares these names ordinal, so another casing keeps the door's `NotSupportedException` with its text
  unchanged. `UtcTimeFromLocalTime` is not taken: no route sends it (it has no Web API operation, #131), so it keeps the
  `NotSupportedException` and its pin in `OrganizationCustomApiDoorTests`; a later item adds it with its own test. No public
  member is added, `OrganizationService.cs` stays SDK-free, and the catalog rule (S.2f6c3b) is not consulted for a fixed name,
  so it is unchanged.
- **The organization read and what a step is handed.** `RetrieveCurrentOrganization` read the `organization` row through the
  SDK member `RetrieveAsync`. It now sends the door's `Retrieve` message with `Target` (a `RecordReference` of
  `organization` and the id) and `ColumnSet` (a `ColumnSelection` of `name`), in the order the SDK request carried them, and
  reads the row as a `Record` (`""` when the name is absent or null, as before). The model request of `Retrieve` is paired by
  the pipeline's model entry with `CoreResponses.TypedRequest("Retrieve")`, a `RetrieveRequest`, which is the type
  `RetrieveAsync` builds, so a step is handed the same request type on both paths. The probes confirmed it before any change:
  the door's `Retrieve` and `RetrieveAsync` gave the same answers, contexts at 10, 20 and 40, webhook bodies, queued jobs and
  faults, for each case, and both run under the migration lock and in a change set. `CoreResponses.TypedRequest` also serves
  requests the core issues itself, so it is not changed (S.2f6c4b, Decisions 4 and 5).
- **The request is built in one place.** `FunctionController` has the standing form of the route files: a private `enum
  DoorMessage` naming its six messages (the five names and `Retrieve`) and one `private static Request DoorRequest(DoorMessage
  message, ParameterBag parameters) => new Request { Name = message.ToString(), Parameters = parameters };`. Each route
  builds its request through a private builder (`ToWhoAmI`, `ToOrganizationRetrieve`, `ToRetrieveUserPrivileges`,
  `ToRetrieveAppComponents`, `ToLocalTimeFromUtcTime`); `ParseInitializeFrom` keeps its name, its checks and its texts and
  answers a `Request`. The builders are reached through the same parsers, so the order of the checks and the texts do not
  change. `WebApiRelationModelTests.DoorNames` gains the five names (S.2f6c4b, Decision 6).
- **The parameters keep their order.** A step's `InputParameters` and a webhook body list the request's parameters in
  order. The model request carries the same parameters, in the same order, with values whose SDK twins are the old values, as
  observed on the code before the change:

  | Message | Parameters, in order | Values now (before) |
  |---|---|---|
  | WhoAmI | none | none |
  | Retrieve (the organization row) | `Target`, `ColumnSet` | `RecordReference`, `ColumnSelection` (`EntityReference`, `ColumnSet`) |
  | RetrieveUserPrivileges | `UserId` | `Guid` (the same) |
  | RetrieveAppComponents | `AppModuleId` | `Guid` (the same) |
  | InitializeFrom | `EntityMoniker`, `TargetEntityName`, `TargetFieldType`, then `SkipParentalRelationshipMapping` only when given, whatever the URL's order | `RecordReference` (`EntityReference`), `string`, `InitializeFrom.TargetFieldType` (the SDK `TargetFieldType`), `bool` |
  | LocalTimeFromUtcTime | `TimeZoneCode`, then `UtcTime` | `int`, a UTC `DateTime` (the same; an offset in the URL is applied) |

  `TargetFieldType` is the one value whose model type is not what `SdkMessages.ToModel` gives (that keeps the SDK
  enumeration): the model request carries the core's `InitializeFrom.TargetFieldType`, with the same member names and values,
  which `InitializeFrom.Parameters` reads exactly as the SDK one. The probes ran 84 combinations (7 cases, 4 members, the
  skip flag absent, true and false) through `Parameters`, through the model run with each enumeration and through the SDK edge:
  the answers and faults are the same, and `Parameters` refuses an int, a string, `null` and an undefined number alike for
  both. The values are read in the old order, so the first fault is the old one (an unknown parameter, then `EntityMoniker`,
  `TargetEntityName`, `TargetFieldType`, `SkipParentalRelationshipMapping`).
- **The readers and writers.** Each writer is a model twin with the old body (S.2f6c4b, Decision 7):
  - `FunctionController.ToJson(string, IEnumerable<PrivilegeGrant>)` is the old writer's body on the model grants: `Depth` is
    `PrivilegeScope.ToString()` (the probes show every depth text, 0 to 4 and 9, equals the SDK depth's), the ids are
    `Guid.ToString()`, and `PrivilegeName` is written as it is (`null`, `""` or the name); no literal table was needed.
    The reader of the privileges never gives a grant without a name, so the S.2f6c4a difference between `""` and `null` cannot
    arise on this route;
  - `FunctionController.InitializedJson(string, IMetadataStore, Record)` is the old body on a `Record`: a `RecordReference`
    takes the lookup arm (navigation property and set as before, skipped when either is missing), every other value is written
    by `RollupActions.RowValueJson`, which gives the old texts (the probes compared string, empty string, int, long, decimal
    with trailing zeros, double, bool, Guid, a date of each kind, choice, choices, money, bytes and a reference). It is the
    third caller of `RowValueJson`, and its doc says so;
  - `RetrieveAppComponents` writes each row with the model `ODataJson.ToRecordJson(Record, …)` (the SDK shim's target since
    S.2f6b1), and reads `WhoAmI`, `RetrieveCurrentOrganization` and `LocalTimeFromUtcTime` as `Guid` and `DateTime` from the
    model response;
  - the SDK writers `ToJson(string, IEnumerable<RolePrivilege>)` and `InitializedJson(string, IMetadataStore, Entity)` are
    removed with their last callers, and `ODataJson.ToJsonValue(object?)` in `Sdk/RecordJson.Sdk.cs` went with its last caller
    (the SDK `InitializedJson`); the header comment of that file names the callers left (`ActionController` until S.2f6c5,
    MCP until S.2h; S.2h2a removed the file with MCP's calls);
  - `FunctionController.cs` names no SDK type and no `Xrmd.Abstractions.Sdk` member. Its XML docs that said "executed as the
    SDK request" say "sent through the organization service's model door"; the checks and faults are still the SDK path's.
- **Why nothing changes.** The door runs the SDK edge's arms for these names with the same checks and the same run, through
  the same model members; the organization row is read through the door's `Retrieve` arm, whose run is the SDK member's;
  the requests carry the same parameters in the same order with values whose SDK twins are the old values, `TargetFieldType`
  read alike. The routes read the same URL and query with the same checks and texts, and write the same JSON: the writers
  are the old bodies on the model types, with the old texts. SOAP, the CLI, MCP and every SDK caller of the time zone
  messages reach the same body through the shim. No SDK member of the organization service changes (S.2f6c4b, Decision 9).
  At run time each Web API answer is converted once less; a time zone message through the SDK edge converts once more
  (SDK to model and back).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values unless named (S.2f6c4b,
  Decision 8):
  - `OrganizationModelDoorTests.Door_takes_only_its_messages`: its summary adds the five names; in the list of names the door
    refuses, `"WhoAmI"` becomes `"whoAmI"`, since the door now takes `WhoAmI` and the other casing stays refused; the test
    still pins a name outside the door's names refused with a NotSupportedException, and nothing is written. This is a deliberate change.
  - The two other door filter tests that also pinned `"WhoAmI"` as refused,
    `OrganizationAccessAuditDoorTests.Access_and_audit_names_pass_the_door_filter` and
    `OrganizationCustomApiDoorTests.Catalog_names_pass_the_door_filter`, get the same `"whoAmI"` edit and the same reason.
  - `OrganizationCustomApiDoorTests.Sdk_edge_names_are_not_catalog_names`: the publisher-prefix fault and the two catalog
    checks stay for the four names; the door-refusal leg stays for `CloneAsPatch`, `CloneAsSolution` and
    `UtcTimeFromLocalTime`; for `LocalTimeFromUtcTime` it now checks that the door's answer (time zone code 110, 2026-03-29
    01:30 UTC) equals the model reading of the SDK member's answer to the same request. This is a deliberate change.
  - `tests/fixtures/webapi-customapi-golden/faults.txt`, section `names`: the door now takes `WhoAmI` and
    `LocalTimeFromUtcTime`, so two lines, which pinned the door's `NotSupportedException` for them since S.2f6c3b, were edited
    by hand in a commit of their own: `WhoAmI` is now `model door: OK Response`, and `LocalTimeFromUtcTime` with a `Text`
    parameter is now `model door: XrmdFaultException|0x80040203|400|Required parameter 'TimeZoneCode' of request
    'LocalTimeFromUtcTime' is missing or invalid.` (the SDK member's text). The file was not regenerated and nothing else in
    it changed. This is a deliberate change.
  - `WebApiRelationModelTests.DoorNames`: the five names.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.WebApi` 6 → 5.
  - `InitializeFromFunctionTests`: the typed properties of the old request become the model request's parameters
    (`EntityMoniker` a `RecordReference` with the same logical name and id, `TargetEntityName`, `TargetFieldType` the core's
    enumeration with the same member, `SkipParentalRelationshipMapping` present only when given); the `InitializedJson` case
    builds a `Record` with a `RecordReference`, a choice and money. `RetrieveUserPrivilegesTests`: `new RolePrivilege {…}`
    becomes `new PrivilegeGrant(…)`. Every asserted JSON value is unchanged.
  - `ODataJson.ToJsonValue` is not called any more, so three tests that reached it by reflection call a written-out copy of its
    old body instead: `WebApiRecordModelTests` (its list of shims loses the name), `WebApiRecordProbeTests` (the `ToJsonValue`
    section of `values.txt`, byte-identical on both providers) and `CustomApiDoorRequestTests`. `FunctionTwinTests` drops the
    legs that called the removed SDK writers and keeps the comparison with the written-out copies.
  - Visibility only (`private` → `internal`): helpers of `WebApiFunctionProbeTests` that `OrganizationFunctionDoorTests`
    reuses.

  New:
  - `WebApiFunctionProbeTests` (integration): the three golden probes `Contexts_are_todays`, `Answers_are_todays` and
    `Faults_are_todays`, captured before any change, with tables of their own (`new_f6c4bsource`, `new_f6c4btarget`);
    `Function_routes_name_no_sdk_type`, which checks by reflection that no member of `FunctionController` (and of its nested
    and compiler-made types) names an SDK type; and `Function_routes_send_only_door_messages`, which checks that each name of
    `DoorMessage` gets past the door's filter (a fault is allowed, but it must be a fault of the service, because `WhoAmI`
    answers without one).
  - `OrganizationFunctionDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_functions` runs 109 cases through the
    door and through the SDK member and compares the answer or the fault, the caller's request after the call, the dumps of
    steps at 10, 20 and 40, the webhook bodies and the queued jobs; each of the six calls in an open change set and under the
    migration lock, held by an organization service of the test's own. `Function_names_pass_the_door_filter` checks that each
    of the five names gets the same outcome on both paths, that each name with the case of its first letter flipped, and
    `UtcTimeFromLocalTime`, keep the `NotSupportedException`, and that a custom API still passes the catalog rule.
  - `TimeZoneTwinTests` (`Xrmd.Core.Tests`): `Time_zone_twins_agree` (192 inputs, with a written-out copy of the old body,
    typed requests included) and `Time_zone_twins_refuse_alike`.
  - `FunctionTwinTests` (`Xrmd.WebApi.Tests`, 38 cases): the privilege writers agree for each depth, a null name, an empty
    name and a mixed list; the initialized writers agree for each column kind, each lookup shape and a record of every kind
    mixed; both give the same fault for an unknown table.
  - `FunctionDoorRequestTests` (`Xrmd.WebApi.Tests`): `Function_requests_are_the_model_twins_of_todays` (503 cases, 480 of
    them `InitializeFrom`) compares each built request with `SdkMessages.ToModel` of the request built as before, key by key in
    order, `TargetFieldType` by its type name and its number; `First_fault_is_todays` (8 pairs of faults).
  - `WebApiFunctionModelTests` (`Xrmd.Repository.Tests`): `Function_routes_are_sdk_free` and
    `Function_routes_build_only_door_requests` (every check of `Compute_routes_build_only_door_requests`).
- **What the probes pinned.** `tests/fixtures/webapi-function-golden/` holds three files (its README lists every case):
  - `contexts.txt`: what the organization row read and the other routes hand over, for each route as the code before the
    change gave it;
  - `answers.txt`: each route's body for each case: the organization name, the privileges of a user with each depth, the
    components of an app, `InitializeFrom` for each column kind, each `TargetFieldType` member and the skip flag,
    `LocalTimeFromUtcTime` around the changes of daylight saving time, and the six calls through the organization
    service's SDK member;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets per caller; every URL parameter of the five
    routes given twice; each route in a `$batch` change set and outside one; through the organization service's SDK
    member, the six calls under the migration lock and in a change set.

  Found while probing, all as before the change: in a `$batch` change set each of the routes is refused with 400 ("A GET
  request is not allowed in a change set."), outside one each runs. Through the organization service's SDK member, all six
  calls run under the migration lock and in an open change set. The Web API answers `GET WhoAmI()` and `POST WhoAmI` with
  404; it has no `UtcTimeFromLocalTime` route; every route in lower case runs, while the SDK member throws a
  `NotSupportedException` for the time zone names in another casing; `AccessType`, `AppModuleId`, `TimeZoneCode` and `UtcTime`
  given twice answer 400 while `TargetEntityName` and the other `InitializeFrom` parameters take the last value; `AppModuleId`
  in braces runs and the empty GUID answers 400 with a misleading text; an empty parameter list answers 404 for four of the
  routes. Some answers are wrong, a known issue (#449, see [Known issues](../../known-issues.md)): `InitializeFrom` copies a
  reference into a lookup of another table, its repeated parameters run while the other functions' answer 400, and the time
  zone names in another casing throw a raw `NotSupportedException` through the organization service. Some answers are not yet
  checked against Dataverse (#450): `WhoAmI()` with parentheses, the missing Web API `UtcTimeFromLocalTime`, the `Z` and the
  dropped fractions of `LocalTime`, `AppModuleId` in braces, and the `TargetFieldType` forms.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` 6 → 5 (`FunctionController.cs` names no SDK namespace any more); one
  file leaves `Xrmd.Core` and one enters, so it stays at 16; every other project as before.
  `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The source change is
  about 190 lines added and 100 removed in seven files. At run time the routes do the same work or less (above). The tests
  gain `WebApiFunctionProbeTests` (about 13 seconds of test time on SQL Server, and about 9 on PostgreSQL; no organization of
  its own), `OrganizationFunctionDoorTests` (about 11 seconds for its main test on SQL Server), `TimeZoneTwinTests`,
  `FunctionTwinTests`, `FunctionDoorRequestTests` and `WebApiFunctionModelTests`. The budget is the CI integration shards
  within 10% of the S.2f6c4a pull request run (#445), sum and slowest shard; the shard timings in `eng/test-timings/` were
  refreshed in S.2f6c4a and are refreshed here only if the slowest shard misses its budget while the sum holds (S.2f6c4b,
  Decision 11).

### The file, seed and read actions of `ActionController` on the organization service's model door (S.2f6c5a)

S.2f6c5a puts fourteen Web API actions and functions of `ActionController` on the organization service's model door: the five
file block actions (`InitializeFileBlocksUpload`, `UploadBlock`, `CommitFileBlocksUpload`, `InitializeFileBlocksDownload` and
`DownloadBlock`), `DeleteFile`, `GetTrackingTokenEmail`, `RetrieveExchangeRate(…)`, `RetrieveFormattedImportJobResults(…)`,
`CloneAsPatch`, `CloneAsSolution`, and the three autonumber messages (`SetAutoNumberSeed`, `GetAutoNumberSeed(…)` and
`GetNextAutoNumberValue(…)`). It is the first of three parts of S.2f6c5, so S.2f6c5 is not done. Nothing changes for a caller:
every Web API answer (status, the headers a route sets, the body, `$batch` included), every fault (code, status and text),
every plug-in context, webhook body and queued job context, every stored row (the autonumber sequences, the file rows and the
blobs included), every MCP answer, and every golden of earlier steps stays as it was, apart from the two lines of the custom API
golden named under "The tests". The new goldens in `tests/fixtures/webapi-unbound-golden/` were captured on the code before the
change. Pull request #451.

- **The scope, measured; split in three.** `ActionController.cs` has 894 lines, about 33 of them naming an SDK type. Its 28
  operations need model twins of three SDK-only collaborators (the autonumber messages, the metadata-write entry with the
  solution component messages and the `Label` value, and the request readers of the solution importer and exporter with four
  SDK-only parameter values), about three times the size of S.2f6c4b, so the item is split by collaborator:

  | Part | Operations | Needs |
  |---|---|---|
  | S.2f6c5a (this step) | the fourteen above | the small autonumber twin; the door's default branch for `DeleteFile`, `GetTrackingTokenEmail` and `RetrieveExchangeRate` |
  | S.2f6c5b | `InsertOptionValue`, `UpdateOptionValue`, `PublishXml`, `PublishAllXml`, `AddSolutionComponent`, `RemoveSolutionComponent` | a model entry of the metadata writes and of the solution component messages, the `Label` parameter as the model label set |
  | S.2f6c5c | `ImportSolution`, `ImportSolutionAsync`, `ExportSolution`, `UninstallSolutionAsync`, `StageAndUpgrade`, `StageAndUpgradeAsync`, `DeleteAndPromote`, `DeleteAndPromoteAsync` | model readers of the solution importer and exporter, model values of `SolutionParameters`, `LayerDesiredOrder`, `ExportComponentsParams` and `ComponentParameters`; then the SDK path of the file is removed and the file is SDK-free |

  `ExecuteCosmosSqlQuery` has been on the door since S.2f6c3a. S.2f6c5b and S.2f6c5c may be planned as one. The file stays
  SDK in this step, so `Xrmd.WebApi` stays at 5 until S.2f6c5c (5 → 4 then).
- **The autonumber twin.** `AutoNumberMessages` is now `sealed partial`: `ExecuteAsync(Request, Caller, DataSession?,
  CancellationToken) → Task<Response>` (public, model) holds the old body on the model request: the name matched ignoring
  case, the table read from the store by its lower-case name and the column from its `Attributes` ignoring case, the
  autonumber check on the model column (a `TextColumn` with an `AutoNumberFormat`, the model type of the string attribute the
  SDK check accepted; every other column kind is refused as before), `Value` as an `int` or a `long`, the same session
  handling and the same SQL. It answers a model `Response` with the old result (`AutoNumberSeedValue` or `NextAutoNumberValue`,
  a `long`; none for `SetAutoNumberSeed`) and no response name, as the SDK responses had none. The SDK `ExecuteAsync` moves
  to the new `src/Xrmd.Core/Sdk/AutoNumberMessages.Sdk.cs` as a shim: the request read into the model, the model member, then
  the old typed response (`SetAutoNumberSeedResponse`, `GetAutoNumberSeedResponse` or `GetNextAutoNumberValueResponse`) with
  the one result copied. `AutoNumberMessages.cs` is SDK-free and the shim file enters, so `Xrmd.Core` stays at 16 (S.2f6c5a,
  Decision 3).
- **The door's nine names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes nine more names, compared ordinal, so it
  now takes 60 fixed names and then the custom API catalog. Each runs as the SDK member runs it, with the same checks and the
  same run as through the SDK edge:
  - `DeleteFile`, `RetrieveExchangeRate` and `GetTrackingTokenEmail` join the default branch (the five file block names were
    already there); `DeleteFile` was not on the door before, because S.2f6c2 left it to this step;
  - `RetrieveFormattedImportJobResults` reads the import job's `data` column through the door's `Retrieve` and answers the
    formatted results as before;
  - `CloneAsPatch` and `CloneAsSolution` answer the fault of the SDK member with its text ("… is not supported: solution
    patches are not supported yet by xrmverse."); they are fixed names now, so the catalog rule (S.2f6c3b) is not consulted
    for them, and the rule itself is unchanged;
  - the three autonumber messages take the model twin above;
  - each answers the model response as it is.

  The SDK edge matches the autonumber messages ignoring case; the door compares all nine names ordinal, so another casing
  keeps the door's `NotSupportedException` with its text unchanged (the route sends the exact name). No public member is added
  and `OrganizationService.cs` stays SDK-free.
- **What a step is handed.** Every request of the fourteen is a plain request of its name on the SDK path, and the model
  request is paired by the pipeline's model entry with a plain request of the name, so a step sees the same request type on
  both paths. The import job read of `RetrieveFormattedImportJobResults` is a `Retrieve` on both paths, paired with
  `RetrieveRequest`. The probes confirmed it before any change: through the door and through the SDK member, `DeleteFile`,
  `RetrieveExchangeRate`, `GetTrackingTokenEmail` and the job read gave the same answers or faults, dumps at 10, 20 and 40,
  webhook bodies and queued jobs for every caller they ran as (30 cases, none different). `CoreResponses.TypedRequest` also
  serves requests the core issues itself, so it is not changed (S.2f6c5a, Decision 5).
- **The request is built in one place.** `ActionController` has a private `enum DoorMessage` naming the fourteen messages and
  one `private static Request DoorRequest(DoorMessage message, ParameterBag parameters) => new Request { Name =
  message.ToString(), Parameters = parameters };`. An operation goes through the door when a `DoorMessage` member has its name
  (ordinal); every other operation still becomes the SDK request of its name until S.2f6c5c. The loop that read the body's
  parameters is now one reader, `ReadParameters(…, bool model)`, with the same checks, texts and order (annotations skipped,
  unknown parameter, `null` handling, the `SolutionComponent` name); the SDK `ToRequest` (public, unchanged signature) and the
  new `public static Request ToDoorRequest(string action, JsonObject body, IMetadataStore store, bool ieee754Compatible =
  false)` both call it. The model reader reads the `Target` entity reference as a `RecordReference`; the five parameter kinds
  that have no model value yet (`EntityCollection`, `SolutionParameters`, `LayerDesiredOrder`, `ExportComponentsParams` and
  `Label`) throw an `InvalidOperationException` in the model mode, which no door operation reaches. The functions send
  `DoorRequest` from the ids and strings their parsers read (`ToStringFunctionRequest` became
  `ToStringFunctionParameters`, with the same checks and texts), and the two patch actions send an empty request after the
  body was read. `WebApiRelationModelTests.DoorNames` gains the nine names (S.2f6c5a, Decision 6).
- **The parameters keep their order.** A step's `InputParameters` and a webhook body list the request's parameters in
  order. Both paths carry the same parameters, in the same order, with values whose SDK twins are the old values, as observed
  on the code before the change:

  | Message | Parameters, in order | Values now (before) |
  |---|---|---|
  | InitializeFileBlocksUpload | `Target`, `FileName`, `FileAttributeName` | `RecordReference` (`EntityReference`), `string`, `string` |
  | UploadBlock | `BlockId`, `BlockData`, `FileContinuationToken` | `string`, `byte[]`, `string` |
  | CommitFileBlocksUpload | `FileName`, `MimeType` only when given, `BlockList`, `FileContinuationToken` | `string`, `string`, `string[]`, `string` |
  | InitializeFileBlocksDownload | `Target`, `FileAttributeName` | `RecordReference` (`EntityReference`), `string` |
  | DownloadBlock | `Offset`, `BlockLength`, `FileContinuationToken` | `long`, `long`, `string` |
  | DeleteFile | `FileId` | `Guid` (the same) |
  | SetAutoNumberSeed | `EntityName`, `AttributeName`, `Value` | `string`, `string`, `long` (the same) |
  | GetTrackingTokenEmail | `Subject` only when given (`null` is the same as absent) | `string` (the same) |
  | GetAutoNumberSeed, GetNextAutoNumberValue | `EntityName`, `AttributeName`, in the URL's order | `string` (the same) |
  | RetrieveFormattedImportJobResults, RetrieveExchangeRate | `ImportJobId`, `TransactionCurrencyId` | `Guid` (the same) |
  | CloneAsPatch, CloneAsSolution | none | none |

  The parameters of the POST actions follow the body's order, a `null` of an optional one is not set. `UnboundDoorRequestTests`
  compares each built request with `SdkMessages.ToModel` of the request built as before, key by key in order.
- **The answer writer.** `ActionController.ResponseJson(string, string, Response)` is the old `Respond` body on the model
  response (the same value switch for `Guid`, `string`, `long`, `int`, `decimal`, `bool` and `byte[]`, the same
  `InvalidOperationException` text for another type, `null` for an operation without a response type). The model `Respond`
  writes it (204 with `OData-Version: 4.0`, or the JSON result) and the SDK `Respond` is its shim through
  `SdkMessages.ToModel`, which serves the operations still on the SDK path until S.2f6c5c. The probes showed that `ToModel`
  keeps the CLR type and value of every response property of the file's operations, including a decimal's scale and the bytes.
  The class summary of `ActionController` now says that the fourteen operations are sent through the organization service's
  model door and the others become the SDK request of the same name.
- **Why nothing changes.** The door runs the SDK edge's arms for these names with the same checks and the same run (the
  migration lock and the open change set included); each request carries the same parameters in the same order, read by the
  same loop; a step is handed the same request type; the answer is written by the old body. The routes read the same body,
  URL and query with the same checks and texts. SOAP, the CLI, MCP and every SDK caller of the autonumber messages reach the
  same body through the shim. No SDK member of the organization service changes. At run time each of the fourteen requests and
  answers is converted once less on the Web API; an autonumber message through the SDK edge is converted once more (SDK to
  model and back), and each SDK operation of the file once more for its answer (S.2f6c5a, Decision 9).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values unless named (S.2f6c5a,
  Decision 8):
  - `OrganizationFileDoorTests.File_names_pass_the_door_filter`: `"DeleteFile"` becomes `"deleteFile"`, since the door now
    takes `DeleteFile` and the other casing stays refused; the test still pins a name outside the door's names refused with a
    `NotSupportedException`, and nothing is written. This is a deliberate change.
  - `OrganizationCustomApiDoorTests.Sdk_edge_names_are_not_catalog_names`: the publisher-prefix fault and the two catalog
    checks stay for the four names; the door-refusal leg stays for `UtcTimeFromLocalTime`; for `CloneAsPatch` and
    `CloneAsSolution` it now checks that the door's fault equals the SDK member's fault for the same name (type, code, status
    and text). This is a deliberate change.
  - `tests/fixtures/webapi-customapi-golden/faults.txt`, section `names`: the door now answers `CloneAsPatch` and
    `CloneAsSolution` as the SDK member does, so two lines, which pinned the door's `NotSupportedException` for them since
    S.2f6c3b, were edited by hand in a commit of their own: the `model door:` line of each is now
    `XrmdFaultException|0x80040203|400|` followed by the SDK member's text. The file was not regenerated and nothing else in
    it changed. This is a deliberate change.
  - `WebApiRelationModelTests.DoorNames`: the nine names.
  - `ActionTwinTests`: `PatchActions` is now an array of `DoorMessage`, so the line that read it as `string[]` reads the same
    two names through `ToString()`; every assertion is unchanged.
  - Visibility only (`private` → `internal`): helpers of `WebApiUnboundProbeTests` that `OrganizationUnboundDoorTests` reuses.
  - `tests/fixtures/sdk-usage-baseline.json` is unchanged (`Xrmd.WebApi` 5, `Xrmd.Core` 16).

  New:
  - `WebApiUnboundProbeTests` (integration): the three golden probes `Contexts_are_todays`, `Answers_are_todays` and
    `Faults_are_todays`, captured before any change, with a table of its own (`new_f6c5aseed`);
    `Unbound_routes_name_no_sdk_type`, which checks by reflection that no member of the door path of `ActionController` (and of
    its nested and compiler-made types) names an SDK type; and `Unbound_routes_send_only_door_messages`, which checks that
    each name of `DoorMessage` gets past the door's filter and that the metadata and solution operations still answer as the
    SDK member does.
  - `OrganizationUnboundDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_unbound_actions` runs 172 cases through
    the door and through the SDK member and compares the answer or the fault, the caller's request after the call, the dumps of
    steps at 10, 20 and 40, the webhook bodies and the queued jobs, each of the fourteen also in an open change set and under
    the migration lock; `Unbound_names_pass_the_door_filter` checks that each of the nine names gets the same outcome on both
    paths and that a custom API still passes the catalog rule.
  - `AutoNumberTwinTests` (integration): `Autonumber_twins_agree` (30 inputs, typed and plain requests, `int` and `long`
    values, other casings, with a written-out copy of the old body) and `Autonumber_twins_refuse_alike`.
  - `ActionTwinTests` (`Xrmd.WebApi.Tests`): the request readers agree (every body of the routing tests and of the file tests,
    each parameter with each value of its kind, each wrong type, `null` and an annotation, with `IEEE754Compatible` off and
    on), every door operation has model kinds, and the answer writers agree for every operation and every value type.
  - `UnboundDoorRequestTests` (`Xrmd.WebApi.Tests`): `Unbound_requests_are_the_model_twins_of_todays` (35 bodies, each with
    `IEEE754Compatible` off and on, 20 string function inputs, 8 GUID function inputs and the two patch actions),
    `First_fault_is_todays`, and `Door_posts_reach_the_model_door`, which checks that the eight door POST actions reach the
    model door and three others still reach the SDK member.
  - `WebApiUnboundModelTests` (`Xrmd.Repository.Tests`): `Unbound_routes_build_only_door_requests`: one `new Request`, in
    `DoorRequest`; one `new OrganizationRequest`, in the SDK `ToRequest`; each send is a `DoorRequest`, a builder answering
    one, or the one SDK send in `PostAsync`. It skips the `$metadata` declaration of a navigation property, which names a
    property and is not a request, until S.2f6c5c makes the file SDK-free.
- **What the probes pinned.** `tests/fixtures/webapi-unbound-golden/` holds three files (its README lists every case):
  - `contexts.txt`: what a step at 10, 20 and 40, a webhook and a queued job see behind each operation, for each caller;
  - `answers.txt`: each operation's body for each case, the autonumber sequence after each autonumber case, and the same
    messages through the organization service's SDK member;
  - `faults.txt`: pairs of inputs that differ by one, and the outcome each gets per caller; every parameter of every action
    missing, `null`, of another JSON type, with an annotation and given twice; every URL parameter of the functions given twice;
    each operation in a `$batch` change set and outside one; through the SDK member, the fourteen messages under the
    migration lock and in an open change set.

  Found while probing, all as before the change: in a `$batch` change set the four `GET` functions answer 400 ("A GET request
  is not allowed in a change set."), `SetAutoNumberSeed` answers 400 ("cannot run in a change set: it commits in a transaction
  of its own.") and `CloneAsPatch` and `CloneAsSolution` answer 400 ("cannot run in a change set: only record writes, $ref and
  actions can."), although they are actions; outside a change set all run. Under the migration lock only
  `RetrieveFormattedImportJobResults` and `RetrieveExchangeRate` run: the other twelve answer 503 with a text that says reads are
  allowed. In an open change set the three autonumber messages are refused, the two reads among them. Through the SDK member
  `RetrieveFormattedImportJobResults`, `CloneAsPatch` and `CloneAsSolution` in another casing throw a `NotSupportedException`,
  while the other names of the file run in any casing; every route in another casing runs as the canonical name. A repeated
  JSON key of an action answers 400 for every parameter (#446); a GUID function parameter given twice, or followed by an
  unknown parameter, answers "Invalid … a GUID is expected." with the rest of the list as the value, while the autonumber
  functions answer "is given more than once"; `ImportJobId` as the empty GUID answers 400 where `TransactionCurrencyId` and
  `FileId` answer 404; `InitializeFileBlocksDownload` matches the column name case-sensitively where the autonumber messages
  do not; `SetAutoNumberSeed` accepts 0 and `Int64.MaxValue`; the SDK autonumber messages ignore an unknown parameter that the
  Web API refuses; a missing `FileAttributeName` answers "Attribute '' not found…" and a missing `FileContinuationToken`
  "token is not valid". The wrong answers are a known issue (#452) and the behaviours not yet checked against Dataverse are
  listed in #453 (see [Known issues](../../known-issues.md)). `GetTrackingTokenEmail` answers its tracking-off fault in every case:
  its success answer is not pinned, because the probes never write the organization row.
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` stays at 5 (`ActionController.cs` keeps the SDK for the operations of
  S.2f6c5b and S.2f6c5c), and one file leaves `Xrmd.Core` while one enters, so it stays at 16; every other project as before.
  `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The tests gain
  `WebApiUnboundProbeTests` (about 12 seconds of test time on SQL Server, and about 8 on PostgreSQL; no organization of its
  own), `OrganizationUnboundDoorTests` (about 17 seconds for its main test on SQL Server), `AutoNumberTwinTests`,
  `ActionTwinTests`, `UnboundDoorRequestTests` and `WebApiUnboundModelTests`. The budget is the CI integration shards within
  10% of the S.2f6c4b pull request run (#448), sum and slowest shard; the shard timings in `eng/test-timings/` are refreshed
  only if the slowest shard misses its budget while the sum holds (S.2f6c5a, Decision 11).

### The publish and solution component actions of `ActionController` on the organization service's model door (S.2f6c5b1)

S.2f6c5b1 puts four Web API actions of `ActionController` on the organization service's model door: `PublishXml`,
`PublishAllXml`, `AddSolutionComponent` and `RemoveSolutionComponent`. It is the first of two parts of S.2f6c5b, so S.2f6c5b
and S.2f6c5 are not done. Nothing changes for a caller: every Web API answer (status, the headers a route sets, the body,
`$batch` included), every fault (code, status and text), every stored row (the `solutioncomponent` rows, the `Default`
membership, `rootcomponentbehavior`, the root component of the columns a table brings, the metadata cache after a publish),
every MCP answer, and every golden of earlier steps stays as it was. The new goldens in
`tests/fixtures/webapi-component-golden/` were captured on the code before the change. Pull request #456.

- **The scope, measured; split in two.** `ActionController.cs` has about 1,000 lines; since S.2f6c5a its fourteen door
  operations go through the door and every other action becomes the SDK request of its name. The six operations S.2f6c5a left
  to S.2f6c5b reach the SDK edge's metadata-write arm, `MetadataOperations.ExecuteAsync(OrganizationRequest, …)`, which has no
  model entry. The four of this step need about 140 lines; the two option value messages need about 300 more (their body on
  the model metadata types and a model reader of the `Label` parameter), over one step's size, so S.2f6c5b is split by
  collaborator:

  | Part | Operations | Needs |
  |---|---|---|
  | S.2f6c5b1 (this step) | `PublishXml`, `PublishAllXml`, `AddSolutionComponent`, `RemoveSolutionComponent` | a model entry of `MetadataOperations` for the four messages, the solution component messages on the model |
  | S.2f6c5b2 | `InsertOptionValue`, `UpdateOptionValue` | their body in the model entry (on the model choice, option, label and column types), the `Label` parameter read as the model label set, its SDK conversion in the shim |
  | S.2f6c5c (unchanged) | the eight solution operations | as S.2f6c5a describes; then the file is SDK-free |

  `Xrmd.WebApi` stays at 5 in both parts of S.2f6c5b.
- **The model entry of `MetadataOperations`.** `MetadataOperations` is now `sealed partial`. The new SDK-free file
  `src/Xrmd.Core/MetadataOperations.Model.cs` holds `public async Task<Response> ExecuteAsync(Request request, Caller caller,
  DataSession? session, CancellationToken ct)` and `public static bool IsModelMessage(string? messageName)`, true for the four
  names in any casing (as the metadata messages are matched). The body is the old one for these names, on the model request:
  the null checks, the write's privilege and kind, a session without a transaction refused with the same
  `InvalidOperationException`, the canonical name, the privilege demand; the publish messages reload the metadata store when
  no session is given and answer a model `Response` named as the canonical message; the component messages run the model
  solution component messages in the caller's session or in a session of their own (committed, or rolled back and the
  exception rethrown). Any other name is a `NotSupportedException` ("Request '…' is not a metadata message the model entry
  takes yet: use the SDK member."). The private `InOwnSessionAsync` became generic, with the same body.
- **The shim.** The SDK `ExecuteAsync(OrganizationRequest, Caller, DataSession?, CancellationToken)` keeps serving the other
  metadata writes. After its two null checks it hands a name `IsModelMessage` takes to the model entry, the request read into
  the model by `SdkMirror`, and answers the old typed response: `PublishXmlResponse` or `PublishAllXmlResponse`, or
  `AddSolutionComponentResponse` or `RemoveSolutionComponentResponse` with the result `id`, each with the canonical
  `ResponseName`. The old SDK code of these four messages is removed, since nothing reaches it. So SOAP, the CLI
  (`solution add-component`, `solution publish`), MCP, `MetadataController`, the admin services that call
  `MetadataOperations` with a session of their own, and every other SDK caller reach the same body. The probes confirmed that
  `SdkMirror` keeps every parameter of the four messages as given: a plain request as the Web API built it, a typed
  `AddSolutionComponentRequest` as the process authoring builds it, `Guid`, `int`, `string`, `bool`, `string[]`, a
  `List<string>` and `null`.
- **The model solution component messages.** `SolutionComponentMessages.ExecuteAsync(Request, DataSession,
  CancellationToken) → Task<Response>` replaces the SDK member, whose only caller was the metadata-write entry. It is the old
  body on the model request, reading the model metadata store (`GetAllTables`, `GetOneToManyDefinitions`,
  `GetManyToManyDefinitions`, `GetAllChoiceSets`, `GetTable`) where it read the SDK view; the probes compared both views on the
  shared organization (tables, columns, choices and relationships, by `MetadataId`, on both engines) and found them equal. It
  answers a model `Response` named `AddSolutionComponent` or `RemoveSolutionComponent` with the result `id`, and every fault
  text is the old one. The file no longer names an SDK type, so `Xrmd.Core` goes from 16 to 15 in the SDK usage counter
  (S.2f6c5b1, Decision 3).
- **The door's four names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes `PublishXml`, `PublishAllXml`,
  `AddSolutionComponent` and `RemoveSolutionComponent`, compared ordinal, so it now takes 64 fixed names and then the custom
  API catalog. One arm sends them to the model entry with the resolved caller and no session, and answers the model response
  as it is: the same checks and the same run as through the SDK edge (the migration lock and the open change set are the
  door's shared checks already). The SDK edge matches these names ignoring case; the door compares them ordinal, so another
  casing (`publishXml`, `PUBLISHALLXML`) keeps the door's `NotSupportedException` with its text unchanged (the route sends
  the exact name). No public member is added and `OrganizationService.cs` stays SDK-free.
- **The request reader and the answer writer do not change.** The parameter kinds of the four operations (`String`, `Guid`,
  `Int32`, `Boolean`, `StringCollection`, and `SolutionComponent`, read as `ComponentId` before the value is read) already
  have model values equal to the SDK ones, and `ResponseJson` writes `id` or 204. In `ActionController` the `DoorMessage`
  enum gains the four names after `CloneAsSolution`, so `PostAsync` sends their `ToDoorRequest`; the class summary names
  them among the door operations. Nothing else in the file changes. Both paths carry the same parameters in the same order,
  as observed on the code before the change:

  | Message | Parameters, in order | Values |
  |---|---|---|
  | PublishXml | `ParameterXml` when given | `string` |
  | PublishAllXml | none (any parameter is refused) | none |
  | AddSolutionComponent | the body's keys in the body's order, annotations skipped, `DoNotIncludeSubcomponents` `null` left unset | `Guid`, `int`, `string`, `bool`, `string[]` |
  | RemoveSolutionComponent | `ComponentId` (from `SolutionComponent`), `ComponentType`, `SolutionUniqueName`, in the body's order | `Guid`, `int`, `string` |
- **Why nothing changes.** The door runs the SDK edge's arm for these names with the same checks and the same run; each
  request carries the same parameters in the same order with equal values; the answer is written by the old body. At run time each
  of the four requests and answers is converted once less on the Web API, and each SDK call of the four messages once more
  (the request read into the model).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values unless named (S.2f6c5b1,
  Decision 6):
  - `ActionTwinTests`: `DoorNames` gains the four names; `Door_operations_have_model_kinds` counts 16 operations with
    parameters instead of 12, and the expected keys of a door operation name `SolutionComponent` `ComponentId`, the name the
    reader gives it.
  - `UnboundDoorRequestTests.Door_posts_reach_the_model_door`: `PublishAllXml` now reaches the model door (a deliberate
    change), and `PublishXml`, `AddSolutionComponent` and `RemoveSolutionComponent` are added; `UpdateOptionValue` and
    `DeleteAndPromote` stay the examples of the SDK path.
  - `WebApiUnboundProbeTests.Unbound_routes_send_only_door_messages`: the enum's names are the fourteen of S.2f6c5a followed by
    the four of `WebApiComponentProbeTests.Messages`; the loop that checks that a request with no parameter is refused walks
    the fourteen, because `PublishXml` and `PublishAllXml` run with no parameter (the four are checked by the tests below).
  - `WebApiRelationModelTests.DoorNames`: the four names.
  - `WebApiComponentProbeTests`: the null request of one case is cast to `OrganizationRequest`, since `MetadataOperations`
    now has two `ExecuteAsync` overloads; compile-only, the golden is unchanged.
  - `tests/fixtures/sdk-usage-baseline.json`: `Xrmd.Core` 16 → 15.

  New:
  - `WebApiComponentProbeTests` (integration): the three golden probes `Answers_are_todays`, `Rows_are_todays` and
    `Faults_are_todays`, captured before any change, with a table of its own (`new_f6c5bcomp`), a global choice, a web
    resource, a process definition and solutions of their own; and `Component_routes_send_only_door_messages`, which checks
    that the four names are door messages that pass the door's filter and that an option value and a solution operation still
    answer as the SDK member does (status, code and message).
  - `MetadataWriteTwinTests` (integration): `Component_twins_agree` runs 41 inputs through the shim and through the model
    entry, each with no session, in a caller's session committed and rolled back, and as a member, and compares the answers
    (name, keys, values and CLR types) and the rows; `Component_twins_refuse_alike` compares 49 refused inputs and the four
    messages in a session without a transaction (type, code, status, text and rows), and the names the model entry refuses.
  - `OrganizationComponentDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_component_actions` runs 88 cases
    through the door and through the SDK member (as each caller, in an open change set and under the migration lock) and
    compares the answer or the fault, the request after the call and the rows; `Component_names_pass_the_door_filter` checks
    the four names on both paths, the other casings refused by the door, and that a custom API still passes the catalog rule.
  - `UnboundDoorRequestTests.Component_requests_are_the_model_twins_of_todays` (`Xrmd.WebApi.Tests`): for each operation,
    inputs that differ from a valid body by one (each parameter missing, `null`, of another JSON type, with an annotation, in
    another casing, given twice, in another order; an unknown parameter; the values of the probes), each with
    `IEEE754Compatible` off and on: where the old reader builds a request, the door's request is its model twin key by key in
    order; where it refuses, the door's reader refuses with the same exception and text.
- **What the probes pinned.** `tests/fixtures/webapi-component-golden/` holds three files (its README lists every case):
  - `answers.txt`: each operation's answer for each case, and the same messages through the organization service's SDK
    member and through `MetadataOperations` with no session and in a caller's session;
  - `rows.txt`: the `solutioncomponent` rows each case leaves: each kind of component the probe owns (its table with and
    without `AddRequiredComponents` and `DoNotIncludeSubcomponents`, a column, the choice, the web resource, the process
    definition and its activation, a relationship given as type 3 and as type 10, an unknown id, an unsupported type) added
    twice and removed, and the `Default` membership;
  - `faults.txt`: pairs of inputs that differ by one and the outcome each gets per caller; each operation in a `$batch` change
    set and outside one; through the SDK member, the four messages under the migration lock, in an open change set and with
    each parameter missing, `null`, in another casing or of another CLR type.

  Found while probing, all as before the change: a body that repeats a key answers 400 with the .NET text (#446); a property
  annotation is refused as an unknown parameter; through the SDK member an unknown parameter, an optional parameter in another
  casing and an optional parameter of another type are ignored; the columns made with a table have no `Default` row; the
  system relationships of a custom table carry no `MetadataId`; `PublishXml` does not read `ParameterXml`;
  `RemoveSolutionComponent` reads the key of `SolutionComponent` as the component's own id; `AddRequiredComponents` and
  `IncludedComponentSettingsValues` as `null` answer 400 while `DoNotIncludeSubcomponents` as `null` is accepted; a table added
  with `AddRequiredComponents` brings its system columns, and adding it again sets `rootcomponentbehavior` again; in a `$batch`
  change set the four answer 400 and outside one they run; a managed solution and a removal from `Default` answer 400, an
  unknown solution or component 404, type 300 400. The wrong answers and the behaviours not yet checked against Dataverse are
  listed in [Known issues](../../known-issues.md).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` stays at 5 (`ActionController.cs` keeps the SDK for the operations of
  S.2f6c5b2 and S.2f6c5c), `Xrmd.Core` goes from 16 to 15; every other project as before. `tests/fixtures/sdk-free-assemblies.json`
  and `tests/fixtures/sdk-free-baseline.json` are unchanged. The tests gain `WebApiComponentProbeTests` (about 11 seconds of
  test time on SQL Server, about 8 on PostgreSQL; no organization of its own), `MetadataWriteTwinTests` (about 14 seconds on
  SQL Server), `OrganizationComponentDoorTests` (about 11 seconds on SQL Server) and one test each in
  `UnboundDoorRequestTests` and `WebApiComponentProbeTests`. The budget is the CI integration shards within 10% of the
  S.2f6c5a pull request run (#451), sum and slowest shard; the shard timings in `eng/test-timings/` are refreshed only if the
  slowest shard misses its budget while the sum holds (S.2f6c5b1, Decision 9).

### The option value actions of `ActionController` on the organization service's model door (S.2f6c5b2)

S.2f6c5b2 puts the last two Web API actions of S.2f6c5b on the organization service's model door: `InsertOptionValue` and
`UpdateOptionValue`. With it the option value row of the S.2f6c5b1 parts table is done, and so is S.2f6c5b; S.2f6c5 is not
done (S.2f6c5c, the eight solution operations, remains). Nothing changes for a caller, in an organization that uses the
Microsoft SDK and in one that uses the xrmverse SDK alike: every Web API answer (status, the headers a route sets, the body,
`$batch` included), every fault (code, status and text), every stored option (value, labels and user label, description,
colour, the option set and column as read back), every `solutioncomponent` row and layer, every MCP answer, and every golden
of earlier steps stays as it was. The new goldens in `tests/fixtures/webapi-optionvalue-golden/` were captured on the code
before the change. Pull request #466.

- **The scope, measured.** `ActionController.cs` had about 1,000 lines and eighteen door operations; the two of this step
  were the last ones S.2f6c5a left to S.2f6c5b, and both reached the SDK edge's metadata-write arm,
  `MetadataOperations.ExecuteAsync(OrganizationRequest, …)`. Their body in `MetadataOperations.cs` (since S.2f6d1, `MetadataOperations.Writes.cs`) read the SDK metadata
  view and wrote through the SDK overloads of the metadata view, which only converted to the model and called
  the model members of `IMetadataStore`; the model view has every read they need. No other option value message exists to
  move: `DeleteOptionValue`, `OrderOption`, `InsertStatusValue` and `UpdateStateValue` are neither actions of
  `ActionController` nor metadata messages of the organization service. They answer what any unknown action or message
  answers (404 "Resource not found for the segment '…'" over the Web API, `NotSupportedException` "Request '…' is not
  supported yet." through the SDK member), as before; adding them would be a new feature, not a move (see
  [Known issues](../../known-issues.md)).
- **The model body.** The new SDK-free file `src/Xrmd.Core/MetadataOperations.OptionValues.cs` holds a private record,
  `OptionValueWrite`, with the old body on the model types: `ChoiceSet`, `ChoiceOption`, `LabelSet` and `LocalizedText` for
  the SDK option set, option, label and localized label; `ChoiceColumn`, `MultiChoiceColumn` and `StatusColumn` for the SDK
  choice columns; `GetChoiceSet`, `GetTable` and the model system-component checks for the SDK reads; `MetadataJson.Clone`
  for the SDK serializer's clone. Parameter reads keep the old texts (`Parameter 'Label' of request '…' must be a Label, not
  a …`). Three short helpers of the SDK write record (the changed component tracked in a solution, the managed layer, the
  customizable check) and its `SolutionUniqueName` read are copied into the record, since they name no SDK type; the SDK
  record keeps its own for the other metadata writes. The SDK record loses the two messages and every member only they
  used.
- **The model entry.** `IsModelMessage` now takes six names in any casing, the two option value messages added. For the two
  names the model entry runs the same checks as the SDK member (a target with no `OptionSetName` is a column, a non-empty one
  a global choice), builds the record with the same flags, and runs it in the caller's session or in a session of its own.
  `InsertOptionValue` answers a model `Response` with the result `NewOptionValue` (an `int`), `UpdateOptionValue` one with no
  result. A name the model entry does not take keeps its `NotSupportedException` text.
- **The shim and the label conversion.** The SDK member hands the two names to the model entry like the four of S.2f6c5b1:
  the request read in by `SdkMirror`, then each of `Label`, `Description`, `MergeLabels` and `Color` given: an SDK `Label`
  given as `Label` or `Description` becomes the model `LabelSet` (the same conversion as `SdkTwin.Model`), `null` stays
  `null`, and any other value, an SDK `Label` given as `MergeLabels` or `Color` included, is handed on as the caller gave it, so a fault that names a value's type names the caller's type as before. A model `LabelSet` given to
  the SDK member is refused as before ("… must be a Label, not a LabelSet."). The answers are the old typed responses,
  `InsertOptionValueResponse` with `NewOptionValue` and `UpdateOptionValueResponse`, named as the canonical message. So the
  schema tools (`SchemaApplier`, and `SchemaDeltaApplier`, which S.2h2b2 moved to the model, in a migration import), the in-process SDK callers and the organization service reach the same body. In a migration import, an organization on the xrmverse SDK takes format 3 packages only and refuses formats 1 and 2 and plug-in content; an organization on the Microsoft SDK takes every format as before. The probes confirmed that
  `SdkMirror` keeps `string`, `int`, `bool`, `int[]`, a `List<int>`, `long`, `char` and `null` as given, for a plain request as
  the Web API built it and for a typed `InsertOptionValueRequest` or `UpdateOptionValueRequest` as the schema tools build it.
- **The store is handed the same changes.** For a global choice `UpdateOptionSetAsync` is handed a `ChoiceSet` with its
  `Name` and the one option written; for a column `UpdateAttributeAsync` is handed a fresh column of the column's own model
  type (`Activator.CreateInstance`) with its `LogicalName` and a local `ChoiceSet` holding the one option. The option carries
  its value, label with user label, description when given (an empty one on an update without one), colour when given, an
  empty `ExternalValue` and `IsHidden` false, and a status option its state; `replaceLabels` is false on an insert and true
  on an update. `store-calls.txt` records each call as `MetadataJson`, and the model entry writes it line for line.
- **The door's two names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes `InsertOptionValue` and
  `UpdateOptionValue`, compared ordinal, so it now takes 66 fixed names and then the custom API catalog. They join the arm of
  S.2f6c5b1, which sends them to the model entry with the resolved caller and no session: the same checks and the same run as
  through the SDK edge (the migration lock and the open change set are the door's shared checks already). Another casing
  (`insertOptionValue`, `UPDATEOPTIONVALUE`) keeps the door's `NotSupportedException` with its text unchanged (the route sends
  the exact name). No public member is added and `OrganizationService.cs` stays SDK-free.
- **The `Label` kind's model reader.** In `ActionController`, `ReadLabelSet` reads a `Microsoft.Dynamics.CRM.Label` parameter
  as the model `LabelSet` with `MetadataJson.Options`, with the checks and fault text of the SDK reader (not an object, not
  readable, `null`, a localized label `null`, without `Label` or with a `LanguageCode` of 0 or less). `Kind.Label` leaves the
  kinds the model reader refuses (the other four stay refused until S.2f6c5c). The `DoorMessage` enum gains the two names
  after `RemoveSolutionComponent`, so `PostAsync` sends their `ToDoorRequest`. `Respond` and `ResponseJson` do not change:
  `NewOptionValue` is an `int` and `UpdateOptionValue` answers 204. The probes confirmed, for every label body the tests
  send (`LocalizedLabels`, `UserLocalizedLabel`, `IsManaged`, `MetadataId`, `HasChanged`, an `@odata.type` annotation, an
  unknown property, lower-case keys), that the model read equals the SDK read converted and that both refuse the same bodies.
- **Why nothing changes.** The door runs the SDK edge's arm for these names with the same checks and the same run; each
  request carries the same parameters in the same order with equal values, but for the `Label` kind, whose model value is the
  shim's conversion of the SDK one; the store is handed the same model objects; the answer is written by the old
  `ResponseJson`. Neither path depends on the organization's SDK, so the Web API, `$batch`, MCP and the CLI answer the same in
  both kinds of organization. At run time each request is converted once less on the Web API, and each SDK call of the two
  messages once more (the request read in and its labels converted).
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values unless named (S.2f6c5b2,
  Decision 8):
  - `ActionTwinTests`: `DoorNames` gains the two names; `Door_operations_have_model_kinds` counts 18 operations with
    parameters instead of 16; `SdkOnlyKinds` loses `Label`; `Request_reader_twins_agree` expects the model `LabelSet` of an
    SDK `Label`.
  - `UnboundDoorRequestTests.Door_posts_reach_the_model_door`: `UpdateOptionValue` now reaches the model door (a deliberate
    change) and `InsertOptionValue` is added; `DeleteAndPromote` stays the example of the SDK path.
  - `WebApiUnboundProbeTests.Unbound_routes_send_only_door_messages`: the enum's names now end with the two of
    `WebApiOptionValueProbeTests.Messages`; its `UpdateOptionValue` leg now compares the door's answer with the SDK member's.
    `WebApiComponentProbeTests.Component_routes_send_only_door_messages`: its summary says the same of its
    `InsertOptionValue` leg.
  - `OrganizationComponentDoorTests.Component_names_pass_the_door_filter`: the two names leave the names the door refuses.
  - `MetadataWriteTwinTests.Component_twins_refuse_alike`: `UpdateOptionSet` replaces `InsertOptionValue` as the example of a
    name the model entry does not take.
  - `WebApiRelationModelTests.DoorNames`: the two names.

  New:
  - `WebApiOptionValueProbeTests` (integration): the four golden probes `Answers_are_todays`, `Rows_are_todays`,
    `Store_calls_are_todays` and `Faults_are_todays`, captured before any change, with a table of its own (`new_f6c5b2opt`),
    a global choice, a Picklist, a MultiSelectPicklist and a solution of their own, and the table's `statuscode`; and
    `Option_routes_send_only_door_messages`, which checks that the two names are door messages that pass the door's filter
    and that a solution operation still answers as the SDK member does.
  - `OptionValueTwinTests` (integration): `Option_twins_agree` runs the inputs of the organization service section of
    `answers.txt` through the SDK member and through the model entry, with no session and in a caller's session committed and
    rolled back, and compares the answers and what the components hold; `Option_writes_hand_the_store_todays_changes`
    writes `store-calls.txt` line for line through the model entry; `Option_twins_refuse_alike` compares the refused inputs
    (type, code, status, text and what the components hold) and checks that an SDK `Label` given as `Color` or
    `MergeLabels` is refused as "… not a Label."
  - `OrganizationOptionValueDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_option_values` runs each case
    through the door and through the SDK member (as each caller, in an open change set and under the migration lock) and
    compares the answer or the fault and what the components hold; `Option_names_pass_the_door_filter` checks the two names on
    both paths, the other casings refused by the door, and that a custom API still passes the catalog rule.
  - `UnboundDoorRequestTests.Option_requests_are_the_model_twins_of_todays` (`Xrmd.WebApi.Tests`): for each operation, on a
    global choice and on a column, inputs that differ from a valid body by one (each parameter missing, `null`, of another JSON
    type, with an annotation, in another casing, given twice, in another order) and the label, `ParentValues`,
    `ExternalValue`, `IsHidden`, colour and target bodies of the probes, each with `IEEE754Compatible` off and on: where the
    old reader builds a request, the door's request is its model twin key by key in order; where it refuses, the door's reader
    refuses with the same exception and text.
- **What the probes pinned.** `tests/fixtures/webapi-optionvalue-golden/` holds four files (its README lists every case):
  - `answers.txt`: each operation's answer, and the same messages through the organization service's SDK member (typed
    requests, the requests the schema tools build, other casings) and through `MetadataOperations` with no session and in a
    caller's session, also over a managed layer;
  - `rows.txt`: what each write leaves on the global choice, the Picklist, the MultiSelectPicklist and the kept `statuscode`
    (the target read back, the `solutioncomponent` rows and the layers);
  - `store-calls.txt`: the model objects the metadata store is handed for each write;
  - `faults.txt`: pairs of inputs that differ by one and the outcome of each; each operation in a `$batch`
    change set and outside one; through the SDK member, the two messages under the migration lock, in an open change set and
    with each parameter missing, `null`, in another casing or of another CLR type; the other option value names.

  Found while probing, all as before the change: a body that repeats a key answers 400 with the .NET text; a property
  annotation is refused as an unknown parameter; through the organization service (the SDK member) an unknown parameter, a
  parameter name in another casing and a `Value` or `SolutionUniqueName` of another type (a `long` `Value`, for example, so
  that a value is assigned) are ignored rather than refused; an `InsertOptionValue` `Label` with no localized label
  adds an option with an empty label, while `UpdateOptionValue` refuses it; an option added without `Value` takes the highest
  value plus one, never below 100000000, and a value already used answers 412; with both `OptionSetName` and a column the
  global choice is written; `UpdateOptionValue` without `MergeLabels` replaces the labels; a description cannot be removed;
  in a `$batch` change set the two answer 400 and outside one they run; the two write no `audit` row. The wrong answers and
  the behaviours not yet checked against Dataverse are listed in [Known issues](../../known-issues.md).
- **Counts and cost.** SDK usage counter: `Xrmd.Core` stays at 15 and `Xrmd.WebApi` at 4 (`MetadataOperations.cs`, since S.2f6d1
  `Sdk/MetadataOperations.Sdk.cs`, and `ActionController.cs` keep the SDK for their other messages; the new file is SDK-free); every other project as before.
  `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The tests gain
  `WebApiOptionValueProbeTests` (about 13 seconds of test time on SQL Server, about 10 on PostgreSQL; no organization of its
  own), `OptionValueTwinTests` (about 27 seconds on SQL Server), `OrganizationOptionValueDoorTests` (about 18 seconds on SQL
  Server) and one test each in `UnboundDoorRequestTests` and `WebApiOptionValueProbeTests`. The budget is the CI integration
  shards within 10% of the S.2m1 pull request run (#465), sum and slowest shard; the shard timings in `eng/test-timings/` are
  refreshed only if the slowest shard misses its budget while the sum holds (S.2f6c5b2, Decision 11).

### The solution actions of `ActionController` on the organization service's model door, and the file SDK-free (S.2f6c5c)

S.2f6c5c puts the last eight Web API actions of `ActionController` on the organization service's model door:
`ImportSolution`, `ImportSolutionAsync`, `ExportSolution`, `UninstallSolutionAsync`, `StageAndUpgrade`,
`StageAndUpgradeAsync`, `DeleteAndPromote` and `DeleteAndPromoteAsync`. With them every action and function of the file goes
through the door, the file's SDK path is removed, and `ActionController.cs` no longer uses the Microsoft SDK. Nothing changes
for a caller, in an organization that uses the Microsoft SDK and in one that uses the xrmverse SDK alike: every Web API answer
(status, the headers a route sets, the body, `$batch` included), every fault (code, status and text), every stored row
(`solution`, `solutioncomponent`, the layers, `importjob`, `asyncoperation` and its `data`), every queued job, every exported
solution file (its entries and their content), every MCP answer, and every golden of earlier steps stays as it was. The new
goldens in `tests/fixtures/webapi-solution-golden/` were captured on the code before the change. Pull request #469.

- **The scope, measured; one step.** `ActionController.cs` had 1,031 lines. Its twenty other operations already went through
  the door; `PostAsync` sent these eight as SDK requests to `OrganizationService.ExecuteAsync(OrganizationRequest)` (since
  S.2i3b3a the extension `OrganizationServiceSdk.ExecuteAsync`), whose SDK edge runs each in an arm of its own: the solution importer for the two import and the two upgrade forms, the exporter
  for `ExportSolution`, the uninstaller for `UninstallSolutionAsync` and the promoter for the two promote forms. What kept
  them off the door was only the reading of the request: the collaborators themselves take a file, import options, a unique
  name or promote options, none of them an SDK type, but `SolutionImporter.ReadRequest` and `SolutionExporter.ReadRequest`
  took SDK requests, and four parameter kinds (`ComponentParameters`, `SolutionParameters`, `LayerDesiredOrder`,
  `ExportComponentsParams`) had no model value. Once the eight move, the SDK path of the file has no caller left, so its
  removal is part of the same step. About nine source and fixture files change, inside the usual size of a step, so the step
  is not split again: a split between the move and the removal would have left a dead SDK path in the file for one pull
  request and touched the same tests twice.
- **Not in this step.** `ExecuteAsync` (the message) is not a Web API operation of this file: the door keeps refusing it,
  and the SDK edge keeps running it. The SDK edge's eight arms keep their SDK readers for their SDK callers: in-process
  `ExecuteAsync(OrganizationRequest)` callers, MCP's solution export, and a plug-in's organization service in an
  organization that uses the Microsoft SDK, which refuses these messages as before. Solution import and export on the model
  (the importer's and the exporter's bodies) are S.2g.
- **The model values.** The new SDK-free file `src/Xrmd.Model/Messages/SolutionValues.cs` holds two model types with names
  of their own. `OpaqueValue` (with `WireType`, the Web API type's name) is the value of an open complex parameter whose
  properties xrmverse does not read, so only its presence counts: `LayerDesiredOrder`, `ExportComponentsParams` and each item
  of `SolutionComponentOptions`. `SolutionStagingValue` (with `StagedUploadId` and `ComponentOptions`) is the Web API's
  `SolutionParameters` as far as the Web API reads it. `ComponentParameters` needs no new type: its model value is a
  `RecordCollection` with one `Record` per item, of the type its `@odata.type` names (no type when it has none), which is
  what `SdkMessages.ToModel` makes of the SDK collection. No `SdkMirror` twin is added, since no model request carrying them
  crosses to the SDK.
- **The model readers of the importer and the exporter.** `SolutionImporter` and `SolutionExporter` are now `sealed
  partial`. The new SDK-free files `src/Xrmd.Solution/SolutionImporter.Model.cs` and `SolutionExporter.Model.cs` hold
  `ReadRequest(Request)` for each, and `ExportAsync(Caller, Request, CancellationToken)` for the exporter: the old bodies on
  the model request, every check in the same order with the same text. A non-empty `ComponentParameters` is a
  `RecordCollection` with records; a `SolutionParameters` with a value is read by the importer's shared `HasValues`, which
  gives the same answer for the model value as for the SDK one. The SDK members stay unchanged for the SDK edge. They are
  copies, not shims, because the exporter names a value's CLR type in its fault (`must be a Boolean, not …`), and a shim
  through `SdkMirror` could change the type it names; they go with their last caller.
- **The door's eight names.** In `src/Xrmd.Core/OrganizationService.cs` the door takes the eight names, compared ordinal, so
  it now takes 74 fixed names and then the custom API catalog. Each name has an arm of its own, before the default branch,
  that copies the SDK edge's arm statement for statement without the mirror: the same checks and the same run as through the
  SDK edge (the migration lock and the open change set are the door's shared checks already), the collaborators called with
  the same arguments, and a model `Response` named as the message with the same results: none for `ImportSolution`,
  `ExportSolutionFile` for `ExportSolution`, `SolutionId` for `StageAndUpgrade` and `DeleteAndPromote`, `AsyncOperationId` for
  the queued forms, with `ImportJobKey` (the import job id as a string) for `ImportSolutionAsync` and
  `StageAndUpgradeAsync`. Another casing (`importSolution`, `EXPORTSOLUTION`) keeps the door's `NotSupportedException` with
  its text unchanged (the route sends the exact name), and so does `ExecuteAsync`. No public member is added and
  `OrganizationService.cs` stays SDK-free.
- **The four kinds' model readers.** In `ActionController`, `ReadComponentRecords` reads `ComponentParameters` with the
  checks and texts of the SDK reader, one `Record` per object; `ReadSolutionStaging` reads `SolutionParameters` property by
  property in the same order with the same texts, one `OpaqueValue` per component option (the options are not read, as
  before); `LayerDesiredOrder` and `ExportComponentsParams` read as an `OpaqueValue` of that name for an object, with the
  same refusal otherwise. `DeployMissingPackagesBeforeSolutionImport` set to `true` and a `PackageHistoryReference` are
  refused by the Web API reader, as before. The `DoorMessage` enum gains the eight names after `UpdateOptionValue`.
  `Respond` and `ResponseJson` do not change: the results are a `Guid`, a `string` or a `byte[]`, and `ImportSolution`
  answers 204.
- **The SDK path removed.** `PostAsync` now sends the door request only. Removed from the file: both `ToRequest` members,
  the `model` parameter of `ReadParameters` and `ReadValue` (they read model values only), the SDK readers of the `Label`,
  `EntityCollection` and `SolutionParameters` kinds, the SDK `ReadEntityReference`, `ReadEntity` and `ReadEntities` (which
  had stayed as shims since S.2f6c4a), the SDK `Respond` and `using Microsoft.Xrm.Sdk;`. The `$metadata` declarations
  (`AddOperations`) are untouched. The SDK usage counter goes from 4 to 3 for `Xrmd.WebApi` in the same change.
- **Why nothing changes.** The door runs the SDK edge's arm for these names with the same checks and the same run; the model
  readers are the old bodies on the model request; each request carries the same parameters in the same order, the four
  kinds as model values whose reads hand the collaborators the same file, options and names (`reads.txt`, below, is read
  through the door line for line); the answer is written by the old `ResponseJson`. An organization that uses the xrmverse
  SDK refuses a solution that carries plug-in assemblies inside the importer, as before (see
  [Organizations on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)): the synchronous forms answer 400
  `0x80090900`, the queued forms queue a job that ends failed with the same message; an organization that uses the
  Microsoft SDK accepts it, as before. The door calls the importer with the same arguments, so both kinds of organization
  answer as before. The Web API, `$batch`, the CLI (`xrmd solution import`, `export`, `upgrade`, `promote` and `uninstall`,
  over HTTP) and the web admin answer the same in both kinds; MCP's export and every SDK caller keep the SDK edge. The eight
  messages run outside the pipeline on both paths. At run time each request and answer of the eight operations is converted
  once less.
- **The tests.** No golden is regenerated. The lines that change, each asserting the same values unless named (S.2f6c5c,
  Decision 8):
  - `ActionRequestsAsBefore` (new, `Xrmd.WebApi.Tests`): the old SDK request builder of the file, frozen, with the SDK value
    readers written out, and `DoorValueOf`, the model value the Web API reads for each SDK value the frozen builder reads
    (an SDK `Label` its model label set, an `EntityCollection` what `ToModel` makes of it, a `SolutionParameters` a
    `SolutionStagingValue` whose empty upload id is no id, since the SDK's id is not nullable, the two open types an
    `OpaqueValue`). The tests that called `ActionController.ToRequest` call it instead.
  - `ActionTwinTests`: `DoorNames` gains the eight names; `Door_operations_have_model_kinds` counts 26 operations with
    parameters instead of 18 (its expected keys leave out the two Web API-only parameters of the import actions, which no
    request carries); the kinds without a model value are gone, replaced by a check that each good value of the four kinds
    reads to `DoorValueOf` of the SDK read; every action is a door action; `Request_reader_twins_agree` compares the door with
    the frozen builder only, and `ReadParameters` loses its `model` argument.
  - `UnboundDoorRequestTests.Door_posts_reach_the_model_door`: `DeleteAndPromote` now reaches the model door (a deliberate
    change) and the seven other solution actions are added, so every action reaches the door; the three
    `*_requests_are_the_model_twins_of_todays` tests take the frozen builder.
  - `ActionRoutingTests` and `FileRoutingTests`: the requests are the door requests, and each value is asserted as its model
    value (`RecordReference`, `LabelSet`, `RecordCollection`, `SolutionStagingValue`, `OpaqueValue`); every fault assertion
    is unchanged.
  - `ActionRecordReaderTests`, `CustomApiReaderTwinTests` and `AccessAuditTwinTests`: the calls of the removed shims become
    `SdkRecords.ToSdk` of the model reader they wrapped.
  - `WebApiUnboundModelTests.Unbound_routes_build_only_door_requests`: the file builds no SDK request and names no
    `OrganizationRequest`, makes no SDK `ExecuteAsync` call, and `PostAsync` sends the door request only.
  - `WebApiUnboundProbeTests`: `Unbound_routes_send_only_door_messages` expects the eight names as well, and its
    `DeleteAndPromote` leg now compares the door's answer with the SDK member's; `Unbound_routes_name_no_sdk_type` walks every
    member of `ActionController` and of the types the compiler made in it (235 members), not only the door path.
    `WebApiComponentProbeTests` and `WebApiOptionValueProbeTests`: the summaries of their solution legs.
  - `WebApiSolutionProbeTests.Reads_are_todays` reads the HTTP bodies through the door request, since the SDK builder is
    gone; `reads.txt` is unchanged.
  - `WebApiRelationModelTests.DoorNames`: the eight names.

  New:
  - `WebApiSolutionProbeTests` (integration): the four golden probes `Reads_are_todays`, `Rows_are_todays`,
    `Answers_are_todays` and `Faults_are_todays`, captured before any change, each on an organization database of its own
    with solutions of its own (an unmanaged solution with a global choice, a managed solution in two versions with another
    one), so no shared component is touched; `Door_reads_are_todays`, which reads every body of `reads.txt` through the door
    and compares the lines; and `Solution_routes_send_only_door_messages`, which checks that the eight names are door
    messages that pass the door's filter and that a `DeleteAndPromote` over the Web API answers as the SDK member does.
  - `SolutionRequestTwinTests` (`Xrmd.Solution.Tests`): about 250 SDK requests (the bodies of `reads.txt` as the builder
    wrote them, a file over the size limit, values of other CLR types, typed requests) and their model twins hand the
    importer, the exporter and the promoter the same file, options and name, or fail with the same fault; `HasValues`
    reads the staging value as it reads the SDK value.
  - `OrganizationSolutionDoorTests` (integration): `Door_answers_like_the_sdk_edge_for_solutions` runs each case from the
    same arranged state through the SDK member and through the door, and compares the answer or the fault, the rows, and the
    rows after the queued jobs run: 17 successes covering the eight operations, then the faults, in an open change set and
    under the migration lock included; `Solution_names_pass_the_door_filter` checks the eight names on both paths, the other
    casings and `ExecuteAsync` refused by the door, and that a custom API still passes the catalog rule.
  - `UnboundDoorRequestTests.Solution_requests_are_the_model_twins_of_todays` (`Xrmd.WebApi.Tests`): for each operation,
    bodies that differ from a valid one by one input (each parameter missing, `null`, of another JSON type, annotated, in
    another casing, given twice, an unknown parameter, the reverse order) and the file, option, `ComponentParameters`,
    `SolutionParameters`, export and name bodies of the probes, each with `IEEE754Compatible` off and on: where the frozen
    builder builds a request, the door's request is its model twin key by key in order; where it refuses, the door's reader
    refuses with the same exception and text.
- **What the probes pinned.** `tests/fixtures/webapi-solution-golden/` holds four files (its README lists every case):
  - `reads.txt`: for each operation and body, what the importer, the exporter or the promoter is handed (the file's length
    and digest and each import option, or the name), or the fault, then SDK requests (a file over the limit and at it,
    values of other CLR types, typed requests, other casings);
  - `rows.txt`: what each import, upgrade, promote, uninstall and export leaves (the solutions, their components, the
    layers, the import jobs and the queued jobs, before and after the jobs run), and the exported files as their entries;
  - `answers.txt`: each operation's answer over the Web API, as several callers, and through the organization service's SDK
    member as typed and plain requests;
  - `faults.txt`: pairs of inputs that differ by one and the outcome of each; each operation in a `$batch` change set and
    outside one; through the SDK member, the eight messages under the migration lock, in an open change set and with
    parameters of other CLR types; the other names; and an organization that uses the xrmverse SDK.

  Found while probing, all as before the change: a body that repeats a key answers 400 with the .NET text; a property
  annotation or a parameter name in another casing is refused as an unknown parameter; the options xrmverse does not take
  (`ConvertToManaged`, `IsTemplateMode`, `LayerDesiredOrder`, a non-empty `ComponentParameters` or `SolutionParameters`,
  among others) answer 400 naming them; `ExportSolution` with `Managed` `null` answers 400 while an `Export…` setting `null`
  is accepted; the export of a managed solution or of `Default` answers 400 and of an unknown solution 404;
  `StageAndUpgrade` of a solution not installed installs it; `UninstallSolutionAsync` of an unmanaged solution answers 400;
  in a `$batch` change set every operation but `ExportSolution` answers 400 and outside one each runs; the queued forms
  write `asyncoperation` rows of operation types 203, 207, 208 and 211. The wrong answers and the behaviours not yet checked
  against Dataverse are listed in [Known issues](../../known-issues.md); the supported options are in
  [Solutions](solutions.md#request-options).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` goes from 4 to 3 (`ActionController.cs` leaves it; the three left
  are `MetadataController.cs`, `Sdk/RecordJson.Sdk.cs` and `Sdk/DeltaQuery.Sdk.cs`); `Xrmd.Core` stays at 15 and
  `Xrmd.Solution` at 20 (the two new files are SDK-free; the SDK members stay in their files); every other project as before.
  `tests/fixtures/sdk-free-assemblies.json` and `tests/fixtures/sdk-free-baseline.json` are unchanged. The tests gain
  `WebApiSolutionProbeTests` (about 85 seconds of test time on SQL Server and about 47 on PostgreSQL, an organization
  database of its own included; most of it is `Faults_are_todays`), `OrganizationSolutionDoorTests` (about 23 seconds on SQL
  Server and 12 on PostgreSQL, also with a database of its own), `SolutionRequestTwinTests` (no database) and one test each
  in `UnboundDoorRequestTests` and `WebApiSolutionProbeTests`. The budget is the CI integration shards within 10% of the
  S.2f6c5b2 pull request run (#466), sum and slowest shard; the shard timings in `eng/test-timings/` are refreshed only if
  the slowest shard misses its budget while the sum holds (S.2f6c5c, Decision 11).

S.2f6c5c is the last part of S.2f6c5: S.2f6c5, and with it S.2f6c, is done.

### The SOAP organization service removed (S.2r1)

S.2r1 removes the SOAP organization service in every organization, in organizations that use the Microsoft SDK and in SDK-free
ones alike (see [SOAP organization service](../administrator/microsoft-sdk.md#soap-organization-service)). Pull request #459.

- **The refusal.** `src/Xrmd.WebApi/OrganizationSoapRefusal.cs` (the S.2a refusal of SDK-free servers, renamed) is mapped in
  every organization on `POST /XRMServices/2011/Organization.svc/web`: HTTP 501, `text/xml; charset=utf-8`, a SOAP 1.1
  `s:Client` fault whose `OrganizationServiceFault` detail carries `0x80090900` (FeatureNotAvailable), the text
  `OrganizationSoapRefusal.Message` and `OrganizationSoapRefusal.DocsLink` as its `HelpLink`. The body is never read. The type
  names no SDK type; the envelope is written by hand from wire identifiers. `OrganizationSoapEndpoint.cs` is deleted. What stays
  because the route stays: the route's challenge prefix (a client without a token gets 401 with the `WWW-Authenticate`
  header), `/XRMServices` among the UI host's server paths (GET stays a 405) and in the migration lock's list, and the three
  endpoints of `RetrieveCurrentOrganization`. No other answer, stored row, MCP answer or golden of earlier steps changes.
- **The tests.** `SoapRefusalTests` pins the refusal in a standard organization: a Dataverse SDK `Execute` envelope, a body
  that is missing, empty, not XML, of the SOAP 1.2 content type or 2 MB long, no token, and the neighbouring paths; the detail is read back with the SDK's own `OrganizationServiceFault` data contract.
  `SdkFreeRefusalTests` and `MigrationLockTests.Soap_is_the_refusal_under_the_lock` assert the same envelope in an SDK-free
  organization and under the migration lock. The 14 `CustomWorkflowActivityTests` drive the published custom activity hosts
  through a Web API client, with the same rows, codes and texts. The audit and file door probes lose their `soap` door: the
  `soap` blocks of `audit-read-golden/doors.txt` and `file-message-golden/doors.txt` were removed by hand, never regenerated.
- **Tests removed** (S.2r1, Decision 4). `OrganizationSoapEndpointTests` (21 tests) with the endpoint; six CI tests whose only
  subject was SOAP (in `CustomApiAuthoringWebApiTests`, `CustomApiExecutionTests`, `MetadataMessageTests`,
  `RetrieveUserPrivilegesTests`, `SqlFaultTests` and `WebhookWebApiTests`; their SDK and Web API tests stay); the SOAP legs of
  `FormComponentsTests` and `MailboxDeliveryContractTests`; and the `ServiceClient` acceptance classes, which never ran in CI.
  Each behaviour of the deleted acceptance tests that is not specific to the SOAP client has a CI test; the workflow parity
  scenarios are kept in `WorkflowAuthoringParityTests` through the Web API, and a real export's custom API runs in CI through
  the Web API (`RealExportImportTests`). `ServiceClientFixture` is now `KestrelHostFixture`.
- **Goldens** (S.2r1, Decision 5). Only the two `doors.txt` above and four golden READMEs change, by hand, in one commit;
  `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged (the tour uses no SOAP).
- **Counts and cost.** SDK usage counter: `Xrmd.WebApi` goes from 5 to 4; every other project as before. Integration test
  time only shrinks: `OrganizationSoapEndpointTests` and eight SOAP test cases go, `CustomWorkflowActivityTests` changes only
  its client. The budget is the CI integration shards within 10% of the S.2f6c5b1 pull request run (#456), sum and slowest
  shard; the shard timings in `eng/test-timings/` are refreshed only if the slowest shard misses its budget while the sum
  holds (S.2r1, Decision 8).

### The SQL (TDS) endpoint removed (S.2r2)

S.2r2 removes the read-only SQL (TDS) endpoint in every organization, in organizations that use the Microsoft SDK and in
SDK-free ones alike (see [SQL endpoint](../administrator/sql-endpoint.md)).

- **What went.** `src/Xrmd.Tds` and `tests/Xrmd.Tds.Tests` with their entries in `xrmverse.sln` and the `Dockerfile`;
  `src/Xrmd.Host/Tds/TdsAuthenticator.cs` and the host's TDS registrations; `CredentialService.SignInForSqlLoginAsync`, whose
  only caller was the authenticator; `QueryModel.OrderByStoredValues`, set only by the SQL translator, with its branches in
  `SqlQueryCompiler` and `ElasticQueryRules`; the CLI's TDS options, `.env` keys, compose blocks and the `tds-certs` service
  and script; the integration test classes under `Tds/`, `CalculatedTdsQueryTests`, `FormulaTdsQueryTests` and the probe's
  `tds` step.
- **Nothing listens on the former port** (S.2r2, Decision 1). An explicit answer would need the TDS server library this step
  removes, and a port kept open for a removed feature. A TDS client gets its own network error; the refusal is documented on
  [SQL endpoint](../administrator/sql-endpoint.md), in [Known issues](../../known-issues.md) and in every CLI and host message below, each with the
  link `https://xrmverse.com/docs/sql-endpoint`.
- **Existing installations** (S.2r2, Decision 4). `Installation.Load` accepts `ORG_<ORG>_TDS_PORT` and `XRMD_TDS_BIND` with any
  value and lists them in `RemovedTdsSettings`. `server up` and `server upgrade` drop them, render the compose file without
  TDS, run `up -d --remove-orphans`, then delete `<dir>/tds` whenever it exists (so a failed `up` is finished by the next
  one) and print one notice; `certs/tds.*`, the customer's files, are named and kept. `server status` prints a line,
  `server doctor` has the warning `sql-endpoint-removed`, and `org add` and `org remove` exit 5 until the keys are gone. The
  old options of `init` and `org add` are hidden and refuse with exit 2 (S.2r2, Decision 3).
- **Host** (S.2r2, Decision 5). Leftover `Tds:*` settings are ignored: `UseXrmdAsync` logs `TdsRemoval.SettingsIgnored` once at
  Warning and the host starts as usual (`TdsRemovalTests`).
- **Packages** (S.2r2, Decision 6). `Meziantou.Framework.TdsServer`, `Microsoft.SqlServer.TransactSql.ScriptDom` and, with them,
  `Meziantou.Framework.JsonPath` and `System.CodeDom` go; `THIRD_PARTY_NOTICES.md` loses those four sections and nothing else.
  No project references `Microsoft.SqlServer.Management.SqlParser` any more; `eng/check-no-sdk.sh` keeps refusing its DLL as
  a guard.
- **Counts and cost.** SDK usage counter: the `Xrmd.Tds` key goes (176 to 172 files); `sdk-free-assemblies.json` loses
  `Xrmd.Tds` (14 to 13); `sdk-free-baseline.json` loses the `tds` step (21 to 20). Integration test time only shrinks: the
  deleted TDS classes took about 30 s plus their fixture's start, and `TdsRemovalTests` adds two hosts of their own (about 10 s in all). The
  budget is the CI integration shards within 10% of the S.2r1 pull request run (#459), sum and slowest shard; the shard
  timings in `eng/test-timings/` are refreshed only if the slowest shard misses its budget while the sum holds.

### The SDK chosen per organization (S.2m1)

S.2m1 moves the choice of SDK from the installation to the organization: an organization uses the Microsoft SDK (the default)
or, created with `--sdk-free` (`xrmd server init` or `xrmd server org add`), the xrmverse SDK, fixed at creation (see
[Organizations on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)). Pull request #465.

- **One organization, one process** (S.2m1, Decision 1). Each organization already runs in its own `xrmd-<org>` service and
  process, and the host reads `Sdk:Mode` once per process (`SdkBootstrap`, `SdkModeInfo`). So an organization on the xrmverse SDK
  is a process in mode `none`, which `SdkFreeResolver` keeps free of every Microsoft SDK assembly. No server code path changes:
  `Sdk:Mode`, its values `standard` and `none`, the host's fallback to the environment variable of earlier releases and exit
  code 3 stay; only the texts of the refusals, the health and doctor answers and the About page name the organization's SDK.
- **Where the choice is stored** (S.2m1, Decision 2). `.env` has `ORG_<ORG>_SDK_MODE=none` for an organization on the xrmverse
  SDK and no key for one on the Microsoft SDK, so the `.env` of an installation on the Microsoft SDK is unchanged. The key is
  one of the organization keys of `Installation` (parsed case-insensitively; another value is exit 5 naming the key). The
  compose template sets `Sdk__Mode: ${ORG_<ORG>_SDK_MODE:-standard}` per service, and `ComposeRenderer` adds the `./sdk` mount
  only to the services of organizations on the Microsoft SDK. The two compose goldens changed by hand on those five lines.
  S.2m2 also records it in the database (see below).
- **Existing installations** (S.2m1, Decision 3). `Installation.Load` applies the installation-wide line of earlier releases to
  every organization without a key of its own (an organization key wins) and exposes it as `LegacySdkMode`; `Save` drops it
  and writes the organization keys. Every command that saves prints one notice on stderr after the save, and `server up` and
  `server upgrade` save when the line is there. The resolved `Sdk__Mode` of every service is the same before and after, so
  Docker Compose recreates no container (`ComposeRendererTests.Migrating_the_server_wide_key_resolves_to_the_same_mode_per_service`).
- **The probe** (S.2m1, Decision 7). `SdkFreeProbeTests` runs and checks the same as before; what makes it hold per organization
  is `ComposeRendererTests.An_installation_of_both_kinds_gives_each_service_its_own_sdk` (the service of an organization on the
  xrmverse SDK resolves `Sdk__Mode` to `none` and has no `./sdk` mount, which is the probe's process) and the integration test
  `SdkFreeAdminTests.Two_organizations_report_each_its_own_sdk` (two organizations, one in each kind, each reporting its own SDK
  in health and doctor).
- **Counts and cost.** The SDK usage counter, `sdk-free-baseline.json` (20 steps) and `sdk-free-assemblies.json` (13
  assemblies) are unchanged. Tests: the CLI tests of S.2a move to `ServerSdkModeTests`, and about 20 CLI unit tests, one
  Core test and one integration test (one host with its own database, a few seconds) are added; one Vitest case changes its
  text. The budget is the CI integration shards within 10% of the S.2r2 pull request run (#464), sum and slowest shard.

### The organization's SDK recorded in its database (S.2m2)

S.2m2 records the SDK of each organization in its own database and refuses a process started with the other one (see
[Fixed at creation](../administrator/microsoft-sdk.md#fixed-at-creation)). Pull request #472.

- **Storage** (S.2m2, Decisions 1 and 2). Migration 0024 `0024_organization_settings.sql` (SQL Server and PostgreSQL, guarded
  so a re-run does not fail) creates `meta.organization_setting(name, value, recorded_on)`: `name` is the key, `recorded_on`
  is UTC (`datetime2` on SQL Server, `timestamptz` on PostgreSQL). The scripts write no row: SQL cannot know the mode of a
  process. The one row is `sdk-mode`, `standard` or `none`. The table is general: later settings of the organization itself
  that must never pass through the Web API add rows, not tables. It is not a Dataverse table and the Web API does not expose
  it. `Xrmd.Metadata.OrganizationSettings` reads and inserts rows; nothing updates or deletes the `sdk-mode` row (S.2m2,
  Decision 7).
- **Who records, and when** (S.2m2, Decision 3). The organization's own process, at the start that migrates its database:
  `UseXrmdAsync` passes `SdkModeInfo.Mode` in `SeedOptions.SdkMode`, and `OrganizationDatabase.PopulateAsync` calls
  `OrganizationSdkRecord.EnsureAsync` right after `SchemaMigrator.MigrateAsync`, before the metadata load, under the startup
  and instance locks it already holds. `EnsureAsync` inserts the row when it is absent (under a key lock on
  `meta.organization_setting`/`sdk-mode`), then compares it with the configured mode; a start with the same mode changes
  nothing (`recorded_on` stays). `POST /admin/orgs` passes no mode and records nothing.
- **Existing organizations** (S.2m2, Decision 4). Recorded the same way, at their first start after the upgrade, with the
  mode that start is configured with. A first record of `none` over a database with rows in `data.pluginassembly` is refused
  (`OrganizationSdkRecord.PluginAssembliesMessage`, exit 3) and leaves the organization unrecorded.
- **Two checks, in this order** (S.2m2, Decisions 5 and 6).
  1. `Xrmd.Host.SdkModeGuard.CheckAsync` in `Program`, after `ProxyOptions.Validate` and before `SdkBootstrap.Ensure`. It
     opens the server-level connection with the startup's retries (`DatabaseBootstrapper.OpenServerAsync`), checks the
     database exists, and reads the row over an unpooled connection (`OrganizationDatabase.CheckSdkRecordAsync`). It
     returns null, and the start goes on, when there is no connection string, `Sdk:Mode` is invalid (`Ensure` refuses it),
     the database does not exist yet, or there is no table or no row. It writes nothing and takes no lock. A non-null text
     is written to stderr and the process exits 3.
  2. `EnsureAsync` at the start that migrates (above), the authoritative check. A mismatch throws
     `SdkModeMismatchException`, which `Program.RunAsync` catches (like a refused assembly), so the text is printed without a
     stack trace and the exit code is 3.

  Both give the same texts (`MismatchMessage`, `UnknownMessage`). `SdkModeGuard`, `OrganizationSdkRecord` and
  `OrganizationSettings` name no SDK type, so a process in mode `standard` with an empty SDK folder still gets the text, not
  a load failure (`SdkFreeHostTests`). The guard reads through the storage seams (`OrganizationDatabase`,
  `PostgresDatabases`), so the confinement tests of `Xrmd.Core.Tests` hold; run that project too when you change it.
- **In-process test hosts.** The guard runs there too: `WebApplicationFactory` gives its `UseSetting` values to
  `builder.Configuration` before `Build`, so the guard sees the connection string as a published process does. A refusal
  in an in-process host therefore comes from the guard; `OrganizationSdkRecordTests.The_check_at_the_start_refuses_the_other_sdk`
  calls `EnsureAsync` directly, and the plug-in assemblies case reaches `Program`'s catch (the guard finds no record there).
  On PostgreSQL the guard reloads the types of its connection (`PostgresDatabases.OpenUnpooledWithFreshTypesAsync`): Npgsql
  keeps one type cache per connection string, `Pooling=false` included, and the instance lock's connection can fill it before
  migration 0001 creates `citext`.
- **An unreachable database server.** The guard waits for the startup's retries and then fails as the startup does. So a
  process in mode `none` whose database server cannot be reached now waits for the retries and reports the server as not
  reachable, instead of exiting at once with "This build cannot run an organization on the xrmverse SDK yet". With a reachable
  server and a database that does not exist yet, it still gets that text.
- **The Admin API and the CLI** (S.2m2, Decisions 8 and 9). `OrganizationInfo.SdkMode` (`sdkMode` in `GET /admin/orgs`) is read
  per database when the table exists (SQL Server: a separate `OBJECT_ID` check, then the read; PostgreSQL:
  `PostgresDatabases.ReadOrganizationAsync`). `ServerCommands.RecordedSdkModesAsync` asks `GET /admin/orgs` through the
  profiles of the installation's organizations in `XRMD_ORGS` order, stops at the first that answers an array, and gives up
  within one probe timeout; `null` (nobody answered, or no row has a known `sdkMode`) means the commands go on as before.
  `org add`, `up`, `upgrade`, `status` and `doctor` use it before they write, pull or start anything; `status` and `doctor`
  ask only the organizations whose own probe answered. Tests: `ServerSdkRecordTests` (CLI), `AdminOrgTests`.
- **Counts and cost.** The SDK usage counter, `sdk-free-baseline.json` (20 steps) and `sdk-free-assemblies.json` (13
  assemblies) are unchanged. Startup cost: one more server connection and two queries per process (the guard, one more on
  PostgreSQL for the type reload), and one insert-if-absent per start. Tests: about 25 CLI unit tests, one Core test,
  `OrganizationSdkRecordTests` (in-process hosts with their own databases), two published-host cases in `SdkFreeHostTests`
  that exit at the guard, and two `AdminOrgTests` cases. The migration count pins of the schema tests move from 23 to 24. The
  budget is the CI integration shards within 10% of the S.2f6c5c pull request run (#469), sum and slowest shard.

### The metadata writes of `MetadataOperations` on the model (S.2f6d1)

S.2f6d1 moves the thirteen metadata writes of `MetadataOperations` (`CreateEntity`, `UpdateEntity`, `DeleteEntity`,
`CreateAttribute`, `UpdateAttribute`, `DeleteAttribute`, `CreateOneToMany`, `CreateManyToMany`, `DeleteRelationship`,
`CreateCustomerRelationships`, `CreateOptionSet`, `UpdateOptionSet`, `DeleteOptionSet`) onto xrmverse's own model types. It is
the first half of S.2f6d. Pull request #476.

- **What stays the same** (S.2f6d1, Decision 8). Every Web API answer (status, headers, body, `$batch` included), every fault
  (exception type, code, status and text), every stored definition (`meta.*` rows), every row (`solutioncomponent`, layers,
  `savedquery`, `systemform`, `savedqueryvisualization`), every call the metadata store receives with its arguments and every
  typed SDK response is what it was, in an organization on the Microsoft SDK and in one on the xrmverse SDK. The routes did not
  change; they reach the moved code through the SDK member of `MetadataOperations` or through `CreateTrackedAsync`. The Web API,
  `$batch`, the CLI and the web admin answer the same in both kinds of organization; MCP, the migration, the schema applier,
  workflow authoring and the uninstaller keep calling the SDK member. These messages run outside the plug-in pipeline on both
  paths, and a plug-in's organization service in a Microsoft-SDK organization refuses them as before. An organization on the
  xrmverse SDK has no SDK plug-in.
- **The scope, measured, and the split** (S.2f6d1, Decision 1). `MetadataController.cs` takes the SDK in three ways: reads
  (`EntityDefinitions`, `GlobalOptionSetDefinitions`, `RelationshipDefinitions`), the reader of the bodies of the writes (its
  `Invalid request body: …` text prints a `JsonException` that names an SDK CLR type), and the writes themselves (eleven routes
  that build SDK requests for `MetadataOperations.ExecuteAsync(OrganizationRequest, …)`, and the two creates that write through
  the SDK overloads of the store). The write half is a change of `Xrmd.Core` and `Xrmd.Solution`: `MetadataOperations` ran every
  write but the six of S.2f6c5b on SDK types, with `MetadataRequestRules` beside it. Together with the controller that is about
  fourteen source files and eight or nine tasks, past the line of ten files and six tasks, so S.2f6d is split where a reviewer can
  approve one half alone. S.2f6d1 (this one) puts the thirteen writes, their request rules and the SDK member as an edge on the
  model; S.2f6d2 puts `MetadataController.cs` on it (the reads, the body reader, the eleven routes on the model entry, the two
  creates on the store's model overloads; `Xrmd.WebApi` goes from 3 to 2 counted files there). S.2f6d2 cannot come first, because
  its routes need the model entry, and one pull request for both would put the port of the Core and the JSON texts of the Web API,
  two unrelated risks, in one review. `Xrmd.Core` stays at 15: the writes leave `MetadataOperations.cs` for SDK-free files, but
  the SDK member keeps source callers outside the Web API (`OrganizationService.Sdk`, `ComponentRemover`, `SchemaApplier`,
  `WorkflowSolutionComponents`, `ArchiveSchema`, `SchemaDeltaApplier`), so it moves to `Sdk/MetadataOperations.Sdk.cs`: the counted
  file is renamed, not removed, as in S.2f6c5a. `Xrmd.Core` goes down when the last SDK caller of the edge goes (`ComponentRemover`
  in S.2g, the Admin files in S.2h2, the SDK edge of the organization service in S.2i). As a whole S.2f6d takes `Xrmd.WebApi` from
  3 to 2 and leaves `Xrmd.Core` at 15.
- **The model entry** (S.2f6d1, Decision 3). `MetadataOperations.ExecuteAsync(Request, Caller, …)` in the SDK-free
  `MetadataOperations.Model.cs` takes the thirteen writes after the six of S.2f6c5b: `IsModelMessage(name)` is now
  `IsWriteMessage(name)`, in any casing. The entry keeps the order of the SDK member before it: a session without a transaction
  is refused, the name is made canonical, then the write runs in the caller's session or in one of its own. Its response is a
  `Response` named as the message, with the results the typed response had (`EntityId`, `AttributeId`, `RelationshipId`,
  `ManyToManyRelationshipId`, `RelationshipIds` as a `Guid[]`, `OptionSetId`), in the same order and with the same CLR types. A
  name it does not take (a read, `WhoAmI`) still fails with `NotSupportedException` and the same text. The model door of the
  organization service (`OrganizationService.ExecuteAsync(Request)`) keeps refusing the thirteen names: no model caller needs
  them yet.
- **The port** (S.2f6d1, Decision 4). The new SDK-free `MetadataOperations.Writes.cs` holds the private record `Write` on the model:
  the body of the SDK `Write` statement for statement, with only these substitutions: the model store reads (`GetTable`,
  `GetAllTables`, `GetChoiceSet`, `GetRelationshipDefinition`, `GetOneToManyDefinitions`, `GetManyToManyDefinitions`), the model
  types (`TableDefinition`, `ColumnDefinition`, `TextColumn`, `LookupColumn`, `ImageColumn`, `ChoiceSetBase`, `ChoiceSet`,
  `OneToManyRelationship`, `ManyToManyRelationship`, `LabelSet`, `RequirementLevel`), `MetadataJson.Clone` and `SerializeColumn`
  for the clones, and `CoreOperations.Parameter<T>(Request, name, sdkTypeName)`, which prints the fault text with the name of the
  SDK type the SDK reader named (`EntityMetadata`, `AttributeMetadata`, `OneToManyRelationshipMetadata`,
  `ManyToManyRelationshipMetadata`, `OptionSetMetadataBase`). The SQL of `DeleteViewsAndFormsAsync` and `StepOnAsync` moved
  unchanged, and so did the shared members that name no SDK type (the constructor, `WriteMessages`, `Canonical`,
  `CreateTrackedAsync`, `InOwnSessionAsync`, the refusals). They are in `MetadataOperations.Model.cs`; no `MetadataOperations.cs`
  remains.
- **The edge and its read-in** (S.2f6d1, Decision 5). `Sdk/MetadataOperations.Sdk.cs` keeps `ExecuteAsync(OrganizationRequest, …)`,
  `ModelRequestOf`, `ModelLabel`, `ReadSdk` and the new `TypedOf`. For one of the thirteen it reads the request in as a model
  request, runs the model entry and hands the answer back as today's typed response (`TypedOf`, the nineteen message names of
  S.2f6c5b1, S.2f6c5b2 and this step). `ModelRequestOf` replaces each SDK metadata value of the request by a fresh model twin
  (`SdkMetadataBridge.ToModel`; the caller's object is never changed, as the SDK clone never changed it): an `EntityMetadata`,
  `AttributeMetadata`, `OptionSetMetadataBase` or `RelationshipMetadataBase`, and an array whose runtime type is exactly
  `OneToManyRelationshipMetadata[]` as a `OneToManyRelationship[]` (a null item stays null). Any other array stays as it is and is
  refused by the type test of the body, as before. A model value in a parameter becomes a mark, `NotAnSdkDefinition`, that is no
  model type, so the body refuses it with today's "is missing or not a …" text, as the SDK member refused a model value. A
  conversion that throws becomes an `UnreadDefinition` mark that the body rethrows at the point where the clone threw. Both marks
  are private records of `MetadataOperations.Writes.cs`. An option built with the SDK constructor `new OptionMetadata(label,
  value)` reads in with `ExternalValue` `""`, the default of the model option; the write clones the parameter before it compares
  options, which gives the SDK options `""` as well, so an unchanged option is still dropped.
- **The model rules** (S.2f6d1, Decision 6). `MetadataRequestRules` becomes `public static partial class`. The SDK-free part
  `MetadataRequestRules.Model.cs` holds the string tables built with `nameof` of the model types (the same strings), the JSON-only
  helpers, and public model members with today's bodies: `DemandSupportedEntity(TableDefinition, …)`,
  `DemandOnlyModelledSettings`, `DemandOnlyModelledAttributeSettings`, `UnappliedEntityChanges`, `UnappliedAttributeChanges`,
  `UnappliedOptionSetChanges` and `RemoveUnchangedOptions`. `ManagedProperties.Renamed` gains a `LabelSet` overload. The SDK
  members stay for their callers (the importer, the controller until S.2f6d2, `Xrmd.Schema.Tests`, two Web API tests). A fault that
  interpolates a model enum prints it as the SDK enum does (`ModelEnumTextTests.Enums_print_alike` pins every model enum with a
  `WireType`); `TableOwnership` already carries `[Flags]`, which is why a combined ownership prints as `'TeamOwned, BusinessOwned'`, as the SDK enum does.
- **Tests** (S.2f6d1, Decision 7). `WebApiMetadataWriteProbeTests` pins today's behaviour before the port, in four goldens in
  `tests/fixtures/metadata-write-golden` (`answers.txt`, `rows.txt`, `store-calls.txt`, `faults.txt`; each test has its own database).
  `MetadataRequestRulesTwinTests` runs the model rules and the SDK rules over the same corpus (48,005 cases of requests built from
  the metadata corpus and the probe's inputs, no difference). `MetadataWriteEntryTests` checks that each SDK parameter reads into
  the model twin the SDK member's clone had, that the model entry and the SDK member answer alike in 188 cases (answer or fault,
  and the `meta.*`, `solutioncomponent` and layer rows, on two organizations arranged alike), and that the entry takes every
  write. Two existing lists changed: `MetadataWriteTwinTests.Component_twins_refuse_alike` and
  `OptionValueTwinTests.Option_twins_refuse_alike` now name reads where they named writes as the names the model entry refuses,
  and `ChangeTrackingSchemaTests` expects the raw delete of `savedquery` in `MetadataOperations.Writes.cs`. No golden was
  regenerated after the port.
- **What the probes pinned** (S.2f6d1, Decision 9). Where the writes differ from Dataverse or have not been compared, they are listed
  in [Known issues](../../known-issues.md) (the metadata write row, #477): ownership other than user or organization, `TableType` in
  another casing, a global Boolean choice, the missing `PUT GlobalOptionSetDefinitions` route, the Customer column rules, change
  sets and the migration lock, an unknown solution, message names in other casings, an update inside the session that created the
  component, and the parameter texts. The probes also found that `$batch` refuses each metadata write route (fourteen requests over eleven routes)
  inside a change set and runs them outside one, and that a plug-in step on a table makes `DeleteEntity` of it fail with a
  400 that names the step.
- **Counts and cost** (S.2f6d1, Decision 10). The SDK usage counter is unchanged (`Xrmd.Core` 15, `Xrmd.Solution` 20,
  `Xrmd.WebApi` 3); `MetadataOperations.Model.cs`, `.Writes.cs`, `.OptionValues.cs` and `MetadataRequestRules.Model.cs` are SDK-free.
  `sdk-free-assemblies.json` and `sdk-free-baseline.json` are unchanged. The new integration classes cost about 85 seconds of test
  time for the four probes on SQL Server (about 43 on PostgreSQL) and about 45 for `MetadataWriteEntryTests`, mostly metadata DDL
  in organizations of their own. The run-time cost of a write is one JSON conversion of each SDK metadata parameter, instead of
  the SDK clone. The budget is the CI integration shards within 10% of the S.2m2 pull request run (#472), sum and slowest shard.

### `MetadataController` on the model (S.2f6d2)

S.2f6d2 moves `MetadataController.cs`, the Web API routes `EntityDefinitions`, `EntityDefinitions(…)/Attributes`,
`RelationshipDefinitions`, `GlobalOptionSetDefinitions` and `CreateCustomerRelationships`, onto xrmverse's own model types. The
file reaches no Microsoft SDK type any more. It is the second half of S.2f6d. Pull request #479.

- **What stays the same** (S.2f6d2, Decision 2). Every Web API answer (status, headers, body, `$batch` included), every fault (code,
  status and text), every stored definition (`meta.*` rows), every row (`solutioncomponent`, layers) and every call the metadata
  store receives is what it was, in an organization on the Microsoft SDK and in one on the xrmverse SDK. The routes check in the
  same order as before; only the types and members changed. The two differences are stated below (the `RequiredLevel` text and a
  cast that names a non-public SDK type). MCP, the CLI, the migration and the uninstaller keep their own paths (S.2g, S.2h).
- **The scope, measured, and one plan** (S.2f6d2, Decision 1). `Xrmd.WebApi` counted three SDK files (`MetadataController.cs`,
  `Sdk/RecordJson.Sdk.cs`, `Sdk/DeltaQuery.Sdk.cs`). `MetadataController.cs` (831 lines) is the only source file the plan had to
  change, because everything it needs already exists on the model (S.2b2, S.2f6a, S.2f6d1), except two small SDK-free files: the body
  reader and the wire names. That is three source files (one changed, two new) and five tasks, under the line of ten files and six
  tasks, so S.2f6d2 is one plan.
- **The rule: the same answers, read and run on the model** (S.2f6d2, Decision 2). Each SDK read of the file became the model read
  (`GetTable`, `GetAllTables`, `GetChoiceSet`, `GetAllChoiceSets`, `GetRelationshipDefinition`, `GetOneToManyDefinitions`,
  `GetManyToManyDefinitions`), and each SDK class test became the test of its model class with the pairing of S.2f6a
  (`StringAttributeMetadata` is `TextColumn`, `LookupAttributeMetadata` is `LookupColumn`, `EnumAttributeMetadata` is
  `ChoiceColumnBase`, `BooleanAttributeMetadata` is `BooleanColumn`, `EntityMetadata` is `TableDefinition`, and so on). The JSON is
  written with `MetadataJson.Options`, the same property names, order and encoder as before (`ModelParityTests`), and
  `ExportedSettings` is called through its model members. The 70 table and column definitions the probes compared print the same
  text on both sides.
- **The body reader and its SDK type texts** (S.2f6d2, Decision 3). The new SDK-free `MetadataBodies.cs` holds the reader on the
  model: `Normalize`, `Typed`, `Deserialize<T>` and `ReadAsync<T>` with the bodies of the former reader, on `MetadataJson.Options`.
  The text after "Invalid request body: " comes from `System.Text.Json` and used to print the SDK type that failed (for example
  `Microsoft.Xrm.Sdk.Label`, `LocalizedLabelCollection`, `BooleanManagedProperty`, `OptionMetadataCollection`). The model reader
  prints the model type, so `SdkText` replaces each model type text by the text of the SDK type at the same property, longest key
  first. The table `SdkTypeTexts` lists those pairs as string literals (91 entries, measured from the public property signatures of
  the model and of the SDK types, only the pairs whose texts differ). It is only a table of strings: it names no SDK type, so it does
  not count for the SDK usage counter. `MetadataBodyTwinTests` runs the former reader (a frozen copy in the tests) and this one
  over the same bodies and requires equal values and equal faults, and `Sdk_type_texts_cover_every_model_type` requires that the
  table has no missing and no stale pair.
- **The one changed text, on every route that reads a column** (S.2f6d2, Decision 3). On `POST` and `PUT …/Attributes`, on
  `POST EntityDefinitions` (`Attributes[n]`), on the `Lookup` of `POST RelationshipDefinitions` and on the `Lookup` of
  `CreateCustomerRelationships`, a `RequiredLevel.Value` that does not convert (null, or a name that is not a requirement level)
  still answers 400 with the same code and the same path. The converter text now names
  `Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevel` where it named `Microsoft.Xrm.Sdk.Metadata.AttributeRequiredLevelManagedProperty`:
  `System.Text.Json` prints the type of the property that failed, and on the model that is the enum, not the class that holds it.
  The twin tests accept this one replacement at a path that ends in `.RequiredLevel.Value` and nothing else (ten bodies), and the
  four entries of `metadata-route-golden/bodies.txt` that pin it were edited by hand in their own commit. A `RequiredLevel` that is
  not an object, or a `Value` that is a number, answers as before.
- **The wire names and a cast that names a non-public SDK type** (S.2f6d2, Decision 4). The new SDK-free `MetadataWireNames.cs`
  holds the 119 property names `$select` accepts on `EntityDefinitions` as string literals (the fault "Could not find a property
  named '…' on type 'Microsoft.Dynamics.CRM.EntityMetadata'." is unchanged), a table of the 21 public attribute metadata class names
  for a cast segment and a body `@odata.type`, each paired with its model column class, and `EnsureCast` with the texts of before
  ("Unknown attribute metadata type '…'." and "Attribute '…' is a …, not a ….", the class name being the column's wire type). The
  one difference: the former code resolved a cast in the SDK assembly, so a name that
  the assembly resolved to a non-public type was accepted as a cast. The table lists public attribute metadata classes only, so such
  a name now answers 400 "Unknown attribute metadata type". No documented Web API
  type is a non-public one; the difference is listed in [Known issues](../../known-issues.md) (#481). A name in lower case or without its namespace answered 400 and still does.
- **The writes on the model entry** (S.2f6d2, Decision 5). Each write route builds a model `Request` named as the SDK request was,
  with the parameters the typed request held, in the same order (for example `CreateOneToMany` holds `Lookup` and then
  `OneToManyRelationship`; `CreateCustomerRelationships` holds `Lookup`, `OneToManyRelationships` and the body's
  `SolutionUniqueName`; `UpdateEntity` and `UpdateAttribute` hold `MergeLabels` set to false), and runs it through
  `MetadataOperations.ExecuteAsync(Request, …)` of S.2f6d1. The `MSCRM.SolutionUniqueName` header is set last, as before. The ids are
  read from the response results. The routes no longer go through `SdkMetadataBridge`: `MetadataRouteRequestTests` proves that each
  request equals the model request the S.2f6d1 edge built from the SDK request (name, keys in order, runtime types and JSON text) for
  every relationship and customer body of the corpus, with and without the header. `RelationshipRequest` and
  `CustomerRelationshipsRequest` are `internal static` for that test and keep the 400 texts that name the Web API types.
- **The creates, unchanged on the model** (S.2f6d2, Decision 6). `CreateEntityAsync` and `CreateAttributeAsync` run the same checks
  as before, on the model, in the same order and with the same texts. No check was added or removed.
- **What went, and the counter** (S.2f6d2, Decisions 7 and 8). The file lost its SDK usings and the reader of the bodies on the SDK.
  `PublisherPrefixRule.DemandEntity(EntityMetadata, …)` in `Xrmd.Metadata` had no other caller and was removed; the other SDK
  members the controller called keep callers in the importer, the schema applier, the SDK twins of `ExportedSettings` and the tests,
  so they stay. The SDK usage counter goes from 3 to 2 for `Xrmd.WebApi` (the two left are `Sdk/RecordJson.Sdk.cs` and
  `Sdk/DeltaQuery.Sdk.cs`, the shims S.2h2a removes) and stays at 15 for `Xrmd.Core`, 20 for `Xrmd.Solution` and 26 for
  `Xrmd.Metadata`. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged (`host-start` still needs the SDK).
- **What the probes pinned** (S.2f6d2, Decision 10). `WebApiMetadataRouteProbeTests` records, before the port, the reads (283
  cases), the bodies (613 cases for four callers) and the creates (72 cases with three headers) in `tests/fixtures/metadata-route-golden`
  (`reads.txt`, `bodies.txt`, `creates.txt`, each test with its own organization). The behaviours that differ from Dataverse or have
  not been compared are in [Known issues](../../known-issues.md): the `$filter` and `$expand` of `EntityDefinitions`, the case of keys and
  casts, `@odata.type` in a body, properties a body names but a route does not take, the CLR type names in 400 texts, a column
  without a `LogicalName`, the `EntitySetName` rules, URL keys and a global choice that a column uses (#481). A repeated key in
  `CreateCustomerRelationships` answers 500 (#482), and the golden pins that answer until the fix, which edits it by hand.
- **Counts and cost** (S.2f6d2, Decision 9). The new classes are `MetadataBodyTwinTests`, `MetadataWireNameTests` and
  `MetadataRouteRequestTests` (unit tests of `Xrmd.WebApi.Tests`, which grew from 923 to 930 tests) and `WebApiMetadataRouteProbeTests`
  (about 49 seconds on SQL Server and 24 on PostgreSQL). A write reads its body once on the model, where it used to read it on the
  SDK types and then convert it at the S.2f6d1 edge, so one JSON conversion fewer per write, and a read skips the round trip of the
  SDK view. The budget is the CI integration shards within 10% of the S.2f6d1 pull request run (#476), sum and slowest shard.

S.2f6d2 is the last part of S.2f6d: S.2f6d, S.2f6 and S.2f are done. The two remaining Web API files that name the SDK are the shims
S.2h2a removes (see [the section](#mcp-the-web-apis-last-sdk-shims-and-the-hierarchy-security-settings-on-the-model-s2h2a)).

### Solution removal on the model (S.2g1)

S.2g1 puts the removal of solution components on xrmverse's own model types: the component index and the removal helpers, the
metadata deletes, the guard requests of the uninstall, the promote and the Admin API's cascade delete, and the component the workflow
authoring adds to a solution. It also puts the plug-in type check of registration behind an interface. The five files of the removal
reach no Microsoft SDK type any more. Pull request #483.

- **What stays the same** (S.2g1, Decision 10). Every Admin API, Web API and MCP answer (status, headers, body), every fault (code,
  status and text), every row deleted, kept or restored (`data.*`, `meta.*`, `solutioncomponent`, `meta.component_layer`), every
  system job and every call the metadata store receives is what it was, in an organization on the Microsoft SDK and in one on the
  xrmverse SDK. Only the types and members changed. The one stated difference is the
  plug-in type check below. Removal is an xrmverse feature, not something that comes from Dataverse: the doors that reach it keep
  their answers.
- **The scope, measured, and the split of S.2g** (S.2g1, Decision 1). Measured with the rules of `SdkUsageTests`, S.2g touches
  `Xrmd.Solution` (20 counted files, about 11,600 lines, with `SolutionPackage` as the hub that 15 test files build or read),
  `Xrmd.Core/Solutions` (3 files) and `Xrmd.Admin` (2 solution files). Putting `SolutionPackage` on the model touches most of the 20
  files at once, far past the line of about ten files and six tasks, so S.2g is split by module. S.2g1 (this item) is the removal:
  `ComponentIndex`, `ComponentRemover`, `DataLossGuard`, `SolutionUninstaller` (`Xrmd.Core` 15 to 12), `SolutionCascadeDeleter` and
  `WorkflowSolutionComponents` (`Xrmd.Admin` 19 to 17), plus the plug-in type check. S.2g2 (import and export on the model) is next:
  `SolutionPackage` on model types, the reader and the writer of `customizations.xml`, `MetadataDifferences`, `KeptXml`,
  `CustomApiReader`, `LayerPayload`, the importer, the exporter, the SDK half of `MetadataRequestRules` and the seven settings
  upgrades. The roadmap counted three `Xrmd.Admin` files for S.2g. Measured, `Xrmd.Admin` has five counted files outside
  `Migration/Import/`: `HealthReport.cs` (the Microsoft SDK version it reports, S.2i), `HierarchySecuritySettings.cs` (S.2h2, done in S.2h2a),
  `SchemaApplier.cs` (the schema YAML of `Xrmd.Schema`, S.2h3, with `Xrmd.Schema`) and the two solution files above. Only those two are
  solution code, so S.2g takes `Xrmd.Admin` from 19 to 17 and S.2h2 and later items keep the other three.
- **The plug-in type check behind `IPluginAssemblyInspector`** (S.2g1, Decision 2). `RegistrationValidator` no longer names
  `PluginAssemblyLoader`: it takes an `IPluginAssemblyInspector` (new, SDK-free, in `Xrmd.Pipeline/Registration`) with
  `IsPluginType`, `IsWorkflowActivityType` and the `CodeActivityTypeName` constant. `PluginAssemblyLoader` implements it, and the
  checks give the same texts. `XrmdHost` registers the loader as the inspector in an organization on the
  Microsoft SDK and a `SdkFreePluginAssemblyInspector` in one on the xrmverse SDK (since S.2i3c1, the SDK adapters' entry
  `SdkAdapterServices` registers both). The two paths stay apart:
  - *The content check of an organization on the xrmverse SDK.* `ValidateAsync` refuses a Create or Update of `pluginassembly` and a
    Create of `plugintype`, and an import of a solution with plug-in assemblies is refused through it. It is
    decided by `SdkModeInfo` and did not change.
  - *The type check of an organization on the Microsoft SDK.* A plug-in type, a custom workflow activity, a type marked as an
    activity that is not one, a missing type and an unreadable content answer with the same codes, statuses, texts and fills as
    before; the inspector is the loader.
  - *The one stated difference.* In an organization on the xrmverse SDK the inspector is reached only by an Update of a `plugintype`
    row that touches `typename`, `pluginassemblyid` or `isworkflowactivity`, of an assembly with content. Such a row cannot exist through any public surface (its
    Create is refused, an import that brings one is refused, and an organization with plug-in assemblies cannot be recorded as using
    the xrmverse SDK). Should one exist anyway, for example a row written in SQL, the update now gets the refusal of the content
    check (the same fault as for a `pluginassembly`) instead of a load of the assembly through the Microsoft SDK: it fails
    explicitly and never loads the SDK. A unit test pins it.
- **The rule: the same removal, read and run on the model** (S.2g1, Decision 3). Each SDK read of the five files became the model
  read (`GetAllTables`, `GetTable`, `GetOneToManyDefinitions`, `GetManyToManyDefinitions`, `GetAllChoiceSets`,
  `GetRelationshipDefinition`), in the same order, and each SDK class test became the test of its model class with the pairing of
  S.2f6a (`EntityMetadata` is `TableDefinition`, `AttributeMetadata` is `ColumnDefinition`, `LookupAttributeMetadata` is
  `LookupColumn`, and so on). A model property that is nullable where the SDK's was not is read with `!` only where the former code
  dereferenced it, so a malformed definition fails where it failed.
- **`ComponentIndex` on the model** (S.2g1, Decision 4). Its dictionaries hold model values, and the constructor, `TableId` and the
  member names are unchanged. `StoredBy` and `OwnerDeleted` take model columns and tables, and `ComputedFirst`, `DeletionOrder`,
  `RowNameAsync`, `NameAsync`, `DataLossGuard` and the uninstaller read the model values. `SolutionRemovalTwinTests` compares the
  index and every helper with frozen copies of the former SDK forms (`SolutionRemovalAsBefore`) on every table and column of the
  seeded metadata and of the probes' solutions.
- **The metadata deletes on the model entry** (S.2g1, Decision 5). `ComponentRemover.MetadataRequest` builds a model `Request` per
  component, named and keyed as the typed request was (`DeleteEntity`, `DeleteAttribute`, `DeleteRelationship`, `DeleteOptionSet`),
  and `ExecuteAsync` calls the model entry of `MetadataOperations`. A twin test proves each request equals the model form of the
  former request (name, keys in order, values), and `metadata-write-golden` is unchanged.
- **The guard requests** (S.2g1, Decision 6). The uninstall, the promote and the cascade delete hand the same requests as before, as model requests, to
  the guard and to the system table rules. The authoring's
  `AddSolutionComponent` request is the model form of the former typed request. Twin tests prove each request equals the model form
  of the former one.
- **What went, and the counter** (S.2g1, Decisions 7 and 8). The five files lost their SDK usings. `SecurityGuard.AuthorizeAsync` on
  an SDK `OrganizationRequest` had no other caller and was removed; the other SDK members the five files called keep callers in the
  importer, the workflows, the schema applier and the tests, so they stay (`MetadataStore.IsSystemAttribute` on SDK metadata keeps
  only a test caller until S.2i). The SDK usage counter goes from 15 to 12 for `Xrmd.Core` and from 19 to 17 for `Xrmd.Admin`;
  `Xrmd.Solution` stays at 20, `Xrmd.Pipeline` at 20 and `Xrmd.Security` at 4. `sdk-free-baseline.json` and
  `sdk-free-assemblies.json` are unchanged (`host-start` still needs the SDK).
- **What the probes pinned** (S.2g1, Decision 10). `SolutionRemovalProbeTests` records, before the port, in
  `tests/fixtures/solution-removal-golden`: the uninstall and the promote (dry run, drop data, a missed expected data loss), the
  cascade delete of the Admin API, the registrations of plug-in assemblies and types in both kinds of organization, and the
  authoring's component, on solutions that hold a table with data, a column of a system table, a money column, a calculated column
  reading a rollup, relationships with an intersect table, a global choice, a role, a field security profile, a web resource and a
  chart, a plug-in assembly with a type, a step and an image, a custom API and a classic workflow. The kept cases (a component of
  another solution, a layer above, a system column of a table that remains, an intersect table, the built-in profile) and the
  restored layers are in the goldens; the reason "the layer below has no content to restore" is not built, because every layer the
  probes write has a content. Two behaviours differ from Dataverse or were not compared, and are in
  [Known issues](../../known-issues.md): a solution import gives new `MetadataId` values to tables, columns, relationships and custom
  APIs (#484), and the authoring adds a new process to a managed solution (#485, with #310).
- **Counts and cost** (S.2g1, Decision 9). The new classes are `PluginAssemblyInspectorTests` (4 unit test methods of
  `Xrmd.Pipeline.Tests`), `SolutionRemovalTwinTests` (four integration tests, three of them on their own organization with the probe's import, about 25
  to 30 seconds each on SQL Server) and `SolutionRemovalProbeTests` (about 85 seconds on SQL Server and 42 on PostgreSQL). The
  removal reads the store's model lists, which the SDK views were built from, so one conversion per published definition fewer per
  removal; the metadata deletes skip the read-in of an SDK request and the guard checks skip the mirror. The budget is the CI
  integration shards within 10% of the S.2f6d2 pull request run (#479), sum and slowest shard.

S.2g1 is the first part of S.2g. S.2g is done when S.2g2 is.

### Solution import and export on the model, part one (S.2g2a)

S.2g2a is the first of three parts of S.2g2, the solution import and export on xrmverse's own model types. It writes the goldens of
the whole import, export and settings-upgrade surface before any part of it moves, then moves the parts that do not hang on
`SolutionPackage`: the seven settings upgrades, the last Microsoft SDK arm of `ComponentType`, the SDK request readers (into a file
of their own) and the import's row writes. Pull request #486.

- **What stays the same** (S.2g2a, Decision 1). Every answer (status, headers, body), every fault (code, status and text), every
  row written, every layer, every export byte and every golden is what it was, in an organization on the Microsoft SDK and in one on
  the xrmverse SDK. Only the types and members changed.
- **The scope, measured, and the split of S.2g2** (S.2g2a, Decision 1). Measured with the rules of `SdkUsageTests`, S.2g2 touches
  20 counted files of `Xrmd.Solution`, about 11,000 lines. `SolutionPackage` is the hub: the reader fills it, the writer and the
  importer read it, the exporter and the schema delta applier of the migration build it, and 15 test files build or read it. Moving
  it with all its readers and writers in one step is far past the line of about ten files and six tasks, so S.2g2 is split along the
  package:
  - **S.2g2a** (this item): the goldens, the settings upgrades, `ComponentType`, the SDK request readers and the import's row
    writes. `Xrmd.Solution` goes from 20 to 13.
  - **S.2g2b** (next): the package and the export side. `SolutionPackage`'s metadata lists and labels become model types, with
    `CustomizationsReader`, `CustomizationsWriter`, `CustomApiReader`, `KeptXml` and the exporter. The importer reads the model
    package through a conversion at its entry, proved lossless on every package of the goldens before it is used.
  - **S.2g2c** (after): the import's metadata half on the model, which removes that conversion.

  Each part ships with behaviour identical, and all three keep the goldens of S.2g2a byte for byte.
- **The goldens** (S.2g2a). New probes record, before any change, the import of every component kind (tables,
  columns, relationships, choices, roles, field security, views, forms, site maps, app modules, web resources, charts, custom
  controls, custom APIs, environment variables, plug-in assemblies, steps and images, classic workflows, entity maps), the calls the
  import makes to the pipeline core and to the metadata store, the import into an organization on the xrmverse SDK, the export of
  the same solutions and the seven settings upgrades on a database arranged in its legacy state. They are in
  `tests/fixtures/solution-transfer-golden`. Plug-in assemblies and workflow activities built with the tests print no size or
  digest, so the goldens do not depend on the build.
- **Dataverse is an input: what was dropped, what was kept** (S.2g2a, Decision 2). One test existed only to keep an export
  importable into Dataverse: `Steps_carry_the_dataverse_message_ids`, which asserted that an exported step names Dataverse's
  well-known message and filter ids. It was dropped. Kept, because they are the input side or xrmverse to xrmverse: the tests that
  map a Dataverse message id to its message on import, the import of real Dataverse exports, and every export-then-import test. The
  export itself still writes the Dataverse ids (the exact bytes are in `export.txt`), and an export of a step on a message with no
  known Dataverse id is still refused, as code, with a test (`Step_on_a_message_without_a_known_dataverse_id_is_400_naming_it`).
  Candidate behaviour change, outside S.2: the export could write xrmverse's own message ids and drop that refusal, since xrmverse's
  import binds a step to any message of the organization.
- **The settings upgrades on the model** (S.2g2a, Decision 3). The seven upgrades (access teams, activities, audit, change tracking,
  currency columns, duplicate detection, queues) read the store's model lists in place of its SDK views, in the same order, and write
  their partial updates as model `TableDefinition` values through the store's model `UpdateEntityAsync`. Every check, warning text,
  log line and loop order is as before, and the upgrades have no branch on the SDK mode. Each upgrade has one `internal static
  Candidates` member that `EnsureAsync` uses, and a twin test compares its selection and values with a frozen copy of the former SDK
  form (`SettingsUpgradesAsBefore`) on every upgrade. The SDK members only the upgrades called were removed (the SDK forms of
  `ActivitySettingRefusal`, `QueueSettingRefusal`, `SetAuditSettingsAsync`, `AllowsAccessTeams`, `SetBaseMoneyMetadata` and the
  queue setting flag); members that keep a caller, tests included, stay.
- **`ComponentType` and the readers** (S.2g2a, Decisions 4 and 5). `ComponentType.IsWorkflowDefinition` lost its
  `OptionSetValue` arm: no caller passed one. The SDK readers of the two messages, `SolutionImporter.ReadRequest(OrganizationRequest)`,
  `SolutionExporter.ReadRequest(OrganizationRequest)` and `SolutionExporter.ExportAsync(Caller, OrganizationRequest, …)`, moved
  unchanged to `src/Xrmd.Solution/Sdk/SolutionRequests.Sdk.cs`, so S.2g2b and S.2g2c do not move them again. Their
  callers (the organization service's SDK edge, which S.2i removes, and MCP through it, which S.2h2a moved) compile unchanged.
- **The import's row writes on the model** (S.2g2a, Decision 6). Every row the importer builds is a model `Record` and every write
  is a model `Create`, `Update` or `Delete` request handed to the pipeline core: the same requests as before, as model requests, with
  the same names, keys, values and attribute order. The core may remove, in place, values of the import's own model `Record` that it
  does not write; what the import reads of a row afterwards is not among them. The stored images of the registration check come from
  the core's `RetrieveImageAsync` with a `RecordReference`, and the registration validator and the system table rules take the model request.
  `RegistrationValidator.ValidateAsync(string, Entity, Entity?, …)`, the SDK twin whose last caller was the import, and
  `StageCheckTwins.WriteBackAsync` were removed. The import keeps its metadata SDK use (S.2g2c). A reflection test
  (`Import_rows_name_no_sdk_type`) checks that the row types and members of the importer name no Microsoft SDK type. Process
  triggers and the owner of a workflow row stay SDK types until S.2h1.
- **The counter** (S.2g2a, Decision 7). `Xrmd.Solution` goes from 20 to 13 (the seven upgrades and `ComponentType` leave,
  `Sdk/SolutionRequests.Sdk.cs` is new) and `Xrmd.Metadata` from 26 to 25 (an SDK file with no caller left was removed);
  `Xrmd.Pipeline` stays at 20, `Xrmd.Core` at 12 and `Xrmd.Admin` at 17. `sdk-free-baseline.json` and `sdk-free-assemblies.json`
  are unchanged (`host-start` still needs the SDK).
- **What the probes pinned** (S.2g2a). The import of a solution with plug-in assemblies is refused in an organization on
  the xrmverse SDK with the same fault as before, and is accepted in one on the Microsoft SDK: the two have their own golden files
  (`import.txt` and `import-sdk-free.txt`). Two imports of different solutions carrying the same plug-in assembly name under
  different ids answer 412 in one organization, so the fixture cases run in a second organization. The importer's calls to the core
  are recorded one by one (`core-calls.txt`), as are its calls to the metadata store (`store-calls.txt`). The divergences from
  Dataverse that the probes found are in [Known issues](../../known-issues.md): a column root component given only by id (#487) and an app
  module created through the Web API that cannot be exported (#488).
- **Cost** (S.2g2a, Decision 8). The upgrades read the store's model lists that the SDK views were built from, so one conversion per
  table fewer per startup, and the import's row writes skip the mirror crossing of each request and image. The new probe classes add
  about 3 minutes (import), 2 (export) and 1.5 (upgrades) of SQL Server time to the integration suite, each class well under 4
  minutes. The budget is the CI integration shards within 10% of the S.2g1 pull request run (#483), sum and slowest shard.
- **Both kinds of organization** (S.2g2a, Decision 9). An import into an organization on the Microsoft SDK and into one on the
  xrmverse SDK gives the same answers and rows for a solution without plug-in assemblies. A solution with plug-in assemblies or
  custom workflow activities is refused in an organization on the xrmverse SDK by the content check of `RegistrationValidator` and
  imported through the plug-in type check in one on the Microsoft SDK. The upgrades and the export have no branch on the SDK mode.

S.2g2a is the first part of S.2g2. S.2g2 is done when S.2g2c is, and S.2g with it.

### Solution import and export on the model, part two (S.2g2b)

S.2g2b is the second of three parts of S.2g2. It moves the solution package, the reader that fills it, the writer that turns it
into files and the exporter that builds it from the store onto xrmverse's own model types. The importer still reads the package as
Microsoft SDK metadata, through one conversion at its entry, until S.2g2c. Pull request #491.

- **What stays the same** (S.2g2b, Decision 9). Every answer (status, headers, body), every fault (code, status and text), every row
  written, every layer, every export byte and every golden of S.2g2a is what it was, in an organization on the Microsoft SDK and in
  one on the xrmverse SDK. `import.txt`, `import-sdk-free.txt`, `store-calls.txt`, `core-calls.txt`, `export.txt` and the upgrade
  goldens are unchanged. Only the types and members changed.
- **The scope, measured, and why it was not split** (S.2g2b, Decision 1). Measured with the rules of `SdkUsageTests`, S.2g2b touches
  the 13 counted files of `Xrmd.Solution` that S.2g2a left: the package and the layer payload, the two readers, the writer with
  `KeptXml`, and the exporter, about 4,400 lines. That is six tasks, at the line at which an item is split; it is not split because each
  move has its own byte-for-byte proof (the reader: the twin pin; the writer: the twin pin and `export.txt`; the exporter:
  `export.txt`), so one can be rejected without the others.
- **The package on model types** (S.2g2b, Decision 2). `SolutionPackage` keeps its parameters, names and order. Its metadata lists
  are `TableDefinition`, `LookupColumn`, `RelationshipDefinition` and `ChoiceSetBase` items, and the labels of the publisher, the
  solution, the custom APIs and their fields, and `RelationshipDescriptions`, are `LabelSet` values. The model types keep the SDK's
  member names, so code that only reads names and labels compiled unchanged.
- **The conversions at the edges: what remains, what went** (S.2g2b, Decision 3). Parts of the work were shippable only with
  temporary conversions: the reader's exit, the writer's entry and the exporter's package builder. Each was removed by the task that
  moved its side, so the package, its reader, its writer and the export hold no conversion. Two edges still convert:
  - **The importer**, through the internal `Sdk/SdkPackage` wrapper, once per import. It is removed by S.2g2c with the importer's last
    SDK read.
  - **The migration's schema delta** (`SchemaDeltaApplier`), which builds the package from SDK metadata. It stays until S.2h2b2 (S.2h2b1 moved the record phases).
- **Proved lossless before use, and the twin pin** (S.2g2b, Decision 4). Before any code moved, every item and label of every package
  of the goldens, and of every package a restore of one component reads, crossed SDK to model to SDK and model to SDK to model with
  the JSON compared, and both JSONs are pinned by SHA-256 per item in `tests/fixtures/solution-package-twin`. The directory also pins
  what the writer writes from each package and the solutions the migration's schema delta builds. It is a pin of the package between
  the reader and the importer, not an import or export golden: it records no answer, row or file of the server. The test compiles
  against the package before and after the move and stays green after every task. The one difference the proof found: an option read
  without an external value crosses as the empty text instead of null. The model's default is the empty text, nothing in the importer,
  writer or payloads tells the two apart, and the pin normalises the difference, so every golden stayed byte-identical.
- **The reader on the model** (S.2g2b, Decision 5). `CustomizationsReader` and `CustomApiReader` build model types directly: every
  SDK constructor became its model twin, a property that was read-only on the SDK is a plain assignment, and where an SDK constructor
  set a value implicitly (a type code, an option set's type, an option's external value) the model code sets the value the pin shows.
  Every check, refusal text and order is as before, including the label of a file's first language when the base language has none.
- **The writer on the model** (S.2g2b, Decision 6). `CustomizationsWriter` and `KeptXml` read the model types: each type test takes
  the model twin in the same order, and the model members replace their SDK twins. The writer writes an option's external value as an empty
  attribute for both a missing and an empty one, as it did. It reads the package's objects as they are and changes none of them.
- **The exporter on the model** (S.2g2b, Decision 7). The exporter reads the store's model lists and views (`GetAllTables`,
  `GetTable`, `GetOneToManyDefinitions`, `GetManyToManyDefinitions`, `GetAllChoiceSets`, `GetChoiceSet`) in the same order as the SDK
  views it replaced, builds model objects, and clones with `MetadataJson.Clone`, so the store's live objects are never changed.
  Before the change a check on the seeded metadata and on the metadata after each probe import found the same ids in the same order
  in every pair of lists, and no value that an SDK view had by constructor default and the model leaves null. Only the SDK request
  edge in `Sdk/SolutionRequests.Sdk.cs` remains in the exporter's area (S.2i).
- **The counter** (S.2g2b, Decision 8). `Xrmd.Solution` goes from 13 to 7: the package, the layer payload, the two readers, the writer,
  `KeptXml` and the exporter leave and `Sdk/SdkPackage` is new. The seven left are the importer's metadata half
  (`SolutionImporter`, `MetadataDifferences`, `MetadataRequestRules`, `Layers/ManagedProperties`), `Sdk/SdkPackage` and the two SDK
  edge files (`Sdk/SolutionRequests.Sdk`, `Sdk/ExportedSettings.Sdk`). `Xrmd.Metadata` stays at 25, `Xrmd.Admin` at 17, `Xrmd.Pipeline`
  at 20, `Xrmd.Core` at 12 and `Xrmd.Host` at 4: no SDK twin in `Xrmd.Metadata` lost its last caller, because the importer or a test
  still calls each. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged.
- **Cost** (S.2g2b, Decision 8). While the importer converts the package at its entry, an import converts each item once (twice in
  the middle of the plan, while the reader also converted at its exit), one JSON round trip per item; an export converts nothing.
  Each table shell and column the exporter copies is one model JSON clone (`MetadataJson.Clone`), where it was an SDK clone. The new twin pin
  tests add about 1.5 minutes to one integration shard, the exporter's two new tests about 11 seconds. The budget is the CI integration
  shards within 10% of the S.2g2a pull request run (#486), sum and slowest shard.
- **Both kinds of organization** (S.2g2b, Decision 9). The package, its reader and writer, and the exporter have no branch on the SDK
  mode, so an organization on the Microsoft SDK and one on the xrmverse SDK get the same files and the same import. No test was
  dropped, and none existed only to keep a solution importable into Dataverse. No new difference from Dataverse was found, so
  [Known issues](../../known-issues.md) does not change.
- **Also in this pull request.** `Microsoft.Bcl.Cryptography` is pinned to 10.0.16 in `Xrmd.Host` to leave the range of a security
  advisory on the version that arrived through the token library; `THIRD_PARTY_NOTICES.md` was regenerated to list it.

S.2g2b is the second part of S.2g2. S.2g2c, the import's metadata half, removes the importer's conversion and `Sdk/SdkPackage`.

### Solution import and export on the model, part three (S.2g2c)

S.2g2c is the last of three parts of S.2g2. It moves the solution importer's metadata half, the reads and checks and the metadata
writes, onto xrmverse's own model types, and removes the conversion of the package at the importer's entry. Pull request #494.

- **What stays the same** (S.2g2c, Decision 8). Every answer (status, headers, body), every fault (code, status and text), every
  warning, every row written, every layer, every store call and every golden of S.2g2b is what it was, in an organization on the
  Microsoft SDK and in one on the xrmverse SDK. `import.txt`, `import-sdk-free.txt`, `store-calls.txt`, `core-calls.txt`, `export.txt`,
  the layer goldens and the S.2g2b twin pin are unchanged. Only the types and members changed.
- **The scope, measured, and why it was not split** (S.2g2c, Decision 1). Measured with the rules of `SdkUsageTests`, S.2g2c touches
  the 7 counted files of `Xrmd.Solution` that S.2g2b left, about 5,000 lines, in four tasks. It is not split: the checks are proved by
  the answers and faults of `import.txt` and the twin pin, the writes by `store-calls.txt`, so the two moves can be rejected apart. The
  end count is 5, more than S.2g2a expected: two SDK members stay because tests compare them with the model half
  (`MetadataRequestRules`' SDK half and `ManagedProperties.Renamed` on SDK labels), and the process trigger rows are types of
  `Xrmd.Workflows`, which S.2h1 moves.
- **`MetadataDifferences` on the model** (S.2g2c, Decision 2). `OfAttribute`, `OfEntity`, `OfRelationship` and `LabelsMatch` take
  model types and return the same differences in the same order and the same text; the four SDK members are gone. Where the text came
  from an SDK type name, it comes from the type's wire name, which is that name (a column type without `AttributeMetadata`, a
  relationship kind such as `OneToManyRelationshipMetadata`). A pin of the differences for a corpus of cases, written on the code
  before the move, stays byte-identical.
- **The reads and checks, then the writes** (S.2g2c, Decisions 3 and 4). The importer's reads and checks (the plan, the restore
  checks, the dependency, hierarchy, prefix and re-import checks, the rows, custom API and field security plans) read the model package
  and the store's model members (`GetTable`, `GetAllTables`, `GetChoiceSet`, `GetRelationshipDefinition` and the one-to-many,
  many-to-many and hierarchical lists). Its metadata writes go through the store's model write members, in the same order with the
  same arguments, and SDK constructors became their model twins. `SolutionImporter` and `MetadataDifferences` name no SDK type. The
  package conversion and `Sdk/SdkPackage` are removed: an import reads its package once, as the reader builds it, and the stage check,
  the plan, the re-check under the lock and a restore all use that package.
- **The objects the importer writes to** (S.2g2c, Decision 5). The store's model members return the store's own objects, where an SDK
  view was a copy. The importer therefore never assigns to a member of a store object, nor adds to or removes from its collections: it
  changes a `MetadataJson.Clone` of it, including each column of a published table before it fills a default. It writes nothing to the
  package's own items either: every write goes to a clone.
- **The twin pin and the published-definitions test** (S.2g2c, Decision 6). Before the move, `tests/fixtures/solution-import-twin`
  pinned what `MetadataDifferences` answers for each case of a corpus, and `SolutionTransferTwinTests` checked that an import never
  changes a definition the store had published before it. Both were green on the old code and stay green after every task. The
  directory is a pin of the import's comparisons, not an import or export golden.
- **The counter and the cost** (S.2g2c, Decision 7). `Xrmd.Solution` goes from 7 to 5, and every counted file is under `Sdk/`:
  `SolutionRequests.Sdk`, `ExportedSettings.Sdk`, `MetadataRequestRules.Sdk`, `ManagedProperties.Sdk` and
  `SolutionImporter.ProcessTriggers.Sdk`. The last waits for S.2h1, the others for S.2i. `Xrmd.Metadata` stays at 25, `Xrmd.Admin` at 17,
  `Xrmd.Pipeline` at 20, `Xrmd.Core` at 12, `Xrmd.Host` at 4 and `Xrmd.WebApi` at 2: every SDK twin in `Xrmd.Metadata` still has a
  caller. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged. An import no longer converts its package, one JSON
  round trip less per item, and reads no SDK view; each clone is a `MetadataJson.Clone` where it was a `MetadataSerializer.Clone`. The
  budget is the CI integration shards within 10% of the S.2g2b pull request run (#491), sum and slowest shard.
- **Both kinds of organization** (S.2g2c, Decision 8). The importer's metadata half has no branch on the SDK mode, so an organization
  on the Microsoft SDK and one on the xrmverse SDK get the same import. No test was dropped, and none existed only to keep a solution
  importable into Dataverse. No new difference from Dataverse was found, so [Known issues](../../known-issues.md) does not change.

The two mail settings upgrades, `MailboxSettingsUpgrade` and `IncomingMailSettingsUpgrade`, which S.2g2a had left on the store's SDK views, now read the model tables (`GetTable`) too, and `Solution_sdk_use_is_under_sdk` also refuses a `using Xrmd.Metadata.Sdk` outside `Sdk/` (S.2g2c, Decision 3).

S.2g2c is the last part of S.2g2: S.2g2 is done, and S.2g with it.

### Calculated, formula and rollup columns on the model (S.2h1a)

S.2h1a is the first of four parts of S.2h1. It moves the translators of calculated, formula and rollup columns, and the two services
that call them, onto xrmverse's own model types. Pull request #498.

- **What stays the same** (S.2h1a, Decisions 6 and 8). Every translation, refusal text, source type mask, computed SQL and golden is
  what it was, in an organization on the Microsoft SDK and in one on the xrmverse SDK. The translators have no branch on the mode.
  `rollup-edge-golden`, `webapi-compute-golden`, `metadata-write-golden`, `metadata-golden`, `solution-transfer-golden`,
  `solution-removal-golden` and the inputs under `calculated/`, `formula/` and `rollup/` are byte-identical. Only the types and
  members changed.
- **The scope, measured, and the split of S.2h1** (S.2h1a, Decision 1). Measured with the rules of `SdkUsageTests`, `Xrmd.Workflows`
  has 28 counted files. S.2h1 as a whole takes it to 3, the three counted `Custom/` files (`CustomActivityRunner`,
  `WorkflowActivityServices`, `WorkflowContextProxy`); `Custom/WorkflowSdk.cs` names the SDK only in string literals and is not
  counted, so the measured end is 3 and not the roadmap's "-24". S.2h1 is split in four, each with its own callers: S.2h1a the
  computed column translators (five counted files), S.2h1b authoring (Admin and MCP), S.2h1c rows, store and activation, and S.2h1d
  the engine, the hooks and the background jobs. After S.2h1a, `Xrmd.Workflows` has 23, `Xrmd.Metadata` 22 and `Xrmd.Query` 9; every
  other project is unchanged. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged.
- **The interfaces on the model, the shims removed** (S.2h1a, Decision 2). `IComputedColumns` and `IRollupColumns` moved from
  `Xrmd.Metadata/Sdk/` to `Xrmd.Metadata/Computed/` (same namespace) and take `TableDefinition`, `ColumnDefinition` and
  `OneToManyRelationship`. The model overloads that converted to SDK views (`SdkComputedCalls`, `TranslatePublished`) and the query
  callbacks (`SdkQueryCallbacks`) are deleted: the store, the query compilers, the rules and the importer call the interface
  members directly. The SDK twins that stay for tests convert before they call an interface.
- **The translators and their texts** (S.2h1a, Decision 3). `CalculatedTranslator`, `FormulaTranslator` and `RollupTranslator` take the
  model, with the type tests mapped one to one (for example `PicklistAttributeMetadata` to `ChoiceColumn`, `EnumAttributeMetadata` to
  `ChoiceColumnBase`). Where a text names the CLR type of a column, it names the type's wire name, which is the SDK name it printed
  before.
- **The services** (S.2h1a, Decision 4). `CalculatedColumns` and `RollupColumnsService` implement the model members with their old
  bodies and name no SDK type. `CalculatedColumns.TargetTypeOf(ColumnDefinition)` answers the same texts. The parse caches keep their
  keys (names and text); nothing is keyed by instance.
- **The objects a translator reads** (S.2h1a, Decision 5). A translator now gets the model objects themselves (the store's published
  tables and columns, the working copies of a pending change, the importer's package items, the query compiler's tables) where it
  got a fresh SDK copy or a cached view. It never assigns to a member of what it is given, nor changes a collection of it.
- **The twin pin** (S.2h1a, Decision 6). `tests/fixtures/computed-translation-twin/translations.txt` was written on the code before
  the port: for every case of a corpus, what the translators answer. It reads the same after every task. A second test checks that the
  definitions of a case, as JSON, are the same before and after the call.
- **The counter and the cost** (S.2h1a, Decision 7). A definition check no longer converts every table it reads to an SDK copy, and a
  query compilation no longer looks up SDK views. The budget was the CI integration shards within 10% of the S.2g2c pull request
  run (#494), sum and slowest shard.
- **Tests with SDK metadata** (S.2h1a, Decision 9). The tests that build SDK metadata reach the model translators through a test-side
  helper (`tests/Shared/SdkComputedTestCalls.cs`), not through SDK overloads kept in `src`. One assertion changed because it pinned
  the views this part removes: `Definition_passes_the_published_views` became `Definition_passes_the_published_definitions` and
  asserts the same shape on the model objects.
- **Both kinds of organization** (S.2h1a, Decision 8). The translators have no branch on the SDK mode, and nothing here loads or
  stops loading a Microsoft assembly. No test was dropped, and none existed only to keep a solution importable into Dataverse. No
  new difference from Dataverse was found, so [Known issues](../../known-issues.md) does not change.

### Workflow authoring on the model (S.2h1b)

S.2h1b is the second of four parts of S.2h1. It moves workflow authoring (the compiler's binder, the authoring environment and the
authoring service that the web admin and the MCP tools call) onto xrmverse's own model types and the pipeline's model entry.
Pull request #503.

- **What stays the same** (S.2h1b, Decisions 7 and 9). Every compile, refusal text, stored `workflow` row, plug-in context and answer is
  what it was, in an organization on the Microsoft SDK and in one on the xrmverse SDK. Authoring has no branch on the mode. Custom
  workflow activities are read only where the workflow SDK is installed, as before. `workflows/`, `stage20-golden/`,
  `guard-fault-golden/`, `core-response-golden/`, `plugin-context-golden/` and `computed-translation-twin/` are byte-identical.
- **The scope, measured** (S.2h1b, Decision 1). Measured with the rules of `SdkUsageTests`, five counted files of `Xrmd.Workflows`
  used the SDK: `PropertyTypes`, `IAuthoringEnvironment`, the binder, `AuthoringEnvironment` and `WorkflowAuthoring`. The callers
  (Admin and MCP) see the same signatures. `Xrmd.Workflows` goes from 23 to 18; every other project is unchanged, and
  `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged.
- **The metadata reads** (S.2h1b, Decision 2). `IAuthoringEnvironment.GetEntity` became `GetTable` and answers the store's published
  `TableDefinition`. The binder and `PropertyTypes` read tables and columns with the types mapped one to one (for example
  `LookupAttributeMetadata` to `LookupColumn`, `AttributeTypeCode` to `ColumnTypeCode`); a refusal that prints a column type prints the
  same member name.
- **The two reads and the requests through the model entry** (S.2h1b, Decisions 3 and 5). The environment's two reads (the primary
  name and the process read check) and every request of the authoring service (Create, Update, SetState, Retrieve, RetrieveMultiple) go
  through the pipeline's model entry as model requests, with the same invocation as before. The stored row is read with the core's
  image read. An answer that lacks an expected key is an error, never a silent null.
- **The core message table** (S.2h1b, Decision 4). The designer used to read the arguments of a core message by reflection over the SDK
  assemblies, which an organization on the xrmverse SDK does not load. They now come from a table of our own, in
  `Xrmd.Workflows/Authoring`, that holds the answers the reflection gave. The designer's core message arguments are fixed to today's
  answers in both kinds of organization: the installed SDK version of a Microsoft-SDK organization no longer changes them. A new core
  message needs its entry in the table; a test fails otherwise.
- **The row of a record, transitional** (S.2h1b, Decision 6). `WorkflowStore.FromRecord` reads the row of a model record through the SDK
  converter, until S.2h1c puts the row on the model.
- **The twin pins** (S.2h1b, Decision 7). Four pins were written on the code before the port and read the same after every task: the
  property types, the compiles of a corpus of definitions (canonical XAML and row, or every compile error), the arguments of the core
  messages, and the end-to-end authoring requests (answers or faults, stored rows, audit actions and plug-in contexts).
- **The counter and the cost** (S.2h1b, Decision 8). A compile no longer builds SDK views of the tables it reads, and the arguments of a
  core message are a lookup instead of a reflection walk. Each authoring request crosses into the SDK once, in the model entry. The budget
  was the CI integration shards within 10% of the S.2h1a pull request run (#498), sum and slowest shard.
- **Tests with SDK metadata** (S.2h1b, Decision 9). The fake authoring environment keeps its SDK builders and converts each table once;
  the assertions did not change. No test was dropped, and none existed only to keep a definition importable into Dataverse.

### Workflow rows, store and activation on the model (S.2h1c)

S.2h1c is the third of four parts of S.2h1. It moves the workflow row, the workflow store, the activation of a workflow and the
process trigger rows of the solution import onto xrmverse's own model types and the core's model members. Pull request #505.

- **What stays the same** (S.2h1c, Decisions 7 and 9). Every stored `workflow` and `processtrigger` row, core call, refusal, cast text,
  audit row, plug-in context and import job and warning is what it was, in an organization on the Microsoft SDK and in one on the
  xrmverse SDK. The store, the row and the activation have no branch on the mode. `workflows/`, `workflow-authoring-twin/`,
  `solution-transfer-golden/`, `stage20-golden/`, `guard-fault-golden/`, `core-response-golden/`, `plugin-context-golden/` and
  `computed-translation-twin/` are byte-identical. Process definitions come from solutions and from xrmverse's own authoring alike;
  nothing here exists to keep a solution importable into Dataverse.
- **The scope, measured** (S.2h1c, Decision 1). Measured with the rules of `SdkUsageTests`, four counted files used the SDK:
  `WorkflowRow`, `WorkflowStore` and `WorkflowActivation` in `Xrmd.Workflows`, and the process trigger file of `Xrmd.Solution`.
  `Xrmd.Workflows` goes from 18 to 15 and `Xrmd.Solution` from 5 to 4; every other project is unchanged, and `sdk-free-baseline.json`
  and `sdk-free-assemblies.json` are unchanged.
- **The row on the model, and the hook's one conversion** (S.2h1c, Decision 2). `WorkflowRow.OwnerId` is a `RecordReference?`.
  `WorkflowStore.FromRecord` reads a model record natively, column by column, with the same defaults, and `ToRecord` writes the same
  columns in the same order; `FromEntity` and `ToEntity` are removed. The workflow hook, which still receives SDK types until S.2h1d,
  converts its Target to the model once per `workflow` write and works on the model from there.
- **The store through the core's model members** (S.2h1c, Decision 3). The store's Create, Update, Delete and Assign are model requests
  sent with `ExecuteCoreAsync` as the internal caller, with the parameter names the SDK requests carried, and `GetAsync` reads the
  stored row with the core's image read. The order of writes and of columns is unchanged, and so are the refusal texts. A write no
  longer crosses into the SDK and back.
- **The process triggers and the owner of the import** (S.2h1c, Decision 4). The solution import builds the `processtrigger` rows and
  the owner of a new process as model records and references, with the same columns, warnings and fault texts. The file moved out of
  `Sdk/` because nothing in it names an SDK type any more.
- **The activation** (S.2h1c, Decision 5). The activation reads the store's published `TableDefinition` and `ColumnDefinition` objects
  and the guard's model member, and names no SDK type. The SDK twin of the rollup value check lost its last caller and was removed.
- **The cast texts kept** (S.2h1c, Decision 6). A Target that reaches the row reader may hold a value of another type. Every read goes
  through `SdkTypeNames.SdkValue<T>`, so a wrong type fails with the same exception type and text as before, naming the SDK types.
  `SdkTypeNames` became public for that (the class only).
- **The twin pins** (S.2h1c, Decision 7). `workflow-store-twin/` was written on the code before the port and reads the same after every
  task: the rows read and written for a corpus of records, entities and rows, the store's calls and answers with the rows read back and
  the audit rows, the activation, the imported triggers, and the public writes with well-typed values and with values of another type.
- **The counter and the cost** (S.2h1c, Decision 8). The store's writes and reads no longer build an SDK mirror, and the activation
  reads the published tables instead of SDK views. The budget was the CI integration shards within 10% of the S.2h1b pull request run
  (#503), sum and slowest shard.
- **The tests' call sites** (S.2h1c, Decision 9). Tests that built an `EntityReference` owner or passed SDK entities to the store
  changed at the call, the assertions did not. No test was dropped.

### The workflow engine, hooks and background jobs on the model (S.2h1d)

S.2h1d is the last of four parts of S.2h1. It moves the workflow engine, the workflow hooks of the pipeline, `ExecuteWorkflow`, the
background jobs and their waits onto xrmverse's own model types, and puts the custom activity host behind an interface. With it S.2h1,
workflows on the model, is done. Pull request #509.

- **What stays the same** (S.2h1d, Decisions 13 and 14). Every core call, plug-in context (but for the instance identity of Decision 7), refusal, type name a text prints, stored row,
  `asyncoperation` row and its `data`, wait row, trace row and audit row is what it was, in an organization on the Microsoft SDK and in
  one on the xrmverse SDK alike. The engine, the hooks, the jobs and the waits have no branch on the mode; the only thing that depends
  on it is where a custom workflow activity runs (see the activity host below). Process definitions come from solutions and from
  xrmverse's own authoring alike; nothing here exists to keep a solution importable into Dataverse. Every other directory
  under `tests/fixtures`, `sdk-free-baseline.json` and `sdk-free-assemblies.json` included, is byte-identical. Three changed, each on purpose:
  `sdk-seam-golden/dispatch.txt` records that `ExecuteWorkflow` holds no window (Decision 6), `solution-removal-golden/registration.txt`
  records the new size of the test assemblies, and `workflow-engine-twin/` is new (its identity tokens of moved values and an appended
  `hooks.txt` section are described below).
- **The scope, measured, and why it was not split** (S.2h1d, Decision 1). Measured with the rules of `SdkUsageTests`, fifteen counted
  files of `Xrmd.Workflows` and two of `Xrmd.Pipeline` (the workflow hook interface and the queue of asynchronous operations) used the
  SDK. The engine, its evaluators, the hooks, the job state, the jobs and the waits depend on each other's signatures, so a smaller
  step would have needed conversions between the two forms at every seam; the part that could have been split off was too small to
  justify its own pull request.
- **The values of a run** (S.2h1d, Decision 2). A run evaluates and keeps model values: `ChoiceValue`, `MoneyValue`,
  `RecordReference`, `Record` and `RecordCollection`, and the primitives as before. Every text that prints a type, every target type
  check and every cast keeps the SDK names it printed, through `SdkTypeNames`, which are also the names the process XAML carries.
  `RecordReference` has no value equality: where the engine compared two references it now compares the table name and the id.
- **The steps' requests** (S.2h1d, Decision 3). A step sends a model `Request` through the pipeline's model entry, with the name and
  the parameters, in the order, that the SDK request carried: Create, Update, Assign, SetState, SendEmail, Retrieve and the action
  call. The answers are read as before and every refusal text is unchanged.
- **The nested model entry** (S.2h1d, Decision 4). The model entry of the pipeline takes a parent context when the caller gives the
  mirror of its execution chain, so a call from a running plug-in or workflow can use it. A call with a parent context reads its
  answer in, so the outputs of an action called from a workflow step are not lost; a parent without a mirror is refused with the SDK
  entry's text. Calls without a parent behave as before.
- **The hooks on the model** (S.2h1d, Decision 5). `IWorkflowPipelineHook` takes the model Target, the model request and the stage's
  model context. A stage no longer lends a view of its context to the hook and reads it back: one write out and one read in less for
  every real-time workflow, business rule, XAML action and `ExecuteWorkflow`. The plug-ins of a stage see the same attributes, in the
  same order, before and after a workflow as they did. The Target a stage 20 workflow changed reaches the caller's entity as before.
  The view is lent only to a custom activity, for the duration of that activity (`SdkChainEdge.LendViewAsync` since S.2i3b2a).
- **The held window closed** (S.2h1d, Decision 6). The held window of a XAML action and of `ExecuteWorkflow` is closed: their hooks
  read the model request, which is current at stage 30 as for any core message on the model. Only a custom action or custom API whose
  stage 30 holds an SDK plug-in type, or none, keeps a window, until S.2i. The plug-ins of the steps of a XAML action and of
  `ExecuteWorkflow` see the same contexts as before.
- **Action inputs and outputs** (S.2h1d, Decision 7). The variables of a XAML action start as the model values of its arguments, and
  an output a step sets is checked against the model type of the declared output type (`CustomApiTypes.ModelType`), with the refusal
  text it had. A plug-in no longer sees the same object instance for an action's input and for its output: it sees equal values in
  two instances, as it does in Dataverse, where each call crosses a serialization boundary. The same holds for the request of a later step
  that carries an output.
- **`ExecuteWorkflow`** (S.2h1d, Decision 8). The message reads the model request and context. Its `InputArguments` parameter is read
  for emptiness through `SdkMessages.EmptyArguments`, because in an organization on the Microsoft SDK it is the caller's
  `InputArgumentCollection`. The texts are unchanged. The SDK twin of the guard member it called had no caller left and was removed.
- **The custom activity host** (S.2h1d, Decision 9). The engine, the hook, `ExecuteWorkflow` and the job handler call an
  `ICustomActivityHost` with model inputs and get model outputs. `CustomActivityRunner` implements it and stays the SDK edge (counted,
  `Custom/`): it converts the inputs and outputs, and lends the view of the run's parent context for the duration of the activity (a
  background run has none). In an organization on the Microsoft SDK it runs the customer's activity as before. In an organization on
  the xrmverse SDK the workflow SDK is not loaded, so a definition with a custom activity step activates and the run of that step is
  refused as before. S.2i moves the runner and its helpers to the adapters. This is the only place where the two kinds of organization
  differ.
- **The background jobs** (S.2h1d, Decision 10). `WorkflowJobState`, the queueing calls, the job request and the waits take
  `RecordReference` and `TableDefinition?`. The variable codec keeps its tags and forms, so `asyncoperation.data` is byte-identical,
  and the SQL and parameters of the waits are unchanged. The job handler compares wait records by table name and id.
- **The store's references** (S.2h1d, Decision 12). The references the workflow store passes to the core carry no keys, so the core
  does not change them on the way. This is written down where the store passes them and checked by
  `WorkflowStoreInvariantTests`; no behaviour changed.
- **The twin pins** (S.2h1d, Decision 14). `workflow-engine-twin/` was written on the code before the port and reads the same after it:
  `values.txt` (every value an evaluator makes or takes), `steps.txt` (each step's core call, plug-in contexts and answer),
  `hooks.txt` (the contexts the plug-ins of a stage see around real-time workflows, business rules, actions and `ExecuteWorkflow`),
  `jobs.txt` (the job and wait rows and the outcomes) and `activities.txt` (what a custom activity sees and returns). They run on SQL
  Server and on PostgreSQL with exact comparison, through the host's pipeline, core, queue, worker and plug-in loader. Only the
  object-identity markers of `steps.txt` and `hooks.txt` were rewritten after the port, checked by a one-to-one renaming of the
  markers that left both files otherwise byte-identical; a section of `hooks.txt` (the caller's Entity after a stage 20 workflow with no
  other step) was added after the port, written on the code before it.
- **The counter and the cost** (S.2h1d, Decision 11). `Xrmd.Workflows` goes from 15 to 3 (the activity runner, its services and its
  context proxy stay: they are the SDK edge of the custom activity host), `Xrmd.Pipeline` from 20 to 18 and `Xrmd.Security` from 4 to
  3, because the file that held the removed SDK twin no longer names an SDK type; every other project is unchanged. The budget was
  the CI integration shards within 10% of the S.2h1c pull request run (#505), sum and slowest shard.

### MCP, the Web API's last SDK shims and the hierarchy security settings on the model (S.2h2a)

S.2h2a is the first of two parts of S.2h2. It moves the MCP server of `Xrmd.Mcp` onto xrmverse's own model types, removes the
last two SDK shims of `Xrmd.WebApi`, and writes the hierarchy security settings of the Admin API through the pipeline's model entry.
With it `Xrmd.Mcp` and `Xrmd.WebApi` name no Microsoft SDK type. Pull request #515.

- **What stays the same** (S.2h2a, Decisions 8 and 11). Every MCP tool and resource answer, core call, plug-in context, refusal,
  type name a text prints, stored row, audit row and Admin API answer is what it was, in an organization on the Microsoft SDK and in
  one on the xrmverse SDK alike. MCP, the record JSON and the hierarchy settings have no branch on the mode. The only thing that
  depends on it is unchanged: SDK plug-ins run only in an organization on the Microsoft SDK, and only such an organization can still
  hold the SDK change page described below. The migration from Dataverse and its tools are not touched here (S.2h2b). Every
  directory under `tests/fixtures` other than the new `mcp-admin-twin/` is byte-identical, `sdk-free-baseline.json` included; the
  SDK usage baseline and `sdk-free-assemblies.json` change as described under the counter below.
- **The scope, measured, and the split of S.2h2** (S.2h2a, Decision 1). Measured with the rules of `SdkUsageTests`, S.2h2 held 27
  counted files of about 4,000 lines, plus allowing the migration from Dataverse into an organization on the xrmverse SDK, where it is
  refused today. That is too much for one plan, so S.2h2 is split. S.2h2a (this part) moves eight
  counted files of MCP, the two Web API shims and `HierarchySecuritySettings`. S.2h2b moves the migration import of
  `Xrmd.Admin/Migration/Import/` (14 counted files) onto the model and allows the migration from Dataverse into an organization on
  the xrmverse SDK, refusing only the SDK plug-in assemblies and custom workflow activities it would bring. Two counted `Xrmd.Admin`
  files are not S.2h2's: `HealthReport.cs`, which reports the version of the loaded Microsoft SDK (an SDK edge by nature, S.2i), and
  `SchemaApplier.cs`, whose whole SDK use is the API of `Xrmd.Schema` (it moves with `Xrmd.Schema` in S.2h3).
- **The table metadata** (S.2h2a, Decision 2). `describe_table`, `list_tables` and the `query` tool read the store's
  `TableDefinition` and `ColumnDefinition` instead of their cached SDK view, member for member and in the same order: names, the
  entity set, the display name and description, the primary columns, the ownership, whether the table is custom, the columns
  ordered by logical name without the helper columns, and each column's type, requirement, read-only and secured flags, maximum
  length, lookup targets and choice options. The names of the model enums the JSON prints (`ColumnTypeCode`, `TableOwnership`,
  `RequirementLevel`) were compared value by value with the SDK names they replace before use: they are the same.
- **The door's model query member** (S.2h2a, Decision 3). `OrganizationService.RetrieveRecordsAsync(RecordQuery, CancellationToken)`
  is the model twin of the SDK `RetrieveMultipleAsync(QueryBase)` for a `QueryExpression`: it refuses what the SDK member refuses,
  with the same texts, runs a `RetrieveMultiple` request through the door's model run and answers a `RecordCollection`. The steps see
  the typed `RetrieveMultipleRequest` with the twin of the caller's query, as before. All runs of one `RecordQuery` instance on one
  service share one execution chain, so the steps of every page of a paged read see one query object, as they saw the caller's one
  `QueryExpression` before, and a step's change to the query is read back into the caller's `RecordQuery` before the next page. A
  `RecordQuery` instance must therefore not run concurrently on one service. `RetrieveRecordsAsync(QueryModel)` (S.2e3c3b2a) is not
  used for these reads, because its steps see a placeholder query. The SDK `RetrieveMultipleAsync(QueryBase)` keeps its other callers
  and is unchanged. `RecordQueryDoorTests` compares the two members over a corpus of queries (columns, conditions of each value kind,
  orders, links, `TopCount`, distinct, paging with a cookie, invalid queries, an unknown table, a secured column, a step that changes
  the query across pages): the same core calls, plug-in contexts at stages 20 and 40, rows and faults.
- **The queries and rows** (S.2h2a, Decision 4). The knowledge reads, `list_custom_apis`, `get_plugin_traces`, `get_async_jobs` and
  `list_solutions` build model queries (`RecordQuery`, `ColumnSelection`, `QueryCondition`, `QueryOrder`, `QueryPaging`,
  `QueryLink`) with the same columns, conditions, values and orders, in the same order, and read rows with `Record.GetValue<T>`,
  which gives what the SDK read gave for a present value, an absent column and a null. MCP writes each row with the model
  `ODataJson.ToRecordJson(Record, …)` and no longer converts the rows from the SDK form first.
- **The records, audit and solutions through the door** (S.2h2a, Decision 5). `create_record` and `update_record` read `data` with
  the model reader and send a model `Create` or `Update` through the door; `delete_record` calls `DeleteRecordAsync`. The
  `xrmverse://schema` resource reads the default publisher's prefix with a model `Retrieve`. `get_audit_history` sends the model
  `RetrieveRecordChangeHistory` or `RetrieveAttributeChangeHistory` and writes each model audit entry through the Web API's writer;
  any other value is refused with the text it had, which names the value's own type. `export_solution` sends a model
  `ExportSolution`. Each door message answers as the SDK member MCP called answers the same request, with the same refusals.
- **The two Web API shims** (S.2h2a, Decision 6). `Sdk/RecordJson.Sdk.cs`, the SDK half of the record JSON (S.2f6b1), is removed
  with its last caller, MCP. The tests that called it convert at the call with the converters and keep their assertions; the record
  JSON goldens are unchanged. `Sdk/DeltaQuery.Sdk.cs` (S.2f6b2a) is removed: `DeltaQuery.PageOf` is in `DeltaQuery.cs` and reads a
  model change page as it is, and the copy of an SDK change page item by item moved unchanged into the converter as
  `SdkRecords.CopyChanges`. Only an organization on the Microsoft SDK can still hold such a page (a post-operation SDK step can leave
  one with no model twin); S.2i moves the converter, and the copy with it, to the adapters.
- **The hierarchy security settings** (S.2h2a, Decision 7). `HierarchySecuritySettings` writes the two `organization` columns with a
  model `Update` through the pipeline's model entry, with the same invocation context, and reads the table from the store's model
  members. The transaction, the excluded tables, the cache invalidation after the commit, the rollback and every text are unchanged;
  the steps on `organization` Update see the same typed request.
- **The twin pins** (S.2h2a, Decision 11). `tests/fixtures/mcp-admin-twin/` was written on the code before the port and reads the
  same after every part of it, on SQL Server and on PostgreSQL: `tools.txt` (each tool's and resource's answer or error, the core
  calls, the plug-in contexts at stages 20 and 40 of the messages it sends, and the rows a write leaves), `tables.txt`
  (`describe_table` for every kind of column and setting, and `list_tables`) and `hierarchy.txt` (each Admin API answer of the
  hierarchy settings, the core call, the plug-in contexts and the row after). The grouped aggregate cases filter out the empty group,
  whose place differs between the two engines (see [Known issues](../../known-issues.md#postgresql-organizations)).
- **The counter and the cost** (S.2h2a, Decision 9). `Xrmd.Mcp` goes from 8 to 0 and `Xrmd.WebApi` from 2 to 0 (both leave the SDK
  usage baseline) and `Xrmd.Admin` from 17 to 16; `Xrmd.Abstractions` stays at 6 and every other project is unchanged. The two
  assemblies no longer reference the SDK, so `sdk-free-assemblies.json` loses `Xrmd.Mcp` and `Xrmd.WebApi`, as its probe requires;
  `sdk-free-baseline.json` is unchanged (`host-start` still needs the SDK). No SDK member was left without a caller; those that keep
  only test callers stay until S.2i. At run time an MCP read no longer converts each row from the SDK form, a write no longer
  converts its record to the SDK form and back, the metadata reads use the model instance, and the hierarchy settings cross the
  pipeline once on the model entry where they crossed once on the SDK entry. The budget was the CI integration shards within 10% of
  the S.2h1d pull request run (#509), sum and slowest shard.

S.2h2a is the first part of S.2h2. S.2h2b, the migration import on the model and the migration from Dataverse into an organization
on the xrmverse SDK, is next.

### The migration import's record phases on the model (S.2h2b1)

S.2h2b1 is the first of two parts of S.2h2b. It moves the record phases of the migration import (`src/Xrmd.Admin/Migration/Import/`)
onto xrmverse's own model types: the values a package's records become, the records the import creates and updates, the lookups it
defers, the files, N:N pairs, security links and shares it writes, the business logic it switches off and back on, and the
verification that reads every record back. Pull request #516.

- **What stays the same** (S.2h2b1, Decisions 7 and 11). Every value the mapper gives, row, audit row, ledger row, issue, chunk mark,
  deferred lookup, link, share, file content, run report, Admin API and MCP answer and fault is what it was, and every type name a
  text prints is the one it printed. The import has no branch on the SDK mode and gains none. Migration into an organization on the
  xrmverse SDK stays refused, with the same fault, until S.2h2b2, which puts the schema delta and the diff solutions on the model and
  lifts the refusal; every pin and test of this part therefore runs in an organization on the Microsoft SDK. Migration keeps going
  through solutions: the package's own solutions through the solution importer, the diff solution imported before the data; nothing
  here creates a table, column, relationship or other component by a direct call. Every directory under `tests/fixtures` other than
  the new `migration-import-twin/` is byte-identical, `sdk-free-baseline.json` included; the SDK usage baseline changes as described
  under the counter below.
- **The scope, measured, and the split of S.2h2b** (S.2h2b1, Decision 1). Measured with the rules of `SdkUsageTests`, S.2h2b held the
  14 counted files of `Migration/Import/` (2,841 lines), plus allowing migration from Dataverse into an organization on the xrmverse
  SDK. Thirteen of them are record phases (1,770 lines); `SchemaDeltaApplier.cs` alone has 1,071 lines and five classes (the delta
  applier, the archive requests, the source metadata converter, the diff solution builder and a model twin helper). The split follows
  the code's own seam: the record phases call the core's record members, the schema delta calls the metadata messages and builds
  solutions. S.2h2b1 (this part) moves the 13 record-phase files; S.2h2b2 moves `SchemaDeltaApplier` and lifts the refusal, which can
  only happen once both halves load no Microsoft assembly. Two counted `Xrmd.Admin` files are not S.2h2b's: `SchemaApplier.cs`
  (S.2h3, with `Xrmd.Schema`) and `HealthReport.cs` (S.2i).
- **The values** (S.2h2b1, Decision 2). `ImportValueMapper.Map(ColumnDefinition, MigrationValue, idMap)` switches on
  `ColumnTypeCode` with the same arms in the same order and gives the model twin of each value it gave: texts, numbers (`int` or
  `long` as before), decimals, doubles, yes/no, dates and GUIDs as they are; money as the model money value of `Xrmd.Model.Records`
  (written with a namespace alias, since the package's own money value has the same simple name); a choice as `ChoiceValue`; a
  multi-select (`MultiChoiceColumn`) as `ChoiceValues`; a lookup, customer or owner as `RecordReference`; a file or image column and
  a null as before. The error text prints the `ColumnTypeCode` name, which was compared value by value with the SDK name it replaces:
  they are the same. For every arm, the converter's model copy of the old SDK value equals the new model value, so the core receives
  the record it received through the SDK twin's copy.
- **The record builder and writer** (S.2h2b1, Decision 3). `ImportRecordBuilder.Build` gives `BuiltRecord(Record Record, …)` (the
  property was `Entity`) with the same columns in the same order; a party list is a `RecordCollection` of `activityparty` records
  holding `participationtypemask`, `partyid` and `addressused` in that order; the column checks read `ColumnDefinition` and the model
  `EntityValidator.IsWritable(ColumnDefinition, bool)`. `ImportRecordWriter` writes with `CoreOperations.CreateRecordAsync` and
  `UpdateRecordAsync`, the bodies the SDK `CreateAsync` and `UpdateAsync` ran after copying the entity. The model members validate the
  builder's record in place, as the twins removed values from the caller's entity, so the check for a dropped party list after the
  write reads what it read. `KeepModifiedAsync` and `KeepStateAsync` read the store's `GetTable` and set the same values.
- **The metadata reads and the core calls** (S.2h2b1, Decisions 4 and 5). Each metadata read goes to the model member holding the
  same value (the SDK view was a conversion of the same instance): `GetEntity` → `GetTable`, `GetEntityByObjectTypeCode` →
  `GetTableByObjectTypeCode`, `GetRelationship` → `GetRelationshipDefinition` (`ManyToManyRelationship`), and the column subtypes
  (`LookupColumn`, `TextColumn.AutoNumberFormat`, `ImageColumn`, `FileColumn`, `MoneyColumn`, `DecimalColumn`), with the model
  ownership enum, whose names equal the SDK names. The business logic switch and activation update steps with `UpdateRecordAsync`;
  the deferred lookups with a `Record` of `RecordReference` values; the relationships phase calls `AssociateRecordsAsync`, the sharing
  phase `ShareRecordAsync` (the bodies of the old SDK twins); the security phase calls the model `SecurityAdministration.AddRoleAsync`
  and `AddProfileAsync` with a `RecordReference`; the files phase updates images and note bodies with a `Record` and passes the file
  commit's model record as it is, where it converted it before. Each SDK member these phases called was "convert, then call the model
  body" and nothing else.
- **The verification** (S.2h2b1, Decision 6). `VerificationPhase` reads each record back with `RetrieveRecordAsync` and a
  `ColumnSelection`, the body the SDK `RetrieveAsync` ran. `Same` compares the model values in the same arms and order (references by
  id, money and decimals rounded to the column's precision, doubles, dates to the second, multi-selects as a set, choices by value,
  else equality) and `Show` prints them with the same texts. Party lists are left out, as before. Between the move of the builder and
  the move of this phase, the phase read the builder's record through one marked conversion; it is gone.
- **The migration scope** (S.2h2b1, Decision 8). The phases call `CoreOperations` directly inside the migration scope, with no
  pipeline, plug-in or workflow, as before: a step registered on Create and Update of a migrated table does not run during the
  phases. The pins therefore record rows, audit rows and the ledger, not plug-in contexts.
- **The twin pins** (S.2h2b1, Decision 11). `tests/fixtures/migration-import-twin/` was written by `MigrationImportTwinTests` on the
  code before the move and reads the same after every part of it, on SQL Server and on PostgreSQL: `values.txt` (the mapper's answer,
  with its CLR type, for every column type and package value kind, a null and a value of the wrong kind), `records.txt` (the records,
  deferred lookups, post-processing and files phases: rows, audit rows and the ledger), `security.txt` (business units, users, teams,
  memberships, roles and profiles, N:N pairs and shares), `logic.txt` (steps and processes switched off and activated) and
  `verification.txt` (a clean verification, then one mismatch of each value kind and of a file). `Phases_name_no_sdk_type` checks by
  reflection and in the source that the moved phases name no Microsoft SDK type; after S.2h2b2 no file under `src/Xrmd.Admin/Migration`
  is counted (`Xrmd.Admin` is 2).
- **The counter and the cost** (S.2h2b1, Decision 9). `Xrmd.Admin` goes from 16 to 3 (`SchemaDeltaApplier.cs`, `SchemaApplier.cs`,
  `HealthReport.cs`); every other project is unchanged. Three SDK members lost their last caller and were removed:
  `CoreOperations.AssociateAsync`, `CoreOperations.ShareAsync` and the SDK `SecurityAdministration.AddProfileAsync(EntityReference)`.
  Those that keep only test callers (the SDK `CreateAsync`, `UpdateAsync`, `RetrieveAsync`, `EntityValidator.IsWritable` on SDK
  metadata, the SDK `AddRoleAsync`) stay until S.2i. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged. At run
  time each imported record is no longer copied from the SDK form by the write twin, each verified record is no longer shaped as an
  SDK entity, and each metadata read uses the model instance instead of its cached SDK view. The budget was the CI integration shards
  within 10% of the S.2h2a pull request run (#515), sum and slowest shard.

S.2h2b1 is the first part of S.2h2b. S.2h2b2, the schema delta and the diff solutions on the model and migration from Dataverse
into an organization on the xrmverse SDK, is done (see [the section](#the-schema-delta-the-diff-solutions-and-migration-into-an-organization-on-the-xrmverse-sdk-s2h2b2)), so S.2h2b and S.2h2 are done.

### The schema delta, the diff solutions and migration into an organization on the xrmverse SDK (S.2h2b2)

S.2h2b2 is the second and last part of S.2h2b. It moves the schema half of the migration import
(`src/Xrmd.Admin/Migration/Import/SchemaDeltaApplier.cs`) onto xrmverse's own model types: the source metadata converter, the diff
solution builder, the archive tables of a package of format 2 and the schema delta of a package of format 1. It then lifts the
refusal of migration from Dataverse into an organization on the xrmverse SDK, which takes packages of format 3 only there. Migration
goes through solutions: in an organization on the xrmverse SDK, only through the diff solution. Pull request #519.

- **What stays the same in an organization on the Microsoft SDK** (S.2h2b2, Decision 8). Formats 1, 2 and 3 are accepted. The
  package's solutions and the schema delta of formats 1 and 2 are applied as before, their direct metadata messages included (their
  planned removal is in [Known issues](../../known-issues.md)). No content check runs there, since plug-ins are allowed. Every
  metadata item, row (publisher, solution, solution component, form, view), diff solution file, ledger row, report, Admin API and
  MCP answer and fault is what it was, and every type name a text prints is the one it printed. Nothing here exists to keep a
  solution importable into Dataverse. This part adds no direct creation of a table, column, relationship or other component.
- **The scope, measured** (S.2h2b2, Decision 1). Measured with the rules of `SdkUsageTests`, `SchemaDeltaApplier.cs` had 1,071
  lines in six classes and about 189 code lines that name an SDK type: `SourceMetadataConverter`, `DiffSolutionBuilder`,
  `ModelTwin`, `ArchiveSchemaRequests`, `ArchiveDiff` and `SchemaDeltaApplier`. On the same paths but outside the counter were the
  SDK doors that `Mapping/ArchiveSchema.cs` calls and the SDK view read by `MigrationPreconditions` at every run start. The lift
  covered the four calls of the old refusal and the new format and content checks. The work fitted in one part.
- **The source metadata** (S.2h2b2, Decision 2). `SourceMetadataConverter` reads the same cleaned JSON with `MetadataJson`, the
  model reader. `Column(JsonObject, string?)` gives a `ColumnDefinition`, `Table` a `TableDefinition`, `OneToManyOf` a
  `OneToManyRelationship`, `ManyToManyOf` a `ManyToManyRelationship` and `LabelOf` a `LabelSet`. `Clean`, `ServerOwned` and
  `AttributeTypes` are unchanged. The SDK members (`Attribute`, `Entity`, `OneToMany`, `ManyToMany`, `Label`) were removed once
  their last caller had moved.
- **The diff solution builder** (S.2h2b2, Decision 3). `DiffSolutionBuilder.Build` builds model definitions directly, in the same
  order:
  - shells cloned with `MetadataJson.Clone` from `GetTable`;
  - new tables, columns and relationships from the converter;
  - global choices as `ChoiceSet` from `GetChoiceSet`, local choices as `ChoiceColumnBase`;
  - the status column as `StatusColumn` with `StatusOption`s.

  The properties once set by reflection on non-public SDK setters are set on the model's own setters. The solution package gets
  its lists as they are, with no conversion. `Present`, `WithArchives`, the version and every exception text are unchanged.
- **The archive tables** (S.2h2b2, Decision 4). `ArchiveSchemaRequests` builds model requests (`CreateEntity`, `CreateAttribute`,
  `CreateOneToMany`, `CreateCustomerRelationships`, and `Create` and `Update` of a `Record` for the publisher, solution, form and
  view). Their parameters come in the order the SDK door made of the old SDK requests, and the columns are the model subtypes with
  the same values. `ArchiveSchema` runs them through the model door of `MetadataOperations` and `IPipelineCore.ExecuteCoreAsync`,
  the bodies the SDK members ran after converting. `ArchiveDiff` takes them apart as before, and `ModelTwin` is removed.
- **The schema delta** (S.2h2b2, Decision 5). `SchemaDeltaApplier` builds the model requests `CreateEntity`, `CreateAttribute`,
  `CreateOneToMany`, `CreateManyToMany` and `InsertOptionValue`, with their parameters in the same order, and runs them through the
  model door of `MetadataOperations`. `Exists` and `AddMissingOptionsAsync` read the model instances (`GetTable`,
  `GetRelationshipDefinition`, `ChoiceColumnBase`, `GetChoiceSet`). The order of the items, the chunk keys, the one transaction per
  item, `strict` and the ledger texts are unchanged. `MigrationPreconditions` reads `GetTable`. A resumed format 1 run still marks a
  refused Customer column or a lookup without its relationship a second time (#520, listed in
  [Known issues](../../known-issues.md)). The move keeps that behaviour as it was.
- **The failure texts** (S.2h2b2, Decision 6). A delta item that cannot be built is still a warning `schema-item-failed` whose text
  ends with the exception's message, and that message still names the type names it named before. The model reader would name
  model types, so the converter maps the text of a `JsonException` with a table of type texts, written as our own string literals.
  `SdkTypeTextTablesTests` keeps that table equal to the Web API's. The converter checks the kind of a relationship, and the
  applier the kind of a lookup, and each throws the `InvalidCastException` with the same text.
- **The two kinds of organization** (S.2h2b2, Decision 7). The migration branches on the SDK mode only in
  `SdkFreeMigrationCheck`, and each of its members does nothing in an organization on the Microsoft SDK. In an organization on the
  xrmverse SDK it does three things:
  - **The format.** A run of a package of format 1 or 2 is refused at the start with 400 `0x80090900` (FeatureNotAvailable):
    "A migration package of format {version} cannot be imported into an organization that uses the xrmverse SDK: export the
    environment again with this xrmd, which writes format 3. See …". This covers a real or dry run, by package id or server path,
    from the Admin API, the CLI or MCP. Nothing is queued and no run or lock is taken. A package of any format can still be
    uploaded. The diff solution route keeps its own refusal of formats 1 and 2 in every organization.
  - **The content.** The `pluginassembly`, `pluginpackage` and `plugintype` records of the package, and the plug-in assemblies,
    types and step types of each diff solution built, are named in one refusal: "The migration would bring Microsoft SDK plug-in
    assemblies or custom workflow activities, which an organization that uses the xrmverse SDK does not run: {names}. See …". It
    lists at most 20 names, then "and N more". A package of this xrmd holds none, and the builder adds none. The solution import of
    a diff solution keeps its own plug-in check.
  - **The job.** A real run checks its package again, format and content, before its first phase, resumed runs included: a
    server-path file can be replaced between a start and a resume. A refusal there is an error issue `sdk-content` (phase 2) with
    the same text, and it fails the run before any row is written.

  The MCP tool answers with a tool error carrying the same text.
- **The refusal test that changed** (S.2h2b2, Decision 9). `SdkFreeRefusalTests` asserted that every migration was refused, so the
  user decision changed it. It now has `Migration_of_a_package_of_format_1_or_2_is_refused_and_writes_nothing` (no run, no lock, no
  row). The text assertions of `SdkModeTests` follow the new messages. `SdkFreeMigrationTests` runs both kinds of organization:
  - a format 3 package through upload, dry run, plan, diff solution, solution import, run, report and activation, with the same
    result in both kinds;
  - the refusals of formats 1 and 2 and of plug-in records, which write nothing;
  - the diff solution check;
  - a server-path package replaced before a resume;
  - the formats and plug-in records an organization on the Microsoft SDK accepts.
- **What the lift means** (S.2h2b2, Decision 11). The process of an organization on the xrmverse SDK still does not start
  (`sdk-free-baseline.json`: `host-start`), and other modules still use the Microsoft SDK inside. The lift makes the migration's
  own code and answers ready for that organization, as the earlier S.2 refusals of plug-ins were made before the process could
  start. The tests of the xrmverse SDK run in process, on the `Sdk:Mode none` host, as every test of such an organization does
  today.
- **The twin pins** (S.2h2b2, Decision 12). `MigrationSchemaTwinTests` wrote `tests/fixtures/migration-schema-twin/` on the code
  before the move. It reads the same after every step of it, on SQL Server and on PostgreSQL:
  - `source-metadata.txt`: the converter's answer, with its model CLR type or its exception, for every column type, `@odata.type`
    given, short or left out, nested labels and server-owned properties at depth, a mapped table's column, both relationship
    kinds and option labels;
  - `diff-solutions.txt`: new tables, shells, global and local choices gaining values, status reasons, a renamed N:N, archive
    tables with each lookup kind, and each refusal text of the builder;
  - `archive-schema.txt`: the archive tables of a format 2 package for every source column type, with the publisher, solution,
    form, view and ledger rows, a resume and a rollback;
  - `delta.txt`: each delta item kind, mapped tables, items that exist, each failure text, a resume and `strict`.

  `Schema_names_no_sdk_type` checks by reflection and in the source that the moved types name no Microsoft SDK type, and that no
  file under `src/Xrmd.Admin/Migration` uses an SDK namespace.
- **The counter and the cost** (S.2h2b2, Decision 10). `Xrmd.Admin` goes from 3 to 2: `SchemaDeltaApplier.cs` leaves, and
  `SchemaApplier.cs` (S.2h3) and `HealthReport.cs` (S.2i) stay. Every other project is unchanged. The SDK members that were
  candidates for removal (the SDK `MetadataOperations.ExecuteAsync(OrganizationRequest, …)`, `CoreSdkBoundary.ExecuteCoreAsync`,
  `SdkMetadataBridge.ToModel`, `MetadataSerializer.Clone`, the SDK views `GetEntity`, `GetRelationship` and `GetOptionSet`) keep
  other callers and stay until S.2i. `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged. Each delta item,
  archive request and diff solution component is now built once as a model object, where before it was built as an SDK object
  and converted. Each metadata read uses the model instance instead of its cached SDK view. The budget was the CI integration
  shards within 10% of the S.2h2b1 pull request run (#516), sum and slowest shard.

S.2h2b2 is the second and last part of S.2h2b, so S.2h2b and S.2h2 are done. S.2h3a, `Xrmd.Schema`, the schema apply and the
CLI's table commands on the model, is done (see [the section](#xrmdschema-the-schema-apply-and-the-clis-table-commands-on-the-model-s2h3a));
S.2h3b, the CLI's `data` and `dev` commands, is next.

### `Xrmd.Schema`, the schema apply and the CLI's table commands on the model (S.2h3a)

S.2h3a is the first of the two parts of S.2h3. It moves `Xrmd.Schema` (the column types of the schema YAML, the Web API bodies of
the `xrmd table` commands, the schema exporter, the schema diff and its plan), the server's schema apply (`SchemaApplier`, behind
`GET /admin/schema`, `POST /admin/schema/apply` and the MCP tool `apply_schema`) and the column type read of `xrmd table describe`
onto xrmverse's own model types. Every plan, rejection, extra, exported YAML, Web API body, Admin API and MCP answer and CLI output is
what it was. `Xrmd.Schema` names no Microsoft SDK type, and `xrmd table` and `xrmd apply` run with no Microsoft SDK on the operator's
machine. Pull request #521.

- **The scope and the split** (S.2h3a, Decision 1). Measured with the rules of `SdkUsageTests`, `Xrmd.Schema` had five counted
  files (`SchemaColumnTypes.cs`, `SchemaWebApiBodies.cs`, `SchemaExporter.cs`, `SchemaDiff.cs`, `SchemaPlan.cs`), and its two
  callers were `SchemaApplier.cs` in `Xrmd.Admin` and the uncounted `TableCommands.cs` of the CLI. S.2h3 is split in two parts that
  share no code: S.2h3a (this part) is `Xrmd.Schema` with those two callers; S.2h3b is the CLI's `data` and `dev` commands
  (`DataTable.cs`, `DataCommands.cs`, `DevCommands.cs`), which read the Web API metadata with their own `DataTable` and never call
  `Xrmd.Schema`.
- **The column types** (S.2h3a, Decision 2). `SchemaColumnTypes` builds and reads model definitions: `ToDefinition(SchemaColumn)`
  gives a `ColumnDefinition` (`TextColumn`, `MemoColumn`, `IntegerColumn`, `DecimalColumn`, `MoneyColumn`, `BooleanColumn` with a
  `BooleanChoiceSet` of "Yes" = 1 and "No" = 0, `DateTimeColumn`, `ChoiceColumn` and `MultiChoiceColumn` with a global or local
  `ChoiceSet`, `LookupColumn`, `FileColumn`, `ImageColumn`), `ToPrimaryDefinition` and `ToDefinition(SchemaPrimaryName)` give the
  primary `TextColumn`, and `TypeNameOf`, `ToColumn`, `IsGenerated` and `Options` read them. The computed columns go through the
  model members of `ComputedColumnRules`, `RollupColumns` and `FormulaColumnRules`, and a label is a `LabelSet` of one text in
  1033. `Validate`, the type lists and every text are unchanged. The SDK members were removed once their last caller had moved.
- **The Web API bodies** (S.2h3a, Decision 3). `SchemaWebApiBodies` keeps its signatures (`JsonObject` in and out) and writes the
  model definitions with `MetadataJson`: the table's `@odata.type` still comes first, `IsPrimaryName` is still set on the primary
  column, the relationships are `OneToManyRelationship` and `ManyToManyRelationship`, a choice is a global `ChoiceSet`. Every body
  is byte-identical and every exception text unchanged. A choice option's external value is left out of the body when it is empty,
  as before.
- **`xrmd table describe` and the CLI without the SDK** (S.2h3a, Decision 4). `TableCommands.ColumnType` reads each attribute with
  `MetadataJson.DeserializeColumn` and names it with `SchemaColumnTypes.TypeNameOf`; an attribute the model cannot read (the state
  and status options among them) still prints the server's `AttributeType`. The other table commands already sent only
  `SchemaWebApiBodies`' JSON, and `apply` only reads the YAML and posts it. So `table` (every subcommand) and `apply` load no
  Microsoft SDK assembly, while `data` and `dev` still print the missing-SDK message (exit 1) until S.2h3b. This is the one answer
  that changes: `CliWithoutSdkTests.Table_commands_run_without_sdk` runs the published single-file CLI with no SDK folder and checks
  that the table commands and `apply` work and send the bodies they send with the SDK installed;
  `Data_export_without_sdk_prints_the_missing_message` keeps the data half (see
  [Microsoft SDK](../administrator/microsoft-sdk.md#the-cli)).
- **The exporter, the plan and the apply** (S.2h3a, Decisions 5–7). `SchemaExporter.Export` takes the model tables and choice sets
  (`TableDefinition`, `ChoiceSetBase`) with the same filters, orders and texts, and `ElasticTables.IsElastic` takes a
  `TableDefinition`. `SchemaDiff.Compute` takes the same model lists and gives a `SchemaPlan` whose `Changes` are model requests
  (`CreateOptionSet`, `UpdateOptionSet`, `InsertOptionValue`, `CreateEntity`, `UpdateEntity`, `CreateAttribute`, `UpdateAttribute`,
  `CreateOneToMany`, `CreateCustomerRelationships`, `CreateManyToMany`), each the request the SDK door made of the old SDK request:
  the same parameters in the same order, the model definitions, `LabelSet` labels and scalars of the same CLR type, then
  `SolutionUniqueName` when the document names a solution. The order of the changes, the extras and the rejections are unchanged.
  `SchemaApplier` reads the published metadata through `MetadataReads.Execute` and takes the model results as they are, runs each
  change through the model door of `MetadataOperations` in one transaction, with the same refusal mapping, first-refusal stop,
  commit and rollback, and `Describe` gives the same lines from the model request. The publisher prefix check, the migration lock,
  every fault, `SchemaEndpoints` and the MCP tools are unchanged.
- **The texts that name a type** (S.2h3a, Decision 8). The texts that printed an SDK type's name (the exporter's "Global option set
  '…' is a …" and "Column '…' is a … column", the diff's "Choice '…' is a … in the org, not a choice" and "Column '…' is a …
  column", and a `Describe` line of a column `TypeNameOf` cannot name) print the `[WireType]` name of the model type, through
  `SchemaColumnTypes.WireTypeName`. For every metadata type the wire name is the type name the Web API gives, so each text is the
  one it was; enum values print their member names (`TableOwnership`, `ColumnTypeCode`), which are the same.
- **The tests that convert at the call** (S.2h3a, Decision 9). The tests of `Xrmd.Schema` keep their SDK org states and every
  assertion and convert at the call through the test helper `SchemaSdkTwins` (`Tables`, `ChoiceSets`, `ToSdk`, `Plan`):
  `InMemoryOrg` keeps its SDK lists and its SDK `Apply` and gains the model views `Tables` and `ChoiceSets`.
  `CalculatedSolutionImportTests` plans on the store's model reads. Only call sites changed.
- **Both kinds of organization and solutions** (S.2h3a, Decision 10). Nothing here branches on the SDK mode: the schema apply, the
  export and the table commands are the same in an organization on the Microsoft SDK and in one on the xrmverse SDK. The in-process
  host of an organization on the xrmverse SDK still cannot start (`sdk-free-baseline.json`: `host-start`), so the pins run on the
  Microsoft SDK, and the CLI side is proved by the published CLI with no SDK folder. This part adds no way to create a table, column,
  relationship or choice: the schema apply and `xrmd table` are existing features, moved unchanged, and they still put what they
  create into the solution the document or `--solution` names. Nothing here exists to keep a solution importable into Dataverse, and
  no divergence was found.
- **The twin pins** (S.2h3a, Decision 12). `SchemaTwinTests` wrote `tests/fixtures/schema-twin/` on the code before the move. It
  reads the same after every step of it, on SQL Server and on PostgreSQL:
  - `column-types.txt`: the definition of every column type with each parameter, the primary name, and `TypeNameOf`, `ToColumn` and
    `IsGenerated` of every column the organization publishes, with each `Validate` text;
  - `bodies.txt`: every Web API body of `SchemaWebApiBodies` for those columns and every table shape, a lookup, a customer, an N:N,
    a choice and a primary image, with each exception text;
  - `plans.txt`: the plan of a corpus of schema documents against an empty organization, a full one and synthetic states, each
    change as a model request with its `Describe` line, the extras and every rejection kind;
  - `exports.txt`: the exported YAML of those states for two prefixes and each refusal text;
  - `apply.txt`: the Admin API answers of a dry run, an apply and a second apply, the created components and their solution
    components, a run the core refuses half-way and leaves nothing of, the prefix refusal and the YAML error;
  - `table-describe.txt`: what `xrmd table describe` prints for every attribute of the organization and for three tables.

  `Schema_names_no_sdk_type` checks by reflection and in the IL that `Xrmd.Schema` names no Microsoft SDK type; the source check is the
  SDK usage counter (`SdkUsageTests`).
- **The counter and the cost** (S.2h3a, Decision 11). `Xrmd.Schema` goes from 5 to 0 and leaves the baseline, and `Xrmd.Admin` from
  2 to 1 (`HealthReport.cs` stays for S.2i). `Xrmd.Cli` stays at 3 until S.2h3b; every other project is unchanged.
  `CurrencySchema.IsPairAttribute(EntityMetadata, AttributeMetadata)`, left without a caller, was removed; the other SDK members on
  these paths keep a caller and stay until S.2i, as does the Dataverse client package reference of `Xrmd.Schema.csproj`.
  The compiled `Xrmd.Schema` assembly no longer references a Microsoft SDK assembly, so it leaves `sdk-free-assemblies.json`;
  `sdk-free-baseline.json` is unchanged. Each definition and request is now built once as a model
  object, where before it was built as an SDK object and converted, and each read uses the model instances. The budget was the CI
  integration shards within 10% of the S.2h2b2 pull request run (#519), sum and slowest shard.

S.2h3a is the first part of S.2h3; S.2h3b, the CLI's `data` and `dev` commands, is done (see [the section](#the-clis-data-and-dev-commands-on-the-model-s2h3b)), so S.2h3 and S.2h are done.

### The CLI's `data` and `dev` commands on the model (S.2h3b)

S.2h3b is the second and last part of S.2h3. It moves the CLI's table reader `DataTable` and the commands built on it,
`xrmd data export`, `xrmd data import` (with its `RowMapper`) and `xrmd dev seed` (its `Seeder`), onto xrmverse's own model types.
Every request (order, path, query, `Prefer` header, body), exported file, output line and exit code is what it was. `Xrmd.Cli` names no
Microsoft SDK type and `xrmd.dll` references no Microsoft SDK assembly, so no CLI command needs the Microsoft SDK on the operator's
machine.

- **The scope** (S.2h3b, Decision 1). Measured with the rules of `SdkUsageTests`, the three counted files of `Xrmd.Cli` were the
  whole SDK use of the CLI: `Commands/DataTable.cs`, `Commands/DataCommands.cs` (`data export` and `RowMapper`) and
  `Commands/DevCommands.cs` (`Seeder`). `data query` reads no metadata type and is unchanged. `plugin register` and its
  `AssemblyInspector` name SDK assemblies in string literals only, which the counter does not count and which stay. The three files
  share `DataTable`'s signatures, so they moved in one commit.
- **`DataTable` and what `Parse` reads** (S.2h3b, Decisions 2 and 3). `Columns` holds `ColumnDefinition`s, and `Find`, `IsWritable`,
  `IsDataType` and the two `Navigation` overloads take the model types (`LookupColumn` for a lookup). Each SDK type test became the
  model type with the same `[WireType]` name (`TextColumn`, `MemoColumn`, `IntegerColumn`, `BigIntColumn`, `DecimalColumn`,
  `DoubleColumn`, `MoneyColumn`, `BooleanColumn`, `DateTimeColumn`, `ChoiceColumn`, `MultiChoiceColumn`, `StateColumn`,
  `StatusColumn`, `LookupColumn`, `UniqueIdentifierColumn`, `ChoiceColumnBase`), `AttributeTypeCode` became `ColumnTypeCode` (the
  same member names for the same numbers), and the party list test is the model `ActivitySchema.IsPartyList`. `Parse` reads each Web
  API attribute with `MetadataJson.DeserializeColumn`; it keeps the move of `@odata.type` to the front (the model reader takes it
  anywhere) and its catch filter. The two readers read the same attributes with the same properties: an attribute the model cannot
  read is still left out of `Columns` and, when it can be set on create, named in `Unsupported` with the server's `AttributeType`.
  Neither reads a state or status column as the server describes it, so these keep their skip lines and import refusal (see
  [Known issues](../../known-issues.md#known-issues)).
- **Export, import and seed** (S.2h3b, Decisions 4 and 5). Only the type tests and property reads changed. The export keeps its
  column filter, order, `$select` (`_x_value` for a lookup), `Prefer` header, cells and CSV and JSON writers. `RowMapper` keeps its
  checks and texts in the same order, its binds and `Convert` with the same cases; its last text still names the column's type with
  the member name of `ColumnTypeCode`, which is the name it printed before. `Seeder` keeps its column filter (the primary id, columns
  not writable, owners, states and statuses), every request in the same order, the "no options" skip line and every generator, which
  read the model properties of the same names and CLR types; the random values are drawn in the same order, so `--seed n` gives the
  same bodies. `RowWriter`, the readers and the query commands are unchanged.
- **The CLI without the SDK** (S.2h3b, Decision 6). No CLI command loads a Microsoft SDK assembly any more:
  `CliWithoutSdkTests.Cli_references_no_sdk_assembly` reads the reference list of `xrmd.dll` and finds none, and
  `Data_commands_run_without_sdk` runs the published single-file CLI with no SDK folder and checks that `data query`, `data export`,
  `data import` and `dev seed` work and send the requests they send with the SDK installed. These replace the two tests that
  expected the missing-SDK message from `data import` and `data export`: the one answer that changes. What stays for the
  organizations on the Microsoft SDK: `xrmd sdk install` installs the SDK, `xrmd sdk status` reports it (or reports it missing),
  `plugin register` reads plug-ins built on it with the SDK folder's `Microsoft.Xrm.Sdk` when there is one, and the server commands
  check the SDK folder for the organizations they start. `CliApp` keeps setting the SDK folder and its missing-SDK guard until S.2i
  (see [Microsoft SDK](../administrator/microsoft-sdk.md#the-cli)).
- **The tests that convert at the call** (S.2h3b, Decision 7). `DataTableExitCodeTests` checks for a `LookupColumn` where it checked
  for the SDK lookup type; every value assertion is unchanged. No other test named an SDK type at these calls.
- **Both kinds of organization** (S.2h3b, Decision 8). `data` and `dev seed` are Web API clients: they send the same requests to an
  organization on the Microsoft SDK and to one on the xrmverse SDK, and nothing here branches on the SDK mode. The in-process host of
  an organization on the xrmverse SDK still cannot start, so the integration pin runs on the Microsoft SDK, and the CLI side is proved
  by the published CLI with no SDK folder. A Dataverse export file or record the CLI cannot honour still fails explicitly with the same
  texts. Nothing here exists to keep anything importable into Dataverse. The move changes no behaviour; state and status columns, which
  these commands do not support today, are a [known issue](../../known-issues.md).
- **The twin pins** (S.2h3b, Decision 10). Two pins in `tests/fixtures/cli-data-twin/` were written on the code before the move and
  read the same after it, on SQL Server and on PostgreSQL:
  - `data-columns.txt` (`CliDataTwinTests.Data_columns_are_todays`): for every table of an organization with a table holding a column
    of every schema column type, an activity table and a relationship between them, what `DataTable.LoadAsync` reads, each
    attribute's kind and properties, `IsDataType`, `IsWritable`, each navigation of a lookup and each unsupported column with its skip
    lines;
  - `commands.txt` (`CliDataTwinTests.Data_commands_are_todays`): the exit code, output, written file and every request of
    `data export`, `data import` (valid rows and every failure), `dev seed` and `data query` against a fake Web API serving every column
    shape the code branches on.
- **The counter, the probe baselines and the cost** (S.2h3b, Decision 9). `Xrmd.Cli` goes from 3 to 0 and leaves the baseline; every
  other project is unchanged. `ActivitySchema.IsPartyList` for SDK attributes keeps test callers and stays until S.2i.
  `sdk-free-baseline.json` and `sdk-free-assemblies.json` are unchanged: the second lists the assemblies of the published host,
  which neither references nor publishes `xrmd.dll`; `Cli_references_no_sdk_assembly` is the CLI's counterpart. The commands send the
  same requests, and each attribute is read once into a model object where it was read into an SDK object. The budget was the CI
  integration shards within 10% of the S.2h3a pull request run (#521), sum and slowest shard.

S.2h3b is the second and last part of S.2h3, so S.2h3 and S.2h are done. S.2i1, metadata, query and security without the Microsoft SDK, is done (see [the section](#metadata-query-and-security-without-the-microsoft-sdk-s2i1)).

### Metadata, Query and Security without the Microsoft SDK (S.2i1)

S.2i1 is the first of four parts of S.2i, the adapters and zero. It takes the Microsoft SDK out of `Xrmd.Query` and `Xrmd.Security`
and out of everything in `Xrmd.Metadata` but the converters, the SDK view and the few SDK members that write SDK properties, which
move to the adapters in S.2i3. Every SDK twin with test callers only moved to the tests, the twins with one product caller moved into
that caller's own SDK file, and the product files that still reached the SDK through xrmverse's own wrappers (the field security, the
query compiler's SDK views, the metadata store's type-name texts) now read the model. Every answer, text, SQL text, parameter and
stored byte is what it was.

- **The four parts of S.2i** (S.2i1, overview). S.2i1 (this part) is Metadata, Query and Security: test-only twins to the tests,
  single-caller twins into their caller's SDK file, the hidden uses on the model, and a second counter for wrapper use. S.2i2 is Core,
  Solution, Admin and Host (split in S.2i2a and S.2i2b): their test-only twins to the tests, the bridges of `CoreSdkBridges`, the host's UI endpoints on the model
  door, `HealthReport` without SDK types, and their hidden uses. S.2i3 is `Xrmd.Sdk.Adapters`: the seams in `Xrmd.Pipeline`,
  `Xrmd.Core` and `Xrmd.Workflows`, then the converters, the SDK plug-in adapter, `OrganizationService.Sdk`, the custom activity host
  and the host's SDK bootstrap move in, and the host loads the adapters only in organizations on the Microsoft SDK. S.2i4 is zero:
  every step of the SDK-free probe runs in an organization on the xrmverse SDK, `sdk-free-baseline.json` is deleted and `--sdk-free`
  is no longer experimental.
- **The scope** (S.2i1, Decision 1). Measured with the rules of `SdkUsageTests`, the three projects had 34 counted files (Metadata 22,
  Query 9, Security 3). A trial build that marked every member of those files obsolete (not committed) listed every caller: almost all
  were tests, and 20 product call sites outside the files (15 Metadata, 4 Query, 1 Security). Five uncounted product files reached the
  SDK through xrmverse's wrappers: `MetadataStore.cs` and `OptionSetStore.cs` (a model object converted to an SDK object for its type
  name in a refusal text), `RelationshipStore.cs` (an unused `using`), `FieldSecurity.cs` (the SDK view on every field security read)
  and `SecurityGuard.Sdk.cs` (one caller).
- **What stays and why** (S.2i1, Decisions 2 and 3). The model ↔ SDK converters and the SDK view (`MetadataSerializer.cs`,
  `SdkMetadataBridge.cs`, `Sdk/SdkTwin.cs`, `Sdk/SdkViewCache.cs`, `Sdk/SdkMetadataView.cs`) stay in `Xrmd.Metadata` until S.2i3: the
  SDK halves of Core, Pipeline, Solution, Host and Admin call them, and so do more than 170 test files. Four twin files stay with them
  because their bodies write SDK properties through the converters' internal setters (`SdkEntityMetadataExtensions.cs` with
  `SetAttributes` and `SetRelationships`, `SdkComputed.cs` with the formula and mask members, `SdkFieldSecurability.cs` with `Apply`,
  `SdkServerOwnedProperties.cs`): a test copy would need reflection or a new `InternalsVisibleTo`, so they move to the adapters
  unchanged in S.2i3. In `Xrmd.Query` the SDK query edge stays: `QueryExpressionReader.Read(QueryExpression)`,
  `Read(QueryByAttribute)` and `SdkNestingGuard` read the queries of callers on the Microsoft SDK (plug-ins' queries reach them
  through `CoreOperations.ReadQuery`), the guard throws the reader's internal refusals, and their tests are in `Xrmd.Query.Tests`;
  S.2i3 moves the file whole.
- **The moved members and the conversions** (S.2i1, Decision 4). A twin with one product caller went into that caller's own counted
  SDK file, so no count rose and no file was added: `CustomApiTypes.SdkType` became a private `SdkTypeOf` in
  `CustomApiValidator.cs` (it calls the model `CustomApiTypes.ModelType` first, so an out-of-range type throws the same
  `ArgumentOutOfRangeException`); the SDK record team mark (`MarkChecked(OrganizationRequest, …)`, `CopyMark` and its table) moved to
  `CoreSdkBoundary.cs`; the guard's SDK overload `AuthorizeAsync(Request, SdkMirror, …)` became a private method of
  `PipelineExecutor.Sdk.cs`, body unchanged. The other product callers convert at the call with what they hold: with the table's
  logical name they read `GetTable` and call the model member (`SystemAttributes.PrimaryIdName(TableDefinition)` in
  `CoreOperations.cs`, `ElasticTables.IsElastic(TableDefinition)` in `OrganizationService.Sdk.cs` and `PipelineExecutor.Sdk.cs`); with
  only an SDK object they call the model member on `SdkMetadataView.ToModel` of it, the same lookup the twin made
  (`ElasticTables.DemandValidEntity`, `AuditDefaults.ForAttribute` in `MetadataRequestRules.Sdk.cs`, `PrimaryIdName` in
  `MergeStages.Sdk.cs`, the elastic test of a bulk table).
- **The test copies** (S.2i1, Decision 5). Each removed twin has a copy under `tests/Shared/SdkTwins/{Query,Security,Metadata}/`, with
  the product file's name, linked only into the test projects that call it. A static twin `X.M` is `SdkX.M` in `X`'s namespace; an
  instance or extension twin is an extension method (`x.Attribute` became `x.SdkAttribute(store)`, `c.Root` became `c.SdkRoot()`); the
  SDK constructor of `AccessTeamRules.RecordTeamTarget` is a factory; standalone classes (`SdkQueryEnums`, `SdkConditionValues`,
  `SdkSecurityTypes`, `SdkHierarchyReach`) keep their names. Bodies are the product bodies on the public converters
  (`SdkMetadataView.ToModel`, `SdkMetadataBridge.ToSdk`); the SDK value conversion of the `ValueCoercer` copy goes through the same
  record converter the SDK mirror uses. Each area landed in two commits: the copies and the switched call sites while the product
  twins still existed (green, so each copy answers as its twin), then the product twins removed. No assertion changed and no test was
  removed: a test whose subject was a removed twin (`QueryMetadataTests`, `SdkConditionValuesTests`, `QueryEnumParityTests`,
  `SecurityTypeParityTests`) tests its copy. `FormulaSqlSizeTests` writes its formulas into its own `TestMetadata` instance instead of
  the shared one.
- **The hidden uses on the model** (S.2i1, Decision 6). The refusal texts of `MetadataStore.UpdateAttributeAsync` and
  `OptionSetStore.AsPicklistOptionSet` name the type by the `[WireType]` name of the model object's type (`MetadataTypeNames.WireName`,
  new in `src/Xrmd.Metadata/MetadataTypeNames.cs`), which is the name its SDK twin printed. `FieldSecurity` reads `GetTable` and the
  model `IsSecured`, `LogicalName` and `Attributes`, with `FieldSecurability.MainColumnOf(TableDefinition, ColumnDefinition)`.
  `SqlQueryCompiler` no longer builds an SDK view of every column it compiles (`ResultColumn.Attribute`, `CompiledQuery.Root` and the
  view table are gone; no product code read them), so a compilation no longer converts the tables it touches to SDK metadata.
  `ConditionValues.Unwrap` lost its SDK arm: every SDK query reaches the model through the mirror, which converts `Money`,
  `OptionSetValue`, `EntityReference` and their collections and arrays first. `RelationshipStore.cs` lost its unused `using`.
- **The wrapper counter** (S.2i1, Decision 7). `SdkWrapperUseTests` lists every tracked `src/**/*.cs` file that does not count in
  `SdkUsageTests` but names, outside comments and string literals, one of xrmverse's SDK wrappers (`SdkMirror`, `SdkTwin`,
  `SdkViewCache`, `SdkMetadataView`, `SdkMetadataBridge`, `MetadataSerializer`, `SdkRecords`, `SdkQueries`, `SdkRemoteContext`,
  `SdkMessages`, `MetadataTwins`) or has a `using` of one of the `Sdk` namespaces. The list must equal
  `tests/fixtures/sdk-wrapper-baseline.json`: a new file fails ("… uses an SDK wrapper and is not in the baseline"), and a listed file
  that no longer matches fails ("… lower the baseline"). It started at 35 files and ends at 28: `ConditionCompiler.cs` and `ConditionValues.cs`
  (which used the emptied `Xrmd.Query.Sdk`), `FieldSecurity.cs`, `SecurityGuard.Sdk.cs`, `MetadataStore.cs`, `OptionSetStore.cs` and
  `RelationshipStore.cs` left it. S.2i2 and S.2i3 empty it; S.2i4 deletes it.
- **Both kinds of organization** (S.2i1, Decision 8). Nothing here branches on the SDK mode. An organization on the Microsoft SDK keeps
  every SDK path (plug-ins' queries through the reader edge, the custom API type check of a plug-in's outputs, the SDK request's
  crossing of the pipeline, the record team mark of an SDK caller) with the same answers. An organization on the xrmverse SDK no longer
  loads SDK types on three paths it reached until now: every field security read, every query compilation and two refusal texts of
  the metadata store. It still does not start (`host-start` stays in `sdk-free-baseline.json`). Nothing here exists to keep anything
  importable into Dataverse. One refusal text a pin shows is a [known issue](../../known-issues.md#known-issues): a query condition
  holding an `OptionSetValueCollection` on a column it does not fit names the model type `ChoiceValues`, unchanged by this part.
- **The twin pins** (S.2i1, Decision 10). Four pins in `tests/fixtures/metadata-query-security-twin/` were written on the code before
  the ports and read the same after them, on SQL Server and on PostgreSQL:
  - `type-texts.txt` (`MetadataQuerySecurityTwinTests.Type_texts_are_todays`): for every concrete column type of the model, the
    outcome of `UpdateAttributeAsync` changing a column of that type to a text column, a text column to that type, and the column to
    its own type; for every concrete choice-set type, the outcome of creating and updating a global choice of that kind;
  - `field-security.txt` (`Field_security_is_todays`): `IsSecured`, `ForAsync` and `SharesAsync` for a table with a secured column of
    every securable type, two profiles, their users and the administrator, `account` and a table that does not exist;
  - `sdk-condition-values.txt` (`Sdk_condition_values_are_todays`, in `Xrmd.Query.Tests`): the SQL text and parameters, or the
    refusal, of a `QueryExpression` and a `QueryByAttribute` whose condition holds each SDK value, a collection of them and each
    primitive, with `Equal`, `In`, `Between` and `NotNull`;
  - `custom-api-types.txt` (`Custom_api_types_are_todays`, in `Xrmd.Pipeline.Tests`): `CustomApiValidator.Describe`, `Fits` and
    `Complete` for every custom API type with a sample of every SDK and model value type.
- **The counters, the probe lists and the cost** (S.2i1, Decision 9). Measured with the rules of `SdkUsageTests`: `Xrmd.Query` goes
  from 9 to 1 (`QueryExpressionReader.cs`), `Xrmd.Security` from 3 to 0 and leaves the baseline, `Xrmd.Metadata` from 22 to 9 (the
  five converter and SDK view files and the four files that move with them); every other project is unchanged (Abstractions 6,
  Admin 1, Core 12, Host 4, Pipeline 18, Solution 4, Workflows 3). `Xrmd.Security` references no Microsoft SDK assembly any more and
  leaves `sdk-free-assemblies.json`; `Xrmd.Query` and `Xrmd.Metadata` stay in it. `sdk-free-baseline.json` is unchanged. A compilation
  no longer converts tables to SDK views and field security no longer reads the SDK view, so both do less work; the moved members run
  the same code. The budget was the CI integration shards within 10% of the S.2h3b pull request run (#522), sum and slowest shard.

S.2i1 is the first part of S.2i; S.2i2, Core, Solution, Admin and Host without the SDK test-only twins and hidden uses, split in
S.2i2a and S.2i2b, is next.

### Solution, Admin and Host without the Microsoft SDK (S.2i2a)

S.2i2a is the first of the two parts of S.2i2. It takes the Microsoft SDK out of `Xrmd.Admin`, out of the host's UI endpoints and out
of `Xrmd.Solution` but for one file, which moves to the adapters in S.2i3. The Git change sink and the action messages, which still
reached the SDK through xrmverse's own wrappers, now read the model. Every answer, header, byte and text is what it was.

- **The split of S.2i2** (S.2i2a, Decision 1). Measured with the rules of `SdkUsageTests`, the tree had 58 counted files (Abstractions
  6, Admin 1, Core 12, Host 4, Metadata 9, Pipeline 18, Query 1, Solution 4, Workflows 3). S.2i2a takes the files of Host, Admin and
  Solution and two hidden uses of the wrapper baseline. S.2i2b takes Core (12 files: the `CoreOperations`, `EntityValidator`,
  `QueryExecutorSdk`, access, time zone, autonumber and metadata twins and `CoreSdkBridges.JobQueryData`) and the Pipeline twins
  without product callers. S.2i2a changes the organization service's SDK edge only at its solution call sites.
- **The UI endpoints on the model door** (S.2i2a, Decision 2). `WebResourceEndpoints`, `RibbonEndpoints` and
  `CustomControlFileEndpoints` run each query as a `RecordQuery` through `OrganizationService.RetrieveRecordsAsync`, read a web
  resource's content with a model `Retrieve` request, and read their values with `Record.GetValue<T>`. `RibbonEndpoints` reads the
  table with `GetTable`, not the SDK view. The status codes, headers, ETags and bytes are the same. A step registered on
  `RetrieveMultiple` or `Retrieve` of these tables sees the same typed request as before. `Xrmd.Host` keeps one counted file,
  `XrmdHost.cs`, which registers `IOrganizationService` for the SDK plug-in and activity services until S.2i3 (since S.2i3c1 the SDK
  adapters register it, and `Xrmd.Host` has no counted file).
- **The health report** (S.2i2a, Decision 3). `HealthReport` loads the SDK assembly by name
  (`AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName("Microsoft.Xrm.Sdk"))`, the call the host's SDK bootstrap
  makes), not through an SDK type. It resolves the same assembly as before, and it still reads the assembly only in mode `standard`.
  The `sdk` check of the doctor report and `sdkVersion` of `GET /admin/health` are unchanged.
- **The solution requests and the Solution twins** (S.2i2a, Decision 4). The organization service's SDK edge reads an
  `ImportSolution`, `ImportSolutionAsync`, `StageAndUpgrade` or `StageAndUpgradeAsync` request in with the SDK mirror, both as a
  message and inside `ExecuteAsync`, and calls the model reader `SolutionImporter.ReadRequest(Request)`. For `ExportSolution` it first
  runs the model reader `SolutionExporter.ReadRequest(Request)` on the options as sent, so that an option of the wrong type is refused
  with a text that names the type the client sent. Then it reads the request in with the mirror and calls the model
  `ExportAsync(Caller, Request, CancellationToken)`. `Sdk/SolutionRequests.Sdk.cs`, `Sdk/ExportedSettings.Sdk.cs` and
  `Sdk/ManagedProperties.Sdk.cs` are gone from the product. `Sdk/MetadataRequestRules.Sdk.cs` stays until S.2i3: its bodies read
  eleven private tables and helpers of `MetadataRequestRules.Model.cs`, and two of its test projects cannot see `Xrmd.Solution`'s
  internals. Its one call of the removed `ExportedSettings.AttributeDefaults(AttributeMetadata)` now calls the model member on the
  converted column.
- **The hidden uses on the model** (S.2i2a, Decision 5). `RelationshipTables.Of` (new, `src/Xrmd.Metadata/RelationshipTables.cs`)
  names the tables of a model relationship, or of a stored definition. A one-to-many gives its referenced and referencing table and
  a many-to-many its two tables, in that order, with null and empty names dropped and ordinal duplicates removed. The Git change sink
  and the metadata writes call it, the writes' private copy is gone, and so is `MetadataSerializer.RelationshipTables`, which had no
  caller left. `ActionMessages` checks that the custom API table exists with `GetTable`, not the SDK view.
- **The test copies** (S.2i2a, Decision 6). The removed twins have copies under `tests/Shared/SdkTwins/Solution/`, with the product
  file names, linked only into `Xrmd.Solution.Tests` and `Xrmd.Integration.Tests`: `SdkSolutionImporter.ReadRequest`,
  `SdkSolutionExporter.ReadRequest` and an extension `ExportAsync(this SolutionExporter, Caller, OrganizationRequest,
  CancellationToken)`, which do what the edge now does, and `SdkExportedSettings.Entity`, `Attribute` and `AttributeDefaults` and
  `SdkManagedProperties.Renamed`, with the product bodies. Each project landed in two commits, the copies first while the product
  twins still existed (green), then the product twins removed. No assertion changed but the two source checks of the files that stay
  under `Sdk/` and `MigrationImportTwinTests.Phases_name_no_sdk_type`, which now expects no file of the migration import to use an
  SDK namespace. No test was removed. A new test of `SolutionTransferTwinTests` checks that a managed import, its upgrade with
  `StageAndUpgrade` and its uninstall leave the definitions the store had published as they were.
- **Both kinds of organization** (S.2i2a, Decision 8). Nothing here branches on the SDK mode. An organization on the Microsoft SDK
  keeps every SDK path with the same answers: SDK clients' `ImportSolution`, `StageAndUpgrade`, `ExportSolution` and their queued
  forms, plug-in steps on the endpoints' reads, and the doctor's SDK check. An organization on the xrmverse SDK no longer loads SDK
  types on three paths it reached until now: the three UI endpoints, the Git change sink's relationship lookup and an action's
  activation. Its health report already never read the SDK. It still does not start (`host-start` stays in
  `sdk-free-baseline.json`). Nothing here exists to keep anything importable into Dataverse, and no known issue was added.
- **The twin pins** (S.2i2a, Decision 10). Four pins in `tests/fixtures/solution-admin-host-twin/` were written on the code before the
  ports and read the same after them, on SQL Server and on PostgreSQL. They are all in `SolutionAdminHostTwinTests`:
  - `ui-endpoints.txt` (`Ui_endpoints_are_todays`): the status, `Content-Type`, `Cache-Control`, `X-Content-Type-Options`, ETag and
    body of `GET /WebResources/…`, `GET /Ribbon/…` and `GET /Controls/…` for a web resource of each type (two of them with names that
    differ in case only), a custom control and a solution with kept ribbon XML. Each request is made by the administrator, by two
    other users and with no token;
  - `solution-requests.txt` (`Solution_request_readers_are_todays`): the outcome of each import, upgrade and export request through
    the SDK edge, with every parameter value of the pin and values of other types among them, and for an import the `importjob` row
    it wrote;
  - `relationship-tables.txt` (`Relationship_tables_are_todays`): `GitChangeSink.ParentTablesAsync` for every stored relationship of
    a newly seeded organization, an unknown id, and stored definitions with emptied, null, missing or repeated table names;
  - `sdk-assembly.txt` (`Sdk_assembly_is_todays`): the health report's SDK assembly and version, `sdkMode` and `sdkVersion` of
    `GET /admin/health` and the doctor's `sdk` check, in mode `standard` and in mode `none`.
- **The counters, the probe lists and the cost** (S.2i2a, Decision 9). Measured with the rules of `SdkUsageTests`: `Xrmd.Host` goes
  from 4 to 1 (`XrmdHost.cs`), `Xrmd.Admin` from 1 to 0 and leaves the baseline, and `Xrmd.Solution` from 4 to 1
  (`Sdk/MetadataRequestRules.Sdk.cs`). Every other project is unchanged (Abstractions 6, Core 12, Metadata 9, Pipeline 18, Query 1,
  Workflows 3), so the counted files go from 58 to 51. The wrapper baseline goes from 28 to 27 files: `GitChangeSink.cs` and
  `ActionMessages.cs` left it, and `HealthReport.cs` joined it. It no longer counts but keeps a `using` of `Xrmd.Abstractions.Sdk`
  for `SdkAssemblyResolver.VersionOf`, a false positive of the namespace rule like `DoctorReport.cs`. `Xrmd.Admin` references no
  Microsoft SDK assembly any more and leaves `sdk-free-assemblies.json` (9 to 8 assemblies); `Xrmd.Host` and `Xrmd.Solution` stay in
  it. `sdk-free-baseline.json` is unchanged (20 steps). The endpoints no longer build SDK entities and SDK views, and the change sink
  no longer reads a stored relationship as SDK metadata, so both do less work. The solution readers add one mirror read per request,
  and `ExportSolution` runs its option reader twice. No timing test covers these paths. The budget is the CI integration shards: sum
  at most 200:50 and slowest shard at most 38:26.

S.2i2a is the first part of S.2i2; S.2i2b, Core and the Pipeline twins without product callers, is the second (done; see [the section](#core-down-to-the-organization-services-sdk-edge-s2i2b)).

### Core down to the organization service's SDK edge (S.2i2b)

S.2i2b is the second of the two parts of S.2i2. It takes the Microsoft SDK out of `Xrmd.Core` but for the organization service's
SDK edge and two twin files whose bodies read private members of the model half, and it moves the test-only SDK members of the
core's SDK boundary in `Xrmd.Pipeline` to the tests. Every answer, stored byte and text is what it was.

- **The scope** (S.2i2b, Decision 1). Measured with the rules of `SdkUsageTests`, the tree had 51 counted files (Abstractions 6,
  Core 12, Host 1, Metadata 9, Pipeline 18, Query 1, Solution 1, Workflows 3). A trial build that marked every member of the Core
  SDK files and of `CoreSdkBoundary.cs` obsolete (not committed) named the callers of each: the organization service's SDK edge
  only, tests only, or nobody. That list decides the fate of each member below. The part is not split.
- **The edge takes what only it calls** (S.2i2b, Decision 2). `OrganizationService.Sdk.cs` reads in and writes out, itself, the
  messages it answers outside the pipeline (`RetrieveUserPrivileges`, `RetrieveAppComponents`, `InitializeFrom`,
  `RetrieveEnvironmentVariableSecretValue`, `WhoAmI`, `RetrieveFormattedImportJobResults`, `RetrieveUnpublished`,
  `RetrievePrincipalAccess` and `RetrieveSharedPrincipalsAndAccess`) and calls the public model members. Its write check (`ValidateWrite`) runs the model validation on the mirror's record, and its `UnMaskedData` check reads the
  SDK request's parameter and calls `UnmaskedData.Refuse(object?)`. `Sdk/AccessMessages.Sdk.cs` is gone, and so are the edge-only
  members of `CoreOperations.Records.Sdk.cs`, `CoreOperations.cs` and `UnmaskedData.cs`.
- **The job's query writer** (S.2i2b, Decision 3). `AsyncContextSerializer.SerializeJobQuery(Request, QueryDefinition)` writes
  the `data` of a `BulkDetectDuplicates` job: the SDK twin of the query in the request's mirror when there is one (an SDK caller),
  else the model query (a Web API caller). `BulkDetectDuplicatesJob` calls it, and `Sdk/CoreSdkBridges.cs` is gone. The bytes are
  the same.
- **What stays, and why** (S.2i2b, Decision 4). Core keeps three counted files until S.2i3: `Sdk/OrganizationService.Sdk.cs`, the
  edge; `Sdk/MetadataOperations.Sdk.cs`, whose body reads private members of the model half of `MetadataOperations`; and
  `Sdk/CoreOperations.Records.Sdk.cs`, reduced to the `CreateAsync` and `UpdateAsync` twins (tests only), whose bodies call private
  members of `CoreOperations`. A copy through the public model members would change where the caller's entity is written back, so
  none is made.
- **The Core copies** (S.2i2b, Decision 5). The Core twins with test callers have copies under `tests/Shared/SdkTwins/Core/`:
  `SdkEntityValidator`, `SdkTimeZoneMessages` and an extension `FormatFor` of `CurrencySnapshot`, linked into `Xrmd.Core.Tests`;
  an extension `ExecuteAsync` of `AutoNumberMessages`, `SdkCoreOperations.ReadQuery`, extensions `RetrieveAsync` and `DeleteAsync`
  of `CoreOperations` and `QueryExecutorSdk` (same name and members), linked into `Xrmd.Integration.Tests`. Each project landed with
  its copies first, green while the product twins existed, then the product twins went. The edge took private copies of the
  autonumber and time zone answers and of `ReadQuery(QueryBase)`, with the same texts; the two autonumber result names became
  `internal` constants that the edge and the test copy share. `CoreOperations.cs` reads the table definitions with `GetTable` and
  no longer uses the SDK view.
- **The boundary copies** (S.2i2b, Decision 6). `tests/Shared/SdkTwins/Pipeline/CoreSdkBoundary.Sdk.cs`, linked into
  `Xrmd.Integration.Tests`, holds `SdkCoreSdkBoundary` with `ExecuteCoreAsync`, `WrittenEntities`, `LockExistsAsync`, both
  `RetrieveImageAsync` and `MarkChecked`, with the product bodies, and the `SdkNestedRequest` delegate. They call the product's
  internal `CoreAsync` and `ImageAsync`. `CoreSdkBoundary` keeps the members with product callers.
- **Both kinds of organization** (S.2i2b, Decision 8). Nothing here branches on the SDK mode. An organization on the Microsoft SDK
  keeps every SDK path with the same answers: SDK clients' messages through the organization service, the plug-in and activity
  services' calls of the core, and the duplicate detection jobs of SDK callers. An organization on the xrmverse SDK reaches none of
  the moved code; `CoreOperations`, `CurrencySnapshot`, `UnmaskedData`, `AccessMessages`, `AutoNumberMessages`, `TimeZoneMessages`,
  `EntityValidator` and the query executor no longer declare members with SDK types. It still does not start (`host-start` stays in
  `sdk-free-baseline.json`). Nothing here exists to keep anything importable into Dataverse. Three behaviours the pins show,
  unchanged by this part, are [known issues](../../known-issues.md#known-issues): a `QueryByAttribute` with more values than
  attributes is answered, `UnMaskedData` in another letter case is not read, and the Web API's `BulkDetectDuplicates` takes a
  `QueryExpression` with its `EntityName` only.
- **The twin pins** (S.2i2b, Decision 10). Three pins in `tests/fixtures/core-edge-twin/` were written on the code before the
  ports and read the same after them, on SQL Server and on PostgreSQL. They are all in `CoreEdgeTwinTests`:
  - `edge-messages.txt` (`Edge_messages_are_todays`): the answer or fault of each message the edge answers outside the pipeline,
    as the administrator and, for the access reads and `RetrieveUserPrivileges`, as a second user, with known, unknown and missing
    parameters;
  - `edge-writes.txt` (`Edge_write_checks_are_todays`): the outcome of the edge's writes and reads with an unknown table, an unknown
    or calculated column, a value of the wrong type, a write by key, an elastic table, each `UnMaskedData` value and each kind of
    query, and the caller's entity after each call;
  - `job-query-data.txt` (`Job_query_data_is_todays`): the `data` of the `asyncoperation` row of a `BulkDetectDuplicates` job,
    queued through the SDK edge with each kind of query and through the Web API action.
- **The counters and the cost** (S.2i2b, Decision 9). Measured with the rules of `SdkUsageTests`: `Xrmd.Core` goes from 12 to 3;
  every other project is unchanged (Abstractions 6, Host 1, Metadata 9, Pipeline 18, Query 1, Solution 1, Workflows 3), so the
  counted files go from 51 to 42. The wrapper baseline stays at 27 files: every freed file dropped its wrapper `using` too.
  `sdk-free-assemblies.json` (8 assemblies; Core and Pipeline keep their SDK references) and `sdk-free-baseline.json` (20 steps)
  are unchanged. The edge's write check no longer builds a table's SDK view that it never read, so it does less work; every other
  moved body runs the same code. No timing test covers these paths. The budget is the CI integration shards: sum at most 209:20
  and slowest shard at most 40:33.

S.2i2b is the second part of S.2i2, so S.2i2 is done; S.2i3, `Xrmd.Sdk.Adapters`, is next: see [the section](#the-sdk-halves-become-classes-of-their-own-s2i3a).

### The SDK halves become classes of their own (S.2i3a)

S.2i3a is the first of the three parts of S.2i3. The SDK halves that model types shared through `partial` become classes of their
own, and the model paths that still named an SDK class only for a constant, a fault or a loader call reach the model or an
interface. Nothing moves to another project. Every answer, stored byte and text is what it was.

- **The scope and the split of S.2i3** (S.2i3a, Decision 1). Two trial builds, not committed, measured what a move into
  `Xrmd.Sdk.Adapters` needs. In the first, every member of the 42 counted files was marked obsolete. 18 product files outside them
  reached one of those members. In the second, the files were copied into a trial adapters project, and the build stopped at
  declarations: 15 types were `partial` between a counted file and an uncounted one, and a partial type cannot span two
  assemblies. The main finding is that `Pipeline/Sdk/PipelineExecutor.Sdk.cs` is not only the SDK plug-in adapter. It holds the
  pipeline's own engine (the run, the stages, the images, the response), and that engine works on the SDK request for every
  message, the model entry included. Moving `Pipeline/Sdk` whole would leave an organization on the xrmverse SDK without a
  pipeline. So S.2i3 is split in three parts:
  - S.2i3a, this part: the halves that can be separated now, and the model paths that named an SDK class;
  - S.2i3b: the engine runs on the model request, and the pipeline's and the organization service's SDK entries cross in and out
    at their edge;
  - S.2i3c: the `Xrmd.Sdk.Adapters` project, with the counted files moved into it, loaded only in organizations on the Microsoft
    SDK.
- **The halves** (S.2i3a, Decision 2). Thirteen of the fifteen halves are now classes of their own, in the same file and
  namespace, named `<Type>Sdk`:
  - `CascadeHintSdk` and `AuditActionHintSdk` (Abstractions);
  - `ComputedColumnRulesSdk`, `EntityMetadataExtensionsSdk`, `FieldSecurabilitySdk` and `ServerOwnedPropertiesSdk` (Metadata);
  - `QueryExpressionReaderSdk` (Query);
  - `MetadataRequestRulesSdk` (Solution);
  - `CoreOperationsSdk` and `MetadataOperationsSdk` (Core);
  - `BulkTargetsSdk`, `ServiceEndpointRulesSdk` and `WebhookSecretsSdk` (Pipeline).

  A static half became a static class, and the call sites of its members moved from `<Type>.M(` to `<Type>Sdk.M(`. A half with
  instance members became an extension class of its type, with the same names and parameters after `this <Type>`, so instance
  call sites are unchanged. No body changed, except that `this` became the extended instance and that the members of the model
  half are named through their type. `PipelineExecutor` and `OrganizationService` stay partial: their SDK halves are the engine
  and the edge that S.2i3b ports.
- **What the halves read** (S.2i3a, Decision 3). Where a half reads a `private` member of its model half, that member is now
  `internal`, with the same name and body. These are:
  - in `CoreOperations`: `CreateValidatedAsync`, `NoMailSecrets` and the `UpdateRecordAsync` overload that takes the twin's
    validation;
  - in `MetadataOperations`: `ReadMessages`, `Canonical`, `NotAnSdkLabel`, `UnreadDefinition` and `Store`;
  - in `MetadataRequestRules`: twelve helpers;
  - in `BulkTargets`: `NotBulk`, `MissingTargets`, `UnknownTable`, `KeyId`, `DemandAny`, `DemandDistinctIds` and one
    `DemandOneTable` overload.

  `NotAnSdkDefinition`, which only the SDK half named, moved into `MetadataOperationsSdk`. No `InternalsVisibleTo` was added:
  both classes are in one assembly until S.2i3c.
- **The counted files stay counted** (S.2i3a, Decision 4). The new classes stay in their SDK files, so every project keeps its
  count. The two new model files name no SDK type.
- **The model members leave the SDK files** (S.2i3a, Decision 5). Each keeps its namespace:
  - `PluginExecutionException` moved to `Pipeline/Sandbox/PluginExecutionException.cs`, with `Aborted(string, int)`, the plug-in
    abort fault;
  - the trace length is `PluginTraceWriter.MaxLength` (10,240);
  - the type texts of the custom API faults and the warning about undeclared response keys are `CustomApiTexts.Describe` and
    `LogDropped`. `Describe` spells out the CLR names, so it no longer loads SDK types for its text.

  `PluginRunner.Aborted`, `TracingService.MaxLength` and `CustomApiValidator.Describe` forward to them. The workflow hooks, the
  on-demand workflow message, the trace writer and the pipeline call the model members.
- **Two seams** (S.2i3a, Decision 6).
  - The doctor's plug-in assembly check calls `IPluginAssemblyInspector.MissingReferences(byte[])`, and `PluginAssemblyLoader`
    implements it. The inspector of an organization on the xrmverse SDK refuses it, as it refuses the inspector's other questions.
    Such an organization holds no plug-in assembly row, so its doctor never asks.
  - Workflow authoring reads the arguments of a custom workflow activity through
    `ICustomActivityHost.ArgumentsAsync(Guid, long, string, CancellationToken)`. `CustomActivityRunner` implements it with the
    body that `AuthoringEnvironment` had. `AuthoringEnvironment.CreateAsync` and `WorkflowAuthoring` take the activity host
    instead of the loader.
- **Both kinds of organization** (S.2i3a, Decision 7). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK keeps every SDK path, with the same answers. The halves were renamed, not changed, and
    the doctor and authoring reach the same loader through the seams.
  - In an organization on the xrmverse SDK, workflow authoring, the workflow hooks, the doctor and the plug-in trace writer no
    longer name an SDK class. It still does not start (`host-start` stays in `sdk-free-baseline.json`).

  Nothing here exists to keep anything importable into Dataverse, and no known issue was added.
- **The partial counter** (S.2i3a, Decision 8). `tests/Xrmd.Repository.Tests/SdkPartialTypeTests.cs` listed every type declared
  `partial` both in a file that `SdkUsageTests` counts and in one it does not. The list had to equal
  `tests/fixtures/sdk-partial-baseline.json`. A new split failed, and so did a listed type that was no longer split. The counter
  went from 15 types to 2 (`Xrmd.Core.OrganizationService` and `Xrmd.Pipeline.PipelineExecutor`). S.2i3b emptied it, and S.2i3b3a
  deleted the counter and its baseline (see [the section](#the-organization-services-sdk-edge-a-class-of-its-own-s2i3b3a)).
- **The twin pins** (S.2i3a, Decision 11). Two pins in `tests/fixtures/sdk-halves-twin/` were written on the code before the
  ports. They read the same after them, on SQL Server and on PostgreSQL. Both are in `SdkHalvesTwinTests`:
  - `activity-arguments.txt` (`Activity_arguments_are_todays`): what the authoring environment reads of the registered custom
    workflow activities. In the in-process host, which has no workflow SDK, every probe is `null`. In a published host with the
    workflow SDK, the pin holds the compiler's answer for a workflow with one custom activity step of each registered type,
    including types the loader refuses, a type the assembly lacks and two assembly rows sharing a name.
  - `doctor-assemblies.txt` (`Doctor_assembly_checks_are_todays`): every `pluginAssemblies` and `pluginAssembly:*` check of
    `GET /admin/doctor`, for these assemblies:
    - the early-bound test plug-in assembly;
    - one registered without the dependency it references;
    - one that needs the workflow SDK;
    - a row whose content is not a .NET assembly;
    - two rows sharing a name.
- **The counters and the cost** (S.2i3a, Decision 10). The counters are measured with the rules of `SdkUsageTests`:
  - the counted files are unchanged at 42 (Abstractions 6, Core 3, Host 1, Metadata 9, Pipeline 18, Query 1, Solution 1,
    Workflows 3);
  - the partial counter went from 15 to 2;
  - the wrapper baseline (27 files), `sdk-free-assemblies.json` (8 assemblies) and `sdk-free-baseline.json` (20 steps) are
    unchanged.

  The first trial build, repeated at the end of the part, leaves 15 product files outside the 42 that reach a member of them:
  - `ExecuteModelAsync` only: `HierarchySecuritySettings.cs`, `IncomingEmailImporter.cs`, `EntitySetController.cs`,
    `WorkflowEngine.cs`, `AuthoringEnvironment.cs` and `WorkflowAuthoring.cs`;
  - `OrganizationService.cs`;
  - `BulkDetectDuplicatesJob.cs`, `AsyncOperationQueue.cs` and `AsyncOperationWorker.cs`;
  - `PipelineExecutor.cs` and `ModelRequestChain.Sdk.cs`;
  - `DeltaQuery.cs`;
  - `ExecuteWorkflowMessage.cs` (`SdkMessages.EmptyArguments` only);
  - `Program.cs`.

  That is the scope of S.2i3b. `DoctorReport.cs`, `PluginTraceWriter.cs` and `WorkflowPipelineHook.cs` left the list. The renamed
  halves run the same code, and the doctor and authoring make one interface call more. No timing test covers these paths. The
  budget is the CI integration shards: sum at most 200:40 and slowest shard at most 38:13.

S.2i3a is the first part of S.2i3; S.2i3b, the pipeline on the model, is next: it is itself split in three, see [the section](#the-plug-in-step-host-and-the-request-checks-on-the-model-s2i3b1).

### The plug-in step host and the request checks on the model (S.2i3b1)

S.2i3b1 is the first of the three parts of S.2i3b. The pipeline's model file no longer names the SDK mirror or the SDK plug-in
classes: the chain's mirror is an opaque handle, the run of an SDK plug-in step sits behind a seam the pipeline defines, and the
primary entity of a message and the request rules of a custom API and of a XAML action read the model request. Nothing moves to
another project. Every answer, text, trace row, log line and stored byte is what it was.

- **The split of S.2i3b** (S.2i3b1, Decision 1). The engine of `Pipeline/Sdk/PipelineExecutor.Sdk.cs` (the run, the stage-20/30
  window, the images, the inner and nested runs and the response) works on the SDK request and the mirror together, so porting it
  in one pull request is too large. S.2i3b is split in three parts:
  - S.2i3b1, this part: the edges of the engine (the handle the model carries, the seam the run calls for an SDK plug-in, and the
    two groups of rules whose only SDK dependency was that they read the SDK request);
  - S.2i3b2: the run on the model, the SDK entry and `CrossOut` in an SDK class, `ExecuteModelAsync` and the engine in model files;
  - S.2i3b3: the organization service's SDK edge as a class of its own, `ModelRequestChain`'s SDK half, the async queue, worker and
    serializer SDK entries, and the last SDK helpers the model files call.
- **The chain's mirror is opaque** (S.2i3b1, Decision 2). `IChainMirror` (`Xrmd.Abstractions`) has no member; `SdkMirror`
  implements it. `InvocationContext.Mirror` keeps its name and is an `IChainMirror?`; `RunAsyncStepAsync` and
  `AsyncOperationQueue.EnqueueAsync` take an `IChainMirror`. The model carries the handle from one invocation to the next and never
  reads it. SDK code reads it with an explicit cast, never `as` or a type pattern, so a handle of another kind fails with
  `InvalidCastException` instead of standing for a fresh mirror (`ModelRequestChainTests.CrossOut_refuses_a_chain_mirror_of_another_kind`).
  The one write-out the model file made after a real-time workflow ran on a stage's parameters moved into the SDK half
  (`WriteOutParameters`). `PipelineExecutor.cs` no longer needs `using Xrmd.Abstractions.Sdk;`.
- **The plug-in step host** (S.2i3b1, Decision 3). `IPluginStepHost` (`Pipeline/Sandbox/IPluginStepHost.cs`) has one member,
  `RunAsync(PipelineExecutor, PluginStep, StepContext, DataSession, IChainMirror, CancellationToken)`, which runs the plug-in type of
  the step with the view of the context, its nested calls through the executor, reads the view back and returns a
  `PluginStepOutcome` (the trace text, the plug-in's failure if any, the start and the duration); it never throws for the plug-in's
  own failure. Its one implementation, `SdkPluginStepHost`, lives in the counted `Pipeline/Sdk/PluginRunner.cs`: it instantiates the
  type (a load failure is `PluginExecutionException.LoadFailure`, moved from the executor with the same text), lends the view, runs
  the plug-in, reads the view back and revokes the plug-in's service. Its logger keeps the `PipelineExecutor` category. The executor
  keeps the impersonation, the webhook branch and the read of the trace setting, then calls the host and writes the trace row from
  the outcome. The constructor of `PipelineExecutor` takes the host in place of the loader and the runner; the container registers
  `SdkPluginStepHost` as the scoped `IPluginStepHost`. `HeldLevels` is `internal` for the host (a member of `SdkChainEdge` since
  S.2i3b2a).
- **The primary entity on the model request** (S.2i3b1, Decision 4). `MessagePrimaryEntity` (`Pipeline/MessagePrimaryEntity.cs`)
  computes the primary entity name and id of a message, of a custom API and of a XAML action from the model request, arm for arm
  as before: the `Target` record (its id, else its `<table>id` when it is a `Guid`, else the empty id) or reference, the query
  (`RecordQuery`, `AttributeQuery`, the text of a `FetchQuery`), and a bulk collection through the new
  `BulkTargets.TableNameOf(Request)` (its `EntityName`, else its first record's table). `BulkTargetsSdk.TableNameOf` is gone.
- **The request rules on the model request** (S.2i3b1, Decision 5). `CustomApiRequests` (`Pipeline/CustomApis/CustomApiRequests.cs`)
  holds `Validate(CustomApiDefinition, Request)` and `ValidateRequest(…, Request, …)`, the model counterparts of
  `CustomApiValidator.Validate` and `ValidateRequest`. Both share one rule body, `ValidateValues`, which takes what a value is and how
  it is named from a `CustomApiValueRules`: the model rules, or the SDK rules that `CustomApiValidator.ValidateRequest` (signature
  unchanged) forwards with. A text that names a value's type names the SDK type: in the pipeline, the type of the value's SDK twin in
  the chain's mirror (on the SDK entry, the value the caller sent, so an early-bound subclass keeps its own name), else
  `SdkTypeNames.Of`. The pipeline validates a custom API's and a
  XAML action's request on the model request; the response is still completed in the SDK half until S.2i3b2.
- **Both kinds of organization** (S.2i3b1, Decision 6). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK runs its SDK plug-ins through the same loader, runner, view and service factory, now
    called from the step host; its primary entities and refusals are computed from the model twins of the same values, with the
    same texts.
  - An organization on the xrmverse SDK holds no plug-in step, so it never reaches the host; its custom APIs and actions are
    validated on the model request it already sends. It still does not start (`host-start` stays in `sdk-free-baseline.json`).

  Nothing here exists to keep anything importable into Dataverse, and no known issue was added.
- **The counters and the cost** (S.2i3b1, Decision 7). The counted files stay at 42 (the five new files name no SDK namespace); the
  wrapper baseline went from 27 files to 26 (`Pipeline/PipelineExecutor.cs` left it); the partial counter stays at 2;
  `sdk-free-assemblies.json` (8 assemblies) and `sdk-free-baseline.json` are unchanged. A trial build, not committed, that marks
  every member of `SdkMirror`, `PluginAssemblyLoader`, `PluginRunner`, `TracingService`, `PluginLogger`, `PluginServiceProvider`,
  `PluginOrganizationServiceFactory` and `PluginContextAdapter` obsolete gives no warning in `PipelineExecutor.cs`. A second trial
  build leaves, as the scope of S.2i3b2: the SDK entry `ExecuteAsync(OrganizationRequest, …)` (4 product sites in 3 files),
  `ExecuteModelAsync` (13 in 7), `CrossOut` and the test seams (`CoreHandOff.Held`, `StageChecked`, `InnerRequest`), and
  `LendViewAsync` (`SdkChainEdge.LendViewAsync` since S.2i3b2a);
  `InvocationContext.Mirror` is read only by SDK files (`PipelineExecutor.Sdk.cs`, `PluginOrganizationService.cs`,
  `CustomActivityRunner.cs`, `WorkflowContextProxy.cs`). The cost is one interface call per plug-in step and one dictionary lookup
  per refused value. No timing test covers these paths. The budget is the CI integration shards: sum at most 216:53 and slowest
  shard at most 42:16 (PR #530's 197:10 and 38:25, plus 10%).
- **The twin pins** (S.2i3b1, Decision 8). Three pins in `tests/fixtures/pipeline-engine-twin/` were written on the code before the
  ports, in `PipelineEngineTwinTests`. They read the same after them, on SQL Server and on PostgreSQL. Each case runs through the
  SDK entry and the model entry of the organization service:
  - `primary-entities.txt` (`Primary_entities_are_todays`): the primary entity name and id a plug-in sees at stage 10 for each kind
    of message, a `Target` without an id or with a malformed fetch included;
  - `custom-api-requests.txt` (`Custom_api_and_action_requests_are_todays`): the outcome of a custom API and a XAML action request
    for each parameter type and each kind of value, then for a missing or wrong `Target`, a missing required parameter, two unknown
    parameters and a `tag`;
  - `plugin-step-runs.txt` (`Plugin_step_runs_are_todays`): with the plug-in trace setting at All and then at Exception, the answer,
    the `plugintracelog` rows and the log lines of a stage-20 step that succeeds, throws `InvalidPluginExecutionException`, throws
    another exception, names a type the assembly lacks, needs a dependency that is not deployed, or impersonates.

S.2i3b1 is the first part of S.2i3b; S.2i3b2, the run on the model, is next: it is itself split in two, see
[the section](#the-engines-sdk-edge-and-its-model-files-s2i3b2a).

### The engine's SDK edge and its model files (S.2i3b2a)

S.2i3b2a is the first of the two parts of S.2i3b2. Every SDK operation the pipeline engine performs on its chain, other than the SDK
request and the SDK response themselves, goes through a model interface, and the engine's model code leaves
`Pipeline/Sdk/PipelineExecutor.Sdk.cs` for model files. Nothing moves to another project; `PipelineExecutor` stays partial. Every
answer, text, trace row, log line and stored byte is what it was, in both kinds of organization.

- **The split of S.2i3b2** (S.2i3b2a, Decision 1). Measured before the work, the SDK half was 1,373 lines. About 790 of them read the
  SDK request or the SDK response (the run, both entries, `CrossOut`, stage 30, the inner and nested runs, the post images and the
  response). The rest reached the mirror or an SDK class only through it: 505 lines of model code (the stage-20 checks, the image
  reads, the real-time workflow triggers, the webhook's model branch) and 71 of SDK code. Turning the run itself onto the model is the
  part whose answers are most fragile (instance identity of SDK results, typed responses, fresh twins of an inner request), so S.2i3b2
  is split in two:
  - S.2i3b2a, this part: the edge every non-request SDK operation goes through, and the model code that can then leave the SDK file;
  - S.2i3b2b: the run on the model, the SDK entry and `CrossOut` in an SDK class, `ExecuteModelAsync` and `Run` without the SDK request
    and response, `SetState` as a model Update, the window's writers, and the inner and nested runs and the response on the model.
- **The chain's SDK edge** (S.2i3b2a, Decision 2). `IChainEdge` (`Pipeline/Sandbox/IChainEdge.cs`) is what the engine does with the
  twins of its chain, other than its request and response, through the chain's handle. Each member takes the chain first: `HasTwin`,
  `WriteOut`, `IsPlainTwin`, `TypeName`, `SyncHeld`, `ImageAsync`, `ProjectImage` and `SendWebhookAsync`. Its one implementation,
  `SdkChainEdge`, lives at the end of the counted `Pipeline/Sdk/PipelineExecutor.Sdk.cs` and does exactly the lines the engine did
  before. Each member reads the handle with an explicit cast to `SdkMirror`, never `as` or a type pattern, so a handle of another kind
  fails with `InvalidCastException` (`SdkChainEdgeTests.The_chain_edge_refuses_a_chain_mirror_of_another_kind`). `IChainMirror` stays
  without members. The container registers one `SdkChainEdge` as the singleton `IChainEdge` in every organization, as there is one
  step host.
- **The window's readers and the view lending in the edge** (S.2i3b2a, Decision 3). The registry of the levels held by the core
  (`AtCore`), its readers (`HeldLevels`, used by the step host, and `SyncBoundaries`, behind `SyncHeld`) and the lending of the view
  to a custom activity (`LendViewAsync`) are members of `SdkChainEdge`, with unchanged bodies, and are gone from `PipelineExecutor`
  (replaced, not forwarded). The window's writers (`HoldAtCoreAsync`, `ReleaseCore`) stay in the SDK half until S.2i3b2b.
- **The webhook split** (S.2i3b2a, Decision 4). `IWebhookSender` (`Pipeline/Webhooks/IWebhookSender.cs`) has one member,
  `SendAsync(WebhookEndpoint, RemoteContext, string, CancellationToken)`, which `WebhookSender` already had. `SendWebhookAsync` keeps
  its order and its handling of a context that cannot be serialized: it syncs the held levels through the edge, builds the model
  context, and sends it through `IWebhookSender` when the model set carries it (no value with a twin that is not plain), else through
  the edge's SDK fallback, which serializes the view of the chain as before. The constructor of `PipelineExecutor` takes
  `IWebhookSender` and `IChainEdge` in place of `WebhookSender`; the container resolves `IWebhookSender` to the registered
  `WebhookSender`.
- **The write-outs, images and type names through the edge** (S.2i3b2a, Decision 5). The writes of what a stage-20 check or the
  create-only guard changed into the SDK request, and of the stage parameters after a real-time workflow, call `WriteOut` (after
  `HasTwin` for the parameters). The images the core reads are read through `ImageAsync`; each wanted image of a step is projected
  with `ProjectImage`, and an image whose record has no twin is skipped as before. `CustomApiRequests.Validate` and
  `ValidateRequest` take a required type namer (`Func<object, string>`), replacing their earlier signatures; the pipeline passes the
  edge's `TypeName`, which names the type of the value's SDK twin in the chain's mirror, else `SdkTypeNames.Of`. `SdkEntryRules` is
  gone; its body is `SdkChainEdge.TwinTypeName`.
- **The model files and the owner port** (S.2i3b2a, Decision 6). `Run.Mirror` is an `IChainMirror`; the SDK half reads the
  `SdkMirror` through `Run.Twins`, which S.2i3b2b removes. The model members moved verbatim into files of their own that name no SDK
  namespace:
  - `PipelineExecutor.Checks.cs`: the internal checks of stage 20, the guard of the crossed request and the `StageChecked` test seam;
  - `PipelineExecutor.Images.cs`: the pre images and the image reads;
  - `PipelineExecutor.Triggers.cs`: the real-time workflow triggers and the owner a workflow of scope User is matched on;
  - `PipelineExecutor.cs`: `CommitsPerStage`, `AddWrittenEntities`, `WriteOutParameters` and `SendWebhookAsync`.

  The one port: `RecordOwnerAsync` reads the model table's `OwnershipType` (`TableOwnership`) in place of the SDK metadata view's.
  The two were checked equal for every table of the test organization (89 tables) before the port.
- **Both kinds of organization** (S.2i3b2a, Decision 7). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK reaches the same mirror, view adapter, core boundary and serializers, now through the
    edge; its images, write-outs, webhooks and refusal texts are unchanged.
  - An organization on the xrmverse SDK holds no plug-in step and no webhook step that needs the SDK view. It still does not start
    (`host-start` stays in `sdk-free-baseline.json`); S.2i3c gives it an edge without the SDK.

  Nothing here exists to keep anything importable into Dataverse, and no known issue was added.
- **The counters, the cost and the perf gate** (S.2i3b2a, Decision 8). The counted files stay at 42, the wrapper baseline at 26 and
  the partial counter at 2; `sdk-free-assemblies.json` (8 assemblies) and `sdk-free-baseline.json` are unchanged. Trial builds, not
  committed:
  - every member of `SdkMirror`, `PluginContextAdapter`, `CoreSdkBoundary`, `AsyncContextSerializer`, `WebhookSender` and
    `SdkChainEdge` marked obsolete: no warning in `PipelineExecutor.cs`, `.Checks.cs`, `.Images.cs` or `.Triggers.cs`;
  - `Run.Sdk` and `Run.Response` marked obsolete: warnings in `Sdk/PipelineExecutor.Sdk.cs` only (9 sites);
  - the members S.2i3b2b moves, as before: the SDK entry (4 product sites in 3 files, 43 test sites in 29), `ExecuteModelAsync`
    (13 in 7), `CrossOut` (tests only), `InvocationContext.Mirror` (8 in 4, all SDK files), `RunAsyncStepAsync` (1) and the test
    seams; `CustomApiRequests.Validate` now has one product caller, the SDK half.

  The SDK half is 931 lines; `PipelineExecutor.cs` is 736, `.Checks.cs` 289, `.Images.cs` 119 and `.Triggers.cs` 70. The cost is one
  interface call per write-out, image, type name and held-level sync, and one delegate per checked custom API request. No timing
  test covers these paths. The budget is the CI integration shards: sum at most 213:11 and slowest shard at most 39:51 (PR #531's
  193:48 and 36:14, plus 10%).
- **The twin pins** (S.2i3b2a, Decision 10). Three pins in `tests/fixtures/pipeline-edge-twin/` were written on the code before the
  moves, in `PipelineEdgeTwinTests`. They read the same after them, on SQL Server and on PostgreSQL. Each case runs through the SDK
  entry and the model entry of the organization service:
  - `step-images.txt` (`Step_images_are_todays`): the context a step sees, images included, for Update, Create, Delete, Assign,
    UpdateMultiple with an Update step merged into it, CreateMultiple and an asynchronous Update step;
  - `held-window.txt` (`Held_windows_are_todays`): what the steps, queued jobs and webhooks of a custom API, of a custom API it calls
    and of a Create inside it see of the held levels, for plain values, an early-bound entity, a value outside the model set and a
    value that cannot be serialized, with the answer and the executor's log lines;
  - `record-owners.txt` (`Record_owners_are_todays`): whether a real-time workflow of scope User runs on Create, Update and Delete of
    a user-owned table, an organization-owned table and a table without an owner.

S.2i3b2a is the first part of S.2i3b2; S.2i3b2b, the run on the model, is next: it is itself split in two, see
[the section](#stage-30-and-the-response-on-the-model-s2i3b2b1).

### Stage 30 and the response on the model (S.2i3b2b1)

S.2i3b2b1 is the first of the two parts of S.2i3b2b. The pipeline's run holds no SDK request and no SDK response: the window's
writers, stage 30, the response and the post images are model code in model files, and reach the SDK side of the chain through
`IChainEdge`, at the points where the engine worked on the SDK before. Nothing moves to another project; `PipelineExecutor` stays
partial. Every answer (the SDK response's type and instance included), text, fault order, trace row, log line, image, held-window read
and stored byte is what it was, in both kinds of organization.

- **The split of S.2i3b2b** (S.2i3b2b1, Decision 1). Measured before the work, the SDK half was 931 lines: the run's state, stage 30
  and the response (324 lines), and the entries and the crossings (407 lines), with `CoreHandOff` and `SdkChainEdge`. Trial builds
  with these members marked obsolete showed that the first group can drop the SDK request and response without touching the
  entries. Turning the entries onto the model is the part whose fault order is most fragile (the crossing and the parent's view
  must keep their points), so S.2i3b2b is split in two:
  - S.2i3b2b1, this part: the held level and the core call, the answers of stage 30 and the response through the edge, `Run` without
    the SDK, and these members in model files;
  - S.2i3b2b2: the run on the model: the SDK entry and `CrossOut` in an SDK extension class, the private entry, `RunAsync` and
    `ExecuteModelAsync` in model files with the crossing and the parent's view behind the edge, `SetState` as an SDK Update behind
    the edge (S.2i3b2b2, Decision 4), and the nested and inner runs on the model.
- **The held level and the core call** (S.2i3b2b1, Decision 2). Three members join `IChainEdge`: `HoldLevel` registers the level of a
  run held by the core and says whether this run owns it, `ReleaseLevel` removes an owned level and reads the SDK request back, and
  `CoreAsync` calls the core through `CoreSdkBoundary` and returns the model answer. `HoldAtCoreAsync`, `ReleaseCore` and
  `CoreOperationAsync` keep their order around them. The twin of the request is looked up in the chain's mirror; a request without
  one is a server bug (`InvalidOperationException`), never a silent skip. The test of an owner write of a process definition reads
  the model Target. `SdkChainEdge.AtCore` is now private to the edge.
- **The answers of stage 30 as unread shells** (S.2i3b2b1, Decision 3). `Run.Response` is the model handle of the SDK response.
  For the core it is the core's paired answer. For a custom action, `ExecuteWorkflow`, a standard-table Upsert and a bulk message,
  the edge builds today's typed SDK response (`CustomActionResponse`, `ExecuteWorkflowResponse`, `UpsertResponse`, `BulkResponse`)
  and returns an unread shell of it: nothing is converted and nothing is counted in `SyncCount` until a reader reads it in. Every
  reader that made a shell before finds this one, so no object and no count changes; on the SDK entry the mirror now also holds the
  unread shell, which nothing reads.
- **The response's reads and writes** (S.2i3b2b1, Decision 4). Seven more members work on the SDK twin of the response: `IsUnread`,
  `ReadIn`, `CompleteCustomApi` (the custom API's completion and the keys it drops), `KeepResultInstances` (a stage-40 step's output
  values stay the response's result instances, so an early-bound output keeps its CLR type), `CreatedId`, `UpsertedId` (the primary
  entity id a stage-40 step sees) and `CreatedIds` (the post images of a `CreateMultiple`). A response without an SDK twin is a
  server bug (`InvalidOperationException`). `ResponseToContext` and `FinishResponse` keep their statements around them; the SDK entry
  returns the SDK twin of what `FinishResponse` answers, the same object as before. `IChainEdge` has 22 members.
- **`Run` without the SDK** (S.2i3b2b1, Decision 5). `Run.Sdk` and `Run.Twins` are gone, `Run.Response` is a model `Response`, and
  `PipelineExecutor.CreatedIds` is gone (its body is `SdkChainEdge.CreatedIds`); none has a forwarder. The nested and inner runs,
  still in the SDK half, read the chain's `SdkMirror` with an explicit cast.
- **The model files** (S.2i3b2b1, Decision 6). The members moved verbatim into files that name no SDK namespace:
  - `PipelineExecutor.Run.cs`: `Run`;
  - `PipelineExecutor.Operation.cs`: the window's writers (`HoldAtCoreAsync`, `ReleaseCore`), stage 30 (`MainOperationAsync`,
    `CoreOperationAsync`, `StandardUpsertAsync`, `BulkAsync`) and `CoreHandOff`;
  - `PipelineExecutor.Response.cs`: `ResponseToContext`, `CompleteCustomApi`, `FinishResponse`;
  - `PipelineExecutor.Images.cs`: `PostImagesAsync`, after the pre images.

  `PipelineExecutor.Operation.cs` still calls the nested and inner runs of the SDK half until S.2i3b2b2.
- **Both kinds of organization** (S.2i3b2b1, Decision 7). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK reaches the same mirror, core boundary, typed responses and custom API validator, now
    through the edge; its answers, held windows, custom API completions and images are unchanged.
  - An organization on the xrmverse SDK holds no plug-in step and still does not start (`host-start` stays in
    `sdk-free-baseline.json`); S.2i3c gives it an edge without the SDK.

  Nothing here exists to keep anything importable into Dataverse, and no known issue was added.
- **The counters, the cost and the perf gate** (S.2i3b2b1, Decision 8). The counted files stay at 42, the wrapper baseline at 26 and
  the partial counter at 2; `sdk-free-assemblies.json` (8 assemblies) and `sdk-free-baseline.json` are unchanged. Trial builds, not
  committed:
  - every member of `SdkMirror`, `CoreSdkBoundary`, `BulkTargetsSdk`, `CustomApiValidator` and `SdkChainEdge` marked obsolete: no
    warning in `PipelineExecutor.cs`, `.Checks.cs`, `.Images.cs`, `.Triggers.cs`, `.Run.cs`, `.Operation.cs` or `.Response.cs`;
  - every member left in the SDK half marked obsolete: outside it, `ExecuteModelAsync` (13 product sites in 7 files, 6 test
    sites in 5), the SDK entry (2 product sites, 43 test sites in 29 files), `CrossOut` and the `InnerRequest` seam (tests only), and
    3 sites in `PipelineExecutor.Operation.cs` (the nested and inner runs), none in the other model files.

  The SDK half is 717 lines (931 before); `PipelineExecutor.cs` is 736, `.Checks.cs` 288, `.Images.cs` 136, `.Triggers.cs` 70,
  `.Run.cs` 96, `.Operation.cs` 175 and `.Response.cs` 66. The cost is one interface call per held level, core call, answer, unread
  test, read-in, completion, finish and id read; no conversion is added or moved (the shells are made earlier, uncounted). No timing
  test covers these paths. The shard timings were refreshed from PR #532's run. The budget is the CI integration shards: sum at most
  220:45 and slowest shard at most 41:01 (the refreshed expectation, plus 10%).
- **The twin pins** (S.2i3b2b1, Decision 10). Two pins in `tests/fixtures/pipeline-run-twin/` were written on the code before the
  port, in `PipelineRunTwinTests`. They read the same after it, on SQL Server and on PostgreSQL. Each case runs through the SDK entry
  and the model entry of the organization service:
  - `stage-30-answers.txt` (`Stage_30_answers_are_todays`): the answer of every kind of stage 30 (a Create and a Retrieve, a custom
    action, a custom API with declared, unset, undeclared and wrong-typed outputs, the same API with an early-bound output, a XAML
    action, `ExecuteWorkflow`, a standard-table Upsert that creates and one that updates, `CreateMultiple` and `UpsertMultiple`), with
    and without a stage-40 step: the response's type and results, the model answer and whether it is unread, the fault, what the
    stage-40 step sees and the executor's log lines; the wrong-typed output also through a plug-in's nested call;
  - `definition-owners.txt` (`Definition_owner_writes_are_todays`): the owner of a process definition's activation after an Update of
    its `ownerid` while it is activated, an Update of another column while it is a draft, and an Assign.

S.2i3b2b1 is the first part of S.2i3b2b; S.2i3b2b2, [the run on the model](#the-run-on-the-model-s2i3b2b2), is the second.

### The run on the model (S.2i3b2b2)

S.2i3b2b2 is the second of the two parts of S.2i3b2b. `PipelineExecutor` is model code in every file: its entries, the run's
crossing, the parent's view, `SetState` and the nested and inner runs reach the SDK side of the chain through `IChainEdge`, at the
points where the engine worked on the SDK before. The SDK entry is the extension `PipelineExecutorSdk.ExecuteAsync`, and the SDK lines
of the entries are members of `SdkChainEdge`, both in `src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs`. Nothing moves to another
project. Every answer (the SDK response's type and instance included), text, fault order, trace row, log line, image, held-window read
and stored byte is what it was, in both kinds of organization.

- **The scope, and no split** (S.2i3b2b2, Decision 1). Measured before the work, the SDK half was 717 lines: a `PipelineExecutor`
  partial of 429 lines (the SDK entry, the model entry, `CrossOut`, the private entry with `SetState`, `RunAsync`, and the nested and
  inner runs with their helpers) and `SdkChainEdge`. With the partial's members marked obsolete, a trial build found their callers:
  `ExecuteModelAsync` (13 product sites in 7 files), the SDK entry (2 product sites, 43 test sites in 29 files), `CrossOut` and the
  `InnerRequest` seam (tests only), and 3 sites in `PipelineExecutor.Operation.cs`. The work has the shape of S.2i3b2b1 (pins first,
  then the run, the entries, the move and the full run), so it is not split again.
- **The entry handle** (S.2i3b2b2, Decision 2). `IChainEntry` (`src/Xrmd.Pipeline/Sandbox/IChainEntry.cs`) is the request a run
  starts from, before it crosses into the model. The model reads only its `Name`, the message name, so the checks that run before the
  crossing read the name, as before. Its one implementation, `SdkEntry`, holds the SDK request and, for the model entry, the model
  request that has already crossed. The edge reads a handle with an explicit cast, so a handle of another kind is an
  `InvalidCastException`.
- **The run and the crossing** (S.2i3b2b2, Decision 3). The private `ExecuteAsync` and `RunAsync` take an entry and return the model
  answer with its chain; `ExecuteEntryAsync` is the door of the SDK entry. Seven members join `IChainEdge` and hold the lines that the
  run did on the SDK: `NewChain` (the chain's mirror), `EnterParent` and `LeaveParent` (a running parent's view is read back before
  the call and written again after it, also when the call fails; a parent that is not running is neither), `CrossIn` (the request
  read in, or the model entry's crossed request, with its audit mark), `Bind` (the request registered with its mirror and a bag shared
  with the parent paired), `SetStateUpdate` and `SetStateResponse`. Every statement keeps its order.
- **`SetState` through the edge** (S.2i3b2b2, Decision 4). `SetState` stays an SDK Update, built by the edge (`SetStateUpdate`) with
  today's texts for a missing or mistyped parameter and today's Set State audit mark. Built on the model, the Update would read the
  request in before the parent's view is synced and write a new SDK Target out, so a step would no longer see the caller's
  `OptionSetValue` instances. The answer is a `SetStateResponse` named `SetState`, paired with an unread shell in the chain's mirror
  (a new one at a first-level SDK entry) that nothing reads; `SyncCount` is unchanged. An organization on the xrmverse SDK gets an edge
  of its own at S.2i3c.
- **The answer and its chain** (S.2i3b2b2, Decision 5). The SDK entry returns the SDK twin of the model answer
  (`SdkChainEdge.ResponseTwin`; an answer without one is a server bug, `InvalidOperationException`), the object it returned before.
  `ExecuteModelAsync` and the nested and inner runs return the model answer itself, which is the paired answer or the shell they
  returned before. For a call with a parent context, the model entry reads an unread answer in (`IsUnread`, `ReadIn`).
- **The nested, inner and model entries** (S.2i3b2b2, Decision 6). Three more members: `NestedEntry` (the SDK twin of a request that
  the core issues, else the request written out), `InnerEntry` (the typed SDK request of an inner run of an Upsert or a bulk message,
  its parameters taken from their SDK twins and the Upsert copy paired with the caller's instances) and `ModelEntry` (the model entry's
  mirror and SDK request, through `PipelineExecutorSdk.CrossOut`). The helpers of these lines and the test seam
  `SdkChainEdge.InnerRequest` are members of `SdkChainEdge`. `IChainEdge` has 32 members.
- **The extension class and the partial counter** (S.2i3b2b2, Decision 7). `PipelineExecutorSdk` holds the SDK entry
  `ExecuteAsync(this PipelineExecutor, OrganizationRequest, InvocationContext, CancellationToken)`, with today's argument checks, and
  `CrossOut`; the callers compile unchanged (three test files gained a `using Xrmd.Pipeline;`). The model file
  `PipelineExecutor.Entry.cs` holds `ExecuteModelAsync`, `ExecuteEntryAsync`, the private `ExecuteAsync` and `RunAsync`, moved
  verbatim; `CoreNestedAsync` and `RunInnerAsync` are in `PipelineExecutor.Operation.cs`. No part of `PipelineExecutor` is in an SDK
  file any more, so `sdk-partial-baseline.json` lists only `Xrmd.Core.OrganizationService` (S.2i3b3a empties it and deletes the
  counter).
- **Both kinds of organization** (S.2i3b2b2, Decision 8). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK reaches the same mirror, crossing, parent's view, `SetState` Update and inner and nested
    requests, now through the edge; its answers, faults, images and stored rows are unchanged.
  - An organization on the xrmverse SDK holds no plug-in step and still does not start (`host-start` stays in
    `sdk-free-baseline.json`); S.2i3c gives it an edge without the SDK.

  Nothing here exists to keep anything importable into Dataverse. The pins found one behaviour that was not listed: a key that a
  stage-40 step adds to the outputs of a standard message (a `Retrieve`) is not in the answer; it is now a row of the
  [known issues](../../known-issues.md#pipeline-workflows-and-integrations).
- **The counters, the cost and the perf gate** (S.2i3b2b2, Decision 9). The counted files stay at 42 (`Xrmd.Pipeline` 18) and the
  wrapper baseline at 26; the partial counter goes from 2 to 1; `sdk-free-assemblies.json` (8 assemblies) and
  `sdk-free-baseline.json` are unchanged. Trial builds, not committed:
  - both members of `PipelineExecutorSdk` marked obsolete: 57 sites, the SDK entry's 2 product sites and 46 test sites in 30 files,
    `CrossOut`'s 8 test sites and `SdkChainEdge.ModelEntry`; none in the seven files that call `ExecuteModelAsync` and none in a
    `PipelineExecutor` model file;
  - `SdkMirror`, `CoreSdkBoundary`, `BulkTargetsSdk`, `CustomApiValidator`, `PluginContextAdapter`, `AuditActionHintSdk` and
    `SdkChainEdge` marked obsolete: 26 warnings, all in SDK or async files, none in `src/Xrmd.Pipeline/PipelineExecutor*.cs`.

  The SDK file is 533 lines (717 before); `PipelineExecutor.Entry.cs` is 259, `.Operation.cs` 225 and `PipelineExecutor.cs` 738. The
  cost is one interface call per chain made, parent entered and left, crossing, bind, entry built and `SetState`, and one tuple per
  run; no conversion is added or moved (the `SetState` shell is uncounted). No timing test covers these paths. The shard timings were
  refreshed from PR #533's run. The budget is the CI integration shards: sum at most 226:36 and slowest shard at most 43:09 (PR #533's
  run, plus 10%).
- **The twin pins** (S.2i3b2b2, Decision 11). Two pins in `tests/fixtures/pipeline-entry-twin/` were written on the code before the
  port, in `PipelineEntryTwinTests`. They read the same after it, on SQL Server and on PostgreSQL. Each case runs through the SDK entry
  and the model entry of the organization service, and where named through a plug-in's nested call:
  - `entries.txt` (`Entries_are_todays`): `SetState` with a status and with status -1 (what a step on Update sees, the stored state
    and the audit action), without its parameters and with a parameter of another type; a refused activity message and an unknown
    message; a bulk message from a plug-in; a step that updates its own row past the depth limit; a changed reserved shared variable;
    two faults at once (the first is answered, as before); the parent's view across a nested call that succeeds and one that fails; a
    request on the plug-in's own `InputParameters`; the inner runs of an Upsert and a `CreateMultiple`; and a cascade Delete issued by
    the core;
  - `outputs-and-owners.txt` (`Stage_40_outputs_and_owner_negatives_are_todays`): a custom API and a `Retrieve` whose stage-40 steps
    change an output, add an undeclared key and set an early-bound value; an answer that nobody reads; and the owner of a process
    definition's activation after an Update of another column, an Update of `ownerid` to its current owner, and an Update of `ownerid`
    while it is a draft followed by its activation.

S.2i3b2b2 is the second and last part of S.2i3b2b, so S.2i3b2b and S.2i3b2 are done; S.2i3b3, the organization service's SDK edge, is
next: it is itself split in S.2i3b3a,
[the organization service's SDK edge, a class of its own](#the-organization-services-sdk-edge-a-class-of-its-own-s2i3b3a), and S.2i3b3b.

### The organization service's SDK edge, a class of its own (S.2i3b3a)

S.2i3b3a is the first of the two parts of S.2i3b3. `OrganizationService` is model code: it is no longer a partial class, it no longer
implements `IOrganizationService`, and its model door calls no SDK member. The public SDK members are the extension class
`OrganizationServiceSdk`, and the synchronous `IOrganizationService` is the class `SdkOrganizationService`, both in
`src/Xrmd.Core/Sdk/OrganizationService.Sdk.cs`. `ModelRequestChain` is model-only. Nothing moves to another project. Every answer (the
SDK response's type and instance included), text, fault order, trace row, log line and stored byte is what it was, in both kinds of
organization.

- **The scope and the split** (S.2i3b3a, Decision 1). Measured before the work, the SDK half of the organization service was one
  partial of 876 lines (the eight synchronous members, the public asynchronous SDK members, the dispatch and 25 private helpers, two
  of which, the door's bulk twins and its answer read-in, the model half called). With every member of that half marked obsolete, a
  trial build found 6,697 sites, all in `Xrmd.Integration.Tests` (340 files) but the two calls of the model half. S.2i3b3 also holds
  the SDK entries of the asynchronous queue, worker and serializer and two last SDK helpers of the model files; with the pins and the
  full run that is more than one pull request, so it is split: S.2i3b3a (this part) makes the organization service's SDK edge and
  `ModelRequestChain`'s SDK half classes of their own, and S.2i3b3b moves the queue, the worker, the serializer and the two helpers.
- **The door's helpers behind the edge** (S.2i3b3a, Decision 2). Two members join `IChainEdge`, which now has 34:
  `BulkTwins(IReadOnlyList<object?>)` returns an `IBulkTwins` (`src/Xrmd.Pipeline/Sandbox/IBulkTwins.cs`: the SDK twins of the targets
  of a bulk fan-out on one request chain, a model value that several targets share being one SDK value), and `ReadAnswer(Request,
  Response)` reads an unread answer of the request's mirror in and returns it. They hold the lines of the door's two former SDK
  helpers, unchanged; the implementation, `SdkBulkTwins`, is in `src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs`. The door reaches
  them through `PipelineExecutor.Edge` (internal).
- **The model-only chain** (S.2i3b3a, Decision 3). `ModelRequestChain` is a sealed class, no longer partial; its mirror is an opaque
  handle that the SDK edge makes on first use. `ModelRequestChainSdk` (`src/Xrmd.Pipeline/Sdk/ModelRequestChain.Sdk.cs`; since
  S.2i3b3b in `Sdk/PipelineExecutor.Sdk.cs`) reads it with an explicit cast, so a handle of another kind is an `InvalidCastException`, and `ModelRequestChainSdk.Over(SdkMirror)` builds a chain
  over a mirror the edge already holds (it was `ModelRequestChain.Over`; a null mirror is still an `ArgumentNullException`).
- **The extension and the synchronous classes** (S.2i3b3a, Decision 4). `OrganizationServiceSdk` holds the public asynchronous SDK
  members (`CreateAsync`, `RetrieveAsync`, `UpdateAsync`, `RetrieveMultipleAsync` of a `QueryBase` and of a `QueryModel`, `UpsertAsync`
  and `ExecuteAsync(OrganizationRequest)`) as extensions of `OrganizationService`, with the same names, parameters, defaults and
  exceptions, and the dispatch and its helpers as private static members. Their bodies moved unchanged, every statement in its
  order. `SdkOrganizationService(OrganizationService)` is the synchronous `IOrganizationService`; the host (since S.2i3c1, the SDK
  adapters) registers it for a request scope over that scope's `OrganizationService`. `DeleteAsync(string, Guid)` names no SDK type, so it is a member of
  `OrganizationService`.
- **The widenings** (S.2i3b3a, Decision 5). The members of `OrganizationService` that the moved code reads are `internal`, nothing
  wider: its eleven collaborators as read-only properties and the methods the compiler named when the code moved.
- **The binding proof** (S.2i3b3a, Decision 6). An extension is used only when no instance member applies, so a call could have bound
  to a model member instead. With every member of `OrganizationServiceSdk` and `SdkOrganizationService` marked obsolete, a trial build
  gives each member the count it had before the move, site by site (one more `ExecuteAsync` site: a new test); the synchronous members
  have none, since their callers go through `IOrganizationService`. The callers compile unchanged; the integration test project gained
  one `<Using Include="Xrmd.Core" />`, the 104 synchronous calls of six test files go through an `SdkOrganizationService` over the
  same service, and a probe that looks up a moved member reads `OrganizationServiceSdk`. A `null` SDK argument is cast to its SDK
  type (`(OrganizationRequest)null!`), since an uncast one now binds to the model door.
- **The partial counter gone** (S.2i3b3a, Decision 7). No type is split between an SDK file and a model file any more. The counter
  passed with an empty baseline, then `SdkPartialTypeTests` and `tests/fixtures/sdk-partial-baseline.json` were deleted; the usage and
  wrapper counters stay.
- **Both kinds of organization** (S.2i3b3a, Decision 8). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK reaches the same dispatch, bulk twins, read-in and answers, now through the extension class,
    the edge and the synchronous class.
  - An organization on the xrmverse SDK still does not start (`host-start` stays in `sdk-free-baseline.json`); its front ends use the
    model door, which changes only by the two edge calls.

  Nothing here exists to keep anything importable into Dataverse. The pins found one behaviour that was not listed: a `Create` with
  an unknown `SolutionUniqueName` succeeds for a data row; it is now a row of the [known issues](../../known-issues.md#known-issues).
- **The counts, the cost and the perf gate** (S.2i3b3a). The counted files stay at 42 (`Xrmd.Core` 3, `Xrmd.Pipeline` 18) and the
  wrapper baseline at 26; the partial counter is deleted; `sdk-free-assemblies.json` and `sdk-free-baseline.json` are unchanged. Trial
  builds, not committed:
  - every member of `OrganizationServiceSdk` marked obsolete: 6,212 sites, none in `src/` (`CreateAsync` 2,070 in 279 files and 3 with
    a solution name, `ExecuteAsync` 2,464 in 258, `UpdateAsync` 843 in 150, `RetrieveAsync` 504 in 130, `RetrieveMultipleAsync` 307 and
    7, `UpsertAsync` 9 and 5), all in `Xrmd.Integration.Tests`;
  - `SdkOrganizationService`: its constructor's 9 sites (the host's registration and the tests); without `IOrganizationService` on the
    class, the one error is the host's registration;
  - both members of `ModelRequestChainSdk` marked obsolete: no site in `src/` outside the two SDK files.

  `OrganizationService.cs` is 871 lines (822 before) and the SDK file 866 (876). The cost is one interface call per answer of the
  door and per fan-out of the door; no conversion is added or moved. No timing test covers these paths. The shard timings were
  refreshed from PR #534's run. The budget is the CI integration shards: sum at most 214:23 and slowest shard at most 40:35 (PR #534's
  run, plus 10%). The CI integration shards of PR #536 took 210:54 in all, the slowest 39:10.
- **The twin pins** (S.2i3b3a, Decision 10). Two pins in `tests/fixtures/org-service-edge-twin/` were written on the code before the
  move, in `OrganizationServiceEdgeTwinTests`. They read the same after it, on SQL Server and on PostgreSQL:
  - `sdk-members.txt` (`Sdk_members_are_todays`): each asynchronous SDK member once, through `OrganizationService`; one request of
    each branch of `ExecuteAsync(OrganizationRequest)`; a null request and a null entity; a missing or mistyped parameter; a caller
    with no `systemuser`; writes in a change set, also under the migration lock (the first fault, as before); and the synchronous
    members through the `IOrganizationService` of a request scope;
  - `door.txt` (`Door_answers_are_todays`): the model door's Upsert of a new and of an existing row, its `CreateMultiple`,
    `UpdateMultiple` (also with a missing row) and `DeleteMultiple` on an elastic table whose targets share a value while a stage-40
    step changes it in place, and two runs of one query.

S.2i3b3a is the first of the two parts of S.2i3b3; S.2i3b3b, [the asynchronous job data and the last SDK helpers at the
edge](#the-asynchronous-job-data-and-the-last-sdk-helpers-at-the-edge-s2i3b3b), is the second; so S.2i3b3 and S.2i3b are done.

### The asynchronous job data and the last SDK helpers at the edge (S.2i3b3b)

S.2i3b3b is the second of the two parts of S.2i3b3. The asynchronous queue, the worker and the bulk duplicate detection job write and
read their `asyncoperation.data` through a model writer and reader whose SDK fallbacks are members of the chain's edge; the
ExecuteWorkflow message and the Web API's delta read reach their two SDK helpers through the edge; and `ModelRequestChainSdk` joins
the edge's file. No product file outside the counted SDK files reaches a member of them any more, `src/Xrmd.Host/Program.cs` (the
host's entry point) aside. Nothing moves to another project. Every answer (the SDK response's type and instance included), text, fault
order, trace row, log line, stored byte (the job `data` above all) and the values a job's step sees are what they were, in both kinds
of organization.

- **The scope** (S.2i3b3b, Decision 1). Measured before the work, with every type and every member with an access modifier of the 42
  counted files marked obsolete, a trial build found sites in seven files outside them: the queue (writing a step's data), the worker
  (reading it), the bulk duplicate detection job (writing and reading its query), `ExecuteWorkflowMessage.cs`
  (`SdkMessages.EmptyArguments`), `DeltaQuery.cs` (`SdkRecords.CopyChanges`), `Sdk/ModelRequestChain.Sdk.cs` (`SdkMirror`) and
  `Program.cs`. The pins, those moves and the full run fit in one pull request, so this part is not split.
- **Six members join the edge** (S.2i3b3b, Decision 2). `IChainEdge` now has 40 members: `SerializeStep(IChainMirror, StepContext)`
  writes the plug-in view of a step chain, `DeserializeStep(IChainMirror, string)` reads a payload the own reader does not read into
  the given chain, `SerializeJobQuery(Request, QueryDefinition)` writes a query job's data, `DeserializeJobQuery(string)` reads a
  query payload the own reader does not read, `EmptyArguments(object)` tells whether an SDK argument collection is empty (null for any
  other value) and `CopyChanges(object)` copies an SDK change page into a model page (null for any other value). In `SdkChainEdge`
  (`src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs`) each is one call of the SDK code that did the work before, with an explicit cast
  of the chain handle, so a handle of another kind is an `InvalidCastException`. The writer of a query job stays whole on the edge: a
  model caller's query was written through its SDK form and the SDK writer's choice, so no model-only writer would store the same
  bytes.
- **The model writer and reader and the SDK fallback** (S.2i3b3b, Decision 3). `AsyncJobData`
  (`src/Xrmd.Pipeline/Async/AsyncJobData.cs`, internal) writes and reads the job data with the own serializers: `WriteStep` writes the
  model context with `ContextXml` when the model set carries it and no value has an SDK twin in the chain that is not plain (an
  early-bound entity, a value read with extension data), and otherwise asks the edge for the plug-in view; `ReadStep` makes the job's
  new chain on both paths and reads with `ContextXml`, else through the edge; `ReadJobQuery` reads with `QueryXml`, else through the
  edge. In `AsyncContextSerializer`, the members that started with the model branch are replaced by their SDK halves, internal:
  `SerializeView`, `DeserializeModelWithSdk` and `DeserializeQueryDefinitionWithSdk` (the public `DeserializeQueryDefinition` is
  gone). The fallback counter counts as before.
- **Who holds the edge** (S.2i3b3b, Decision 4). `AsyncOperationQueue(IChainEdge? edge = null)` takes the edge the host (since S.2i3c1, the SDK
  adapters) registers; its internal `Edge` throws `InvalidOperationException` ("This queue has no chain edge.") on a queue built without one, which only the
  rollup scheduler's fallback does, and it writes no step or query data. The queue writes a step's data with `AsyncJobData.WriteStep`
  inside the same `try` (the 500 text unchanged), the worker reads it with `AsyncJobData.ReadStep` and runs the step on the chain it
  returns, and `BulkDetectDuplicatesJob` (built by the host only) takes the queue and goes through `queue.Edge`.
- **The two seams** (S.2i3b3b, Decision 5). `ExecuteWorkflowMessage` asks `executor.Edge.EmptyArguments` first, then the model switch
  as before. `DeltaQuery.PageOf(object?, IServiceProvider)` takes a model page as it is and asks the request's services for the edge
  only for a page that is not a model page (the `NoInlining` SDK helper is gone: an interface call loads no SDK type); the texts are
  unchanged.
- **`ModelRequestChainSdk` in the edge's file** (S.2i3b3b, Decision 6). The class moved, unchanged, to the end of
  `src/Xrmd.Pipeline/Sdk/PipelineExecutor.Sdk.cs`, and `Sdk/ModelRequestChain.Sdk.cs` is deleted. The same trial build at the end
  lists `Program.cs` (`AddXrmd`, `UseXrmdAsync`) and nothing else.
- **Both kinds of organization** (S.2i3b3b, Decision 7). Nothing here branches on the SDK mode.
  - An organization on the Microsoft SDK writes and reads the same job data, gets the same ExecuteWorkflow faults and the same delta
    pages, now through the model writer and reader and the edge.
  - An organization on the xrmverse SDK still does not start: the SDK-free probe still lists `host-start` as failing, since the host's
    registration is SDK code until S.2i3c (since S.2i3c1 that registration is in the SDK adapters, which the host still loads in
    that mode until S.2i3c2), so `sdk-free-baseline.json` is unchanged.

  Nothing here exists to keep anything importable into Dataverse. Pinning found two behaviours that were not listed, now rows of the
  [known issues](../../known-issues.md#known-issues): the job of an asynchronous step whose `Target` is an early-bound entity fails in
  the worker, and a `Create` input parameter the message does not declare does not reach the steps.
- **The counts, the cost and the perf gate** (S.2i3b3b). The counted files stay at 42 (`Xrmd.Pipeline` 18) and the wrapper baseline
  goes from 26 to 21 (`AsyncOperationQueue.cs`, `AsyncOperationWorker.cs`, `DeltaQuery.cs`, `ExecuteWorkflowMessage.cs` and
  `ModelRequestChain.Sdk.cs` leave it); `sdk-free-assemblies.json` and `sdk-free-baseline.json` are unchanged. Trial builds, not
  committed: with 906 marks in the counted files, the only site outside them in `src/` is `Program.cs` (51, 53); in the tests, the
  serializer's renamed members are reached only by `AsyncJobDataTests`. `AsyncContextSerializer.cs` is 280 lines (278 before),
  `AsyncJobData.cs` 65, `IChainEdge.cs` 288 (230) and `PipelineExecutor.Sdk.cs` 653 (609). The cost is one interface call per job
  written or read, per ExecuteWorkflow with arguments and per delta page that is not a model page; no conversion is added or moved. No
  timing test covers these paths. The shard timings were refreshed from PR #536's run. The budget is the CI integration shards: sum at
  most 231:59 and slowest shard at most 43:05 (PR #536's run, plus 10%). The CI integration shards of PR #540 took 203:28 in all, the
  slowest 38:26.
- **The twin pins** (S.2i3b3b, Decision 9). Three pins in `tests/fixtures/async-data-twin/` were written on the code before the move,
  in `AsyncDataTwinTests`. They read the same after it, on SQL Server and on PostgreSQL:
  - `step-data.txt` (`Step_data_is_todays`): the stored `data` of an asynchronous step's job, whole, for a Create with plain values,
    an Update with an early-bound `Target`, values outside the model set, a shared variable, a nested Create and a value that cannot
    be written (the 500 fault, no job row); then each job's run and what its step saw;
  - `job-data.txt` (`Job_data_is_todays`): `BulkDetectDuplicates` through the SDK entry with a query the model writer does not carry,
    through the model door with the model twins of the three kinds of query, and two payloads no reader reads: the stored `data`, the
    run and the duplicate records;
  - `helpers.txt` (`Helpers_are_todays`): ExecuteWorkflow through the model door with empty and non-empty arguments.

  `step-data.txt` and `job-data.txt` hold stored bytes: a difference there is a change of the stored format, never a pin to rewrite.

S.2i3b3b is the second of the two parts of S.2i3b3, so S.2i3b3 and S.2i3b are done.

### The Microsoft SDK adapters project and the host's SDK registration (S.2i3c1)

S.2i3c1 is the first of the five parts of S.2i3c. A new project, `Xrmd.Sdk.Adapters`, holds the host's registration of the Microsoft
SDK services and their start. The host does not reference its assembly: `Xrmd.Sdk.Adapters.dll` ships beside `Xrmd.Host.dll` and the
host loads it by path at startup. `XrmdHost.cs` leaves the counted files, and `Program.cs` reaches no member of them any more. Every
service, lifetime, answer, text, fault order, trace row, log line and stored byte is what it was, in both kinds of organization; the
only new behaviour is the refusal of a host whose adapters are missing or cannot be loaded.

- **The scope and the split** (S.2i3c1, Decision 1). Measured before the work with the rules of `SdkUsageTests`, the tree had 42
  counted files (Abstractions 6, Core 3, Host 1, Metadata 9, Pipeline 18, Query 1, Solution 1, Workflows 3), 31 of them under
  `src/*/Sdk/`. With every type and member with an access modifier of those files marked obsolete, a trial build found sites outside
  them only in `Program.cs` (`AddXrmd`, `UseXrmdAsync`): `XrmdHost.cs` was the one file through which the product reached the
  counted files. So the host's SDK registration leaves it first, then organizations on the xrmverse SDK get their own services, then
  the counted files move, top-down:
  - S.2i3c1 (this part): the project, its contract, the shipping by path, the loader and its refusal, and the host's SDK
    registrations;
  - S.2i3c2: organizations on the xrmverse SDK get a model implementation or an explicit refusal where the adapters register an SDK
    service, and the host loads the adapters only in organizations on the Microsoft SDK;
  - S.2i3c3: the Workflows and Core counted files move into the adapters;
  - S.2i3c4: the Pipeline counted files move;
  - S.2i3c5: the Solution, Query, Metadata and Abstractions counted files move, so S.2i3c is done.
- **The contract** (S.2i3c1, Decision 2). `src/Xrmd.Abstractions/SdkAdaptersEntry.cs` (namespace `Xrmd.Abstractions`; it names no
  SDK type) holds `ISdkAdapters`, with `AddServices(IServiceCollection)` (the services of an organization on the Microsoft SDK) and
  `Start()` (the SDK's start-up work, before any database work), and the assembly attribute `SdkAdaptersEntryAttribute(Type entry)`,
  which names the adapters' `ISdkAdapters` type. No package is added.
- **The project and the folder rule** (S.2i3c1, Decision 3). `src/Xrmd.Sdk.Adapters/Xrmd.Sdk.Adapters.csproj` references
  `Xrmd.Abstractions`, `Xrmd.Pipeline`, `Xrmd.Core` and `Xrmd.Workflows` and no package: the SDK compile reference comes through
  `Xrmd.Abstractions`, as for every product project. Its entry is `SdkAdapterServices` in `Host/SdkAdapterServices.cs` (namespace
  `Xrmd.Sdk.Adapters`, public parameterless constructor). A file that moves into the project in a later part goes to
  `src/Xrmd.Sdk.Adapters/<origin project without "Xrmd.">/<its path in that project>` and keeps its namespace; this part's file comes
  from the host, hence `Host/`. `ArchitectureTests.Only_the_host_references_the_adapters_and_not_their_assembly` checks that only the
  host references the project, without its assembly, and that the project has no package reference.
- **Shipping by path** (S.2i3c1, Decision 4). `Xrmd.Host.csproj` references the project with `ReferenceOutputAssembly="false"` and
  copies its output beside the host's: `Xrmd.Sdk.Adapters.dll` is in the build output and the publish folder, so in `/app` in the
  image, and it is not in the host's `deps.json`. A project that references the host (the test projects) gets the file too.
  `docker/Dockerfile` copies the project file for the restore stage. The assembly is our own code, Apache-2.0, and holds no
  Microsoft assembly; `eng/check-no-sdk.sh` stays green on the published host and the image.
- **The loader and the refusal** (S.2i3c1, Decision 5). `SdkAdaptersLoader.Load(folder)` (internal, `src/Xrmd.Host`) loads
  `<folder>/Xrmd.Sdk.Adapters.dll` into the default load context, reads the entry the attribute names and makes one instance per folder:
  every host of a process that runs from the same folder shares it, and a test host whose folder also lists the file loads the same
  assembly. These two reflection calls are the only product reflection the part adds. A missing file, or a file that is not an
  assembly or cannot be loaded (and a `FileNotFoundException`, for a file removed after the existence check), throws
  `SdkAdaptersMissingException`; the host then writes
  `This host cannot start: its SDK adapters (<path>) are missing or cannot be loaded. Reinstall xrmverse: the server image ships them next to Xrmd.Host.dll.`,
  no stack trace, and exits with code 3, before any start-up database work (no database is created or written), as the other start-up refusals do. An assembly that names no
  entry is a build fault (`InvalidOperationException`). `AddXrmd` calls `AddServices` where the SDK registrations were, and
  `UseXrmdAsync` calls `Start` where the SDK's known types were initialized.
- **The registrations** (S.2i3c1, Decision 6). `SdkAdapterServices.AddServices` holds the host's former SDK lines, unchanged and in
  the same relative order, with their comments: the plug-in loader and its inspector, the webhook sender and `IWebhookSender`, the
  plug-in runner, the custom activity host, the step host, the chain's edge and the SDK `IOrganizationService` of a request scope.
  `Start()` holds `PluginAssemblyLoader.Initialize()`. Each of these nine service types has exactly one descriptor in the host, so
  grouping them changes the order of no two descriptors of one service type. The webhook timeout check stays in the host for every
  organization and leaves the SDK file: `PipelineOptions.IsValidWebhookTimeout(TimeSpan)` and
  `PipelineOptions.WebhookTimeoutOutOfRange` replace `WebhookSender.IsValidTimeout` and `WebhookSender.TimeoutOutOfRange`, with the
  same body and text. `XrmdHost.cs` names no SDK type any more.
- **Both kinds of organization** (S.2i3c1, Decision 7). Nothing branches on the SDK mode that did not before.
  - An organization on the Microsoft SDK gets the same services, lifetimes and factories and the same start, the SDK's known types
    initialized at the same point, before any database work.
  - An organization on the xrmverse SDK still loads the adapters (until S.2i3c2 they are the only provider of those services) and is
    still refused at start: the same `sdk-free:` line and `This build cannot run an organization on the xrmverse SDK yet: … still
    needs the Microsoft SDK` text, exit 3. The component named is still `Xrmd.Host.XrmdHost.AddXrmd`: `SdkFreeResolver` names the
    first xrmd method on the stack outside its own namespace and outside the adapters' namespace, so it names the product code that
    reached the adapters. `sdk-free-baseline.json` is unchanged (`host-start` still fails).

  Nothing here exists to keep anything importable into Dataverse, and no row of the known issues changes.
- **The counters** (S.2i3c1, Decision 8). In `sdk-usage-baseline.json`, `Xrmd.Host` (1) leaves and `Xrmd.Sdk.Adapters` (1) joins: 42
  counted files in all. The adapters are the destination of every counted file, so during S.2i3c their count is the only one that
  grows, and the total only goes down. The wrapper baseline stays at 21. `Xrmd.Host` no longer references the SDK and leaves
  `sdk-free-assemblies.json` (7 assemblies); `SdkFreeProbeTests` requires `Xrmd.Sdk.Adapters` among the assemblies that reference
  the SDK and compares the others with the baseline, since the adapters are the assembly that references the SDK at the end.
- **The counts, the cost and the perf gate** (S.2i3c1). The same trial build at the end (898 marks in the 42 counted files) finds no
  site outside them in `src/`. `XrmdHost.cs` is 541 lines (562 before), `SdkAdapterServices.cs` 55, `SdkAdaptersLoader.cs` 50 and
  `SdkAdaptersEntry.cs` 24. The cost is one assembly load and one interface call per process start (and per in-process test host); no
  request path changes and no timing test covers the start. The shard timings were refreshed from PR #540's run. The budget is the CI
  integration shards: sum at most 223:48 and slowest shard at most 42:16 (PR #540's run, plus 10%).
- **The twin pins** (S.2i3c1, Decision 10). Four pins in `tests/fixtures/sdk-adapters-twin/` were written on the code before the
  move, in `HostRegistrationTwinTests`. They read the same after it, on SQL Server and on PostgreSQL:
  - `registrations.txt` (`Registrations_are_todays`): every descriptor of the host's services after `AddXrmd()`, for SQL Server and
    PostgreSQL storage, sorted by service type, each type written without its assembly so that the file holds while later parts move
    types between assemblies;
  - `webhook-timeout.txt` (`Webhook_timeout_refusal_is_todays`): a zero, a too large and a valid `Pipeline:WebhookTimeout`;
  - `sdk-free-start.txt` (`Sdk_free_start_is_todays`): the start of the published host in an organization on the xrmverse SDK, its
    exit code and its `sdk-free:` and `This build cannot run` lines (retired in S.2i3c2: the host now starts);
  - `published-files.txt` (`Published_files_are_todays`): the `Xrmd.*` files of the published host, the adapters' own files aside
    (`SdkAdaptersTests` proves those, with the refusals above).

S.2i3c1 is the first of the five parts of S.2i3c.

### The xrmverse SDK's own services, and an organization on the xrmverse SDK that starts (S.2i3c2)

S.2i3c2 is the second of the five parts of S.2i3c. An organization on the xrmverse SDK gets services of its own where the SDK
adapters register Microsoft SDK ones: a model chain edge, a model webhook sender, and explicit refusals for the plug-in step host,
the custom activity host and the plug-in assembly inspector. The host loads `Xrmd.Sdk.Adapters` only in organizations on the
Microsoft SDK, so the process of an organization on the xrmverse SDK starts, with no Microsoft assembly loaded, also from a folder
without `Xrmd.Sdk.Adapters.dll`. An organization on the Microsoft SDK keeps every service, lifetime, factory, answer, text, fault
order, trace row, log line (and its category), stored byte and start-up line it had.

- **The scope** (S.2i3c2, Decision 1). Of the nine service types the adapters register, five are used outside the counted files:
  `IChainEdge` (the executor, `OrganizationService`, the job data, the queue, custom APIs, bulk duplicate detection, change pages,
  `ExecuteWorkflow`), `IPluginStepHost` and `IWebhookSender` (the executor), `ICustomActivityHost` (the workflow engine, authoring,
  background jobs, hooks) and `IPluginAssemblyInspector` (the registration checks and the doctor). The other four
  (`PluginAssemblyLoader`, `WebhookSender`, `PluginRunner`, `IOrganizationService`) are used only by counted files, so an organization
  on the xrmverse SDK needs no counterpart of them. A trial that only skipped the adapters in mode `none` started the host and
  answered `/healthz` and `GET EntityDefinitions`; `WhoAmI` and the record requests answered 500 for want of `IPluginStepHost`. So
  nothing at start-up needed the Microsoft SDK once the adapters were skipped: the five services were what the requests lacked.
- **Each kind's services** (S.2i3c2, Decision 2). `SdkFreeServices.AddServices` (internal, `src/Xrmd.Host/SdkFreeServices.cs`)
  registers, in the adapters' relative order: `IPluginAssemblyInspector` as `SdkFreePluginAssemblyInspector` (singleton),
  `IWebhookSender` as a `ModelWebhookSender` factory (singleton), `ICustomActivityHost` as `SdkFreeCustomActivityHost` (scoped),
  `IPluginStepHost` as `SdkFreePluginStepHost` (scoped) and `IChainEdge` as `ModelChainEdge` (singleton). `AddXrmd` calls it in mode
  `none` and `SdkAdaptersLoader.Load(...).AddServices` otherwise, at the same place; `UseXrmdAsync` calls the adapters' `Start()`
  only in mode `standard`. These are the only two lines of the host that branch on the mode for the services; the model services
  never test the mode. The adapters' inspector factory lost its branch for mode `none` and is now the plug-in loader.
- **The model chain edge** (S.2i3c2, Decision 3). `ModelChainEdge` (`src/Xrmd.Pipeline/Sandbox/ModelChainEdge.cs`) gives, for each
  member of `IChainEdge`, the model answer that the SDK edge's result reads in as. A model value has no twin, except a record the
  chain read as a step image, so a step still gets its images. Images, the core call and the custom API completion follow the SDK
  edge's rules on the model (a declared response property of the wrong type is `CustomApiResponseTypeMismatch`; undeclared ones are
  dropped and missing ones get their default). The responses of a custom action, `ExecuteWorkflow`, `Upsert`, the bulk messages
  (an `UpsertMultiple`'s `Results` is an array of model `Upsert` responses) and `SetState` are model `Response`s; a workflow's set
  state step becomes the same Update on the model, with the same refusal texts for a missing or mistyped parameter. Requests are
  registered with their chain in a weak table; a request registered with another chain is the SDK edge's
  `InvalidOperationException`. A job query is written with `QueryXml` when `ModelSet.CanCarry(QueryDefinition)` (new) holds. What
  only the SDK serializer could carry (a webhook context or a step job's context outside the model set, step and job data the SDK
  serializer wrote) throws `SerializationException`, which its callers already turn into their existing faults (a webhook step's
  final 500, an asynchronous step's 500 when it is queued, a job that fails without a retry when its data is read). The summaries of `IChainMirror`, `IChainEdge`, `IChainEntry`, `ModelRequestChain` and
  `PipelineExecutor` name both edges.
- **The webhook split** (S.2i3c2, Decision 4). The HTTP delivery leaves the SDK file: `WebhookPost` (internal) holds the post, the
  retry, the authentication, the safe URL and the log lines, moved unchanged, under the log category
  `Xrmd.Pipeline.Webhooks.WebhookSender` in both kinds. `WebhookBody.Build` writes the model body and trims it to
  `WebhookBody.SizeLimit` (262144 bytes), which replaces `WebhookPayload.SizeLimit`; a context outside the model set throws
  `SerializationException`. `WebhookSender` keeps its members over a `WebhookPost`; `ModelWebhookSender` is the sender of an
  organization on the xrmverse SDK. A delivery has the same headers, body bytes, trimming, retry, fault text and log lines in both
  kinds.
- **The refusing hosts** (S.2i3c2, Decision 5). Registration, import and migration already refuse plug-in assemblies and custom
  workflow activities in an organization on the xrmverse SDK, so no such step or activity exists there. A host reached anyway
  refuses with an existing text: `SdkFreePluginStepHost` throws the plug-in assembly refusal (`0x80090900`, 400);
  `SdkFreeCustomActivityHost` throws the custom activity fault with the workflow parser's text for such a step, and reads no
  arguments. The fault's body moved from `CustomActivityRunner` to `CustomActivityFault.Of`.
- **The doctor** (S.2i3c2, Decision 6). The plug-in assembly checks also catch the inspector's refusal: in an organization on the
  xrmverse SDK, a `pluginassembly` row is reported as the check `pluginAssembly:<name>` with status error and the refusal's text,
  and every other check is still reported.
- **Both kinds of organization** (S.2i3c2, Decision 7).
  - Microsoft SDK: the same nine services, lifetimes and factories (`registrations.txt` unchanged), the same start, answers and
    stored bytes. A missing adapters file is still refused with exit code 3; that refusal is now theirs only.
  - xrmverse SDK: five model services, no adapters loaded, no Microsoft assembly at start. Every in-process answer, stored row and
    webhook delivery of the pins below is unchanged. Every refusal is explicit.

  Nothing here exists to keep anything importable into Dataverse. The known issues' row of organizations on the xrmverse SDK now
  says that they start.
- **The start, the probe and the resolver** (S.2i3c2, Decision 8). The start-refusal pin `sdk-free-start.txt` and its fact retired in
  a commit of their own, before the switch; `SdkFreeHostTests.Host_in_sdk_free_mode_starts_without_the_adapters` replaces the
  refusal's fact: a copy of the published host without `Xrmd.Sdk.Adapters.dll`, in mode `none`, answers `/healthz`, prints no
  `sdk-free:`, `This build cannot run` or `Unable to resolve service` line and no stack trace, and records `none` in the database.
  `SdkAdaptersTests.A_host_without_the_adapters_refuses_to_start` runs on mode `standard` only. Every step of the SDK-free probe's
  tour now passes in mode `none`, on SQL Server and on PostgreSQL, so `sdk-free-baseline.json` is `{"needsSdk": []}`: `host-start`,
  `healthz`, `admin-health`, `webapi-whoami`, `webapi-crud`, `webapi-metadata`, `query-odata`, `query-fetchxml`,
  `security-privilege`, `webhook`, `workflow`, `custom-api`, `solution-export-import`, `audit`, `files`, `mcp`, `web-admin`, `apps`,
  `workflow-studio` and `cli` left it. The probe in mode `none` also requires that the host's output holds no `sdk-free:` and no
  `Unable to resolve service` line. The probe covers its tour only: the modules still hold Microsoft SDK code until S.2i3c5, and a
  path outside the tour that still reaches it is refused by `SdkFreeResolver` (an `sdk-free:` line) and answers with an error.
  `SdkFreeResolver` no longer skips the adapters' frames: they are never loaded in mode `none`, so a frame of them there is named.
  Its start-time message `This build cannot run an organization on the xrmverse SDK yet` stays as a safety net for a start that
  would reach the Microsoft SDK; no start does today.
- **The counts, the cost and the perf gate** (S.2i3c2). The counters are unchanged: 42 counted files (the adapters 1), 21 in the
  wrapper baseline, the same `sdk-free-assemblies.json`; no product reflection is added. `ModelChainEdge.cs` is 465 lines,
  `WebhookPost.cs` 175, `ModelWebhookSender.cs` 53, `WebhookBody.cs` 31, `SdkFreeServices.cs` 35; `WebhookSender.cs` is 65 lines
  (195 before) and `XrmdHost.cs` 545 (541 before). The cost: the probe runs the whole tour on one published host in mode `none`;
  the model edge does less than the SDK edge; no timing test covers it. The shard timings were refreshed from PR #543's run. The
  budget is the CI integration shards: sum at most 208:31 and slowest shard at most 41:10 (PR #543's run, plus 10%).
- **The twin pins** (S.2i3c2, Decision 10). Two pins in `tests/fixtures/sdk-free-services-twin/` were written in
  `SdkFreeServicesTwinTests` on the code before the change, when the adapters' SDK services served an in-process organization on
  the xrmverse SDK. They read the same with the model services, on SQL Server and on PostgreSQL:
  - `answers.txt` (`Answers_of_an_organization_on_the_xrmverse_sdk_are_todays`): through the Web API, the record operations,
    upserts, a cascading delete, the bulk messages, a custom API called right and with a wrong type, `ExecuteWorkflow`, a workflow
    step that sets the state, a change page and its delta link, duplicate detection and its job's data, an asynchronous webhook
    step's job data and the plug-in assembly refusal;
  - `webhook.txt` (`Webhook_deliveries_are_todays`): for mode `standard` and mode `none`, a webhook delivery, a trimmed body and a
    receiver that answers 503 twice: the answer, each request received and every log line with its category.

  The S.2i3c1 pins `registrations.txt`, `webhook-timeout.txt` and `published-files.txt` are unchanged. The S.2i3c1 pins' README
  still says that S.2i3c2 pins the new start in a file of its own: it is proved by the fact above instead, and that README is not
  edited.

S.2i3c2 is the second of the five parts of S.2i3c.

### The Workflows and Core SDK files in the adapters (S.2i3c3)

S.2i3c3 is the third of the five parts of S.2i3c. The three counted files of `Xrmd.Workflows` (the custom activity runner, its
organization service factory and its context proxy) and the three of `Xrmd.Core` (the SDK record twins, the SDK metadata writes, the
organization service's SDK edge and `SdkOrganizationService`) move into `Xrmd.Sdk.Adapters`, namespaces kept. `Xrmd.Core` and
`Xrmd.Workflows` then hold no Microsoft SDK code, and their assemblies reference no SDK assembly. An organization on the Microsoft
SDK loads the moved code through the adapters and keeps every service, answer, text, fault order, trace row, log line (and its
category), stored byte and SDK response object it had; an organization on the xrmverse SDK never loads it.

- **The scope** (S.2i3c3, Decision 1). Measured before the work with the rules of `SdkUsageTests`, the tree had 42 counted files
  (Abstractions 6, Core 3, Metadata 9, Pipeline 18, Query 1, Sdk.Adapters 1, Solution 1, Workflows 3). Core's were
  `Sdk/CoreOperations.Records.Sdk.cs` (`CoreOperationsSdk`), `Sdk/MetadataOperations.Sdk.cs` (`MetadataOperationsSdk`) and
  `Sdk/OrganizationService.Sdk.cs` (`OrganizationServiceSdk`, `SdkOrganizationService`); Workflows' were
  `Custom/CustomActivityRunner.cs`, `Custom/WorkflowActivityServices.cs` and `Custom/WorkflowContextProxy.cs`. Outside them only the
  adapters' registrations and comments named their types, and the Core and Workflows files name no type of each other. A trial that
  moved the six files and changed nothing else failed only on internals (`CoreOperations.ServerValues` and the organization
  service's own, `CoreResponses`, `PipelineExecutor.MarkDoomed`); with the visibility below every `src` project built, and the tests
  compiled once three test projects referenced the adapters.
- **Where the files went** (S.2i3c3, Decision 2). By the folder rule of S.2i3c1:
  `src/Xrmd.Sdk.Adapters/Workflows/Custom/{CustomActivityRunner,WorkflowActivityServices,WorkflowContextProxy}.cs` and
  `src/Xrmd.Sdk.Adapters/Core/Sdk/{CoreOperations.Records.Sdk,MetadataOperations.Sdk,OrganizationService.Sdk}.cs`. Each move is a
  commit of pure renames (100% similarity): the move commits change no line; the runner's one change, its Authoring using, came with
  `CalleeArgument` (Decision 5).
- **Visibility** (S.2i3c3, Decision 3). `Xrmd.Pipeline` and `Xrmd.Core` give their internals to `Xrmd.Sdk.Adapters` (`MarkDoomed`
  and `CoreResponses`; the organization service's internal members and `CoreOperations.ServerValues`), and the adapters give theirs
  to `Xrmd.Workflows.Tests` (the runner's argument helpers) and `Xrmd.Integration.Tests` (`MetadataOperationsSdk.ModelRequestOf`).
  `Xrmd.Workflows` gives none. `Xrmd.Pipeline` still gives its internals to `Xrmd.Workflows`, since `ExecuteWorkflow` reads its
  input arguments through the executor's chain edge. No member's visibility changes and no product reflection is added.
- **The test projects and the one copy** (S.2i3c3, Decision 4). `tests/Xrmd.Workflows.Tests`, `tests/Xrmd.Integration.Tests` and
  `tests/Xrmd.WebApi.Tests` reference the adapters project. Among the product projects only the host references it, still without
  its assembly (`ArchitectureTests.Only_the_host_references_the_adapters_and_not_their_assembly` is unchanged). A test process that
  names a moved type loads `Xrmd.Sdk.Adapters.dll` from its own folder into the default load context, and the in-process host's
  `SdkAdaptersLoader.Load(AppContext.BaseDirectory)` gets that same assembly: one copy, whichever comes first. The published host
  is unchanged: the adapters are absent from `Xrmd.Host.deps.json` and loaded by path.
- **`CalleeArgument`** (S.2i3c3, Decision 5). The record moves, unchanged, from `Xrmd.Workflows.Authoring` to
  `src/Xrmd.Workflows/Engine/CalleeArgument.cs` (namespace `Xrmd.Workflows.Engine`), beside `ICustomActivityHost`, so the engine
  and the runner no longer import the authoring namespace. No serialized form names the type: its JSON and the authoring answers are
  unchanged.
- **Comments** (S.2i3c3, Decision 6). The Core files that named `Sdk/CoreOperations.Records.Sdk.cs`, `Sdk/MetadataOperations.Sdk.cs`
  or the organization service's edge name the new paths under `Xrmd.Sdk.Adapters/Core/Sdk/`; `OrganizationService.cs` names
  `OrganizationServiceSdk` and `SdkOrganizationService` as code, since a cross-reference to a type of another assembly would not
  resolve. `ICustomActivityHost` says that the runner is in the SDK adapters. Comments inside the moved files are untouched.
- **Both kinds of organization** (S.2i3c3, Decision 7).
  - Microsoft SDK: the same services (`registrations.txt` unchanged: it names types without their assembly), the same log
    categories (the runner's is still `Xrmd.Workflows.Custom.CustomActivityRunner`), answers, faults, trace rows and stored bytes;
    `published-files.txt` unchanged (`Xrmd.Core.dll` and `Xrmd.Workflows.dll` stay).
  - xrmverse SDK: the adapters are never loaded, so neither is the moved code; Core and Workflows compile without it. The probe's
    tour, `SdkFreeHostTests.Host_in_sdk_free_mode_starts_without_the_adapters` and `sdk-free-baseline.json` (`{"needsSdk": []}`)
    are unchanged.

  Nothing here exists to keep anything importable into Dataverse, and no row of the known issues changes.
- **The carries** (S.2i3c3, Decision 8). From S.2i3c2: `WebhookBody.Write(RemoteContext, int)` (internal) writes and trims the body,
  so each webhook body checks the model set once; the refusing hosts `SdkFreePluginStepHost` and `SdkFreeCustomActivityHost` return
  a faulted task of the same fault instead of throwing; `ModelChainEdge.ProjectImage` refuses a record the chain did not read as an
  image (`InvalidOperationException`, a server bug); the adapters' comments say "every organization on
  the Microsoft SDK"; the administrator manual says what a migration from Dataverse takes. The CLI's `--sdk-free` help says that a
  migration from Dataverse takes format 3 packages without Microsoft SDK plug-ins or custom workflow activities. The shard timings
  were refreshed from PR #547's run.
- **The counters** (S.2i3c3, Decision 9). In `sdk-usage-baseline.json`, `Xrmd.Workflows` (3) and `Xrmd.Core` (3) leave and
  `Xrmd.Sdk.Adapters` goes from 1 to 7: Abstractions 6, Metadata 9, Pipeline 18, Query 1, Sdk.Adapters 7, Solution 1, 42 in all. A
  project absent from the baseline has a baseline of 0, so any SDK use in Core or Workflows fails the counter. Both leave
  `sdk-free-assemblies.json` (`referenceSdk`: Abstractions, Metadata, Pipeline, Query, Solution). The wrapper baseline stays at 21.
  The SDK compile reference of Core and Workflows stays until S.2i3c5: it is not theirs but flows from `Xrmd.Abstractions`' package
  reference (`ExcludeAssets="runtime"`) to every project that references it, the adapters included, and the moved code compiles
  through it. Cutting it for Core and Workflows alone would cut it for the adapters too, or need an SDK package reference in their
  project files, which `ArchitectureTests.Dataverse_client_is_referenced_only_by_abstractions_and_schema` refuses; it goes with the
  adapters' own reference in S.2i3c5.
- **The twin pin** (S.2i3c3, Decision 10). `tests/fixtures/sdk-adapters-move-twin/custom-activity.txt`
  (`SdkAdaptersMoveTwinTests.Custom_activity_runs_are_todays`) was written on the code before the move, on the published host with
  the workflow SDK, where the adapters load by path: per case the answer, the rows the activity wrote, the trace rows, a background
  run's job end and every host output line of the categories `Xrmd.Workflows.Custom.` and `Xrmd.Pipeline.Tracing.`; the cases are a
  real-time run with mapped outputs, the context an activity sees in real time and in the background, a missing required input, an
  abort in real time and in the background, a crash, a swallowed service failure, `Stop` succeeded and canceled, an unregistered
  type, and a dry run of the authoring apply that reads an activity's arguments. It reads the same after the move, on SQL Server and
  on PostgreSQL. The public members of the moved Core types were already pinned (`org-service-edge-twin`, `core-edge-twin`,
  `core-row-golden`, `metadata-write-golden`), so no other pin is added. Every earlier pin is unchanged.
- **The counts, the cost and the perf gate** (S.2i3c3). 42 counted files (the adapters 7), 21 in the wrapper baseline, 5 assemblies
  in `referenceSdk`. The moved files keep their lines: `OrganizationService.Sdk.cs` 866, `MetadataOperations.Sdk.cs` 182,
  `CoreOperations.Records.Sdk.cs` 111, `CustomActivityRunner.cs` 372, `WorkflowContextProxy.cs` 163, `WorkflowActivityServices.cs`
  100; `CalleeArgument.cs` is 7. The cost: none measurable, the same code in another assembly and one more project reference in three
  test projects; no timing test covers it. The budget is the CI integration shards: sum at most 218:14 and slowest shard at most
  42:10 (PR #547's run, plus 10%).

S.2i3c3 is the third of the five parts of S.2i3c.

### The Pipeline SDK files in the adapters (S.2i3c4)

S.2i3c4 is the fourth of the five parts of S.2i3c. The 18 counted files of `Xrmd.Pipeline` (the plug-in sandbox, the SDK chain
edge, the SDK webhook sender and payload, the custom API checks, the asynchronous context serializer and its type allowlist, the
SDK boundary of the core, the SDK stage checks and merge stages) move into `Xrmd.Sdk.Adapters`, namespaces kept. `Xrmd.Pipeline`
then holds no Microsoft SDK code, and its assembly references no SDK assembly. An organization on the Microsoft SDK loads the moved
code through the adapters and keeps every answer, text, fault order, trace row, log line (and its category), stored byte, webhook
request and SDK response object it had; an organization on the xrmverse SDK never loads it.

- **The scope** (S.2i3c4, Decision 1). Measured before the work with the rules of `SdkUsageTests`, the tree had 42 counted files
  (Abstractions 6, Metadata 9, Pipeline 18, Query 1, Sdk.Adapters 7, Solution 1). Pipeline's were the 13 files of `Sdk/`
  (`CoreSdkBoundary.cs`, `EnvironmentVariableService.cs`, `MergeStages.Sdk.cs`, `PipelineExecutor.Sdk.cs`,
  `PluginAssemblyLoader.cs`, `PluginLogger.cs`, `PluginOrganizationService.cs`, `PluginRunner.cs`, `PluginServiceProvider.cs`,
  `SandboxCallGate.cs`, `StageChecks.Sdk.cs`, `TracingService.cs`, `XrmdPluginExecutionContext.cs`),
  `Async/AsyncContextSerializer.cs`, `CustomApis/CustomApiValidator.cs`, `Serialization/SdkTypeAllowlist.cs` and
  `Webhooks/{WebhookPayload,WebhookSender}.cs`: 3,760 lines, none a part of a partial type. Outside them no `src` code named
  their types, only comments, and they depend on each other and on the rest of the pipeline only, so the move compiles in one step.
  A trial that moved the 18 files and changed nothing else built every `src` project, through the pipeline's existing
  `InternalsVisibleTo` to the adapters, and failed only in three test projects, which then needed a reference to the adapters.
- **Where the files went** (S.2i3c4, Decision 2). By the folder rule of S.2i3c1: `src/Xrmd.Sdk.Adapters/Pipeline/Sdk/` (the 13
  files of `Sdk/`), `Pipeline/Async/AsyncContextSerializer.cs`, `Pipeline/CustomApis/CustomApiValidator.cs`,
  `Pipeline/Serialization/SdkTypeAllowlist.cs` and `Pipeline/Webhooks/{WebhookPayload,WebhookSender}.cs`. The move is one commit
  of 18 pure renames (100% similarity) with the project files and the baselines; it changes no line of the moved files.
  `src/Xrmd.Pipeline/Sdk/` is gone.
- **Visibility and the package** (S.2i3c4, Decision 3). `Xrmd.Pipeline` still gives its internals to `Xrmd.Sdk.Adapters`: the custom
  workflow activity runner and the plug-in organization service doom a transaction (`MarkDoomed`), the SDK chain edge enters the
  executor (`ExecuteEntryAsync`), the webhook sender posts through `WebhookPost` and `WebhookBody`, and the SDK stage checks and
  custom API checks share the bulk target and custom API rules. Its item for `Xrmd.Pipeline.RaceProbe` goes, since
  `AsyncContextSerializer.WarmUpSdk` moved. The adapters give their internals to `Xrmd.Pipeline.Tests` (the serializer's counters
  and views, the SDK chain edge and its entry, the custom API checks and the `WebhookSender` constructor that takes its
  `HttpMessageHandler`) and to `Xrmd.Pipeline.RaceProbe` (`AsyncContextSerializer.WarmUpSdk`), and their item for
  `Xrmd.Integration.Tests` now also covers `CoreResponses`, `SdkChainEdge.InnerRequest` and the internal members of
  `CoreSdkBoundary`. The `System.Reflection.MetadataLoadContext` package reference stays on `Xrmd.Pipeline`: only the moved plug-in
  assembly loader reads it, but the host references the adapters without their assembly, so the package reaches
  `Xrmd.Host.deps.json` through `Xrmd.Pipeline`, and the adapters take no package reference. No member's visibility changes and no
  product reflection is added.
- **The test projects and the one copy** (S.2i3c4, Decision 4). `tests/Xrmd.Pipeline.Tests`, `tests/Xrmd.Security.Tests` and
  `tests/Xrmd.Pipeline.RaceProbe` reference the adapters project; with the three of S.2i3c3, six test projects do. The reference of
  `Xrmd.Pipeline.Tests` has `ExcludeAssets="runtime"`: the adapters bring the packages of `Xrmd.Workflows` (CoreWF, Power Fx), and
  `WorkflowActivityResolveTests` needs a folder with no `System.Activities`, as on a host without CoreWF; the folder then holds
  `Xrmd.Sdk.Adapters.dll` and `Xrmd.Workflows.dll` but, as before the move, no CoreWF, Xaml or Power Fx assembly. A test process
  that names a moved type loads `Xrmd.Sdk.Adapters.dll` from its own folder into the default load context, and the in-process host's
  `SdkAdaptersLoader.Load(AppContext.BaseDirectory)` gets that same assembly; the race probe's child process loads the adapters from
  its own folder. Among the product projects only the host references the adapters, still without their assembly; the published host
  is unchanged.
- **Comments** (S.2i3c4, Decision 5). Every `<see cref>` outside the adapters whose target is a moved type or member became `<c>` of
  the same text, since a cross-reference to a type of an assembly the project does not reference does not resolve. `BulkTargets.cs`
  and `RegistrationValidator.cs` name `Xrmd.Sdk.Adapters/Pipeline/Sdk/MergeStages.Sdk.cs` and
  `Xrmd.Sdk.Adapters/Pipeline/Sdk/StageChecks.Sdk.cs`. Comments inside the moved files are untouched.
- **Both kinds of organization** (S.2i3c4, Decision 6).
  - Microsoft SDK: the same services (`registrations.txt` unchanged: it names types without their assembly), the same log
    categories (the plug-in runner's is still `Xrmd.Pipeline.Sandbox.PluginRunner`; `WebhookPost.LogCategory` is a constant),
    answers, faults, trace rows, job ends, webhook requests and stored bytes; `published-files.txt` unchanged (`Xrmd.Pipeline.dll`
    stays). The SDK assemblies are still loaded before the plug-in loader's static constructor runs, since the adapters' start
    still runs `SdkBootstrap` first.
  - xrmverse SDK: the adapters are never loaded, so neither is the moved code; the rest of the pipeline compiles without it. The
    probe's tour, `SdkFreeHostTests.Host_in_sdk_free_mode_starts_without_the_adapters`, `sdk-free-baseline.json`
    (`{"needsSdk": []}`) and `sdk-free-services-twin` (the model webhook sender, the refusing hosts) are unchanged.

  Nothing here exists to keep anything importable into Dataverse, and no row of the known issues changes.
- **The carries** (S.2i3c4, Decision 7). From S.2i3c3: the S.2i3c3 section says that its move commits change no line and what the
  core gives the adapters, and the Core project file says why; the facts of `SdkFreeHostsTests` start each refusing host's run once;
  a paragraph of the administrator manual is wrapped again; the project status says that the `Xrmd.Core` and `Xrmd.Workflows`
  assemblies no longer reference the SDK; the twin pin below has a plug-in timeout case; the pull request named the measured CI
  numbers. The shard timings were refreshed from PR #549's run.
- **The twin pin** (S.2i3c4, Decision 8). `tests/fixtures/sdk-adapters-pipeline-twin/plugin-runs.txt`
  (`SdkAdaptersPipelineTwinTests.Plugin_runs_are_todays`) was written on the code before the move, on the published host with the
  workflow SDK, where the adapters load by path, with the asynchronous worker on and a plug-in timeout of 12 s. Everything is
  registered and read through the Web API. Per case it holds the answer, the rows the case wrote, the new trace rows, an
  asynchronous step's job end, the requests a webhook receiver of the test got, and every host output line of the categories
  `Xrmd.Pipeline.Sandbox.`, `Xrmd.Pipeline.Tracing.`, `Xrmd.Pipeline.Webhooks.`, `Xrmd.Pipeline.PipelineExecutor` and
  `Xrmd.WebApi.ODataErrorMiddleware`. The cases: a stage-20 attribute set, a record created through the plug-in's own organization
  service, a context dump with a pre and a post image, an environment variable read, an invalid-plug-in fault, a crash, an
  asynchronous step, a webhook, a custom API echo, a custom API output of the wrong type, and the plug-in timeout. It reads the same
  after the move, on SQL Server and on PostgreSQL. Every earlier pin is unchanged.
- **The counters** (S.2i3c4, Decision 9). In `sdk-usage-baseline.json`, `Xrmd.Pipeline` (18) leaves and `Xrmd.Sdk.Adapters` goes
  from 7 to 25: Abstractions 6, Metadata 9, Query 1, Sdk.Adapters 25, Solution 1, 42 in all. A project absent from the baseline has
  a baseline of 0, so any SDK use in Pipeline fails the counter. Pipeline leaves `sdk-free-assemblies.json` (`referenceSdk`:
  Abstractions, Metadata, Query, Solution). The wrapper baseline stays at 21. The SDK compile reference of Pipeline stays until
  S.2i3c5, as Core's and Workflows' did in S.2i3c3: it flows from `Xrmd.Abstractions`' package reference (`ExcludeAssets="runtime"`)
  to every project that references it, the adapters included, and the moved code compiles through it; it goes with the adapters'
  own reference in S.2i3c5.
- **The probe** (S.2i3c4, Decision 10). `CoreSdkBoundaryTests.No_sdk_extension_methods_on_the_core` scanned the pipeline assembly
  for SDK extension methods, which would pass with nothing to find once `CoreSdkBoundary` moved; it scans the pipeline's and the
  adapters' assemblies, with the same assertion. No other probe reads a moved file or looks up a moved type by name.
- **The counts, the cost and the perf gate** (S.2i3c4). 42 counted files (the adapters 25), 21 in the wrapper baseline, 4
  assemblies in `referenceSdk`. The moved files keep their 3,760 lines. The cost: none measurable for the moved code, the same code
  in another assembly and one more project reference in three test projects; the pin adds one published-host class, about a
  minute, 12 s of it the timeout case; no timing test covers it. The budget is the CI integration shards: sum at most 217:17 and
  slowest shard at most 43:49 (PR #549's run, plus 10%).

S.2i3c4 is the fourth of the five parts of S.2i3c.

### The last SDK files in the adapters and their own SDK reference (S.2i3c5)

S.2i3c5 is the last of the five parts of S.2i3c. The 17 counted files left outside the adapters (`Xrmd.Abstractions` 6,
`Xrmd.Metadata` 9, `Xrmd.Query` 1, `Xrmd.Solution` 1: the SDK records, queries, messages and remote context, the mirror, the request
hints' SDK overloads, the metadata serializer and bridge, the SDK metadata view and its twins, the SDK half of the `QueryExpression`
reader and the SDK half of the metadata request rules) and `SdkProperty`, the SDK property setter that only they use, move into
`Xrmd.Sdk.Adapters`, namespaces kept. Then `Microsoft.PowerPlatform.Dataverse.Client` leaves `Xrmd.Abstractions` and `Xrmd.Schema` and
becomes a compile-only package reference of `Xrmd.Sdk.Adapters`, the only product project that compiles against the SDK. An
organization on the Microsoft SDK loads the moved code through the adapters and keeps every answer, text, fault, row, log line and SDK
object it had; an organization on the xrmverse SDK never loads it.

- **The scope** (S.2i3c5, Decision 1). Measured before the work with the rules of `SdkUsageTests`, the tree had 42 counted files
  (Abstractions 6, Metadata 9, Query 1, Sdk.Adapters 25, Solution 1). Outside the adapters they were
  `Abstractions/Sdk/{RequestHints.Sdk,SdkMessages,SdkMirror,SdkQueries,SdkRecords,SdkRemoteContext}.cs`,
  `Metadata/{MetadataSerializer,SdkMetadataBridge}.cs`, the seven files of `Metadata/Sdk/`, `Query/Sdk/QueryExpressionReader.cs` and
  `Solution/Sdk/MetadataRequestRules.Sdk.cs`: 3,600 lines, none a part of a partial type. `Metadata/SdkProperty.cs` names no SDK
  namespace, so it is not counted, but only moved files call it, so it moved with them. A trial that moved the 18 files and changed
  nothing else built every `src` project but the adapters, which failed only on internals of the origin projects; with the
  visibility items below the whole solution built with no warning, and a second trial that moved the package reference did too.
- **Where the files went** (S.2i3c5, Decision 2). By the folder rule of S.2i3c1: `src/Xrmd.Sdk.Adapters/Abstractions/Sdk/` (the six),
  `Metadata/{MetadataSerializer,SdkMetadataBridge,SdkProperty}.cs`, `Metadata/Sdk/` (the seven), `Query/Sdk/QueryExpressionReader.cs`
  and `Solution/Sdk/MetadataRequestRules.Sdk.cs`. The move is one commit of 18 pure renames (100% similarity) with the project files
  and the baselines; it changes no line of the moved files. `src/Xrmd.Metadata/Sdk/`, `src/Xrmd.Query/Sdk/` and
  `src/Xrmd.Solution/Sdk/` are gone; `src/Xrmd.Abstractions/Sdk/` keeps `MetadataTwins`, `SdkAssemblyResolver`, `SdkFolder`,
  `SdkFreeResolver`, `SdkMode`, `SdkPackage` and `SdkRecord`, none of which names an SDK type.
- **Visibility** (S.2i3c5, Decision 3). `Xrmd.Abstractions` gives its internals to `Xrmd.Sdk.Adapters` instead of `Xrmd.Metadata`
  (the mirror's metadata hook, `MetadataTwins`, which the bridge installs and the mirror reads); `Xrmd.Query` gives them to the
  adapters for the reader's refusals, and `Xrmd.Solution` for the metadata request rules' internal members and
  `ExportedSettings.AttributeDefaults`. `Xrmd.Metadata` no longer gives its internals to six test projects (their items were unused
  once the SDK view moved); its item for `Xrmd.Solution` stays, for the metadata store's internal members. The adapters give their
  internals to `Xrmd.Core.Tests`, `Xrmd.Query.Tests`, `Xrmd.Security.Tests` and `Xrmd.WebApi.Tests` (`SdkMetadataView.ModelOf`,
  which the test fakes of `IMetadataStore` call, and `SdkTwin`) and to `Xrmd.Metadata.Tests` (`SdkViewCache`,
  `ComputedColumnRulesSdk.ValidateDefinition` and the other internals of the moved metadata code); their item for
  `Xrmd.Integration.Tests` now also covers the internals of the moved converters, `SdkTwin` among them. No member's visibility
  changes and no product reflection is added.
- **The test projects** (S.2i3c5, Decision 4). `tests/Xrmd.Audit.Tests`, `tests/Xrmd.Core.Tests`, `tests/Xrmd.Metadata.Tests`,
  `tests/Xrmd.Query.Tests`, `tests/Xrmd.Solution.Tests` and `tests/Xrmd.Schema.Tests` reference the adapters project, with no
  `ExcludeAssets` (none of them checks its own folder for the absence of CoreWF); with the six of S.2i3c3 and S.2i3c4, twelve test
  projects do. A test process that names a moved type loads `Xrmd.Sdk.Adapters.dll` from its own folder. Among the product projects
  only the host references the adapters, still without their assembly.
- **The mirror's metadata hook and its installer** (S.2i3c5, Decision 5). `MetadataTwins` stays in `Xrmd.Abstractions`. The bridge's
  module initializer, which installs the converter, is now the adapters' module's, the same module as the mirror's, so the converter
  is installed before the mirror first runs in both kinds of host. `MetadataTwins.Installer`, the fallback by name, is
  `"Xrmd.Metadata.SdkMetadataBridge, Xrmd.Sdk.Adapters"`; its comments name the bridge's module, and the summaries of three facts of
  `SdkMirrorMetadataTests` too, with no assertion changed.
- **The probes** (S.2i3c5, Decision 6). Two metadata tests read the seed resources from `typeof(MetadataSerializer).Assembly`, which
  would have read nothing once the serializer moved; before the move they read `typeof(SystemSeed).Assembly`, the same assembly
  then. A source-text probe of the solution project, which expected its `Sdk/` folder to hold the file kept until S.2i3, expects it
  empty. No other probe reads a moved file or looks up a moved type by name.
- **The package** (S.2i3c5, Decisions 7 and 8). `Xrmd.Sdk.Adapters` references `Microsoft.PowerPlatform.Dataverse.Client` 1.2.27 with
  `ExcludeAssets="runtime"`; `Xrmd.Abstractions` and `Xrmd.Schema` no longer reference it. `Xrmd.Abstractions` keeps the open-source
  runtime dependencies of the SDK and the pinned patches of its transitive packages, which reach `Xrmd.Host.deps.json` through it.
  `Xrmd.Schema` has had no SDK code since S.2h3a and keeps no SDK reference. Of the built product assemblies only
  `Xrmd.Sdk.Adapters.dll` references an SDK assembly. Nothing ships differently: the published host has the same files and a
  byte-identical `Xrmd.Host.deps.json` before and after the package moved, and no Microsoft SDK assembly. The repository rules say
  so: the package may be referenced only by the adapters under `src/`, the adapters' one package is the SDK, compile-only, and the
  pinned version is read from the adapters' project; the tests keep their runtime reference in `tests/Directory.Build.props`.
- **The counters** (S.2i3c5, Decision 9). `sdk-usage-baseline.json` holds `Xrmd.Sdk.Adapters` 42 only, 42 in all, so every other
  project has a baseline of 0. `sdk-free-assemblies.json` holds an empty `referenceSdk`: the built Abstractions, Metadata, Query and
  Solution assemblies reference no SDK assembly. The wrapper baseline stays at 21.
- **Both kinds of organization** (S.2i3c5, Decision 10).
  - Microsoft SDK: the same services (`registrations.txt` unchanged), answers, faults, rows, log lines, metadata and query objects and
    stored bytes; `published-files.txt` unchanged (the four origin assemblies stay). The SDK assemblies are still loaded before any
    SDK type is touched, since the adapters' start runs `SdkBootstrap` first.
  - xrmverse SDK: the adapters are never loaded, so neither is the moved code, and `Xrmd.Abstractions`, `Xrmd.Metadata`,
    `Xrmd.Query`, `Xrmd.Solution` and `Xrmd.Schema` no longer even compile against the SDK. The probe's tour,
    `SdkFreeHostTests.Host_in_sdk_free_mode_starts_without_the_adapters`, `sdk-free-baseline.json` (`{"needsSdk": []}`) and
    `sdk-free-services-twin` are unchanged.

  Nothing here exists to keep anything importable into Dataverse. The pin below shows a difference that was there before the move;
  it is now a row of the known issues (a step's change to the query of a Web API read).
- **The carries** (S.2i3c5, Decision 11). From S.2i3c4: the S.2i3c4 section says that the pull request named the measured CI numbers;
  two project file comments and a comment of `BulkTargets.cs` name the moved code as it is; the webhook port setting is given only to
  the published host of the pipeline pin; the pipeline pin's helpers were tidied, with its file unchanged. The shard timings were
  refreshed from PR #550's run.
- **The twin pin** (S.2i3c5, Decision 12). `tests/fixtures/sdk-adapters-metadata-twin/plugin-calls.txt`
  (`SdkAdaptersMetadataTwinTests.Plugin_calls_are_todays`) was written on the code before the move, on the published host with the
  workflow SDK, where the adapters load by path. Everything is registered and read through the Web API. Per case it holds the
  answer, for a query each row of the answer, the rows the case wrote and every host output line of the categories
  `Xrmd.Pipeline.Sandbox.`, `Xrmd.Pipeline.PipelineExecutor` and `Xrmd.WebApi.ODataErrorMiddleware`. The cases: a step that edits
  the Web API's query of a `GET` and one that replaces it with a `FetchExpression`, a context dump of that query and its rows, WhoAmI
  and metadata reads (RetrieveEntity, RetrieveAttribute) through a plug-in's organization service, a Create and a `QueryExpression`
  RetrieveMultiple through it, and a fault the plug-in catches. It reads the same after the move and after the package moved, on SQL
  Server and on PostgreSQL. Every earlier pin is unchanged.
- **Comments** (S.2i3c5, Decision 13). Every `<see cref>` outside the adapters whose target is a moved type became `<c>` of the same
  text (`MetadataTwins.cs` and `ExportedSettings.cs`); the other mentions name types and namespaces that did not change. Comments
  inside the moved files are untouched.
- **The counts, the cost and the perf gate** (S.2i3c5). 42 counted files, all in the adapters, 21 in the wrapper baseline, no
  assembly in `referenceSdk`. The moved files keep their 3,600 lines. The cost: none measurable for the moved code, the same code in
  another assembly, and six more test projects that copy the adapters and their packages into their folders. Through the
  adapters they also reference `Xrmd.Core`, so `Xrmd.Files`' SkiaSharp native assets (about 470 MB per folder for every
  operating system, the Windows `libSkiaSharp.dll` and `.pdb` files most of it) came into six more folders, 2.6 GB more for a
  Debug build of the solution, enough to fill the CI runner's disk. `tests/Directory.Build.props` therefore leaves the native
  assets of other operating systems out of every test folder (target `XrmdDropForeignNativeAssets`; a test runs only where it was
  built): a Debug build of the solution takes 3.9 GB, against 5.7 GB before S.2i3c5. The product outputs are untouched. The pin adds one
  published-host class, about a minute; no timing test covers it. The budget is the CI integration shards: sum at most 219:27 and
  slowest shard at most 45:36 (PR #550's run, plus 10%).

S.2i3c5 is the last of the five parts of S.2i3c, so S.2i3c and S.2i3 are done.

### The final probe and the xrmverse SDK out of experimental (S.2i4)

S.2i4 is the last part of S.2i. The SDK-free probe and the SDK usage check reach their final state, with no fixture: the tour must
pass in full in an organization on the xrmverse SDK, only `Xrmd.Sdk.Adapters` may reference the Microsoft SDK among the published
assemblies, and only files under `src/Xrmd.Sdk.Adapters/` may use the SDK namespaces. The four shrink-only baselines
(`sdk-free-baseline.json`, `sdk-free-assemblies.json`, `sdk-usage-baseline.json`, `sdk-wrapper-baseline.json`) are deleted.
Organizations on the xrmverse SDK (`server init --sdk-free`, `server org add --sdk-free`, `ORG_<ORG>_SDK_MODE=none`) are no longer
marked experimental. Every answer, exit code, stored byte and loaded assembly stays as it was; only the label and the texts that
carried it change.

- **The scope** (S.2i4, Decision 1). Before the work, `sdk-free-baseline.json` held no step, `sdk-free-assemblies.json` no assembly,
  `sdk-usage-baseline.json` the adapters' 42 files only, and the wrapper baseline 21 files, none of which can reach an SDK type: no
  product project but the adapters compiles against the SDK, and only the host references the adapters, without their assembly.
  The probe and two repository test classes were the only readers of the four files. The label was carried by the `--sdk-free`
  help of `server init` and `server org add`, the comment above `XRMD_ORGS` in the `.env` template, the host's start refusal in
  mode `none`, a known-issues row and seven manual pages.
- **The probe** (S.2i4, Decision 2). `Tour_passes_in_an_organization_on_the_xrmverse_sdk` checks that the tour returns one result
  per step and that none failed; a failure names each failed step with its error, the `SdkFreeResolver` lines of the host and the
  tail of its output. `Only_the_adapters_reference_the_sdk` reads more than ten `Xrmd.*.dll` files of the published host and checks
  that `Xrmd.Sdk.Adapters` is the only one that references an SDK assembly. `Tour_passes_on_a_standard_server` is unchanged. The
  checks that the tour ran every step and that the scan read assemblies keep the probe from passing on nothing.
- **The usage rule** (S.2i4, Decision 3). See [SDK usage rule](#sdk-usage-rule): a file outside the adapters that uses the SDK
  fails the repository tests with its path, and the adapters must use it, so a pattern that matches nothing fails too. The
  detection is unchanged.
- **The wrapper counter** (S.2i4, Decision 4). `SdkWrapperUseTests` and its baseline are deleted: a file of another product project
  cannot reach an SDK type through a wrapper, since its project neither compiles against the SDK nor references the adapters
  (`ArchitectureTests`, unchanged).
- **The texts** (S.2i4, Decision 5). The `--sdk-free` help of `server init` and `server org add` says that the organizations use
  the xrmverse SDK and never load the Microsoft SDK, what that leaves out, and that it is fixed at creation. A new `.env` gets the
  comment "and ORG_<ORG>_SDK_MODE=none when it uses the xrmverse SDK (`--sdk-free`); without it, the organization uses the Microsoft
  SDK."; an existing `.env` keeps the comment it has, which nothing reads. The host's start refusal in mode `none` reads "This build
  cannot run an organization on the xrmverse SDK: <component> needs the Microsoft SDK, which such an organization never loads (see
  …)". No component of this build requests the SDK there (the probe's tour and `SdkFreeHostTests`); the guard and its exit code 3
  stay as a safety net. Tests pin the two help texts, the template line and the message.
- **The manuals and the known issue** (S.2i4, Decisions 6 and 7). [Organizations on the xrmverse
  SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk), the CLI reference and the migration,
  multiple-organization, install and app-building pages say what such an organization is and refuses instead of calling it
  experimental. The known-issues row "Organizations on the xrmverse SDK" lists what works in it and what it refuses; no other row
  changes.
- **The carries** (S.2i4, Decision 8). The SDK mirror's refusal without a metadata converter names the SDK adapters as its
  installer (reachable through a test seam only); the path of the request hints' SDK overloads and the columns the data commands
  skip are described as they are; the metadata twin pin's README says how properties are ordered; two tests were tidied; the
  compute probe's member floor is the lower of the Debug and Release counts, and the registration probe passes on any build
  configuration. The CLI keeps its SDK resolver and its catch of a missing SDK: `plugin register` and `sdk` still use the SDK
  folder, and the catch is the CLI's safety net, as the host's start guard is. Test helpers copied between the frozen pins of S.2e
  to S.2h stay as they are (test-only, no behaviour). The shard timings were refreshed from PR #551's run.
- **The roadmap image** (S.2i4, Decision 9). Three texts of `docs/images/xrmverse-roadmap.svg` change (the SDK stop reads
  `S.3–S.4`, the cross-cutting pill marks the edges done, the caption under "We are here" says SDK S.2 is done), and the PNG is
  rendered from it; see [The roadmap image](#the-roadmap-image).
- **Both kinds of organization** (S.2i4, Decision 10).
  - Microsoft SDK: nothing changes; every pin under `tests/fixtures` is byte-identical but the four deleted baselines. It stays the
    default of `server init` and `server org add`; `--sdk-free` is opt-in.
  - xrmverse SDK: the same process, answers, refusals, exit codes, health, doctor and About texts; only the texts above lose the
    label.

  Nothing here exists to keep anything importable into Dataverse.
- **The cost and the perf gate** (S.2i4). None expected: no product change, the probe runs the same tour, and two repository test
  classes shrink. The budget is the CI integration shards: sum at most 229:07 and slowest shard at most 42:58 (PR #551's run, plus
  10%). The performance budget of S.2 on servers that use the Microsoft SDK (the timed tests no more than 10% slower than before
  S.2a) is held by these per-step gates: each step of S.2 kept the integration shards within the run of the step before it plus
  10%. The tree before S.2a cannot build today's timing tests, so no direct comparison with it is made.

S.2i4 is the last of the four parts of S.2i, so S.2i and S.2 are done.

### Extensions without the Microsoft SDK (S.3)

S.3 accepts webhooks in an organization on the xrmverse SDK, in the process of a published host with no Microsoft SDK folder,
over the Web API and the CLI, and says in the manuals and the README how each kind of organization is extended. No answer, exit
code, stored byte or loaded assembly changes.

- **The scope** (S.3, Decision 1). xrmverse delivers webhooks only: a service endpoint of any contract but 8 (webhook) is refused
  with 400 `0x80040203` in both kinds of organization, and Azure Service Bus and Event Hub endpoints stay a known issue. So the
  service endpoints S.3 accepts are webhooks (`serviceendpoint` rows of contract 8) and their steps; the other contracts are
  accepted as explicit refusals. Before S.3 the probe's tour covered one Http Header webhook on a synchronous step, and the services
  twin pinned the request body of a Webhook Key delivery in both kinds of organization.
- **The host** (S.3, Decision 2). `PublishedOrgHost.StartInfoAsync` holds the probe's start of a published host (every key and
  value as before), and the probe calls it. The class fixture `SdkFreeExtensionHost` starts one published host in mode `none` with
  an empty SDK folder, the asynchronous worker on (poll 250 ms, retry delay 1 s, one retry) and a webhook timeout of 10 s, on a
  database of its own, then runs the tour's `host-start` step; a start failure is reported to every test of the class.
- **The facts** (S.3, Decision 3). `SdkFreeExtensionTests`, each fact with its own receiver and names, its steps and endpoints
  deleted afterwards, and the host output free of SDK-free refusals and unresolved services:
  - a Webhook Key endpoint on a synchronous Create step: the query key, the `x-ms-dynamics-*` headers and the
    `RemoteExecutionContext` body, whose top-level properties come in the order of the services twin's `none` delivery (the pin is
    read, never written);
  - a Query String endpoint on an asynchronous Update step with a post image: the update answers before the delivery, the job
    succeeds, and the body carries the image with the new value;
  - a failed synchronous delivery fails the request with `0x80050201` and rolls the record back; a failed asynchronous delivery ends
    its job failed and keeps the record;
  - every other contract (1 to 7 and 9 to 11) is refused with its label, and nothing is stored;
  - a solution that carries a webhook is refused with the import's message, and the solution is not created;
  - the CLI registers a webhook and its step, a Create reaches the receiver, and the CLI deletes the webhook.
- **No product change** (S.3, Decision 4). Every fact passed on the code as it was; nothing is added to the probe's tour.
- **The manuals** (S.3, Decision 5). [Webhooks](webhooks.md) no longer says the Microsoft SDK is needed: webhooks work in both
  kinds of organization with the same requests, and the body is written by the SDK serializer in one and by xrmverse's own writer
  in the other. [Plug-ins](plugins.md) says an organization on the xrmverse SDK refuses Microsoft SDK plug-ins. The advice to use
  "webhooks, service endpoints and workflows" now reads "webhooks (service endpoints of contract 8) and workflows" in the
  administrator manual, the developer manual's index and the known-issues row; the install guide no longer repeats a clause. No
  other known-issues row changes.
- **The README** (S.3, Decision 6). A section "Two ways to extend" sets .NET plug-ins and custom workflow activities (organizations
  on the Microsoft SDK only), webhooks (both) and workflows and custom APIs without a plug-in (both) against the two kinds of
  organization; the pipeline bullet says .NET plug-ins run in an organization on the Microsoft SDK; the roadmap row and the status
  sentence mark S.3 done.
- **The roadmap image** (S.3, Decision 7). Two texts of `docs/images/xrmverse-roadmap.svg` change (the SDK stop reads `S.4`, the
  caption under "We are here" says SDK S.2–S.3 is done and S.4 is next), and the PNG is rendered from it; see
  [The roadmap image](#the-roadmap-image).
- **The carries** (S.3, Decision 8). The probe's two tour facts first check that the tour has steps; the host's message for an
  organization that requests the SDK is named `SdkRequestedMessage` (its text unchanged); the solution removal probe masks the
  built assemblies' lengths by the roles it built; the SDK usage rule tests the normalized path for `.cs`; comments added by
  S.2i4 name it; the install guide's repeated clause goes with the manuals. The shard timings were refreshed from PR #553's run.
- **Both kinds of organization** (S.3, Decision 9).
  - Microsoft SDK: nothing changes; its webhooks stay covered by the in-process delivery and authoring tests and by the `standard`
    half of the services twin.
  - xrmverse SDK: the acceptance above checks what it already does; no answer, refusal or text of the product changes.

  A solution that carries a webhook and a service endpoint of another contract are refused explicitly, as before. Nothing here
  exists to keep anything importable into Dataverse.
- **The cost and the perf gate** (S.3). One more published-host start and about a minute of facts, in one shard. The budget is the
  CI integration shards: sum at most 229:05 and slowest shard at most 41:41 (PR #553's run, plus 10%).

S.3 is done.

### Native plug-ins (S.4a)

S.4a lets a team build an in-process plug-in against `Xrmd.Plugins` (xrmverse's own API, Apache 2.0, no Microsoft DLL), register
it with the same rows, CLI, Web API and MCP as an SDK plug-in, and run it on stages 10, 20, 30 (a custom API's main operation) and
40, synchronous and asynchronous, in both kinds of organization. SDK plug-ins, their loader, host, answers and texts do not change,
except the refusal sentence of an organization on the xrmverse SDK and two CLI texts.

- **The seams** (S.4a, Decisions 1 and 9). Every plug-in run goes through `IPluginStepHost.RunAsync` (synchronous steps, the
  asynchronous worker and a custom API's main operation), and every assembly check through `IPluginAssemblyInspector`; each kind
  of organization registers one of each. `NativePluginServices.AddServices`, called in `XrmdHost` right after the kind's own
  services, replaces them with `PluginStepRouter` and `NativeAwareInspector` over the replaced registration: a native assembly goes
  to the native side, anything else to the SDK adapters or to the xrmverse SDK refusals, unchanged. The router reads an assembly's
  kind once per assembly version (`NativePluginLoader.InfoAsync`, cached); a content read that fails goes to the kind's host.
- **The split** (S.4a, Decision 2). S.4 is three pull requests: S.4a (the package, registration, the host, the record service,
  every stage sync and async, custom APIs, the CLI), S.4b (mixed chains, shared variables across kinds, solutions that carry native
  assemblies, typed queries) and S.4c (the test kit, the NuGet publication, the web admin, the README). The asynchronous stage 40
  and the custom API main operation run through the same seam as stage 20, so they are tested here rather than refused.
- **The reconciliations** (S.4a, Decisions 3, 4 and 5). Dataverse is an input: no export refusal, no `--allow-xrmverse-only` and
  no xrmverse-only property in `solution.xml`; a solution with a native assembly exports like any other. The kind is per assembly:
  an assembly is native when it references `Xrmd.Plugins`, and a native assembly that also references a Microsoft SDK assembly is
  refused at registration in both kinds, so no native assembly needs a Microsoft DLL wherever it runs. Registration of both kinds
  goes through `xrmd plugin register`, the Web API or MCP (the SOAP organization service is gone).
- **The package** (S.4a, Decision 6). `src/Xrmd.Plugins` (`net10.0`, no project or package reference, `1.0.0-preview.1`, assembly
  version `1.0.0.0`, XML docs, the guardrails notice packed) holds interfaces and plain types only: `IXrmPlugin`, `PipelineStage`,
  `PluginContext`, `CallerInfo`, `ParameterBag`, `Record`, `RecordRef`, the value types, `IRecordService`, `IPluginLog`,
  `PluginException` and `RecordServiceException`. `Record.Get<T>` converts between `int`, `long`, `double` and `decimal` and throws
  `InvalidCastException` otherwise. The published host carries `Xrmd.Plugins.dll` and its `.pdb`, not its XML doc.
- **The reader and the rules** (S.4a, Decisions 7 and 8). `NativeAssemblyReader.Read` reads the metadata tables only (nothing
  loaded): the `Xrmd.Plugins` reference and its version, the Microsoft SDK references, the plug-in types and the types without a
  public parameterless constructor. Its walks through enclosing types and in-assembly base classes are iterative, visit at most 64
  types and refuse a cycle; such an assembly reads as no assembly, "not a valid plug-in assembly" at registration.
  `NativePluginRules` holds the registration texts (SDK references, another major version, no constructor, type not found, no
  workflow activities). In an organization on the xrmverse SDK a `pluginassembly` Create, or an Update that sends `content`, is
  refused with the plug-in assembly refusal unless the content is native; a `plugintype` of a non-native, missing or empty assembly
  keeps that refusal. A native `plugintype` is stored with `isworkflowactivity` false.
- **The host** (S.4a, Decision 10). `NativePluginLoader` keeps one collectible load context per assembly (its id), replaced when
  the assembly's version changes (the old context is unloaded); `Xrmd.Plugins` resolves to the server's copy, the Microsoft SDK names never load, and a content that cannot
  load fails the same way on every run. `NativePluginStepHost` creates a new instance per run, lends a `PluginContext`
  (`NativeContextView`), runs it with the step timeout on its token, reads the view back and maps failures (`NativeErrorMap`:
  `PluginException` 400 with its code, `RecordServiceException` 400 keeping its code, anything else 500 `0x80040224`, the timeout as
  the SDK host's). `NativeValues` converts the API values; a model value with no API value is hidden from the view and kept, a
  foreign or self-containing value set by the plug-in fails with a named key. The Target is written back in place.
- **The record service** (S.4a, Decision 11). `NativeRecordService` runs each call through `PipelineExecutor.ExecuteModelAsync` one
  level deeper (non-pipeline messages through the core), as the calling user (SYSTEM for an internal run) or as SYSTEM, reading
  the view into the model before the call and refreshing it after. A failed call dooms the transaction, as for an SDK plug-in, and
  surfaces as `RecordServiceException` with the fault's code. `NativeCallGate` runs one call at a time and, once the run has ended,
  refuses every call without touching the connection.
- **The CLI and the refusal text** (S.4a, Decisions 12 and 13). `AssemblyInspector` lists the `IXrmPlugin` types of a native
  assembly from its metadata (its walks bounded as the server's), `InspectedAssembly.IsNative` says so, the empty-assembly text
  names both interfaces and `--config` says how each kind reads it. `SdkFreeMessages.PluginAssembly` gains "use native plug-ins
  (Xrmd.Plugins), webhooks or service endpoints instead"; the golden fixtures that pin the sentence changed with it.
- **The carries** (S.4a, Decision 15). The webhook manual's "same JSON" became "the same properties, in the same order"; a
  `SdkFreeExtensionTests` assertion that could not fail was replaced by a read of the job's state; `PublishedOrgHost` deletes its
  files folder; a job message assertion fails with context; the shard timings were refreshed from PR #554's run.
- **The tests.** The test plug-ins are `tests/Xrmd.TestPlugins.Native` and `tests/Xrmd.TestPlugins.NativeSdk` (a native assembly
  that also references the Microsoft SDK). `Xrmd.Plugins.Tests` pins the API; `tests/Xrmd.Pipeline.Tests/Native` the reader
  (with `CraftedAssembly`, metadata a compiler never emits), the rules, the inspector, the loader, the view, the values, the error
  map and the call gate; `NativeRegistrationTests` the registration in both kinds; `NativePluginMicrosoftSdkTests` and
  `NativePluginXrmverseSdkTests` the same scenarios in each kind (stages, errors, context, load failures, the record service in the
  transaction, depth, parallel calls, a caught failed call, asynchronous steps, a custom API); `SdkFreeExtensionTests` three facts
  on the published host (the CLI registers a native plug-in that runs in process, an asynchronous step on the worker, the
  documented fault), with no Microsoft assembly loaded.
- **Both kinds of organization** (S.4a, Decision 16). Microsoft SDK: native plug-ins run beside SDK plug-ins on the same steps;
  one fact runs both on one message, and the full mixing suite is S.4b. A native custom API's change to its input is not yet seen
  at stage 40 there (#556). xrmverse SDK: native plug-ins are the in-process path and no Microsoft assembly is loaded; SDK
  plug-ins and custom workflow activities are refused as before. Nothing here exists to keep anything importable into Dataverse.
- **The cost and the perf gate** (S.4a). Two in-process classes (one on a database of its own), the registration class and three
  facts on the published host already started by `SdkFreeExtensionTests`. The budget is the CI integration shards: sum at most
  204:03 and slowest shard at most 38:31 (PR #554's run, plus 10%).

S.4b (mixing, shared variables, solutions, typed queries) and S.4c (test kit, NuGet, web admin, README) follow.

### Mixed chains, solutions and typed queries (S.4b)

S.4b makes a chain that mixes plug-ins built on the Microsoft SDK and native plug-ins behave as one chain whatever the order of the
kinds, lets a solution that carries a native assembly move between both kinds of organization, and gives native plug-ins a typed
query beside FetchXML. SDK plug-ins, their loader's execution path, host, answers and texts do not change, except the registration
check of crafted content and the copy that check no longer loads.

- **The scope** (S.4b, Decision 1). Measured on the code: where a native custom API main operation's change to its input was lost
  in an organization on the Microsoft SDK (#556), how real-time workflows already cross the SDK twins, how shared variables are
  lent, the solution importer and exporter, the query surface of `Xrmd.Plugins` and the SDK-side registration check.
- **The carries** (S.4b, Decisions 2 and 3). `NativeAwareInspector` decides a native assembly's missing references without loading
  anything; the doctor names a missing dependency of a native assembly (`CraftedAssembly.AddReference`); a fact impersonates a user
  with no security role, `Records` running as the step's user and `RecordsAsSystem` as SYSTEM; the native custom API fact deletes
  what it creates in a `finally`; `NativeCallGate.HasEnded` also reads the run's own token; a plug-in record linked to a model
  record and set as `Target` is written into the model Target in place. The plug-ins manual names the two codes of a value a
  native plug-in cannot pass. The shard timings were refreshed from PR #555's run.
- **The crossings** (S.4b, Decision 4). `NativePluginStepHost` crosses the SDK twins as real-time workflows do: before it lends
  the view, and after each call of `Records`, a level the core holds is read into the model (`SyncHeld`); after the view is read
  back, and before each call of `Records`, the input, output and shared variable bags are written out to their twins
  (`HasTwin` / `WriteOut`). A native main operation's change to its input reaches stage 40 (#556), and a native stage-10 or 20
  change reaches an SDK caller's own entity in place. On the model edge of an organization on the xrmverse SDK both are no-ops.
- **Shared variables** (S.4b, Decision 5). Every value `Xrmd.Plugins` has a type for crosses between the kinds, both ways, at every
  stage; a value of the Microsoft SDK without such a type stays with SDK plug-ins and is kept across native steps; the last writer
  of a key wins with its kind's type. No code changed: the facts pin the rule the read-back already implements.
- **The mixing suite** (S.4b, Decision 6). `MixedChainTests`, a part of `NativePluginMicrosoftSdkTests`, runs each scenario over
  the kinds of its two steps (`sdk`→`native`, `native`→`sdk`, and the same kind twice as the reference): a stage-20 change, a
  failure that rolls back the other step, a nested write, the caller's record, shared values both ways, an SDK-only value, the
  last writer of a key.
- **Solutions** (S.4b, Decision 7). `NativeSolutionTests` builds a solution with a native assembly and a step through the Web API,
  exports it and imports it into an organization of each kind (own databases, `NativeSolutionApps`), uninstalls a managed copy,
  refuses a solution that also carries an SDK assembly in an organization on the xrmverse SDK, and runs re-imported content
  without a restart. No product code changed; the Microsoft SDK manual and the solutions manual say a native assembly moves in
  both kinds.
- **The test plug-ins** (S.4b, Decision 8). `CopiesColumn`, `SharedValues`, `ChangesApiInput` and `CreatesContactBoth` in
  `Xrmd.TestPlugins.Native`, `SharedValuesPlugin` in `Xrmd.TestPlugins`, one value of each kind per shared variable key.
- **The registration check** (S.4b, Decision 9). `AssemblyTypeWalk` (`MaxTypes` 64) bounds every walk through enclosing types and
  base classes defined in the assembly, accepts the forms of a base class compilers emit, reads each name once and charges what it
  reads to a budget of twice the metadata size. `PluginAssemblyLoader.IsPluginType` and `IsWorkflowActivityType` read metadata
  only (a `MetadataLoadContext`, with the content's own metadata when a reference does not resolve): nothing is loaded for
  execution and no copy is created. A plug-in assembly of either kind whose walk is not bounded is "not a valid plug-in assembly"
  (400 `0x80040203`); `SdkInspectorAnswersTests` pins today's answer for every type of the test assemblies. The native reader and
  `xrmd plugin register` read through the same walk and budget. In `xrmd plugin register`, a type of a second module is named
  from its own module, and an assembly whose base class is in an assembly that is not found (the `System.Activities` of a
  custom workflow activity) is read from its metadata alone, as the server's check and the single-file builds read it; it lists
  the custom workflow activities with the plug-in types, and a missing module, or a missing dependency of an assembly of
  several modules, is a usage error.
- **The typed query** (S.4b, Decision 10). `Query`, `Filter`, `Condition`, `Comparison`, `Sort` and `Join` in `Xrmd.Plugins`
  (`1.0.0-preview.2`, assembly version `1.0.0.0`), `IRecordService.QueryAsync(Query)`; `NativeQueryMap` maps it to the model's
  `RecordQuery`, refusing a value it cannot compare, a null part, a filter or join used twice or inside itself and nesting deeper
  than the core reads, before the call; the core answers the rest as for FetchXML.
- **The docs** (S.4b, Decision 11). The plug-ins manual gains shared variables, queries and the mixed row of where native plug-ins
  run; known issues drop #556 and the solutions row, widen the deep-or-cyclic row to both kinds, and add rows for the shared
  variables of the Microsoft SDK and for typed queries.
- **Both kinds of organization** (S.4b, Decision 12). Microsoft SDK: SDK plug-ins and their answers are unchanged but the
  registration check of crafted content. xrmverse SDK: unchanged, but the native host's crossings are no-ops there and the typed
  query is available; SDK plug-ins and custom workflow activities stay refused. Nothing here exists to keep anything importable
  into Dataverse.
- **The cost and the perf gate** (S.4b). The mixing facts on the shared app, `NativeSolutionTests` with two own databases, the
  typed query and carry facts on the existing classes. The budget is the CI integration shards: sum at most 210:31 and slowest
  shard at most 37:51 (PR #555's run, plus 10%).

S.4c (test kit, NuGet, web admin, README) follows.

### Test kit, packages and the plug-in kind (S.4c)

S.4c lets a plug-in author unit-test a native plug-in without a server (`Xrmd.Plugins.Testing`), makes `Xrmd.Plugins` and the test
kit 1.0.0 packages with a workflow that packs, checks and, on request, pushes them to nuget.org, and shows each plug-in assembly's
kind on the web admin. SDK plug-ins, native plug-ins, webhooks, their answers and texts do not change, except the registration
check of a nested custom workflow activity read from metadata.

- **The scope** (S.4c, Decision 1). Measured on the code: the package's project file, the workflows that pack or push packages,
  what an author needs to test a plug-in today (`PluginContext` and the server's value texts), where the web admin lists the
  assemblies and where the server knows an assembly's kind.
- **The carries** (S.4c, Decisions 2 and 3). The known-issues row on assemblies of several modules names custom workflow
  activities too. The server's metadata fallbacks find a nested type by its reflection name (`Outer+Inner`, through
  `AssemblyTypeWalk.TypeNames`), so a nested public activity is an activity there, as it is for `MetadataLoadContext`. The CLI's
  `IPlugin` metadata check counts only a `Microsoft.Xrm.Sdk.IPlugin` of the assembly `Microsoft.Xrm.Sdk`, listed by the type or a
  base class of the assembly, as the server does. `NativePluginScenarios.WithCustomApiAsync` makes and deletes the custom API of a
  fact; `MixedChainTests` pins an SDK main operation's change to its input reaching a native stage 40. The shard timings were
  refreshed from PR #557's run.
- **The test kit** (S.4c, Decision 4). `src/Xrmd.Plugins.Testing` references `Xrmd.Plugins` only: `PluginContextBuilder`,
  `InMemoryRecordService` (one call at a time, deep copies, the server's codes and texts for a duplicate, a missing record, an
  update without an id, a duplicate link, a refused value and a malformed query; typed queries without joins, the primary key
  `<table>id` returned and filterable; `QueryHandler`, `FetchXmlHandler` and `Handle` for the rest), `TestPluginLog`, `RecordCall`,
  `PluginRunner` (a new instance, the step host's timeout and texts) and `PluginValues` (the values `NativeValues` accepts).
  `TestKitParityTests` compares its value and query checks and runner texts with the server's classes, and
  `NativeRecordAnswersTests` runs one native plug-in on the server and with the kit over the same rows and compares the lines it
  writes (null columns left out, the primary key returned, a distinct query, missing records on Associate and Disassociate, the
  direction of a link of a table with itself), on SQL Server and PostgreSQL. No `src` project references the kit.
- **The kind function** (S.4c, Decision 5). `PluginAssemblyKinds.KindAsync` answers `Native`, `MicrosoftSdk` or `Unknown` from the
  loader's per-version cache (`NativePluginLoader.ReadInfoAsync`: the metadata only, nothing loaded); a content that cannot be
  read is `Unknown`. `PluginAssemblyKindFunction` maps `GET pluginassemblies({id})/Microsoft.Dynamics.CRM.xrmverse_RetrievePluginAssemblyKind()`
  (with or without the parentheses): it retrieves the row and its `versionnumber` as the caller through the organization service's
  model door, so a missing row answers as that Retrieve does, and answers `{ "Kind": … }`; another segment answers 400
  `0x80040203`. `$metadata` declares the bound function and its response type; the name is a reserved entity set name. It is an
  extension of our own, with the `xrmverse_` prefix; no dispatch table, golden or door entry changed.
- **The web admin** (S.4c, Decision 6). Each assembly node of the Plug-ins page reads its kind once and shows a Fluent `Badge`
  after the version: "Native (Xrmd.Plugins)", "Microsoft SDK" or "Kind unknown" (a failed read, or a value the page does not
  know). The CLI hint names both kinds.
- **Version 1.0.0** (S.4c, Decision 7). Both packages are 1.0.0; the assembly version of `Xrmd.Plugins` stays `1.0.0.0`, the major
  the server compares, so plug-ins built against either preview keep running. The server ships `Xrmd.Plugins.dll` 1.0.0.
- **Package metadata** (S.4c, Decision 8). Each package carries a `README.md` (what it is, a sample, the link, the notice), the
  notice in its description, `NOTICE`, the license expression, the project and repository URLs and its release notes; those of
  `Xrmd.Plugins` say that a class of your own that implements `IRecordService` must add `QueryAsync(Query, CancellationToken)`.
- **The packages workflow** (S.4c, Decision 9). The `plug-in packages` workflow lives in the repository the packages are published
  from and is not part of the public one. It runs a dry run on every pull request that touches the packages: the two test
  projects, `dotnet pack` of both, then `eng/check-plugin-packages.sh` (exactly two packages at their project files' versions; id,
  version, license, notice, readme, project and repository URLs; `NOTICE`, `README.md`, the DLL and its XML doc; no file named
  `Microsoft.*`; dependencies none and exactly `Xrmd.Plugins`; a smoke test restored from the packed folder only, which runs a
  plug-in with `PluginRunner`). A manual run from `main` with `publish` set also pushes both packages to nuget.org, `Xrmd.Plugins`
  first, skipping a version already there. It needs one of two credentials, and the sign-in and push steps of the publish job are
  their only readers: the repository secret `NUGET_API_KEY` (a nuget.org API key scoped to push `Xrmd.Plugins*`), or nuget.org
  trusted publishing (the repository variable `NUGET_USER`, the nuget.org account that owns a trusted publishing policy for this
  workflow; the job signs in with its OIDC token and gets a short-lived key). With neither, the job fails with a named error and
  pushes nothing. Until the first push, the developer manual says how to pack the packages from the source.
- **The docs** (S.4c, Decision 10). The plug-ins manual references the package, says how to get it until it is on nuget.org,
  gains "Test one" (an xUnit sample, compiled and run against the packages, the kit's types and what it does not run) and the kind
  function; the web admin manual says the Plug-ins page shows the kind; known issues replace the package and test kit row with
  a row for the packages on nuget.org and one for the test kit's limits.
- **Both kinds of organization** (S.4c, Decision 12). Microsoft SDK: SDK plug-ins and custom workflow activities unchanged but
  the nested activity read from metadata. xrmverse SDK: unchanged but the kind function (native assemblies answer `Native`; SDK
  assemblies cannot be registered there). Both ship `Xrmd.Plugins.dll` 1.0.0. Nothing here exists to keep anything importable
  into Dataverse.
- **The cost and the perf gate** (S.4c). The kind facts, `NativeRecordAnswersTests` (one self-referential table per run) and one
  mixed fact on the shared apps. The budget is the CI integration shards: sum at most 210:31 and slowest shard at most 37:51.

S.4 is done.

## Tests on PostgreSQL

The integration tests run on SQL Server by default. `XRMD_TEST_PROVIDER` chooses the engine of the run:

| Value | Engine |
|---|---|
| `sqlserver` (or not set; also `mssql`) | SQL Server in a Testcontainers container |
| `postgres` (also `postgresql`, `pg`) | PostgreSQL 16 (`postgres:16-alpine`) in a Testcontainers container; the server runs with `Storage:Provider=PostgreSql` |

```bash
XRMD_TEST_PROVIDER=postgres dotnet test tests/Xrmd.Integration.Tests \
  --filter "Category!=Acceptance&FullyQualifiedName~ChangeTracking"
```

The backup tests on PostgreSQL run `pg_dump` and `pg_restore` of the machine: `XRMD_TEST_PG_TOOLS` names their directory;
without it the tests take the highest `/usr/lib/postgresql/<major>/bin` (16 or later) that has `pg_dump`, else the one on
`PATH`. Use version 18, as the server image does (the CI job installs `postgresql-client-18`).

Test traits and attributes that concern the engine:

| Marker | Meaning |
|---|---|
| `[Trait("Category", "Postgres")]` | The class starts a PostgreSQL container of its own and runs on both providers' runs: the meta schema parity, the bootstrap, the parity tests, the sweep of the features PostgreSQL got in 2.7b (`PostgresFeatureSweepTests`), the live dialect tests of `Xrmd.Query.Tests` |
| `[SqlServerFact("<reason>")]` | A test of a SQL Server engine artifact (a T-SQL migration, a database option, a `sys.*` view). It is skipped on PostgreSQL with the reason. Never use it to skip a feature on PostgreSQL: every feature runs on both engines |

Rules for code that touches SQL:

- SQL text that differs between the engines comes from `ISqlDialect` (`src/Xrmd.Abstractions/Storage/ISqlDialect.cs`), with
  `SqlServerDialect` and `PostgresDialect` (`src/Xrmd.Storage.PostgreSql`). Parameters are added with `AddParameter` and a
  `DbType`. `SqlClientConfinementTests` fails when `Microsoft.Data.SqlClient` is used outside the SQL Server classes, or
  `Npgsql` outside the PostgreSQL project.
- What PostgreSQL cannot do as SQL Server does is refused with `ProviderGuard.Unavailable(<feature>)` (HTTP 501), never
  answered differently. Since 2.7b the one such refusal is the PostgreSQL dialect's `like` with character ranges.
- `TsqlConfinementTests` fails when T-SQL constructs (`TOP`, lock hints, `OPENJSON`, `SYSUTCDATETIME`, `ISNULL`, …) appear in
  string literals outside the SQL Server classes: take them from `ISqlDialect`.
- A meta schema migration from 0019 on has two files with the same number: `src/Xrmd.Metadata/Migrations/NNNN_x.sql` and
  `src/Xrmd.Metadata/Migrations/PostgreSql/NNNN_x.sql`. `MigrationParityTests` fails when one is missing. PostgreSQL starts
  from `Migrations/PostgreSql/0018_baseline.sql`.
- `docker/docker-compose.postgres.yml` runs a server built from the clone on PostgreSQL (see
  [PostgreSQL organizations](../administrator/postgresql.md#running-from-a-clone)).
- The server image builds `pg_dump`, `pg_restore` and `libpq` from PostgreSQL's source tarball, pinned by version and
  sha256 (`PG_VERSION` and `PG_SHA256` in `docker/Dockerfile`, stage `pgtools`). For a PostgreSQL security release, change
  `PG_VERSION`, `PG_SHA256` (the `.sha256` file published next to the tarball on `ftp.postgresql.org`) and the `version` of
  the `postgresql` entry in `eng/licenses/image-packages.json` together, in one pull request (`LicensesTests` fails when the
  two versions differ), then regenerate the notices with `eng/licenses.sh notices --out THIRD_PARTY_NOTICES.md`.

## The roadmap image

`docs/images/xrmverse-roadmap.svg` is the roadmap drawing; `docs/images/xrmverse-roadmap.png` is the same drawing rendered at
scale 2 (3800 × 1440), which the README shows. The SVG is edited by hand, text node by text node, without moving a coordinate or
changing a colour the update does not need; the PNG is then rendered from it by a headless Chromium or Google Chrome on the
developer's machine, with the Sora font in `site/assets/fonts` (OFL-1.1, its notice beside it). Nothing else is added to the
repository. With `R` the repository root:

```bash
mkdir -p /tmp/t/roadmap && cat > /tmp/t/roadmap/page.html <<EOF
<!DOCTYPE html><html><head><style>
@font-face{font-family:Sora;src:url(file://$R/site/assets/fonts/sora-latin-wght-normal.woff2) format('woff2');font-weight:100 800;}
@font-face{font-family:Sora;src:url(file://$R/site/assets/fonts/sora-latin-ext-wght-normal.woff2) format('woff2');font-weight:100 800;unicode-range:U+0100-024F,U+2000-206F;}
html,body{margin:0;padding:0;}svg{display:block}</style></head><body>
$(cat $R/docs/images/xrmverse-roadmap.svg)
</body></html>
EOF
google-chrome --headless=new --no-sandbox --disable-gpu --hide-scrollbars --force-device-scale-factor=2 \
  --window-size=1900,720 --virtual-time-budget=3000 --screenshot=$R/docs/images/xrmverse-roadmap.png file:///tmp/t/roadmap/page.html
```

The same page opened by Playwright's Chromium in a 1900 × 720 viewport with a device scale factor of 2, screenshotted once
`document.fonts.ready` has resolved, gives the same PNG.

Check before committing. Render the SVG as it was first and compare it with the committed PNG: the same size, and at most 0.1% of
the pixels differing by more than 30 in summed RGB, so the recipe is known to reproduce it. Then check that the new PNG is
3800 × 1440, that it differs from that first render only inside the edited texts, and look at it: no text overlaps another or runs
out of its shape. A text that grows too long for its shape keeps the shape and gets a `textLength` on its `<text>` node.

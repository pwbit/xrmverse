# SDK adapters twin pins (S.2i3c1)

The host's service registrations, the refusal of an out-of-range webhook timeout, the start of an organization on the xrmverse SDK
and the `Xrmd.*` files of the published host, written once from the code before the host's registrations of the Microsoft SDK
services move into the SDK adapters (`Xrmd.Sdk.Adapters`), and compared on every later run. These files are **twin pins**: they hold
what our own host registers, refuses, prints and ships; nothing here describes Dataverse.

| File | Written by | What it holds |
| --- | --- | --- |
| `registrations.txt` | `HostRegistrationTwinTests.Registrations_are_todays` (`tests/Xrmd.Integration.Tests/`) | for `Storage:Provider` `SqlServer`, then `PostgreSql` (each under `## <provider>`), `Auth:Mode` `Development` and no `Sdk:Mode`: every descriptor of the host's services after `AddXrmd()` (a builder from `WebApplication.CreateBuilder()`), stable-sorted by service type text (ordinal), so the descriptors of one service type keep their order; one line `<service> \| <lifetime> \| type <implementation>`, `\| factory` or `\| instance <type of the instance>` (with ` \| key <key>` for a keyed one, none today); then `count <n>` |
| `webhook-timeout.txt` | `HostRegistrationTwinTests.Webhook_timeout_refusal_is_todays` | the same builder on SQL Server with `Pipeline:WebhookTimeout` `00:00:00`, then `25.00:00:00`, then `00:01:00`: after `Build()`, reading the pipeline options gives the exception's type and message, or `ok` and the value read |
| `sdk-free-start.txt` | `HostRegistrationTwinTests.Sdk_free_start_is_todays` | the published host on a new database with `Sdk:Mode` `none` and an empty SDK folder, started as `SdkFreeHostTests` starts it: `exit <code>`, then every output line that starts with `sdk-free:` or `This build cannot run`, in order, then `stack trace: <yes\|no>` (whether a line contains `   at `) (retired in S.2i3c2: the host now starts) |
| `published-files.txt` | `HostRegistrationTwinTests.Published_files_are_todays` | the names of the top-level files of the published host folder that match `Xrmd.*`, sorted ordinal, except the adapters' own files (`Xrmd.Sdk.Adapters.*`, proved by `SdkAdaptersTests`) |

Every value is printed with its kind and its invariant text. A type is written as its namespace and name (a nested type after its
declaring type and `+`), its generic arguments in `<…>`, recursively, and never with an assembly name: `registrations.txt` therefore
holds while the later parts of S.2i3c move types from one assembly to another.

`sdk-free-start.txt` is the start of an organization on the xrmverse SDK before S.2i3c2: the host is refused at start, exit 3, naming
the component that needed the Microsoft SDK in that build (`Xrmd.Host.XrmdHost.AddXrmd`), with no stack trace. S.2i3c2 changes that start by
design and pins it in a file of its own; this file is not rewritten.

## Facts checked on the code these pins were written on

- Each of the nine service types the host's SDK registration adds (`PluginAssemblyLoader`, `IPluginAssemblyInspector`,
  `WebhookSender`, `IWebhookSender`, `PluginRunner`, `ICustomActivityHost`, `IPluginStepHost`, `IChainEdge`, `IOrganizationService`)
  has exactly one descriptor in the host, every `Add*` extension `AddXrmd` calls included, so grouping them changes the order of no two
  descriptors of one service type.
- Every type these registrations name is public.
- The xrmverse-SDK start names `Xrmd.Host.XrmdHost.AddXrmd`.

## Masks

The name of the test's database is written `{database}` (none of today's lines holds it). Nothing else is masked. The same files pass
on SQL Server and on PostgreSQL.

## A missing file

`CoreDump.AssertGolden` writes a missing file once and fails the test; an existing file is never rewritten. After this item's first
task these files are not edited.

The one exception is `registrations.txt`: it also lists the descriptors that the framework and packages register. A framework or
package update that changes those lines may regenerate it in the same pull request, as long as no `Xrmd.*` line changes.

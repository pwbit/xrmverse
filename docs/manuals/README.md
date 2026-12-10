# xrmverse manuals

[← README](../../README.md#documentation)

The documentation of xrmverse Core is organized in three manuals, one for each kind of reader. Each manual can be read on
its own; where a topic belongs to another manual, the text links to it instead of repeating it.

| Manual | Who reads it | What it covers |
|---|---|---|
| [User manual](user/README.md) | The people who work in the apps built on xrmverse every day | Signing in, the app shell and its navigation, views and forms, related records in side panes, activities and the timeline, email and queues, dashboards and charts, personal settings |
| [Administrator manual](administrator/README.md) | The people who install xrmverse Core and keep it running | **Install**: the server, the CLI, SQL Server or PostgreSQL, several organizations, configuration. **Identity and security**: Entra ID or the local identity provider, roles, field security, auditing. **Run the platform**: the web admin, the CLI, monitoring, email, currencies, duplicate detection. **Bring data in**: migration from Dataverse |
| [Developer manual](developer/README.md) | The people and coding agents who build applications on xrmverse Core | The data model and queries, solutions and app definitions, model-driven apps, plug-ins, workflows, custom APIs, webhooks, the cloud flow connector, MCP and the skills for coding agents, the Admin API, working on xrmverse itself |

Next to the manuals, the [step-by-step guides](guides/README.md) take one scenario from start to finish, command by
command: installing a server, and building an app with Claude Code.

Three pages belong to every reader and stay outside the manuals: [Philosophy](../philosophy.md) (the promise, Core and App
Runtime, Dataverse as a way in), [Architecture](../architecture.md) and [Known issues and limitations](../known-issues.md).

```mermaid
flowchart LR
  U[User manual<br/>work in the apps] --- A[Administrator manual<br/>install and run the Core]
  A --- D[Developer manual<br/>build on the Core]
  D --- U
```

## How the screenshots are made

Every screenshot in the manuals comes from a local server with invented sample data: the companies, people, addresses,
numbers and the sample app itself do not exist. The scripts that build the sample app, create the data and take the
screenshots are in [`eng/manuals/`](../../eng/manuals): run them again after a change to the user interface, so that the
pictures stay in line with the product. See [`eng/manuals/README.md`](../../eng/manuals/README.md) for the steps.

## See also

- [Known issues and limitations](../known-issues.md)
- [xrmverse compared with Dataverse](../dataverse-comparison.md)

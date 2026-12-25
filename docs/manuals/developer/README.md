# Developer manual

[← Manuals](../README.md)

## Introduction

This manual is for the people, and the coding agents, who build applications on xrmverse Core: tables and columns, forms,
views and apps, plug-ins, workflows and custom APIs, integrations through the Web API, webhooks and cloud flows. It also
covers the tools an agent uses (the CLI, the MCP server and the skills) and, last, how to work on xrmverse itself.

**Build with any AI.** xrmverse does not choose your coding agent. An agent that can run a command line or call an MCP
server can describe an app in text, build it into a standard solution, import it and check the result; the agents we name
are the ones we test with. What the agent writes stays in your Git.

```mermaid
flowchart LR
  AG[You or your coding agent] -- app.yaml, schema.yaml,<br/>workflows, plug-ins --> G[(Your Git)]
  G -- xrmd solution build --> SOL[Standard solution]
  SOL -- xrmd solution import --> ORG[xrmverse Core<br/>organization]
  AG -- MCP tools, Web API --> ORG
  ORG -- describe --sync --> G
```

| Part | What you build | Content |
|---|---|---|
| Data model and queries | Tables, columns and how you read them | System tables, FetchXML, QueryExpression and OData, calculated, formula, rollup and autonumber columns, elastic tables, bulk messages, files and images, activities, change tracking, environment variables |
| Solutions and apps | What you deliver | Solutions in the Dataverse format, kept in git, app definitions (`app.yaml`), model-driven apps, their forms, views, scripts and PCF controls |
| Logic and integration | What happens when data changes | Plug-ins, custom APIs, classic workflows and the workflow studio, workflows as code, webhooks, the cloud flow connector |
| AI agents and tools | How an agent works on the platform | The skills for coding agents, the MCP server, the Admin API |

### Compared with Dataverse

| Topic | Dataverse | xrmverse Core |
|---|---|---|
| Solution format | `solution.zip` and the unpacked XML layout | The same, as the base; extensions of our own use the `xrmverse_` prefix |
| Making forms, views and apps | The designers | The web admin designers, or an app definition built offline (`xrmd solution build`) |
| Plug-ins | .NET plug-ins on the Microsoft SDK | The same in organizations that use the Microsoft SDK; webhooks (service endpoints of contract 8) in every organization |
| Tools | `pac`, the Plugin Registration Tool, XrmToolBox | The cross-platform `xrmd` CLI and the built-in MCP server |
| Direction | | Dataverse content comes in; exporting back to Dataverse is not a goal ([Philosophy](../../philosophy.md#dataverse-is-an-input)) |

### The platform rule

Every core capability lives in xrmverse Core. An application built on it (a product, a customer project) extends it only
through solutions: tables, columns, choices, plug-ins and custom APIs, workflows and cloud flows, web resources, PCF
controls, apps, forms, views, charts, dashboards and roles. A service that runs next to it is a client of its public APIs.
An application never patches the platform; when it needs a capability the platform lacks, the capability is added to the
platform first, for every application (see [Platform and applications](../../architecture.md#platform-and-applications)).

## Contents

**Data model and queries**

| Page | What it covers |
|---|---|
| [Tables in every organization](system-tables.md) | Seeded system tables, `account` and `contact`, relationships and cascades |
| [Supported queries](queries.md) | FetchXML, QueryExpression and OData, limits and known deviations |
| [Calculated columns](calculated-columns.md) | Definition paths, supported functions, limits, semantics, security, solution files, what is refused |
| [Formula columns](formula-columns.md) | Power Fx formula columns: types, functions, blank values, dates, definition paths, limits, security, solution files, what is refused and what is not yet compared |
| [Rollup columns](rollup-columns.md) | Types and aggregates, definition paths, filters and hierarchy, semantics, companions and states, the mass and incremental jobs, `CalculateRollupField`, security, solution files, what is refused |
| [Autonumber columns](autonumber-columns.md) | `AutoNumberFormat`, generated values on Create, sequences, seed messages |
| [Elastic tables](elastic-tables.md) | Partitions, time to live, bulk messages, session token, what is refused and the known gaps |
| [Bulk operations](bulk-operations.md) | `CreateMultiple`, `UpdateMultiple`, `UpsertMultiple`, `Upsert` and PATCH upsert on standard tables, the two-way plug-in merge, images, what is refused |
| [Files and images](files-and-images.md) | File and image columns, blob stores, thumbnails, known differences |
| [Activities and notes](activities.md) | Activities, `activitypointer`, party lists, notes and their attachments, custom activities, `SendEmail` without a provider, refused messages, known limits |
| [Change tracking](change-tracking.md) | `ChangeTrackingEnabled`, `RetrieveEntityChanges`, Web API delta queries, the deletion log and its retention, known limits |
| [Glossary and synonyms](glossary-and-synonyms.md) | The five knowledge source, synonym and glossary tables, creating rows over the Web API, what MCP returns, solutions, known limits |
| [Environment variables](environment-variables.md) | Definition and value tables, write rules, import and export, `IEnvironmentVariableService` for plug-ins, `xrmd envvar`, known limits |

**Solutions and apps**

| Page | What it covers |
|---|---|
| [Solutions](solutions.md) | Messages, managed solutions and layers (install, upgrade, uninstall), import and export, preserved XML, deleting a solution, size limits, known limits |
| [Model-driven apps](model-driven-apps.md) | The app picker (`/apps`), site map, views, forms, commands, web resources and form scripts, PCF controls, dashboards, timeline, classic and modern looks, xrmverse extensions (app side panes, app OnLoad, subgrids filtered by a form column), known limits |

**Logic and integration**

| Page | What it covers |
|---|---|
| [Plug-ins](plugins.md) | Registration, pipeline stages, messages, values the server sets, sandbox, trace, async queue, known limits |
| [Custom APIs](custom-apis.md) | Imported custom API definitions: tables, calling through the Web API and a plug-in's organization service, validation, the main operation, `$metadata`, solutions, known limits |
| [Classic workflows](workflows.md) | Workflows, business rules and XAML actions from solutions: triggers, stages and order with plug-ins, background jobs and waits, `ExecuteWorkflow`, custom workflow activities, the step catalog, known limits |
| [Workflow studio](workflow-studio.md) | The visual editor at `/studio/workflows`: access by Process privileges, the list, flow canvas, properties panel, code view with live diagram, problems, save and activate, known limits |
| [Workflow authoring as code](workflow-authoring.md) | Workflows, business rules and actions as YAML: the format, `xrmd workflow`, the authoring API and MCP tools, privileges, export, assumed shapes, known limits |
| [Webhooks](webhooks.md) | Service endpoints of contract 8 and their steps: registering (CLI, Web API, SDK), the request sent, outcomes and retries, known limits |
| [Cloud flow connector](flow-connector.md) | xrmverse's own custom connector for cloud flows: setup with `xrmd connector export`, the row and custom API actions, column types, known limits |

**AI agents and tools**

| Page | What it covers |
|---|---|
| [Skills for coding agents](agent-skills.md) | The seven agent skills that teach Claude to use `xrmd`: installing them as a Claude Code plugin, what each covers, the rules they keep |
| [MCP](mcp.md) | The built-in MCP server for AI agents: connecting a client, the tools, knowledge for agents, workflow and migration tools |
| [Admin API](admin-api.md) | The `/admin` endpoints used by the CLI and the web admin |

**Working on xrmverse itself**

| Page | What it covers |
|---|---|
| [Development](development.md) | Building and testing the repository, acceptance tests |

## Known limits

The limits of each feature are at the end of its page; the full list, with the outlook of each entry, is in
[Known issues and limitations](../../known-issues.md).

## See also

- [Administrator manual](../administrator/README.md): installing the server and the organizations you build on
- [User manual](../user/README.md): what the people who use your app see
- [Architecture](../../architecture.md)

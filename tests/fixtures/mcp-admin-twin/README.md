# MCP and hierarchy settings twin pins (S.2h2a)

What xrmverse's MCP server (its tools and resources) and the Admin API's hierarchy security settings do today, written once from the
code before they move from the Microsoft SDK types onto xrmverse's model types, and compared on every later run. These files are
**twin pins of MCP and the settings**: they hold what our own members do for a fixed corpus. They are not goldens of a stored or wire
format, and nothing here describes Dataverse.

| File | Written by | What each entry holds |
| --- | --- | --- |
| `tables.txt` | `McpAdminTwinTests.Tables_are_todays` (`tests/Xrmd.Integration.Tests/`) | one section per table (`=== describe_table {table} ===`): the text of `describe_table`; then `list_tables`, filtered to the system tables and the pin's own tables (the `pb_` tables the test creates in its own database left out) |
| `tools.txt` | `McpAdminTwinTests.Tools_are_todays` | a first line with the audit flags read back; then one section per case (`=== {name} ===`): the core calls, the dumps of the `ContextDumpPlugin` steps at stages 20 and 40 of the messages the tool sends (each keyed collection with an `(order)` line), the tool's text (`text:`), its error (`isError true:`) or the resource's contents or JSON-RPC error; for a write, the row read back and its audit rows |
| `hierarchy.txt` | `McpAdminTwinTests.Hierarchy_is_todays` | one section per call of `/admin/hierarchy-security`: the core calls, the dumps of the steps on `organization` Update at stages 20 and 40, the status and body, then the `organization` row's two settings columns and the excluded tables read back |

## The corpora

- **Tables.** `account`, `annotation`, `asyncoperation`, `businessunit`, `contact`, `copilotglossaryterm`, `organization`, `systemuser`,
  `task`, and the pin's own tables: `new_mcptwin` (user owned, with a description and labels, a text, memo, whole number, decimal,
  float, money, date and time, date only, boolean, choice and multi-select choice column, a lookup, a customer lookup, a secured
  column, a column with only a localized label and one with no label) and `new_mcptwinplain` (organization owned, no labels). Between
  them they reach every kind of column and setting the table description writes: ownerships, required levels, read-only and secured
  columns, maximum lengths, lookup targets, options of choice, state, status and entity name columns, helper columns of money and
  lookups, synonyms and glossary terms.
- **Tools.** Each tool and resource, as an administrator and, where the answer depends on the caller, as callers with narrower roles:
  `describe_table` and the `xrmverse://tables/{name}` resource (each caller of the knowledge reads, a secured knowledge column, an unknown
  table, an empty name, one row per page); `list_glossary_terms` by table, source, both, and a table no source names;
  `list_custom_apis` (by name in another case, an unknown name, one row per page); `query` with FetchXML and OData (paging with a
  cookie, `count`, `top`, an aggregate, a link and an expand, a secured column, and each refusal of its arguments); `create_record`,
  `update_record` and `delete_record` with a value of each kind and nulls, and their refusals; `get_audit_history` of a record, of a
  column, of a table without audit and of a deleted record; `get_plugin_traces` and `get_async_jobs` with their filters;
  `list_solutions`, `list_component_layers`, `export_solution` (its zip's entries as hashes, and over a lowered size limit); the
  `xrmverse://schema` resource with and without a publisher (the default publisher's prefix: the pin's own tables, whose float column
  the schema YAML refuses, and a prefix no table has, set on the default publisher for that case and set back).
- **Hierarchy.** `GET`; `PUT` with `enabled` alone, `depth` alone, `excludedTables` alone (names in another case and with spaces),
  all three and an empty body; an unknown table; a depth the organization rules refuse, with exclusions (read after it); a depth over
  the range; a caller who is not an administrator; a step at stage 20 that throws, then removed; a step at stage 40 that throws after the
  core's Update, then removed (the row read after it).

Each test runs on its own database. In `tools.txt` auditing is switched on for the organization and `new_mcptwin`, off for `account`,
and set back afterwards; the first line says what it read back. The rows the arrangement creates take fixed ids that grow with the
order of creation, so a read without an order returns them in one order on both providers; aggregates leave out the group of empty
values, whose place in the order differs between the providers. The same files pass on SQL Server and on PostgreSQL.

## How each test reaches the code

- The MCP server is reached through its client (`McpTests.ConnectAsync`) on the host of the test, the Admin API through the host's HTTP
  client; the host's `IPipelineCore` is a `CoreCallRecorder` of its core, with a query or a column selection written member by member.
- The `ContextDumpPlugin` steps are configured with the `#order` suffix and write into `pb_pipe2log`; the core calls of those writes
  are left out. A row a write leaves is read back with the core's `RetrieveImageAsync`.
- `list_custom_apis` and `describe_table` with one row per page set `MetadataTools.PageSize` to 1 and restore it; `Tools_are_todays`
  holds `McpTests.MetadataPageSize` for its whole run, as every test that sets the size does while it is set. The over-limit
  `export_solution` sets `Mcp:ExportSolutionMaxBytes` to 100 and clears it.

So the tests compile and read the same whichever types MCP and the settings take.

## Normalisation and long texts

Ids are named (`{user}`, `{businessunit}`, `{organization}`, `{useraad}`, `{defaultpublisher}`, `{system}`, the callers' and the
names each test gives its own records) or numbered `{id1}`… in first-seen order; `{empty}` is the empty id; identity tokens of the
dumps are numbered `@1`… in first-seen order; dates from 2020 to 2099, in ISO form or formatted, are written `{date}` (the fixed dates
the scenarios write, 2001 and 2101, are kept); row versions are written `{version}`; the size and base64 text of an exported solution
are written `{size}` and `{base64}` (the size also in the over-limit refusal); in a fault's text the name of a security privilege is
written `{privilege}`. A long text is written as its SHA-256 and length, taken after its ids and dates are normalised.

## Facts found while pinning

- The model's column type and table ownership enums have the names of their SDK counterparts value by value.
- A stage 20 plug-in that changes a `RetrieveMultiple` query changes the caller's own query object: a tool that reads page after page
  reuses the changed query.
- `RetrieveRecordChangeHistory`, `RetrieveAttributeChangeHistory` and `ExportSolution` have no `sdkmessage` row: no plug-in step can
  be registered on them, so `tools.txt` has no dumps of these messages.
- `update_record` with the empty id is refused as a request without an id; with an id that names no row it is a "does not exist".
- In a grouped aggregate the group of empty values comes first on SQL Server and last on PostgreSQL.

## Rules

A missing file is written once and its test fails ("twin file … written, review and commit"); an existing file is never rewritten.
These files are not edited once written: a pin that fails is a change of behaviour. They keep their bytes (`-text` in
`.gitattributes`).

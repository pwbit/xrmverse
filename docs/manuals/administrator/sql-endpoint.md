# SQL endpoint

[← Administrator manual](README.md)

The read-only SQL (TDS) endpoint was **removed** in every organization (from the release that removed the SQL
endpoint): those that use the xrmverse SDK and those that use the Microsoft SDK alike. This page stays at its address so
that the links in the CLI messages, the server log and older documents still say what happened and what to use
instead. The difference is listed in [Known issues](../../known-issues.md).

## What changed

- No organization has a SQL endpoint any more, and nothing can turn one on: the server has no TDS listener and no
  `Tds:*` setting.
- `xrmd server init --tds-port`, `--tds-cert`, `--tds-key` and `xrmd server org add --tds-port` are refused (exit 2) with
  the reason and a link to this page, before anything is written.
- The JSON of `xrmd server init` and `xrmd server org add` no longer has `sqlServer`; `xrmd server status` no longer has
  `tdsPort`, `tdsCertificate` or `tdsCertificateExpires`; `xrmd server doctor` no longer has `tdsPort` or the
  `tds-certificate` check. See [CLI `xrmd`](cli.md#set-up-a-server).
- SQL logins of the local identity provider are gone with the endpoint. Web sign-in and the passwords set by
  `xrmd idp user set-password` are unchanged.

## What TDS clients see

SQL Server Management Studio, sqlcmd, Power BI through the SQL Server or Dataverse (TDS) connector,
`Microsoft.Data.SqlClient` and every other TDS client **no longer connect**. After the upgrade nothing listens on the
former port, so the client reports its own network error ("connection refused", or a timeout when a firewall drops the
packets), not a SQL error.

## Reading data instead

Read data through the Web API (OData v4), with a token from Entra or the [local identity provider](local-idp.md):

- `$select`, `$filter`, `$orderby`, `$top` and `$expand` for the columns, rows and related records you need;
- `$apply` for grouped and aggregated results;
- FetchXML through `fetchXml=` on the table's collection.

The rules and limits of these queries are in [Queries](../developer/queries.md). Power BI and other tools that speak OData can read
the Web API directly.

## Upgrading an installation that had it

1. **Install the new CLI first** (see [Install the CLI](install.md#2-install-the-cli)). An older CLI renders the old
   compose file: the new server then ignores the TDS settings, the former port answers nothing, and the `tds-certs`
   service keeps running.
2. Run `xrmd server upgrade --dir <dir>` (or `xrmd server up --dir <dir>`). It removes `ORG_<ORG>_TDS_PORT` and
   `XRMD_TDS_BIND` from `.env`, the `tds-certs` service and the published SQL ports from the compose file, then the
   folder `<dir>/tds` with its certificate copies, and prints what it removed once. If the command fails after it saved
   `.env`, run it again: the next run deletes `<dir>/tds`. If `<dir>/tds` cannot be deleted (its files belong to
   another user, for example), every run prints that it could not delete it: the folder holds copies of your
   certificates and their private keys, so **delete it yourself**.
3. **Close the former SQL endpoint ports in your firewall**: the port of each organization that had the endpoint (5558
   for the first one and the next ports by default, or the ports you chose, such as 1433). The CLI names the ports when
   it removes them, but not on a run that follows a failed one, so check your firewall rules yourself.
4. Behind your own proxy, `certs/tds.crt` and `certs/tds.key` are no longer used. The CLI never deletes them; delete
   them when you like.

Until the upgrade has run, `xrmd server status` prints a line and `xrmd server doctor` the warning `sql-endpoint-removed`
for the TDS settings still in `.env` (or, once they are gone, for a `<dir>/tds` folder that is still there), and
`xrmd server org add` and `org remove` refuse (exit 5) while the settings are left.
A server that is still given `Tds:*` settings (a compose file rendered by an older CLI, or a deployment of your own)
starts as usual, ignores them and logs one warning at startup.

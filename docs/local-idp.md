# Local identity provider

[← xrmverse documentation](../README.md#documentation)

## Introduction

Local mode lets an xrmverse environment sign people and services in with its own identity provider (IdP). No Microsoft Entra
ID tenant is needed, and nothing leaves your network to sign in. This page is the reference for operating it.

### Compared with Dataverse

| Area | xrmverse Local mode | Compared with Dataverse |
|---|---|---|
| Identity provider | The server's own IdP, endpoints under `/adfs/*` | **Extra**: Dataverse signs in with Entra ID only |
| Flows | Client credentials, authorization code with PKCE, device code, refresh tokens | Covers what MSAL-based Web API clients and the xrmverse tools use |
| Multi-factor | Password plus optional TOTP | **Narrower** than Entra policies (no conditional access) |
| Application users | A confidential client bound to any enabled `systemuser` you choose | **Differs**: there is no `systemuser.applicationid` |
| Power Platform CLI (`pac`) | Does not connect | **Narrower**: `pac` uses the SOAP organization service, which xrmverse does not serve |
| Transport | HTTPS only | Same as the cloud service |

### Tasks at a glance

| Task | Command or place | Chapter |
|---|---|---|
| Create an environment in Local mode | `xrmd server init --auth local` | [Create an environment](#create-an-environment) |
| Give a user a password, TOTP | `xrmd idp user set-password`, `xrmd idp user totp enable` | [Users and TOTP](#users-and-totp) |
| Let a service sign in | `xrmd idp client add --app-user` | [Services](#services) |
| Connect from .NET | MSAL.NET and the Web API | [Connect a Web API client](#connect-a-web-api-client) |
| Move to Entra later | Remap `azureactivedirectoryobjectid` | [Moving from Local to Entra](#moving-from-local-to-entra) |

## When to choose Local

Choose Local when:

- the environment has no Internet access, or must work with the Internet blocked;
- you have no Entra tenant, or do not want to register applications in it;
- you want a quick install for a team, a lab or a CI environment.

Choose Entra ([Installing xrmverse](install.md#4-entra-app-registrations)) when you already manage users there and want single sign-on, conditional access or multi-factor policies beyond TOTP.

### How it works

Local mode serves the OAuth 2.0 endpoints under `/adfs/*` of the environment's own host. They follow the layout of Active
Directory Federation Services, so MSAL and other OAuth 2.0 libraries find them as they find an on-premises server's.

| Flow | Used by |
|---|---|
| Client credentials | Services |
| Authorization code with PKCE | Browsers, the web admin, the CLI |
| Device code | The CLI on a machine without a browser |
| Refresh tokens | All of the above |

Users have a password and optionally a TOTP code. There is no consent screen: the clients are first-party.

## Create an environment

```bash
xrmd server init --dir /srv/xrmd --org acme --domain example.com --tls acme --acme-email admin@example.com \
  --auth local --accept-microsoft-license --accept-sql-server-eula
```

`--auth local` needs an `https://` host for every organization ([HTTPS only](#https-only)). `init` generates the administrator and an initial password, and prints the password once:

```text
Initial admin password for acme (shown once): ...
```

### The initial administrator password

The password is also written to `<dir>/secrets/<org>/admin-password`. Every organization has its own folder, and its container mounts only that folder, so one organization cannot read another's password. Neither `secrets` nor the organization folder can be accessed by other users (both are created 0700 for you; the container setup then gives each organization folder to the server's group, mode 2770, with no access for others). `xrmd server org remove` deletes the organization's folder. The server reads the file at its first start, sets the password and deletes the file. After that the password exists only in the database, as a hash. The administrator's user name is the one `init` printed: `Administrator`, or the `SEED_ADMIN_NAME` of `.env`.

When you re-run `init` for an organization that already has its administrator, the administrator and credential are kept and no new password is made. To set one, use `xrmd idp user set-password`.

### First sign-in

Sign in to the web admin at `https://<host>/manage/` with that user name and password. Sign in with the CLI:

```bash
xrmd auth login --profile acme --url https://acme.example.com/ --mode device-code --idp local
```

`--idp local` uses the server's own IdP: the authority is `<url>adfs/` and the client id defaults to `xrmd-cli`. `init` prints this command for each organization. With the proxy's internal CA, the command also carries `--ca-file <dir>/certs/caddy-root.crt`, so that the CLI trusts that host only. Later logins of the same profile keep the CA file. Then run `xrmd auth status` to see the profile.

## Users and TOTP

A user is a normal `systemuser` row. It can sign in once it has a local credential. Set or change the password (at least 12 characters, read from standard input, never from the command line):

```bash
printf '%s\n' 'a long passphrase' | xrmd idp user set-password kim@example.com --password-stdin
```

The user is given as a domain name, a `systemuserid` or an object id.

Turn TOTP on, so that sign-in needs a code from an authenticator app:

```bash
xrmd idp user totp enable kim@example.com    # prints an otpauth:// URI once
xrmd idp user totp disable kim@example.com
xrmd idp user remove kim@example.com         # removes the credential, not the user
```

Add the `otpauth://` URI to the app (paste it, or turn it into a QR code with any tool).

### What each change does

| Change | Effect |
|---|---|
| Set a password | Writes a new GUID to `azureactivedirectoryobjectid` when the user has none (the `oid` of the user's tokens); ends the user's sessions and refresh tokens; clears a lockout |
| Enable TOTP | Ends the user's refresh tokens |
| Five failed sign-in attempts | The account is locked for 15 minutes; the sign-in page never says which part was wrong |
| Disable the user (`isdisabled`) or remove the credential | No new tokens and no refresh from now on; access tokens already issued stay valid until they expire |

## Services

A service (a script, an integration, a CI job) signs in with a client id and a secret, and acts as one user.

```bash
xrmd idp client add --name "nightly import" --app-user svc-import@example.com
```

The command prints the client id and the secret once. Store the secret now: it is not shown again, and not listed later. `xrmd idp client list` shows the clients without secrets, `xrmd idp client remove <client id>` deletes one.

Notes:

- xrmverse has no `systemuser.applicationid`. A confidential client is bound to **any enabled `systemuser` that you choose**. Create a dedicated user for each service, give it the roles the service needs, and use it with `--app-user`. Do not bind a service to a person.
- The tokens of the client carry that user's identity, so `WhoAmI` returns the user bound to the client.
- If the bound user is disabled or deleted, the client gets `invalid_grant`.
- A client-credentials request without `scope` is accepted: the token has `aud` set to the environment's audience and no `scp` claim (no scope was granted). A scope for another resource is refused with `invalid_scope`.
- The built-in clients `xrmd-cli` and `xrmd-web` are public, are recreated at every start and cannot be removed.

For a desktop application that signs a person in with a browser, make a public client:

```bash
xrmd idp client add --name "my tool" --public --redirect-uri http://localhost
```

## Connect a Web API client

Use the environment's URL with the audience as the host, the authority `https://<host>/adfs/` and the scope
`https://<host>/.default`. Then call the Web API with the token. For example, with MSAL.NET and a service (client
credentials):

```csharp
var msal = ConfidentialClientApplicationBuilder.Create("<client id>")
    .WithClientSecret("<secret>")
    .WithAuthority("https://acme.example.com/adfs/", validateAuthority: true)
    .Build();
var token = await msal.AcquireTokenForClient(["https://acme.example.com/.default"]).ExecuteAsync();

using var http = new HttpClient { BaseAddress = new Uri("https://acme.example.com/api/data/v9.2/") };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
var me = await http.GetStringAsync("WhoAmI");
```

A person signs in the same way with a public client (`xrmd idp client add --public`) and MSAL's interactive or device-code
flow. A Web API request without a token gets a 401 whose `WWW-Authenticate` header names the authorization URI, as Dataverse
does, so a client can discover the authority. The integration tests `Idp/ClientCredentialsTests` (client credentials) and
`Idp/InteractiveFlowTests` (device code) run these flows with MSAL.NET.

`ServiceClient` and `CrmServiceClient` connection strings do not connect: they use the SOAP organization service, which no
organization serves (see [SOAP organization service](microsoft-sdk.md#soap-organization-service)).

## HTTPS only

Local mode requires `Auth:Audience` with `https://`. The host refuses to start otherwise, and `server init --auth local` refuses an organization without an `https` URL. There is no HTTP exception: MSAL rejects authorities that are not HTTPS. Use the production install with certificates ([Certificates](install.md#6-certificates)).

Clients must trust the certificate. With Caddy's internal CA, trust `caddy-root.crt` as described there.

### Behind a reverse proxy

The IdP builds its issuer and URLs from the configured audience. A proxy in front of xrmverse must forward `Host` and `X-Forwarded-Proto` (Caddy does by default, and the generated Caddyfile is correct). If they do not match the audience, you get 404 on `/adfs/*` or issuer errors in the clients. See [Your own reverse proxy](install.md#7-your-own-reverse-proxy).

## Sessions and limits

- The IdP's own login cookie is protected with ASP.NET Core Data Protection keys. These keys are **not persisted**: a server restart signs people out of the IdP login pages only. Access and refresh tokens stay valid, so a client that has a refresh token does not notice. Persisting the keys is on the backlog.
- `prompt=login`, `max_age` and consent prompts are ignored. There is no consent screen, because only first-party clients exist.
- Access tokens are signed JWTs and are not encrypted; codes and refresh tokens are.
- Key rotation is not available yet (backlog B1). The signing key is created at the first start and used until then.

## pac does not connect

The Power Platform CLI (`pac`) does **not** connect to xrmverse, in Local mode or with Entra: it uses the SOAP organization service, which no organization serves (see [SOAP organization service](microsoft-sdk.md#soap-organization-service)). To move solutions use `xrmd solution import` and `xrmd solution export` (see [Solutions](solutions.md)).

## Where the keys are

Each organization has its own key ring: one RSA 2048 signing certificate and one encryption certificate, created at the first start in Local mode. They are stored in the organization's database (SQL Server or PostgreSQL), in the `auth` schema, as PFX bytes. Passwords are stored as hashes there too.

So **a database backup contains the signing keys**, and whoever can read the backup can forge tokens for that organization. Protect the backups as you protect the database. The database already holds all the data of the organization, so it is the trust boundary.

A restore brings the keys back with the data, so tokens issued before the backup stay valid.

## Moving from Local to Entra

The token's `oid` is the user's `systemuser.azureactivedirectoryobjectid`. In Local mode, creating a credential for a user without one writes a new GUID there. An Entra token carries the Entra object id instead, so after you switch the organization to `--auth entra` each user must have the `azureactivedirectoryobjectid` of the matching Entra account. Remap the column before the switch, user by user (with a SQL `UPDATE` of `data.systemuser`, or an update of the `systemuser` row through the Web API), and set the administrator's Entra object id: `--admin-object-id` of `server init`, or `ORG_<ORG>_ADMIN_OBJECT_ID` in `.env` for an installation made by `server init` (`SEED_ADMIN_OBJECT_ID` is the key of the single-organization `docker/.env`). Services that used a client secret need an Entra app registration and an application user. The local credentials and clients stay in the `auth` schema and are ignored.

## See also

- [Installing xrmverse](install.md)
- [Security](security.md)
- [SQL endpoint](sql-endpoint.md): available with Local mode only
- [CLI xrmd](cli.md)

# Install xrmverse, step by step

[← Step-by-step guides](README.md)

## Introduction

This guide takes an administrator from an empty server to the first working application. Every command is explained:
what it does, why it is needed and what you should see. The reference for every option is the
[Administrator manual](../administrator/README.md), mainly [Installing xrmverse](../administrator/install.md).

### The example scenario

The guide follows one concrete case. Where you need another choice, the step says so.

| Item | Value in the example |
|---|---|
| Server | An Ubuntu 24.04 virtual machine, x86-64, 8 GB of RAM |
| Domain | `example.com`, managed by you |
| Organization | `contoso`, reached at `https://contoso.example.com` |
| Database | The SQL Server Express that comes with the installation |
| Sign-in | Microsoft Entra ID |
| Certificates | Let's Encrypt, automatic |
| Installation folder | `/srv/xrmd` |
| Version | The latest published release |

### How an installation is made

An xrmverse installation is a folder on the server (here `/srv/xrmd`) that holds a `.env` file with every setting and
secret, plus two files generated from it: `docker-compose.yml` and `Caddyfile`. Docker runs three kinds of containers:

- **Caddy**, the proxy: the only one exposed to the Internet (ports 80 and 443). It manages the HTTPS certificates and
  sends each request to the right organization by host name.
- **One `xrmd` container per organization**: each organization is a separate environment with its own database, users,
  data and solutions (like a Dataverse environment).
- **The database**: SQL Server or PostgreSQL, one server that holds the database of every organization.

```mermaid
flowchart LR
  NET[Internet] -- 443 --> C[Caddy]
  C --> X1[xrmd-contoso] --> DB[(SQL Server<br/>database contoso)]
  C --> X2[xrmd-fabrikam] --> DB2[(SQL Server<br/>database fabrikam)]
```

Everything is managed with one command line program, `xrmd`. Never edit `docker-compose.yml` or `Caddyfile` by hand:
change `.env` (or run an `xrmd` command) and the files are generated again.

### The steps at a glance

```mermaid
flowchart TD
  S1[1. Prepare the server] --> S2[2. Install the xrmd CLI]
  S2 --> S3[3. Register the apps in Entra ID]
  S3 --> S4[4. Initialize the installation]
  S4 --> S5[5. Start the server]
  S5 --> S6[6. Check that everything works]
  S6 --> S7[7. Sign in]
  S7 --> S8[8. Give people access]
  S8 --> S9[9. Install the application]
  S9 --> S10[10. Add more organizations]
  S10 --> S11[11. Day-to-day operations]
```

## 1. Prepare the server

### 1.1 Check the requirements

xrmverse runs on **Linux x86-64** only (no ARM, no Windows as a server). You need at least 2 GB of RAM for SQL Server plus
about 1 GB for each organization: for one or two organizations, 8 GB is enough.

The server must be able to download the images from `ghcr.io` (xrmverse), `docker.io` (Caddy) and `mcr.microsoft.com`
(SQL Server), and the Microsoft SDK package from `api.nuget.org`. Without Internet access, follow the
[offline install](../administrator/install.md#9-offline-install).

Ports **80 and 443** must be reachable from outside: 443 for the users, 80 for Let's Encrypt to issue the certificates.

### 1.2 Install Docker

```bash
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker $USER      # then sign out and in again
docker compose version
```

- The first command installs Docker Engine with the Compose v2 plug-in (it is Docker's official script; you can also
  follow Docker's guide for Ubuntu).
- The second lets you use Docker without `sudo`.
- The last must answer with a version, such as `Docker Compose version v2.x`. If it fails, Compose is missing and
  xrmverse will not start.

### 1.3 Create the DNS records

In your DNS provider create an `A` record that points to the server's public IP address:

- `contoso.example.com` → the server's IP, one per organization;
- or one wildcard record `*.example.com` → the server's IP, which also covers future organizations.

Check from the server itself with `getent hosts contoso.example.com`: it must answer with the right IP. Without working
DNS, Let's Encrypt does not issue the certificate.

## 2. Install the xrmd CLI

```bash
curl -fLO https://github.com/pwbit/xrmverse/releases/latest/download/xrmd-linux-x64.tar.gz
curl -fLO https://github.com/pwbit/xrmverse/releases/latest/download/SHA256SUMS
sha256sum -c --ignore-missing SHA256SUMS
sudo tar -C /usr/local/bin -xzf xrmd-linux-x64.tar.gz xrmd
xrmd --version
```

- The two `curl` commands download the CLI and the checksum file from the **latest published release**: the
  `releases/latest/download/` path is a fixed GitHub link that always points to the latest release, so you do not have
  to write the version number.
- `sha256sum -c` compares the checksum of the downloaded file: it must print `xrmd-linux-x64.tar.gz: OK`. If it does not,
  the download is corrupt: download it again.
- `tar` extracts only the `xrmd` executable into `/usr/local/bin`, so it works from any folder. It is self-contained: no
  .NET runtime is needed.
- `xrmd --version` prints the installed version (followed by `+` and the commit): note it, the next steps use it.

To install a specific version instead (for example to match another environment), replace `latest/download` with
`download/v<version>`, for example `.../releases/download/v0.1.11/xrmd-linux-x64.tar.gz`.

**Why the version matters.** The CLI's version decides the server's version: at initialization the CLI writes into `.env`
the image with its exact number, for example `ghcr.io/pwbit/xrmd:0.1.11`. `latest` is only for downloading the CLI: there
is no `latest` server image, so you always know exactly what runs.

## 3. Register the apps in Microsoft Entra ID

Skip this step if you choose local sign-in (see [Without Entra ID](#without-entra-id---auth-local) at the end).

You need two registrations in the Entra portal (Microsoft Entra admin center → App registrations):

1. **The organization's API**, one per organization:
   - in *Expose an API*, set the Application ID URI to `https://contoso.example.com` (no trailing slash). Entra accepts it
     only if `example.com` is a verified domain of the tenant; otherwise use `api://…` and then set
     `ORG_CONTOSO_AUDIENCE` in `.env`;
   - in the *Manifest*, set `accessTokenAcceptedVersion` to `2`.
2. **The web admin (`/manage`)**: a registration with the *Single-page application* platform, redirect URI
   `https://contoso.example.com/`, and in *API permissions* the scope exposed by the API of point 1.

Note three values: the **Tenant ID** (a GUID), the **Object ID** of your Entra user (it becomes the first System
Administrator) and the **Client ID** of the single-page app.

> Entra v2.0 tokens carry the API's application (client) id, a GUID, as their audience (the `aud` claim), not the
> Application ID URI. After step 4, set both in `.env`, the Application ID URI first:
> `ORG_CONTOSO_AUDIENCE=https://contoso.example.com;<API client id>`
> (see [Entra app registrations](../administrator/install.md#4-entra-app-registrations)).

## 4. Initialize the installation

This is the central command: it decides the database, the sign-in, the host names, the certificates and the SDK. It
starts nothing yet: it only writes the files.

```bash
sudo mkdir -p /srv/xrmd && sudo chown $USER /srv/xrmd
xrmd server init --dir /srv/xrmd \
  --org contoso \
  --auth entra --tenant-id <TENANT-ID> --admin-object-id <YOUR-OBJECT-ID> \
  --domain example.com \
  --tls acme --acme-email admin@example.com \
  --accept-microsoft-license \
  --accept-sql-server-eula
```

| Option | What it does |
|---|---|
| `--dir /srv/xrmd` | The installation folder. Every later command takes it. |
| `--org contoso` | Creates the organization `contoso`. Repeatable: `--org contoso --org fabrikam`. |
| `--auth entra` | Users sign in with Entra ID. Alternatives: `local` (xrmverse is the identity provider) and `dev` (development tokens, **for evaluation only**; it is the default). |
| `--tenant-id`, `--admin-object-id` | The tenant, and the user who becomes System Administrator of the organization. |
| `--domain example.com` | Each organization answers at `<org>.example.com`. For another name: `--public-host contoso=crm.contoso.com`. |
| `--tls acme --acme-email …` | Caddy requests and renews the certificates from Let's Encrypt on its own. Alternatives: `files` (your own certificate, `--tls-cert` and `--tls-key`) and `internal` (Caddy's internal CA, for tests). |
| `--accept-microsoft-license` | You accept the license terms of the Microsoft SDK and the CLI installs it into `/srv/xrmd/sdk`. xrmverse does not distribute it: you download it from NuGet. Pass it only if you accept the terms. |
| `--accept-sql-server-eula` | You accept the license terms of SQL Server Express, which runs in the bundled container. Without it, `init` asks at the terminal. Pass it only if you accept the terms. |

**Other database choices** (make them now: the engine cannot be changed later):

- an existing SQL Server: add `--sql-connection '<connection string>'`;
- another SQL Server edition: `--sql-edition` (Express limits each database to 10 GB, see
  [SQL Server editions](../administrator/sql-server-editions.md));
- PostgreSQL: `--database postgresql` (a bundled `postgres:16-alpine` container, or your own server with
  `--sql-connection "Host=…;Username=…;Password=…"`); there are no SQL Server terms to accept then.

**What you should see.** `init` creates `.env`, `docker-compose.yml`, `Caddyfile` and the `sdk` folder in `/srv/xrmd`,
then prints the DNS records to create and, for each organization, the `xrmd auth login …` command for step 7. Copy that
output somewhere.

**Protect `.env`**: it holds the SQL Server password and the other keys. Keep a safe copy of it: a restore needs it.

## 5. Start the server

```bash
xrmd server up --dir /srv/xrmd
```

It downloads the images (a few minutes the first time) and starts the database, the organizations and the proxy. At the
first start each organization creates and prepares its own database. Caddy requests the certificates from Let's
Encrypt.

If `up` refuses to start, the message says why. The usual cases are a missing Microsoft SDK (run
`xrmd sdk install --dir /srv/xrmd`) or SQL Server terms that were not accepted.

## 6. Check that everything works

```bash
xrmd server status --dir /srv/xrmd
```

One row per organization, with its state and public URL. Exit code 1 when an organization is not healthy.

```bash
xrmd server doctor --dir /srv/xrmd
```

Runs every check: database, file store and, for each public host, DNS and certificate (it warns 14 days before the
certificate expires). Every row should be OK.

```bash
curl https://contoso.example.com/healthz
```

It must answer `ok`. If it does from another machine, DNS, ports and certificate are right.

Optional, recommended in production: check that the image is really the one signed by the project, with
[cosign](https://docs.sigstore.dev/cosign/system_config/installation/):

```bash
V=$(xrmd --version | cut -d+ -f1)   # the installed version, without the commit suffix
cosign verify ghcr.io/pwbit/xrmd:$V \
  --certificate-identity-regexp '(?i)^https://github\.com/pwbit/xrmverse(-private)?/\.github/workflows/release\.yml@refs/tags/v' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

## 7. Sign in

### 7.1 From the command line

Run the command that `init` printed in step 4. It looks like this:

```bash
xrmd auth login --profile contoso --url https://contoso.example.com/ --mode device-code --client-id <CLIENT-ID> --tenant-id <TENANT-ID>
```

It creates the **profile** `contoso` (in `~/.xrmd/config.json`): from now on every command with `--profile contoso` talks
to that organization. With `device-code` the CLI shows a code and an address: open it in a browser, sign in with Entra
and the CLI receives the token. On a server without a browser it is the easiest way.

### 7.2 From the web admin

Open `https://contoso.example.com/manage` and sign in with your Entra user. Only users with the **System Administrator**
or **System Customizer** role get in. The *Environment* page shows the organization's state, version and schema (see
[Web admin](../administrator/web-admin.md)).

## 8. Give people access

In the web admin (`/manage`):

1. **Users**: create or synchronize the users;
2. **Business units**: create the organization structure, if you need one;
3. **Security roles**: assign roles to the users.

It is the same security model as Dataverse (roles, business units, teams). The CLI does the same (`xrmd user add`,
`xrmd role assign …`, see [Security](../administrator/security.md)).

## 9. Install the application

Here the **deployment lifecycle** applies, the same for every organization and every application (see
[Deployment lifecycle of an application](../../architecture.md#deployment-lifecycle-of-an-application)):

1. create the organization (done in step 4, or with `server org add`);
2. import the default solution, if the application has one;
3. import the application's own solution, then run its setup step if it has one.

**No manual customization in between**: everything the application needs is in its solutions.

```bash
xrmd solution import ./DefaultSolution.zip --profile contoso --async
xrmd solution import ./MyApp_1_0_0_0.zip --profile contoso --async
```

- `solution import` uploads the zip (the same format as Dataverse) into the profile's organization.
- `--async` queues the import as a system job and shows its progress every 2 seconds: the right choice for large
  solutions. `--timeout <minutes>` sets how long to wait.
- `--mode` decides what happens to a version that is already installed: `update` (default, imports over it), `upgrade`
  (imports and applies at once, refuses when it would lose data), `stage` (imports as `<name>_Upgrade`, applied later with
  `xrmd solution promote`).

At the end, the web admin shows the imported solutions under **Solutions** and what they brought under **Tables**. Users
open the apps at `https://contoso.example.com/apps`.

## 10. Add more organizations

```bash
xrmd server org add fabrikam --dir /srv/xrmd --admin-object-id <OBJECT-ID>
```

It creates the organization `fabrikam` at `fabrikam.example.com`, adds it to `.env`, generates the files again and starts
**only** its container, without touching the others. With Entra it also needs its own API registration (step 3). Then
repeat the cycle: sign-in (step 7), users (step 8), solutions (step 9).

To remove it: `xrmd server org remove fabrikam --dir /srv/xrmd`. The database stays unless you add `--drop-database`.
See [Multiple organizations](../administrator/multiple-organizations.md).

## 11. Day-to-day operations

### Backup

```bash
xrmd org backup contoso --profile contoso
```

Writes a SQL Server `.bak` (a `.dump` on PostgreSQL) and a `.files.tar` with the attached files into the `backups`
volume. Restore with `xrmd org restore contoso --file <path>`. Besides the backups, keep a copy of `/srv/xrmd/.env` and
`/srv/xrmd/certs`.

### Upgrade

```bash
xrmd server versions --dir /srv/xrmd            # which versions exist and which one is installed
# install the new CLI first (repeat step 2: download the latest release again)
xrmd server upgrade --dir /srv/xrmd --to latest
```

`--to latest` finds the newest release and writes its exact number (it stops when the CLI is older); you can also give a
version, for example `--to 0.1.12`. `upgrade` writes the image version into `.env`, pulls the new image, restarts each
organization and waits until all of them are healthy. Upgrade the CLI first, so that the generated files match the
server.

### Logs

```bash
xrmd server logs --dir /srv/xrmd --tail 200 -f
```

## Alternatives

### Without Entra ID (`--auth local`)

In step 4 use `--auth local` instead of `--auth entra --tenant-id … --admin-object-id …` and skip step 3. xrmverse is
then the identity provider: `init` creates the administrator of each organization and shows its initial password **once**
(it is also in `/srv/xrmd/secrets/contoso/admin-password`, consumed at the first start). HTTPS is still required.
Signing in from the CLI becomes:

```bash
xrmd auth login --profile contoso --url https://contoso.example.com/ --mode device-code --idp local
```

Users, passwords and TOTP are managed with `xrmd idp user …` (see [Local identity provider](../administrator/local-idp.md)).

### Your own reverse proxy

If nginx, Traefik or IIS ARR already sit in front of your servers, replace `--tls …` in step 4 with
`--no-proxy --trusted-proxy <proxy IP>`. No Caddy container is created; your proxy terminates HTTPS and forwards each host
to the port of its organization. The proxy must accept requests up to 128 MiB and wait up to 10 minutes (solution
imports). Configuration examples are in [Your own reverse proxy](../administrator/install.md#7-your-own-reverse-proxy).

### Organizations on the xrmverse SDK

`--sdk-free` on `server init` or `server org add` creates organizations that never load the Microsoft SDK. It is fixed at
creation; such an organization never loads the Microsoft SDK, so it refuses Microsoft SDK plug-ins and custom workflow
activities (see [Organizations on the xrmverse SDK](../administrator/microsoft-sdk.md#organizations-on-the-xrmverse-sdk)).
Use the Microsoft SDK when your apps bring such plug-ins.

## Known limits

- The server runs on Linux x86-64 in Docker only: no Windows service, IIS, Kubernetes or `arm64`
  ([Not supported yet](../administrator/install.md#11-not-supported-yet)).
- The database engine is chosen at `init` and cannot be changed later.
- Organizations on the xrmverse SDK refuse Microsoft SDK plug-ins and custom workflow activities (see above).
- The full list is in [Known issues and limitations](../../known-issues.md).

## See also

- [Installing xrmverse](../administrator/install.md)
- [Getting started (Docker)](../administrator/getting-started.md), for a quick local evaluation
- [CLI](../administrator/cli.md)
- [Build an app with Claude Code, step by step](build-an-app-with-claude-code.md)

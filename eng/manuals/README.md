# Screenshots of the manuals

The images of the [user](../../docs/manuals/user/README.md) and [administrator](../../docs/manuals/administrator/README.md)
manuals come from a throwaway local server with an invented sample application, the **Service Desk**. Nothing in it is
real: the companies, people and requests are made up. Run the steps again whenever the UI changes and commit the new
images with the change.

```mermaid
flowchart LR
  A[app.yaml] -- xrmd solution build --> Z[SampleServiceDesk.zip]
  S[server.sh up] --> O[(organization<br/>sample)]
  Z -- seed.mjs --> O
  O -- shots.mjs --> I[docs/manuals/*/images]
```

| Step | Command | What it does |
|---|---|---|
| 1. Start the server | `eng/manuals/server.sh up` | Builds the image from this checkout and starts SQL Server and `xrmd` on `http://localhost:5000` with development sign-in. The first run writes `.manuals-server/.env` and stops: you read the SQL Server license terms and set `ACCEPT_EULA=Y`, and you set `XRMD_SDK_HOST_DIR` to the folder where you installed the Microsoft SDK. |
| 2. Build the sample solution | `xrmd solution build eng/manuals/app.yaml --out .manuals-server/SampleServiceDesk.zip` | Turns the app definition (3 tables, 2 choices, a role, the app) into a solution. |
| 3. Load the sample data | `node eng/manuals/seed.mjs .manuals-server/SampleServiceDesk.zip` | Imports the solution, adds a timeline to the forms, creates two users, customers, requests, visits, activities, notes, a share, a chart and a dashboard. It can run again on the same organization. |
| 4. Take the screenshots | `node eng/manuals/shots.mjs all` (or `user`, `administrator`) | Opens the pages in Chromium at 1440×900 and writes the PNG files into `docs/manuals/<manual>/images/`. |
| 5. Stop | `eng/manuals/server.sh down` | Stops the server and deletes its volumes. |

| File | Content |
|---|---|
| `app.yaml` | The sample application, as an app definition ([Model-driven apps](../../docs/manuals/developer/model-driven-apps.md)) |
| `lib.mjs` | Development tokens, Web API calls as any sample user, page helpers and the `shot` function |
| `seed.mjs` | The sample data |
| `shots.mjs` | One function per manual; each screenshot has the name the manual's pages use |
| `server.sh` | Starts and stops the server |

The scripts need Node.js 20 or later and Playwright with Chromium. `MANUALS_SERVER_DIR` moves the state folder and
`MANUALS_URL` points the scripts at another server address.

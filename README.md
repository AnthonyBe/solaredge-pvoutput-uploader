# solaredge-pvoutput-uploader

A Windows service that reads your SolarEdge inverter through the **SolarEdge ONE Monitoring API (v2)** and uploads live
generation to [PVOutput.org](https://pvoutput.org). It replaces PVOutput's built-in SolarEdge Auto Uploader, which
stopped working when SolarEdge switched off the v1 API (and its site API keys) in November 2026.

It ships as one self-contained `SolarEdgeUploader.exe`, so there's no .NET runtime to install.

- **Built for the Free tier.** SolarEdge's Free plan gives 2,000 credits a month (one per call) and 10 calls a minute.
  The service spreads the month's credits over the daylight hours left in the billing cycle. In a Sydney summer that's
  a poll about every 16–17 minutes, and every 15 minutes in winter. It doesn't call SolarEdge at night.
- **One credit per poll.** Each poll fetches all the 15-minute data since the last one in a single
  `inverters/telemetry` call (up to 12 hours), so a slower poll doesn't lose detail. Gaps from downtime are filled
  automatically, back as far as PVOutput accepts (14 days, or 90 with a donation).
- **Lines up with 5-minute systems.** SolarEdge only gives 15-minute data. Each 15-minute block is written into its
  three 5-minute slots, with the daily energy total interpolated, so it sits cleanly next to other 5-minute uploaders.
  The old auto uploader's warning about dropping your status interval to 15 minutes no longer applies.
- **Plays well with other uploaders.** By default only generation (v1 energy, v2 power) is sent, so consumption,
  voltage, temperature and v7–v12 from another source (for example a Tesla Powerwall service) are left alone.
- **Paid tiers supported.** Set `Budget.Tier` and the service uses the extra credits: polling every 15 minutes around
  the clock, optional consumption from the site's meters, faster catch-up.

## What you need

1. **The site owner's mySolarEdge login.** Only the owner can approve API access. If your installer still owns the
   site, ask them to make you the owner.
2. **A SolarEdge developer account and a Site Access app** (free):
   1. Sign in at [developer.solaredge.com](https://developer.solaredge.com) with your mySolarEdge login and fill in the
      developer profile. The Free tier is set up automatically.
   2. **Create Application** → Service: *Monitoring API* → Access type: **Site Access**.
   3. Origin URL `http://localhost:8765`, Redirect URI **`http://localhost:8765/callback`**, scopes **SITE_DATA** and
      **DEVICE_DATA**.
   4. Copy the **Client ID** and **Client Secret** (the secret is only shown once).
3. **PVOutput API access:** PVOutput → Settings → API Access *Enabled* → note your **API key** and **System Id**.
4. In PVOutput's System Editor, set the old SolarEdge Automatic Upload device to *None*.

## Install

1. Download `SolarEdgeUploader-<version>-win-x64.zip` from [Releases](../../releases) and unzip it, e.g. to
   `C:\Program Files\SolarEdgeUploader`.
2. Copy `uploader.sample.json` to `uploader.json` and fill in your values (see [Configuration](#configuration)).
3. In an **elevated** PowerShell (Windows PowerShell 5.1 or PowerShell 7) in that folder:
   ```powershell
   .\SolarEdgeUploader.exe validate     # checks the config
   .\SolarEdgeUploader.exe authorize    # opens SolarEdge sign-in; approve access to your site
   .\SolarEdgeUploader.exe test         # checks PVOutput, reads the last 2 hours from SolarEdge (1 credit), uploads nothing
   .\install-service.ps1                # locks down the config and data folder, installs and starts the service
   ```
   `authorize` listens on the Redirect URI for SolarEdge's reply. If that doesn't work (say, the port is taken), copy
   the address your browser ends up on and paste it when asked.

`install-service.ps1` replaces the permissions on `uploader.json` and the data folder (and everything in it) with
Administrators and SYSTEM only, using the same config and data paths the app uses (including the
`SOLAREDGE_UPLOADER_CONFIG` and `SOLAREDGE_UPLOADER_DataDirectory` overrides). It stops if any step fails, refuses to
install before `authorize` has been run, and installs a delayed-auto-start service with restart-on-failure. Pass
`-ConfigPath <file>` to use a config somewhere else. The service is always installed with an explicit `--config` and with
the resolved data folder pinned in its environment. The app also locks the data
folder down itself (owner Administrators, access Administrators and SYSTEM) when it's run elevated, and `authorize`
won't save tokens if it can't, so they're protected before the service is installed.

**Moving the data folder later:** the service's data folder is pinned when it's installed, so editing
`DataDirectory` and restarting isn't enough. In an elevated PowerShell:
1. `Stop-Service SolarEdgeUploader`.
2. Change `DataDirectory` in `uploader.json`. If you set `SOLAREDGE_UPLOADER_DataDirectory` in this shell, update or
   remove it too, because it takes precedence.
3. `.\SolarEdgeUploader.exe status` (add `--config <file>` if your config isn't beside the exe): this creates the new
   folder and locks it to Administrators and SYSTEM before anything is put in it. Check that it shows no
   "Couldn't restrict" warning.
4. Copy the old folder's contents into the new one. That keeps the tokens, the credit count, the fetched data and
   what's already been sent. To start afresh instead, copy just `credits.json` (so this month's credit count isn't
   lost and the budget stays right), then run `.\SolarEdgeUploader.exe authorize` (with the same `--config`). A fresh
   start fetches from today only; anything the old folder hadn't uploaded stays there unless you set
   `Budget.InitialBackfillDays` before the first poll (PVOutput accepts up to 14 days, or 90 with a donation).
5. Re-run `.\install-service.ps1`, with the same `-ConfigPath` if you used one when installing. It re-secures
   everything in the folder, checks for the tokens, updates the pinned folder and restarts the service.

The service exits with a non-zero code if it can't continue (no authorisation, or an unexpected error), so Windows'
restart-on-failure actions apply. Expected problems (network, SolarEdge or PVOutput errors) are logged and retried.

To remove it: `.\uninstall-service.ps1`. Config, tokens and data are left in place.

## Configuration

`uploader.json` is read from beside the exe, or from `--config <file>` or the `SOLAREDGE_UPLOADER_CONFIG` environment
variable. Any setting can be overridden with an environment variable named `SOLAREDGE_UPLOADER_<Section>__<Key>`, for
example `SOLAREDGE_UPLOADER_SolarEdge__ClientSecret`. Restart the service after editing, except for `DataDirectory`
(see [Moving the data folder later](#install)).

| Setting | Default | Notes |
|---|---|---|
| `SolarEdge.ClientId` / `ClientSecret` | — | From your Site Access app. Required. |
| `SolarEdge.RedirectUri` | `http://localhost:8765/callback` | Must match the app exactly. |
| `SolarEdge.SiteId` | from `authorize` | Only needed to override the approved site. |
| `SolarEdge.InverterSerials` | all | Sum only these inverters, e.g. `["7E1234B5-67"]`. |
| `SolarEdge.UploadConsumption` | `false` | Also read the meters and send v3/v4, for whole days including the night (fetched on the first poll after sunrise on Free). Costs roughly a second credit per poll. Leave off if something else already sends consumption. |
| `SolarEdge.UploadVoltage` | `false` | Send inverter AC voltage as v6. Leave off if something else already sends voltage. |
| `PvOutput.ApiKey` / `SystemId` | — | Required. |
| `PvOutput.StatusIntervalMinutes` | `5` | Must match your PVOutput system: 5 or 15. |
| `PvOutput.DonationMode` | `false` | Donation accounts: 100 statuses per batch and 90 days of history. |
| `PvOutput.MaxRequestsPerHour` | `20` | PVOutput allows 60/hour per API key (300 with a donation), shared with any other uploader using the key. |
| `PvOutput.DryRun` | `false` | Log what would be sent, send nothing. Nothing is recorded as sent, so turning it off uploads everything for real. |
| `Budget.Tier` | `Free` | `Free`, `BusinessStarter`, `BusinessGrowth`, `BusinessPro`, or `Custom`. |
| `Budget.MonthlyCredits` / `CallsPerMinute` | tier's | Override the tier's limits (required for `Custom`). |
| `Budget.BillingCycleDay` | `1` | Day of the month your credits reset (see Usage in the developer console). |
| `Budget.BudgetFraction` | `0.85` | Share of the monthly credits to plan for. The rest is headroom for your own testing. |
| `Budget.MinPollMinutes` / `MaxPollMinutes` | `15` / `120` | Bounds on the poll interval. |
| `Budget.DaylightOnly` | Free: on, paid: off | Only schedule polls between sunrise and just after sunset. Night-time data is never requested either way. |
| `Budget.CountTokenRefreshes` | `false` | Treat a token refresh (every 2 hours while polling) as costing a credit. They didn't when this was written (December 2026); if refreshes start showing in the console's credit usage, set this to `true` and the planner reserves credits for them. |
| `Budget.InitialBackfillDays` | `0` | How far back to fetch on the very first run (0 = today). |
| `Budget.MaxCallsPerPoll` | `6` | Caps catch-up per poll; the rest is fetched on later polls. At least 2 with `UploadConsumption`. |
| `Budget.OverlapMinutes` | `30` | Re-read this much already-fetched data each poll to pick up late SolarEdge values (0–120). |
| `Location.Latitude` / `Longitude` | — | Used to work out sunrise and sunset locally (no API calls). |
| `Location.DaylightPaddingMinutes` | `30` | Fetch from this long before sunrise to this long after sunset (0–180). |
| `TimeZone` | PC's | The site's zone, IANA or Windows id, e.g. `Australia/Sydney`. |
| `DataDirectory` | `C:\ProgramData\SolarEdgeUploader` | Tokens, credit ledger, fetched data, sent log. Must be a full path. |
| `LogDirectory` | `<DataDirectory>\logs` | Must be a full path if set. |

### Free-tier credit maths

| | Credits |
|---|---|
| Monthly allowance (Free) | 2,000 |
| Planned (`BudgetFraction` 0.85) | 1,700 |
| Sydney summer: ~15 h polling window × 31 days → one poll every ~16–17 minutes | ~1,700 |

Token refreshes (every 2 hours while polling) don't use credits. If SolarEdge ever starts charging for them, set
`CountTokenRefreshes` to `true`: about 230 credits a month are then reserved for them and polling slows to every
~18–20 minutes. Even if it's left `false`, they would fit in the 15% headroom.

Winter days are shorter, so the same credits allow the 15-minute minimum. The service re-plans before every poll from
what's actually been used, so a catch-up after downtime just slows polling a little for the rest of the cycle.

The SolarEdge API doesn't report how many credits you've used, so the service keeps its own count. If other apps use
the same developer account, lower `BudgetFraction`. If SolarEdge says the monthly limit is reached, the service stops
calling until the next cycle but still refreshes the token weekly so the authorisation doesn't lapse.

## Commands

```
SolarEdgeUploader.exe                 run (as the service, or in a console window for testing)
SolarEdgeUploader.exe authorize       approve access to your SolarEdge site (once; again if it ever lapses)
SolarEdgeUploader.exe validate        check uploader.json and exit
SolarEdgeUploader.exe test            PVOutput check + one SolarEdge read (1 credit); uploads nothing
SolarEdgeUploader.exe test --no-solaredge   PVOutput check only
SolarEdgeUploader.exe status          credits used, next poll, how far data has been fetched
```

## Logs and data

- `<LogDirectory>\uploader-yyyy-MM-dd.log`: kept for 30 days. Every upload is logged as `>>>` and PVOutput's reply as `<<<`.
- Windows Event Log (Application, source `SolarEdgeUploader`): warnings and errors.
- `<DataDirectory>\tokens.dat`: SolarEdge tokens, encrypted with Windows DPAPI (machine scope) and readable only by
  Administrators and SYSTEM.
- `<DataDirectory>\credits.json`: the credit ledger for the SolarEdge developer account.
- `<DataDirectory>\site-<id>\`: fetch progress (`coverage.json`) and fetched 15-minute data (`buckets\`) for one
  SolarEdge site.
- `<DataDirectory>\pvoutput-<host>-<system>\sent.json`: what's been sent to that PVOutput system.

Because data is kept per SolarEdge site and per PVOutput system, changing either in the config starts afresh instead
of mixing them up. `test` and `status` can be run while the service is running; files shared between them are locked
so neither loses the other's changes.

## SolarEdge authorisation

SolarEdge's homeowner access is OAuth only; there's no long-lived API key. Access tokens last 2 hours. Every refresh
returns a new refresh token, and a refresh token expires after 14 days without use. The service saves each new token
before using it (if the save fails it keeps the new token in memory and keeps retrying) and refreshes at least weekly.
If the authorisation is ever lost (for example the PC was off for more than two weeks), the log says so; run
`authorize` again. That's safe to do while the service is running; if you authorised a different site, the service
stops on its next SolarEdge call and Windows restarts it on the new site. If saving a refreshed token ever fails, the
service keeps using it from memory and keeps retrying the save, but a restart before the save succeeds means running
`authorize` again.

## How it works

See [docs/design.md](docs/design.md).

## Building

```
dotnet test
dotnet publish src/SolarEdgeUploader.Service -c Release -r win-x64 -o publish
```

GitHub Actions builds and tests every push and pull request. Pushing a `v*` tag attaches the zipped exe to a GitHub
release.

## Releasing

1. Bump `<Version>` in `Directory.Build.props` and add a `CHANGELOG.md` entry, in the PR.
2. After it's merged: `git checkout main && git pull && git tag vX.Y.Z && git push origin vX.Y.Z`.

## Licence

Apache License 2.0. See [LICENSE](LICENSE). Not affiliated with SolarEdge or PVOutput.

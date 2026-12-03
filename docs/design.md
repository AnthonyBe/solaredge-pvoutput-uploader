# Design

## Constraints

| | Free tier | Source |
|---|---|---|
| SolarEdge credits | 2,000 / month, 1 per successful call; failed calls are free | SolarEdge "Tiers and Rate Limits" |
| SolarEdge rate | 10 calls / clock minute, per developer account | same |
| SolarEdge resolution | 15 minutes (QUARTER_HOUR); at most 12 h per telemetry request; 1 year of history | Basic Monitoring API reference |
| SolarEdge auth | OAuth 2.0 Site Access; access token 2 h; refresh token rotates and expires after 14 days unused | "Authentication", "Homeowner and Self-Access" |
| PVOutput rate | 60 requests / hour per API key (300 with donation) | PVOutput API specification |
| PVOutput batch | 30 statuses per `addbatchstatus` (100 with donation) | same |
| PVOutput history | 14 days (90 with donation) | same |

Paid tiers: Business Starter 20,000 credits / 25 cpm, Growth 100,000 / 50, Pro 400,000 / 100.

## Data flow

```
 PollPlanner ──when──▶ UploaderEngine.PollAsync
                          │
                          ├─ CoveragePlanner: daylight ranges not yet fetched (≤ 12 h each, ≤ MaxCallsPerPoll)
                          ├─ SolarEdgeClient: GET /sites/{id}/inverters/telemetry  (+ meters/telemetry if consumption)
                          ├─ TelemetryParser: sum inverters → 15-minute Buckets (UTC)
                          └─ BucketStore: merge into buckets-yyyy-MM-dd.json (local date)

 UploaderEngine.UploadPendingAsync
                          ├─ SlotBuilder: buckets → PVOutput statuses at the status interval (local time)
                          ├─ SentLog: drop statuses already sent unchanged
                          └─ StatusUploader: addbatchstatus, ≤ MaxRequestsPerHour, bisect on 400
```

## Polling schedule (PollPlanner)

Before every poll:

```
planned  = MonthlyCredits × BudgetFraction
left     = planned − used this cycle
window   = polling time from now to the end of the billing cycle
           (sunrise−30 min → sunset+30 min each day on Free; 24 h on paid tiers unless DaylightOnly)
reserve  = window hours / 2        (token refreshes, if CountTokenRefreshes)
interval = clamp(window / ((left − reserve) / creditsPerPoll), MinPollMinutes, MaxPollMinutes)
next     = last poll + interval, moved into the next window if outside one,
           plus one final poll at the end of each day's window
```

Because it's recomputed every time from the ledger, it absorbs catch-ups, failures and seasonal day length without
any special cases. When `left` can't pay for a poll (or SolarEdge returns "Monthly credit limit reached"), polling stops
until the next cycle; the OAuth token is still refreshed weekly.

## What gets fetched (CoveragePlanner)

- From `coveredUntil − OverlapMinutes` (30) to now, so the last half hour is re-read once to pick up late values.
- Only the parts that overlap each day's daylight window; there's no generation at night, so no credits are spent on it.
- Split into ≤ 12-hour requests (a Sydney summer daylight window is ~15 hours, so a missed day costs 2 credits).
- Never older than PVOutput accepts, or than SolarEdge keeps (1 year).
- A day whose window has ended and was fetched to its end isn't fetched again just for the overlap.
- `coveredUntil` is set to the start of the 15-minute window still in progress; that window is dropped and fetched
  complete next time.

## Turning buckets into statuses (SlotBuilder)

SolarEdge stamps power/energy at the window **start** and voltage at the window **end**; the parser moves voltage back
15 minutes so everything lines up on the start.

PVOutput stamps a status at the **end** of its interval, in local time. A bucket starting 10:00 (local) becomes:

| Interval | Statuses |
|---|---|
| 5 min | 10:05, 10:10, 10:15 — each with the bucket's average power; v1 = day's cumulative energy + ⅓, ⅔, 3/3 of the bucket's energy |
| 15 min | 10:15 |

- v1 is the day's cumulative energy (PVOutput's default, non-cumulative-flag meaning), rebuilt from the stored buckets
  every time, so revisions and restarts are safe.
- Missing energy is derived from power (and vice versa). Negative standby values are clamped to 0.
- The 23:45 bucket's 00:00 status is skipped (it would land on the next day). When clocks go back, local times must
  strictly increase, so the repeated hour is sent once and energy never goes backwards.
- Only fields this service owns are sent: `date,time,v1,v2`, plus v3/v4 (consumption) and `,v5 blank,v6` (voltage)
  when enabled. Absent v3/v4 are `-1`. That keeps values from other uploaders at the same timestamp.

## Uploading (StatusUploader)

- `sent.json` remembers the exact entry sent for each status; only new or changed entries go out.
- Batches of 30 (100 with donation), oldest first, at most `MaxRequestsPerHour` requests per rolling hour.
- A 400 for a batch is bisected down to the offending status, which is logged and skipped so it can't block the queue.
- Connection errors, 5xx and PVOutput rate limits leave statuses pending; the worker retries every 5 minutes.

## SolarEdge calls (SolarEdgeClient)

- Bearer token from `OAuthClient`; a 401 forces one refresh and one retry.
- `CallsPerMinuteLimiter` keeps to 70% of the tier's calls-per-minute in fixed clock minutes.
- 429 is split as SolarEdge documents: `x-ratelimit-remaining-minute: 0` = per-minute limit (wait for `Retry-After`,
  retry once); otherwise = monthly credit limit (record it, stop until the cycle resets).
- Successful calls are recorded in `credits.json`. The ledger re-reads the file before each change, so credits spent by
  the `test` command while the service runs are counted.

## OAuth (OAuthClient, TokenStore)

- `authorize` builds `https://connect.solaredge.com/authorize?client_id&scope&redirect_uri&state`, listens on the
  redirect URI with `HttpListener`, checks `state`, and exchanges the code at `POST /v2/oauth2/token`.
- Each refresh returns a new refresh token and the old one dies, so the new pair is written atomically (temp file +
  replace) **before** it's used.
- Tokens are encrypted with DPAPI, machine scope, plus a fixed entropy string. The install script limits the data folder
  to Administrators and SYSTEM.
- A refused refresh (`invalid_grant` etc.) logs a clear "run authorize again" error and the worker waits an hour
  between attempts (no credits are spent).

## Open questions to confirm against the live API

- Whether OAuth token refreshes cost a credit (`Budget.CountTokenRefreshes` assumes yes).
- Whether `from`/`to` with a `Z` suffix are honoured as UTC (the docs' examples use `Z`; `test` prints the local times
  returned so this is easy to check).
- Whether PVOutput accepts a blank v5 before v6 in `addbatchstatus` (only matters with `UploadVoltage`).

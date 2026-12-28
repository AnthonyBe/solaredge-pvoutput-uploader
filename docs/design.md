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
           (Free: from the end of the first 15-minute block after sunrise to sunset, each day;
            paid tiers: 24 h unless DaylightOnly)
reserve  = window hours / 2        (token refreshes, only if CountTokenRefreshes; off by default)
         + one poll per day        (the final poll after sunset, DaylightOnly only)
interval = clamp(window / ((left − reserve) / creditsPerPoll), MinPollMinutes, MaxPollMinutes)
next     = last poll + interval, moved into the next window if outside one,
           plus one final poll after each day's window
```

**Polling window vs fetch window.** With `DaylightOnly`, the service *fetches* from sunrise − `DaylightPaddingMinutes`
to sunset + padding (so dawn and dusk generation isn't missed), but only *polls* from the end of the first complete
15-minute block after sunrise until sunset. The reasoning, from a live Sydney log (0.1.3):

- Polls in the padding before sunrise came back empty: the inverter wakes some minutes after sunrise, and SolarEdge
  returns only complete blocks. The first poll at `ceil15(sunrise) + 15 min` still fetches everything from
  `floor15(sunrise − padding)`, so starting later loses nothing.
- Polls in the evening padding found at most a few watt-hours. They're replaced by one **final poll** at
  `ceil15(sunset + padding)`, when the last block of the fetch window is complete.

That's about 4–5 credits a day back (~140 a month on Free). The final polls are reserved up front, and the reserve is
enforced: when only the reserved credits are left, regular polls stop and the planner waits for the window's final
poll. The final poll is still made on a first run after sunset, and after a restart past midnight when sunset +
padding falls after midnight (the planner also looks at the previous day's window).

Because it's recomputed every time from the ledger, it absorbs catch-ups, failures and seasonal day length without
any special cases. When `left` can't pay for a poll (or SolarEdge returns "Monthly credit limit reached"), polling stops
until the next cycle; the OAuth token is still refreshed weekly.

## What gets fetched (CoveragePlanner)

Generation (inverters) and consumption (meters) have separate cursors in `site-<id>/coverage.json`, so a failed meter
call never makes an already-paid-for inverter range be fetched again.

- From `coveredUntil − OverlapMinutes` (default 30, at most 120) to now, so recent data is re-read once to pick up late
  values. The cap keeps the overlap well inside one 12-hour request, so every poll moves the cursor forward.
- Generation: only the parts that overlap each day's daylight periods; there's no generation at night, so no credits
  are spent on it. A local day can overlap two periods (at high latitudes in summer the padded evening runs past
  midnight before a short night; or where the time zone is far from the longitude), and each is fetched separately
  without the night between them. Consumption: whole local days, night included.
- Split into ≤ 12-hour requests (a Sydney summer daylight window is ~15 hours, so a missed day costs 2 credits).
- Never older than PVOutput accepts, or than SolarEdge keeps (1 year).
- A window that has ended is fetched up to the end of its last 15-minute block (the day's final poll waits for that
  block to finish). Once the cursor has reached that point, the window isn't fetched again just for the overlap.
- After each request the cursor is set to the start of the 15-minute block still in progress; that block is dropped
  and fetched complete next time.
- Ranges start on a 15-minute boundary, and a range too short to hold one complete block isn't requested at all
  (0.1.3 spent a credit on a zero-length range when a poll landed exactly on the start of the fetch window).
- A response that isn't the documented shape (bad JSON, missing device map, a null device) fails the poll; the credit
  is spent but the cursor doesn't move, so the range is fetched again at the next poll.

## No data from SolarEdge (DataOutage)

Added in 0.1.5, after the inverter's breaker tripped on 7 December 2026 and the service spent ~57 credits a day on
empty `{"inverters":{}}` answers for three days without logging anything unusual.

- **Last data.** `coverage.json` records `LastGenerationDataUtc`: the end of the newest inverter block SolarEdge has
  returned. Blocks re-read by the overlap don't count. On a first run with no data it starts the clock at the first
  successful fetch, so an inverter that's already off is still noticed.
- **Outage.** Sun-up time (sunrise to sunset, no padding) since the last data is at least `NoDataWarningHours`
  (default 3; SolarEdge's platform is sometimes slow). Only daylight counts, so nights, and the all-night polling on
  paid tiers, never trigger it. Measured after each poll with a successful inverter request; a poll whose requests all
  fail (our own network) learns nothing.
- **Warning.** A `Warning` log entry (so also the Windows Event Log), once per local day while the outage lasts,
  naming when data stopped and what to check.
- **Back-off.** The planner polls no more often than `OutagePollMinutes` (default 60) while there's an outage. An
  outage day costs ~15 credits instead of ~57. Polling returns to normal at the first poll with new data.
- **Not a catch-up.** After downtime the newest data is old only because newer data hasn't been asked for yet. While the
  generation cursor is behind by more daylight than polling ever leaves (`CatchUp.IsBehind`: an hour more than the
  longest poll interval), there's no outage: no warning and no back-off. 0.1.5 got this wrong and slowed catch-ups
  down to hourly polls.
- **Gap re-fetch.** When new data arrives, the sun-up time between the old last data and the first new block is the
  gap. If it's at least an hour (shorter gaps are normal at dawn, and the overlap covers the rest), it's saved in
  `coverage.json` with two attempts: one hour later (to give an inverter that lost its connection time to upload what
  it stored), and 24 hours after that if data is still missing. An attempt requests only the gap (`PlanGap`), after the
  poll's normal requests (even if SolarEdge refused one) and within the same caps, unless those have already filled it; `FetchedUntilUtc` lets it carry on at the next poll. A refused or
  failed request puts the attempt off for an hour; an unreadable answer has cost a credit, so it counts as an attempt.
  At the lowest `MaxCallsPerPoll` a due gap gets one request on top, or it would never be fetched. It's filled once no
  daylight stretch of an hour or more is still missing. Until 0.1.7 an attempt moved the main cursor back instead, which
  re-read everything after the gap too.
  Gaps older than PVOutput accepts are dropped. Re-fetched blocks are older than the
  last data, so they never create a new gap.

## New version check (UpdateChecker)

`UpdateCheckWorker` asks GitHub's `releases/latest` at start-up and once a day, separately from the poll loop. It only
reads the tag, ignores anything that isn't `X.Y.Z`, and always links to a fixed page rather than one from the reply. The
answer is saved in `update-check.json`, which `status` reads. The first message about a version is a `Warning` (so it
reaches the Windows Event Log); later ones are information. After a failure it tries again in an hour, and only the first
of several failures in a row is logged. A failure changes nothing else.

There's deliberately no automatic update: the service runs as LocalSystem, so installing whatever a release contains
would give anyone who took over the GitHub account full control of every user's PC. A pop-up would need a second program
running in the user's session, because services can't show one.

## Catch-up logging (CatchUp)

`UploaderEngine.GetCatchUp` reuses the coverage planner, so the log and `status` describe exactly the normal
requests the next poll will make. (Old gaps are fetched after those, and are listed separately.) The worker logs the goal once, progress and the next step after each poll that moves forward, and the
end once nothing is left to fetch or upload. When the hourly PVOutput cap pauses uploads, `StatusUploader` works out when
enough of the hour's requests expire, and the worker waits until then instead of trying every 5 minutes.

Log lines about future events always give the time.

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

- `pvoutput-<host>-<system>/sent.json` remembers the exact entry sent for each status; only new or changed entries go
  out. It's per PVOutput system, so pointing the config at another system starts afresh.
- Only statuses PVOutput lists in its reply are recorded; anything it doesn't confirm stays pending. A reply that
  confirms nothing stops the pass.
- If writing `sent.json` fails after PVOutput accepted a batch, the entries stay recorded in memory and the write is
  retried at the start of the next pass, so they aren't sent twice.
- Batches of 30 (100 with donation), strictly oldest first, at most `MaxRequestsPerHour` requests per rolling hour.
  Batches carried over from a stopped pass keep their boundaries only where that doesn't break time order.
- Only a 400 means "bad data": the batch is bisected down to the offending status, which is logged and skipped so it
  can't block the queue. A bisection interrupted by the hourly cap resumes where it left off on the next pass.
- Anything else (connection errors, 404, 3xx, 5xx, rate limits) leaves statuses pending; the worker retries every
  5 minutes.
- Dry runs are tracked in memory only, so switching `DryRun` off uploads everything.

## SolarEdge calls (SolarEdgeClient)

- Bearer token from `OAuthClient`; a 401 forces one refresh and one retry.
- `CallsPerMinuteLimiter` keeps to 70% of the tier's calls-per-minute in fixed clock minutes.
- 429 is split as SolarEdge documents. Tier keys: `x-ratelimit-remaining-minute: 0` = per-minute limit (wait for
  `Retry-After`, retry once); otherwise = monthly credit limit (record it, stop until the cycle resets). Keys with a
  monthly limit send `x-ratelimit-remaining-month` / `-second` instead (API 2.1.0 docs): `remaining-month: 0` =
  monthly credit limit.
- Successful telemetry calls are recorded in `credits.json`. Every read-change-save runs under a cross-process lock file
  (`credits.json.lock`), so credits spent by the `test` command while the service runs are never lost. A new billing
  cycle already started on disk by another process is kept, not reset.
- The HTTP client never follows redirects, and every credential-bearing URL must be `https://` (checked by `validate`
  and again before each request), so the PVOutput API key and SolarEdge tokens can't be sent anywhere else.

## Credit balance (CreditSync, API 2.3.0)

SolarEdge added `GET /accounts/credits` in API 2.3.0 (December 2026). It costs no credits (it does count toward the
calls-per-minute limit), answers even when the credits are used up, and is account-level: it includes every app on
the developer account. It returns the plan, `allocated` (including mid-cycle upgrades), `consumed`, `remaining`,
`overageEnabled`/`overage`, `hardCap`, and the cycle start and end in UTC.

- **When it's read:** at start-up, before every poll (after waking, before the final re-plan), after a 429 credit
  limit (to learn exactly when credits renew), hourly while out of credits (to notice a plan upgrade), and by
  `status` and `test`. `status` and `test` only use a saved access token that's still valid. They never refresh for
  it, so they can't rotate the refresh token and exit without saving it. `status` otherwise shows the last balance.
- **What it changes:** `CreditLedger.Sync` replaces the local count with `consumed`, the configured allocation with
  `allocated`, and the `BillingCycleDay` cycle with SolarEdge's dates. The planner then plans
  `allocated × BudgetFraction` up to SolarEdge's `cycleEnd`. The ledger rolls to a new cycle at that exact time (not
  local midnight on the cycle day), assuming a one-month cycle until the next sync confirms it.
- **Overage is never used.** It's billed, so the limit counts as reached at `allocated`, even when `overageEnabled`
  would let calls continue to `hardCap`. The engine's per-call cap uses the synced allocation too. The log warns once
  if overage is on, since other apps on the account could still use it.
- **Fallback:** if the balance can't be read (a 404 for an account without a balance, a 403, network trouble), the
  local count carries on exactly as before 0.1.6. This is logged once per run. `CountTokenRefreshes` only reserves
  credits in that case, including after a later read fails: SolarEdge's balance already includes whatever refreshes cost.
- **Races and bad answers:** if a call is recorded while the balance is being read, the balance may or may not include
  it, and if another process adopts a balance meanwhile, that one may be newer. Either way it's discarded and read
  again (three tries, then it counts as a failed read). An answer
  without a count or valid cycle dates is treated as a failed read.
- **Known limit:** if a command reads the balance while the service is still receiving a telemetry reply, that one call
  can be counted twice. It errs on the safe side (one credit too many, never too few) and the next sync, before the
  next poll, corrects it, so requests aren't locked across processes to prevent it.
- **Limit reached but credits showing:** if SolarEdge refuses a call while its balance still shows credits, the refusal
  counts as a poll, so the retry waits for the normal interval.
- **Settings check:** once per run the log points out where `uploader.json` disagrees with SolarEdge: a different
  plan (`Budget.Tier` still sets the calls-per-minute limit and daylight-only polling, so it should match), a
  different `MonthlyCredits`, or a different cycle day. The balance is logged once a day.

Other API 2.1–2.3 changes reviewed for this release, with no code change needed:

- QUARTER_HOUR/HOUR requests more than a year back now return 400 (since 1 December 2026). The service never asks
  for more than PVOutput accepts (90 days at most).
- Time-series values can be `null` (no data) as well as `0`: the parser only takes numbers, so `null` is skipped.
- Repeated hours at the end of daylight saving are now returned as two readings. Buckets are keyed by UTC, so both
  are kept. They fall at night, so they never collide in PVOutput's local-time slots.

## OAuth (OAuthClient, TokenStore)

- `authorize` builds `https://connect.solaredge.com/authorize?client_id&scope&redirect_uri&state&external_id`, with
  the same random marker as `state` and `external_id`, listens on the redirect URI with `HttpListener`, and exchanges
  the code at `POST /v2/oauth2/token`. SolarEdge Connect doesn't send `state` back (its documented callback carries
  only `code`, `site_id` and `external_id`; in practice it returns just `code` and `site_id`), so a redirect is
  accepted if it carries the marker in either parameter or no marker at all; one carrying a *different* marker (a
  stale tab from an earlier attempt) is ignored, and so is any request on the callback path without a `code` and
  `site_id` (or an OAuth `error`). Because a markerless redirect can't be tied to this run, `authorize` asks for
  confirmation before replacing an existing authorisation (or the configured `SolarEdge.SiteId`) with one for a
  different site.
- Each refresh returns a new refresh token and the old one dies, so the new pair is written atomically (temp file +
  replace) before it's used. If that write fails, the pair is kept in memory, used, and saved at the next opportunity,
  unless another process has written a newer authorisation or refresh to the file in the meantime, in which case that
  newer one wins. **If the process stops before the save succeeds, the in-memory pair is lost and `authorize` has to be
  run again** (the log says so when the save first fails).
- Exchanges and refreshes run under a cross-process lock (`tokens.dat.lock`, waits up to 3 minutes) and start from the
  file on disk, so the service, `test` and a re-run `authorize` never refresh with a token another process has already
  rotated. Reading a still-valid access token doesn't take the lock.
- The site is fixed when the process starts (data is stored per site). If `authorize` is run for a different site
  while the service is running, its next SolarEdge call stops the service with a failure, and Windows restarts it on
  the new site.
- An unreadable token file (copied from another PC, corrupted) is reported as "run authorize again", which simply
  replaces it.
- Tokens are encrypted with DPAPI, machine scope (so the `authorize` user and the service account can both read them),
  plus a fixed entropy string. Machine scope doesn't stop other local accounts, so the data folder's ACL does: the app
  sets its owner to Administrators and its ACL to Administrators + SYSTEM (protected, no inheritance) whenever it runs
  elevated, and `authorize` refuses to save tokens if that fails. The install script does the same for the config
  file and everything already in the data folder.
- Because using the data folder locks it, `DataFolder` first refuses one that isn't the program's own: a drive, a Windows
  folder, a user's whole folder, or an existing folder with other files in it. A folder with `tokens.dat` or `credits.json`
  is already in use, and already locked, so it's always accepted: an update mustn't stop a service that works.
- The service runs as LocalSystem, so the program folder has to be locked as well: whoever can replace the exe gets its
  rights. The install script locks it wherever it is instead of insisting on Program Files, so people can use their own
  programs folder. It never changes the folder above, which would affect other programs; if other accounts could rename
  that one, it only warns. It stops when the program folder holds anything else, so it can't lock a shared folder.
- `invalid_grant`, `invalid_request`, `invalid_client` and `unauthorized_client` mean the grant was refused: a clear
  "run authorize again" error, and the worker waits an hour between attempts (no credits are spent). Other OAuth
  errors, timeouts and unreadable replies are temporary and retried at the next poll with the stored grant.

## Failure handling (UploaderWorker)

- Expected failures (network, SolarEdge or PVOutput errors, malformed replies, file I/O) are logged and retried at the
  next planned poll; failed SolarEdge calls cost no credits.
- After a credit-limit or re-authorise error, anything already fetched is still uploaded.
- Anything unexpected is logged as fatal and the process exits non-zero. As a service, the non-zero code is reported to
  the Service Control Manager in the STOPPED status (`ServiceBase.ExitCode`), and the installer sets the failure-actions
  flag (`sc failureflag 1`), so restart-on-failure applies to that clean-but-failed stop as well as to crashes. `run`
  also exits non-zero (3) if no site has been authorised.

## Open questions to confirm against the live API

- ~~Whether OAuth token refreshes cost a credit.~~ Confirmed in December 2026: they don't (the console's credit count
  matched API calls only), so `Budget.CountTokenRefreshes` defaults to `false`.
- ~~Whether `from`/`to` with a `Z` suffix are honoured as UTC.~~ Confirmed: a request from `03:30Z` returned
  values starting 14:30 AEDT.
- ~~Whether SolarEdge echoes OAuth `state`.~~ Confirmed: the redirect carries only `code` and `site_id` (handled since
  0.1.2).
- Whether PVOutput accepts a blank v5 before v6 in `addbatchstatus` (only matters with `UploadVoltage`).

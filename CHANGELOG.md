# Changelog

## 0.1.8 — 2026-12-28

### Safer installation
- `install-service.ps1` locks the program folder so that only administrators can change it, wherever it is. The service has
  full rights on the PC, so anyone who could replace the exe had them too. Program Files was already safe; a folder such as
  `D:\Application\SolarEdgeUploader` wasn't. **If you installed outside Program Files, run `install-service.ps1` again
  after this and every later update** (the README's update section has the steps).
- The script stops, changing nothing, if the program folder also holds other things. It warns if other accounts could
  rename a folder above it.
- `DataDirectory` can't be a whole drive, a Windows folder, a user's whole folder, or a folder that already holds other
  files, because everything in it gets locked. Data folders already in use carry on working.

### Releases
- Each release has a checksum (`SHA256SUMS.txt`) and a signed record from GitHub of how the zip was built. See Part 4 of
  the README for how to check it.
- The GitHub Actions that build a release are pinned to exact commits.

### Documentation
- README: how to install to a different folder.
- README: keep secrets in `uploader.json`, not in environment variables, which other accounts on the PC can read.
- New `SECURITY.md`: how to report a security problem privately.

## 0.1.7 — 2026-12-24

### New version check
- Once a day the service asks GitHub whether there's a newer version and says so in the log, with a warning in the Windows
  Event Log the first time. `status` has a **Version** line, and messages about SolarEdge problems mention the new version
  too. It never installs anything, and sends nothing about you. Turn it off with `"CheckForUpdates": false`.
- README: how to get an email from GitHub when there's a new version (Part 14).

### Filling gaps
- Fetching a gap again now requests only the gap. 0.1.6 also re-read everything after it, which cost extra credits and
  logged a second *"Catching up"*. A gap that's been filled isn't tried a second time, and the log says how it went.

### Logging
- Lines from commands such as `status` are marked, so they aren't taken for the service's.
- The log says when it's waiting for SolarEdge's calls-per-minute limit, and until when.
- In a dry run, *"Uploaded"* and *"Caught up"* no longer suggest anything was sent to PVOutput.
- The finish time given when uploads pause is right for a backlog that takes several hours.

### Fixed
- The daily outage warning is logged even if the credit count can't be saved at that moment.
- At start-up, data already fetched is uploaded before anything is asked of SolarEdge.
- While out of credits, the balance is checked hourly even if uploads are being retried more often.

## 0.1.6 — 2026-12-23

### Credits from SolarEdge, not an estimate (API 2.3.0)
- Before every poll, the service reads the account's credit balance from SolarEdge's new `GET /accounts/credits`.
  It's free, and it includes any other apps on the same developer account and any credits from a plan upgrade.
  Planning uses SolarEdge's used count, allocation and cycle dates instead of the local count, `MonthlyCredits` and
  `BillingCycleDay`. The local count is only a fallback if the balance can't be read.
- The credit cycle rolls over at the exact time SolarEdge renews credits. After the limit is reached, polling resumes
  then, not at local midnight on the cycle day.
- Overage is never used: the service stops at your plan's allocation even if your account allows billed overage, and
  warns once if overage is switched on.
- The log points out once if `Budget.Tier`, `MonthlyCredits` or `BillingCycleDay` disagree with SolarEdge, and logs
  the balance once a day (with SolarEdge's projected run-out date).
- `status` and `test` show SolarEdge's balance and when credits renew.
- A 429 from a key with a monthly limit (`x-ratelimit-remaining-month: 0`) is now recognised as the credit limit.

### Logging
- Catching up after the program was off is now clear in the log: the goal, what each poll fetched, which PVOutput
  statuses were accepted (first and last time), how far it has got, the next step and when, about when the last poll is, and
  *"Caught up"* once everything has been fetched and uploaded. `status` has a **Catching up** line. See
  *Following a catch-up in the log* in the README.
- Log lines about something still to come (next poll, retries, paused uploads, fetching a gap again) say when.
- When the hourly PVOutput request limit pauses uploads, the log says so once, with the time they continue, instead of
  a warning every 5 minutes.
- The log records *"Service stopping"* when the service is stopped or restarted normally, so a crash or power cut (a
  new start without that line before it) is easy to tell apart.

### Fixed
- Catching up is no longer mistaken for a SolarEdge outage. 0.1.5 logged *"no inverter data … checking every 60 min
  until it's back"* and polled only once an hour until it had caught up.
- Running `install-service.ps1` when the service already exists (for example after moving the data folder) no longer
  fails with *"Updating the service failed (exit code 1639)"* and leaves the service stopped.

### Windows on Arm
- Windows 11 on Arm is supported, using the normal download. Every release is now tested as an installed service on
  both x64 and Arm.

### Dependencies
- Microsoft.Extensions.Hosting, Hosting.WindowsServices, Logging.Abstractions and System.Security.Cryptography.
  ProtectedData 10.0.15 → 10.0.16 (#19).

### Documentation
- README: the steps for creating the SolarEdge application follow SolarEdge's page from top to bottom, including the
  required redirect URL label and the **Submit** and **Done** buttons.
- README: credits section, settings, Part 2 (the credit cycle day is now optional) and `test` output updated for
  SolarEdge's credit balance.
- README: SolarEdge's *"We couldn't verify your account"* error at `authorize` means an installer login was used
  (common for DIY installs). Added how to set up a homeowner login, a note in Part 8, and a
  troubleshooting row ([#20](https://github.com/AnthonyBe/solaredge-pvoutput-uploader/issues/20)).
- README: the Settings table is grouped by `uploader.json` section (SolarEdge, PvOutput, Budget, Location, top
  level), with a note on how `Section.Key` maps to the file.

## 0.1.5 — 2026-12-10

### When SolarEdge stops sending data
- After 3 hours of daylight with no new inverter data, a warning goes to the log and the Windows Event Log, once a day
  while it lasts: *"SolarEdge has had no data since …: check in the SolarEdge app for any errors (e.g. "Site not
  communicating"), check your inverter and its connection to SolarEdge, and check your internet connection."* 0.1.4
  kept polling silently: when an inverter breaker tripped on 7 December, nothing in the log said so for three days.
- During such an outage, SolarEdge is checked once an hour instead of every 15 minutes (about 15 credits a day instead
  of about 57). Normal polling resumes as soon as data is back.
- When data comes back, the missing period is fetched again an hour later and once more the next day, so readings an
  inverter stored while offline and sent late still reach PVOutput (within PVOutput's 14 or 90 days).
- New settings: `Budget.NoDataWarningHours` (default 3) and `Budget.OutagePollMinutes` (default 60).
- `status` shows when SolarEdge last had data, flags an outage, and lists any gaps waiting to be fetched again.

### Logs
- The SolarEdge request lines now show times in the site's time zone, like the rest of the log, instead of UTC
  (`2026-12-10 10:15 → 2026-12-10 11:14`, not `2026-12-09 23:15:00Z → 2026-12-10 00:14:35Z`).

### Build
- Every GitHub release now starts with links to the install guide, updating steps and support
  (`.github/release-notes-header.md`), before GitHub's generated list of changes.

### Documentation
- README: compare each day's total with the SolarEdge app's Solar Production (Part 12, step 6, plus a
  troubleshooting row). The app shows one decimal place, so totals rarely match exactly but should agree to within
  0.1 kWh.
- README: Supported Windows versions (Windows 11 x64 recommended; Windows Server 2016+ and Windows 10 LTSC editions
  supported; Windows 10 Home/Pro should work but isn't supported; Arm untested; 32-bit not supported), following
  .NET 10's supported operating systems.
- README: a Support section. All support goes through GitHub Issues; setup help is limited, because this is a free
  tool; problems with how it runs need the log file for the day, with steps to copy it out of the locked folder and a
  note on what the log does and doesn't contain.
- A GitHub bug report form (version, Windows, tier, setup step, error text, `status` output, the day's log, and
  checks that no secrets are included), with links to the install guide and the support policy.
- README: corrected how far behind PVOutput runs and how often the service polls, based on 0.1.4's first full day.
  When the interval is 15 minutes from the 06:00 start, polls land on block boundaries, so each block is uploaded
  seconds after it ends (normally at most 15 minutes behind). With a 16-minute interval, a change during the day, or
  a late SolarEdge block, it can be up to about 30. In a summer cycle the interval is 16 minutes for roughly the
  first two weeks, then 15.
- README: Part 8 (`authorize`) now explains up front that the automatic hand-back often doesn't finish, why
  (SolarEdge doesn't return the OAuth `state` value), and links to the manual `--code`/`--site` finish.
- README: an easy way to update, using only the Services window and File Explorer (stop the service, optionally back
  up the exe, extract the zip over the program folder, start the service). The PowerShell way is still there.
- README: removed the screenshot placeholders.

## 0.1.4 — 2026-12-04

### Fewer wasted credits on the Free tier
- Polling now starts at the end of the first complete 15-minute block after sunrise (15–30 minutes after sunrise)
  instead of at sunrise − 30 minutes. Pre-dawn polls came back empty because the inverter wasn't awake yet. The first
  poll still fetches from sunrise − `DaylightPaddingMinutes`, so no data is lost.
- Regular polls stop at sunset, and one final poll after sunset + `DaylightPaddingMinutes` collects the rest of the
  day. Evening polls in the padding found almost nothing. Credits for the final polls are reserved, and regular polls
  stop rather than spend them. The final poll is also made on a first run after sunset, and after a restart past
  midnight when sunset + padding falls after midnight. A poll at the start of a window, and the number of calls a
  catch-up poll may make, also respect the reserve; the worker re-plans when it wakes before polling.
- Where the sun sets after local midnight (high latitudes), a solar period cut at midnight gets one final poll, after
  the real sunset, instead of one at midnight.
- A request too short to hold a complete 15-minute block is never sent. 0.1.3 spent a credit on a zero-length range
  when a poll landed exactly on the start of the day's window.
- Together that's about 4–5 credits a day back (~140 a month), so polling in a Sydney summer is about every
  15–16 minutes instead of 16–17.
- `status` shows today's fetch window and polling window separately, with the time of the final poll.

### Documentation
- README rewritten for people who aren't technical: what the service does and *why* (credit budget, one call per
  poll, daylight-only polling, 15→5-minute slots, generation only, locked-down files), and a step-by-step install
  covering PVOutput, the SolarEdge developer account and application (with places for screenshots), PowerShell,
  setting the credit cycle day, locking `uploader.json` before secrets go in, editing it, authorising, testing, a dry run, installing, checking, updating, uninstalling and
  troubleshooting.

## 0.1.3 — 2026-12-03

- `Budget.CountTokenRefreshes` now defaults to `false`. On a live Free-tier account, the developer console's credit
  count matched API calls only, so OAuth token refreshes are free. That gives back about 230 credits a month, and
  polling in a Sydney summer goes from about every 18–20 minutes to about every 16–17. The setting stays, in case
  SolarEdge starts charging for refreshes.

## 0.1.2 — 2026-12-03

- `authorize` no longer rejects SolarEdge's redirect with "That sign-in link is from an earlier attempt".
  SolarEdge Connect doesn't send the OAuth `state` back, so `authorize` now also sends its marker as `external_id`
  (which SolarEdge documents as echoed back; in practice the redirect carries only `code` and `site_id`). It accepts
  a redirect carrying either, or no marker at all, and still ignores one carrying a different marker (a stale tab).
- The listener ignores requests on the callback path that have no `code`/`site_id` (or OAuth `error`) and keeps
  waiting, instead of finishing with nothing to save.
- Because the redirect can't be tied to the current run, `authorize` asks before replacing an existing authorisation
  (or the configured site) with one for a different site.

## 0.1.1 — 2026-12-03

Fixes from the CodeRabbit review of 0.1.0 (which was never tagged). First release.

### Credits and data
- Credit ledger updates are serialised across processes, and a billing cycle already started by another process is
  no longer reset.
- Generation and consumption have separate fetch cursors: a failed meter call no longer causes the inverter range to
  be fetched (and paid for) again.
- Consumption (`UploadConsumption`) now covers whole days, night included; generation stays daylight-only.
- The last 15-minute block of each day is fetched once complete (the final daily poll waits for it), instead of being
  skipped when it was still running at the previous poll.
- `OverlapMinutes` is limited to 0–120 and `MaxCallsPerPoll` must cover a whole poll, so catch-up always progresses.
- Malformed SolarEdge telemetry fails the poll (and is retried) instead of looking like "no data" or stopping the
  service.
- Daylight windows are right for zones far from their longitude (e.g. UTC+14 at 157°W).
- Data is kept per SolarEdge site (`site-<id>\`) and the sent log per PVOutput system (`pvoutput-<host>-<system>\`).

### PVOutput
- Only statuses PVOutput confirms are recorded as sent; a 404 or other unexpected reply leaves them pending instead of
  skipping them.
- Dry runs no longer mark statuses as sent.
- A batch split interrupted by the hourly cap resumes where it left off; a failed `sent.json` write is retried without
  re-sending.
- Status keys and file names always use the Gregorian calendar, whatever the PC's culture.

### SolarEdge sign-in
- A rotated token that can't be saved is kept in memory and saved later, rather than lost.
- Token refreshes run under a cross-process lock, so `test` or a re-run `authorize` can't race the service.
- Temporary token-endpoint errors, timeouts and unreadable replies are retried instead of stopping the service.
- `authorize` ignores redirects from stale browser tabs and keeps waiting for the current one.

### Security
- No HTTP redirects are followed, and credential-bearing URLs must be `https://`.
- The data folder is locked to Administrators and SYSTEM by the app whenever it runs elevated.
- `install-service.ps1` replaces (not just adds to) the permissions on the config and data folder, using SIDs, applies
  them to existing files, honours the config/data-folder overrides, and stops on any failed step.

### Service and scripts
- `install-service.ps1` works in Windows PowerShell 5.1 (delayed start set with `sc.exe`) and refuses to install
  before `authorize`; `uninstall-service.ps1` reports failures.
- The service exits non-zero on a fatal error (and when not authorised), so restart-on-failure applies.
- Data fetched before a credit-limit or re-authorise error is still uploaded.
- `test` fails clearly on timeouts, OAuth errors, missing PVOutput system details or a status-interval mismatch.

### Repository
- Dependabot version updates for NuGet and GitHub Actions (weekly, grouped).

### Second review round
- Every daylight period that overlaps a local day is fetched and polled (e.g. Fairbanks at midsummer has two), never
  the night between them.
- Uploads stay strictly oldest-first after a pass stops part-way.
- An unsaved refreshed token no longer overwrites a newer authorisation written by another process; reading a valid
  access token no longer waits for the cross-process lock.
- Authorising a different site while the service runs stops it (and Windows restarts it on the new site) instead of
  mixing the two sites' data.
- The app makes Administrators the owner of the data folder; `authorize` refuses to save tokens if the folder can't be
  locked down.
- Fatal errors are reported to the Service Control Manager as a non-zero exit code, and the installer sets the
  failure-actions flag, so restart-on-failure really applies.
- The installer always passes `--config` and pins the resolved data folder in the service's environment.

### Third review round
- A neighbouring date's midnight sun no longer turns a date's night into daylight; `DaylightPaddingMinutes` must be
  0–180.
- An unreadable `tokens.dat` (e.g. copied from another PC) now asks for `authorize` instead of crashing every command.
- `DataDirectory` and `LogDirectory` must be full paths (a service doesn't start in the exe's folder).
- The installer makes Administrators the owner of everything already in the data folder and shows `icacls`' output
  if a file can't be fixed.

## 0.1.0 — 2026-12-03

First version. Replaces PVOutput's SolarEdge Auto Uploader, which stopped working when SolarEdge retired the v1 API.

- Windows service on .NET 10, published as one self-contained `SolarEdgeUploader.exe`.
- SolarEdge ONE Monitoring API v2 with OAuth Site Access: `authorize` command, rotating refresh tokens saved before
  use and encrypted with DPAPI, weekly keep-alive refresh.
- Credit budgeting for the Free tier (2,000 credits/month, 10 calls/min): polls spread over the daylight left in the
  billing cycle, no calls at night, local credit ledger, monthly-limit and per-minute 429s handled separately.
- Paid tiers (`Budget.Tier`): presets for Business Starter, Growth and Pro, or custom limits.
- One `inverters/telemetry` call per poll fetches every 15-minute value since the last poll; gaps after downtime are
  caught up within PVOutput's 14 (or 90) day limit.
- 15-minute SolarEdge data written into 5-minute PVOutput slots with interpolated daily energy.
- Generation only by default (v1/v2), so other uploaders' consumption, voltage and extended data are untouched.
  Optional consumption from the site's meters (v3/v4) and inverter voltage (v6).
- PVOutput: batched uploads, only new or changed statuses, per-hour request cap, bad statuses isolated and skipped,
  dry-run mode.
- `validate`, `test` and `status` commands; install/uninstall scripts; daily log files and Windows Event Log.

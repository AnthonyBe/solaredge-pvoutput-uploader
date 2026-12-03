# Changelog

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

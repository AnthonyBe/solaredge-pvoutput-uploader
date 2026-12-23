<!--
Title: "x.y.z: summary" for a release, otherwise "Docs: ", "CI: ", "Build: " or "Tests: " and a summary.

PRs are squash merged, so this title and description become the commit message on main.
Keep every heading and list item, and delete the comments. The "PR description" check fails while something is missing.
See CONTRIBUTING.md for the whole process.

Lists: tick an item only if you did it. If it doesn't apply, leave it unticked and add "N/A: reason" to the end of it.
Don't reword or delete items. Every list except the last can be replaced as a whole with "N/A: reason".
-->

## Why

<!-- What was wrong or missing, and what the person running the service will notice. -->

## Changes

<!-- One bullet per change: name the file or class, what changed and why. -->

## Service standards

<!-- The mistakes that cost users credits, data or safety. -->

- [ ] No extra SolarEdge calls: every loop and retry has a limit, and the Free tier only polls in daylight, plus once after sunset
- [ ] A new OAuth refresh token is still saved before it is used
- [ ] No client secret, token or PVOutput API key can reach a log, an error message or the screen
- [ ] Energy sent to PVOutput never goes backwards within a day, and only the fields this service owns are written
- [ ] Times are right across time zones and daylight-saving changes (SolarEdge is UTC, PVOutput is local)
- [ ] Existing `uploader.json` files still work, and new settings have defaults, checks and a row in the README
- [ ] The config and data folders stay readable by Administrators and SYSTEM only

## Testing

<!-- Paste the real summary from `./scripts/check.ps1`, plus anything else you ran. Say what was NOT tested, and whether it ran against the live APIs. -->

```text
```

## Breaking changes

<!-- What someone updating must do, or "None". -->

## Related issues

<!-- "Closes #123", "Part of #123", or "None". -->

## Checklist

- [ ] `CHANGELOG.md` and `README.md` match the change
- [ ] I added tests that fail without this change
- [ ] New and existing tests pass, with no new warnings
- [ ] Code that is hard to understand has comments explaining why
- [ ] A new sub-agent that did not write the change reviewed it, and every finding is fixed or answered
- [ ] CodeRabbit reviewed the latest code, and every finding is fixed or answered
- [ ] Changes this depends on are merged and published
- [ ] No tokens, API keys, site IDs or personal data in the code, tests or output above

# Contributing

This service runs unattended on other people's computers, with their credentials and a limited number of SolarEdge
credits. This page is how each change is kept safe to install.

## The steps

1. **Branch** from `main` and change one thing. Unrelated fixes get their own pull request.
2. **Test it.** A fix needs a test that fails without it.
3. **Update `CHANGELOG.md` and `README.md`** if anything a user installs, sees or sets has changed.
4. **Run the checks** (below) until everything says `PASS`.
5. **Have a new sub-agent, or another person, review the whole diff**, and fix what they find. They must not have
   written the change.
6. **Open a pull request** and complete every section of the template.
7. **Ask CodeRabbit for a review** with the comment `@coderabbitai review`, and fix or answer every finding. It gives
   about one review an hour, and every later push needs another, so gather your fixes first.
8. **Squash and merge** once all checks pass.

## Run the checks

You need the .NET 10 SDK.

```powershell
./scripts/check.ps1
```

If Windows says that running scripts is disabled, use this instead:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/check.ps1
```

It ends with a summary to paste into the pull request's Testing section.

## What is checked, and by what

| Standard | Checked by |
|---|---|
| Builds with no warnings | `scripts/check.ps1` |
| All tests pass, and cover at least 95% of the lines in `SolarEdgeUploader.Core` | `scripts/check.ps1` |
| Same version in `Directory.Build.props` and `CHANGELOG.md` | `scripts/check.ps1` |
| The published Windows program builds | GitHub: `build` |
| Workflows pin their actions, keep untrusted text out of scripts and don't keep credentials | GitHub: `Workflow security` |
| Complete pull request title and description | GitHub: `PR description` |
| Security problems | GitHub: code scanning |
| Everything a machine can't check | The template's lists, and both reviews |

The tests cover `SolarEdgeUploader.Core` only. Changes to the service itself, sign-in or the install scripts need
testing on Windows, and the pull request must say what was tried.

The "PR description" check sees that a review item is ticked, not whether the review happened. Confirm that before
merging. It also uses the workflow, script and template from the pull request itself, so look closely at any change to
those. After the last edit to a description, wait for the check to pass again before merging.

Never lower a limit or skip a test to make a check pass.

## Pull requests are the commit history

Pull requests are squash merged, so the title and description become the commit message.

- **Title:** `x.y.z: summary` for a release. Otherwise start with `Docs:`, `CI:`, `Build:` or `Tests:`.
- **Testing:** real output only, plus what was not tested.
- **Lists:** tick an item only if you did it. If it doesn't apply, leave it unticked and add `N/A: reason` to the end.
  Don't reword or delete items.

This needs one setting on GitHub: Settings, General, Pull Requests, "Allow squash merging", default message "Pull
request title and description".

## Releases

See [Releasing](README.md#releasing) in the README.

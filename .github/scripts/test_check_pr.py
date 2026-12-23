#!/usr/bin/env python3
"""Tests for check_pr.py. Run them with: python3 .github/scripts/test_check_pr.py"""

import os
import sys

from check_pr import find_problems, parse

TEMPLATE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "pull_request_template.md")

checks = failures = 0


def check(ok, msg):
    global checks, failures
    checks += 1
    if not ok:
        failures += 1
        print("    FAIL:", msg)


OUTPUT = "```text\n## not a heading\nPASS  Tests\n```"
TITLE = "1.2.3: summary"

with open(TEMPLATE, encoding="utf-8") as f:
    template = f.read()
sections = parse(template)
standards = next(name for name in sections if name.endswith("standards"))
ticked = {name: s.text.replace("[ ]", "[x]") for name, s in sections.items() if s.boxes}
last = ticked["Checklist"].split("\n")[-1]
unticked = last.replace("[x]", "[ ]")
good = "\n\n".join(f"## {name}\n\n" + ticked.get(name, OUTPUT if name == "Testing" else "Text")
                   for name in sections if name)

def problems(old="", new="", title=TITLE):
    assert old in good
    return find_problems(title, good.replace(old, new, 1), template)

# --- what must pass
check(problems() == [], f"a complete description passes ({problems()})")
check(find_problems(TITLE, good.replace("\n", "\r\n"), template) == [], "Windows line endings pass")
for old, new, what in (
        (last, unticked + ". N/A: nothing private", "an item with a reason"),
        (last, last + " (checked twice)", "an item with extra detail"),
        (ticked[standards], "N/A: documentation only", "a whole standards list with a reason"),
        (OUTPUT, "~~~\nPASS\n~~~", "a ~~~ block"),
        (OUTPUT, "- Tests:\n  ```\n  PASS\n  ```", "an indented block"),
        (OUTPUT, "````\n```\nPASS\n```\n````", "a block in a block"),
        (OUTPUT, "```\n<!-- log\n```\n<!-- note -->", "a comment mark in the output"),
        ("Text", "```x``` is code. Text", "inline code at the start of a line"),
        ("Text", "Fixed `<!--` in descriptions. Text", "a comment mark in inline code"),
        ("Text", "Fixed ``a `<!--` b`` here. Text", "a comment mark in double backticks"),
        ("Text", "`a` <!-- hidden --> `b` Text", "a comment between inline code"),
        (OUTPUT, "1. ```\n   PASS\n   ```", "a block in a numbered list"),
        (last, unticked + ".\n  N/A: nothing\n  private", "a reason on the next line"),
        (OUTPUT, "Output:\n\n    PASS  Tests\n\n    PASS  Versions", "indented code"),
        (OUTPUT, "Output:\n\n    <!-- from the log -->", "a comment mark in indented code"),
        (OUTPUT, "Output:\n\n    <!-- from the log\n\nText", "an open comment mark in indented code"),
        ("Text", "Text\n\n<!--\n\n    hidden\n-->", "an indented line inside a comment"),
        (last, last + "\n\n    More about this item", "a paragraph inside an item")):
    check(problems(old, new) == [], f"{what} passes ({problems(old, new)})")

# --- what must fail
for old, new, expected in (
        ("## Testing", "## Tests", "'Testing' is missing"),
        ("Text", "<!-- hidden -->", "missing or empty"),
        (OUTPUT, "All passed", "real output"),
        (last, unticked, "needs a tick"),
        (last, unticked + ". N/A:", "needs a tick"),
        (last, unticked + ". N/A: reason", "needs a tick"),
        (last, "", "missing this item"),
        (last, "- [x] something else", "missing this item")):
    found = problems(old, new)
    check(len(found) == 1 and expected in found[0], f"{new!r} gives one problem with {expected!r} ({found})")
for old, new, what in (
        (ticked["Checklist"], "N/A: small change", "the last list can't be skipped"),
        (ticked["Checklist"], "```\n" + ticked["Checklist"] + "\n```", "a list hidden in a code block"),
        (ticked["Checklist"], "\n".join("    " + line for line in ticked["Checklist"].split("\n")), "a list shown as code"),
        (OUTPUT, "- Tests\n\n    All passed", "a paragraph inside an item isn't output"),
        (OUTPUT, "<!--\n\n    PASS\n-->\nAll passed", "indented text inside a comment isn't output"),
        (ticked[standards], "N/A: reason", "the placeholder isn't a reason"),
        ("Text", "`code` <!-- never closed\nText", "a comment that is never closed")):
    check(problems(old, new) != [], what)
for title in ("Docs: x", "CI: x", "Build: x", "Tests: x"):
    check(problems(title=title) == [], f"the title {title!r} passes")
for title in ("v1.2.3: summary", "1.2: summary", "1.2.3 summary", "1.2.3: ", "Update README", "Docs:x", ""):
    check(len(problems(title=title)) == 1, f"the title {title!r} fails")
check(len(find_problems(TITLE, "", template)) == len(sections) - 1, "an empty description fails")
check(find_problems(TITLE, template, template) != [], "the untouched template fails")

print(f"check_pr tests: {checks} checks, {failures} failed")
sys.exit(1 if failures else 0)

#!/usr/bin/env python3
"""Checks that a pull request's title and description meet the standard in CONTRIBUTING.md.

The pull request template decides what is needed: every section must be filled in, and every item in its checklists
must be ticked, or left unticked with "N/A: " and a reason at the end.

    PR_TITLE="..." PR_BODY="..." python3 .github/scripts/check_pr.py

Run it from the repo's root. The text comes from the environment, so it never reaches a shell.
"""

import os
import re
import sys

TITLE = re.compile(r"(?:\d+\.\d+\.\d+|Docs|CI|Build|Tests): \S")
TEMPLATE = os.path.join(".github", "pull_request_template.md")
FENCE = re.compile(r"\s*(?:(?:[-*]|\d+[.)]) +)?(`{3,}(?=[^`]*$)|~{3,})")
# Inline code comes first, so that a comment mark inside it stays text.
CODE_OR_COMMENT = re.compile(r"(?P<code>(?P<ticks>`+)(?!`).*?(?<!`)(?P=ticks)(?!`))|<!--.*?-->|(?P<open><!--.*)")
# The rest of a list item, wrapped onto the next line.
WRAPPED = re.compile(r"\n[ \t]+(?=[^\s*-]|[*-]\S)")
BOX = re.compile(r"^\s*[-*] \[([ xX])\] +(.+?)\s*$", re.MULTILINE)
# A reason is required, and the template's placeholder isn't one.
NOT_APPLICABLE = re.compile(r"\bN/A: *(?!reason\W*$)\S")


class Section:
    """What a reader sees under a heading, with code blocks kept apart."""

    def __init__(self):
        self.text = ""
        self.output = ""

    @property
    def boxes(self):
        return [(mark != " ", item) for mark, item in BOX.findall(WRAPPED.sub(" ", self.text))]


def parse(body):
    """Splits a description into its level-two sections, as GitHub shows it."""
    sections = {"": Section()}
    current = sections[""]
    fence = ""
    in_comment = False
    # Four spaces after an empty line are code too, except inside a list, where they belong to the item.
    may_be_code = True
    in_list = False
    for line in body.replace("\r\n", "\n").split("\n"):
        if fence:
            if re.fullmatch(r"\s*%s{%d,}\s*" % (re.escape(fence[0]), len(fence)), line):
                fence = ""
            else:
                current.output += line + "\n"
            continue
        indented = re.match(r" {4}|\t", line)
        if not in_comment and indented and may_be_code and not in_list and line.strip():
            current.output += line + "\n"
            continue
        if in_comment:
            _, end, line = line.partition("-->")
            if not end:
                continue
            in_comment = False
        in_comment = any(m.group("open") for m in CODE_OR_COMMENT.finditer(line))
        line = CODE_OR_COMMENT.sub(lambda m: m.group("code") or "", line)
        may_be_code = not line.strip()
        if line.strip() and not line[0].isspace():
            in_list = bool(re.match(r"(?:[-*+]|\d+[.)]) ", line))
        opening = FENCE.match(line)
        if opening:
            fence = opening.group(1)
        elif line.startswith("## "):
            current = sections.setdefault(line[3:].strip(), Section())
        else:
            current.text += line + "\n"
    for section in sections.values():
        section.text = section.text.strip()
        section.output = section.output.strip()
    return sections


def check_list(name, section, wanted):
    """Lists the items that are missing, or neither ticked nor excused."""
    # Every checklist but the last one can be skipped as a whole.
    if name != "Checklist" and not section.boxes and NOT_APPLICABLE.match(section.text):
        return []
    items = [item for _, item in section.boxes]
    problems = [f"'{name}' is missing this item: {w}" for _, w in wanted.boxes
                if not any(item.startswith(w) for item in items)]
    problems += [f"'{name}' item needs a tick, or 'N/A: ' and a reason at the end: {item}"
                 for ticked, item in section.boxes if not ticked and not NOT_APPLICABLE.search(item)]
    return problems


def find_problems(title, body, template):
    """Lists everything in a pull request that doesn't meet the standard."""
    problems = []
    if not TITLE.match(title):
        problems.append("The title must be 'x.y.z: summary', or start with 'Docs: ', 'CI: ', 'Build: ' or 'Tests: '")
    wanted = parse(template)
    sections = parse(body)
    for name in wanted:
        if not name:
            continue
        section = sections.get(name, Section())
        if not section.text and not section.output:
            problems.append(f"Section '{name}' is missing or empty")
        elif name == "Testing" and not section.output:
            problems.append("Testing needs real output in a code block")
        elif wanted[name].boxes:
            problems += check_list(name, section, wanted[name])
    return problems


def main():
    with open(TEMPLATE, encoding="utf-8") as f:
        template = f.read()
    problems = find_problems(os.environ.get("PR_TITLE", ""), os.environ.get("PR_BODY", ""), template)
    for problem in problems:
        print("-", problem)
    if not problems:
        print("The pull request's title and description meet the standard")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())

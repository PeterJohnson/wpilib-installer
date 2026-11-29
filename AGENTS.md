# Implementation and validation cadence

Read `CONTRIBUTING.md` for setup, local UI commands and CI ownership.

- During implementation, use the smallest check that exercises the changed behavior.
  For UI changes, use `tools/dev_ui.py` and inspect its screenshots, including populated
  screens and minimum window sizes. Reuse matching fixture assets and public manager;
  use a separate `--work` directory for each concurrent developer or agent.
- Run focused C# contracts or relevant Python test modules as needed. Do not repeat
  a passing suite unless subsequent changes affect it or new evidence calls it into
  question. Pure layout/copy changes do not require SDK/editor package rebuilding.
- At a coherent feature checkpoint, run the applicable local native acceptance.
  Before claiming cross-platform completion, run the relevant CI matrix against the
  final code. UI development checks do not establish NativeAOT, packaging, retained
  maintenance, platform integration or release acceptance.
- Commit at logical points when authorized; batch pushes to feature checkpoints.
  CI runs on PRs and pushes to main. Do not dispatch duplicate matrices for a SHA
  already being validated. Use the platform selectors and SDK preflight when they
  answer the question; reserve full SDK/editor/Desktop suites for affected behavior
  and milestone validation. A user's explicit all-platform request takes precedence.
- Follow required CI runs you start through completion; continue independent work
  while they run. Distinguish local checks, pending CI and final acceptance in reports.
- Before sharing a checkout, inspect its status and other agents' scope. Preserve
  their edits, fixtures and running jobs; do not reset, clean, cancel their CI, switch
  the shared branch, or push their unfinished changes as part of your task. Prefer
  separate build directories and an isolated worktree when edits would overlap.

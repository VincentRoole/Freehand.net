# Lessons

Incidents, in the order they happened. The agent that caused or fixed one
writes it the day it is found, and the nightly retro (`retro.md`) adds what it
sees in the day's commits. Nothing here is a rule yet: a rule is what a lesson
becomes after it recurs (`code-standards.md`).

## Entry format

### `<date>` — `<what broke, in one line>`

- **What happened:** the behaviour, not the intention. "Agent X committed
  `dist/` because `git add .` was faster than naming paths."
- **Why it was possible:** the gap in structure or rules that let it through.
- **What it cost:** a reverted commit, a rerun, a user-visible bug, an hour.
- **What changed:** the guard, lint or rule added, with its path. Or why
  nothing was, said plainly.
- **Seen:** `<date>`. Append a date each time it happens again; at three it is
  promoted to `code-standards.md`.
- **Evidence:** commit `<sha>` · issue `#<n>` · the session or log excerpt.

## Entries

### 2026-12-21 — the full suite cannot go green on machines where `codex` is installed next to `node`

- **What happened:** `WebParityTests.Limits_Report_Codex_Windows_When_Signed_In_And_Codex_Installed`
  fails deterministically on this machine: the ChatGPT limits row answers `state: "error"` where the
  test expects `"ok"`.
- **Why it was possible:** the test prepends a fixture `codex.cmd` to `PATH`, but `Limits.FindProgram`
  (`src/Freehand.Web/Limits.cs`) inserts node's directory at the front of its search list. Where npm's
  global install puts `codex` beside `node` (nvm4w here: `C:\nvm4w\nodejs`), the real Codex CLI shadows
  the fixture, fails against the fixture's `auth.json`, and the row answers "error". CI passes because
  its node directory holds no codex.
- **What it cost:** the full suite stays red on such machines; an agent following
  `verification.md` ("run the full suite") hits a red it did not cause and spends the session on it.
- **What changed:** nothing yet. The fix touches product code (`FindProgram`: PATH order before node's
  directory) or the test fixture; weakening tests needs the user's consent (`CLAUDE.md`), so the
  decision goes to the user.
- **Seen:** 2026-12-21.
- **Evidence:** session log 2026-12-21: four full-suite runs, the failure reproduced each time; the
  fixture verified working when run standalone. No commit — found, not caused.

## What the retro adds

The retro appends one entry per finding, in the format above, headed
`### <date> (retro) — <finding>`. A retro finding is an incident like any
other: it starts at `Seen: <date>` and is promoted the same way. When a
finding matches an entry that already exists, it appends to that entry's
`Seen` instead of adding a duplicate.

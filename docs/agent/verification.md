# Verification

What "verified" means before a change is committed or offered for review. The
record is read by the next agent, by the reviewer and by the nightly retro. It
is not a note to the author's conscience.

## Before every commit

1. **Red, then green.** For the behaviour you changed, see the new test fail
   on the old code, or break the change by hand and see the test fail, before
   you see it pass. A test that was never red has not been shown to test
   anything.
2. **The full suite.** Run the project's whole test command (AGENTS.md), not
   only the tests near the change. A guard the normal command does not run
   does not exist.
3. **The diff you are committing.** `git status` and `git diff --stat` show
   only files you meant to touch.
4. **Say what you did not run.** "Not tried" is an answer; silence is not. The
   reader must be able to tell "all green" from "not looked at".

## Commit body

Every commit that changes behaviour carries this body under its summary line.
Each field answers a way agents have gone wrong before:

```
Tests:            the exact command(s) run, and their result
Broken by hand:   how the change was broken to see the test go red
Real use:         how it was exercised the way a user would: command, input, output
Not tried:        what was left unrun or untested, and why
Full suite:       the project's full test command and its result, or "not run: <why>"
```

- `Tests` is what was run, not what exists.
- `Broken by hand` answers a green that proves nothing: the test passed
  because the code path was never reached, or it asserts a constant. Write the
  break and the failure you saw, or `not done: <why>`.
- `Real use` answers tests that pass while the feature does not work.
- `Not tried` answers "it was not said, so everything was tried". An honest
  `Not tried: Windows` lets the reader weigh the risk; a missing line hides it.
- `Full suite` answers "the tests near my change pass".

A commit that changes no behaviour (docs, comments, formatting) may write
`Tests: none, docs only`.

The same body is in `.gitmessage` at the repository root:
`git config commit.template .gitmessage` makes `git commit` open with it.

## Slower on purpose

The checklist costs a few minutes per commit. In the weeks after these files
are created that cost is the design: it is how the first incidents get
recorded and the first guards get written. Speed comes back as structure, one
retired rule at a time. It is not won by skipping the checklist.

## Handoff to review

A change is ready for review when the commit body above is complete. The
reviewer reads `Not tried` first: that is where the risk is stated.

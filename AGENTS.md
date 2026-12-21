# AGENTS.md

The rules agents work under in this repository. This file is an incident
archive, not a best-practice list: a rule earns its place by pointing at the
commit, issue or date where its absence cost something. It is plain Markdown
with no dependency on any agent harness. Harnesses change; the constraints
stay.

## Project facts

Leave a fact blank until it has been checked against this repository. An agent
fills these in when this file is created and corrects them when they drift.

- Build: `dotnet build Freehand.slnx -c Release` (checked 2026-12-21: green, 0 warnings)
- Test, full suite: `dotnet test --project tests/Freehand.Tests/Freehand.Tests.csproj -c Release --no-build`
  — and CI runs two static checks after it: `node scripts/check-web.mjs` and `node desktop/scripts/check.js`
- Lint and format: none. CI runs no lint, and `dotnet format Freehand.slnx --verify-no-changes` is red
  on the existing tree (checked 2026-12-21), so it is not this project's lint; the build is the gate
  (`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` in `Directory.Build.props`)
- One test or guard: `dotnet test --project tests/Freehand.Tests/Freehand.Tests.csproj -c Release --no-build --filter "FullyQualifiedName~<TestName>"`
- Layout: `src/` — the product, 16 projects, all listed in `Freehand.slnx`; `tests/Freehand.Tests/` — the
  only test project (xUnit v3 on `Microsoft.Testing.Platform`); `scripts/` and `desktop/scripts/` — the
  static checks CI runs; `docs/` — English documentation with Chinese translations in `docs/zh/`;
  `docs/agent/` — these rules; `.github/workflows/ci.yml` — CI: Release build, full tests, both static
  checks, on ubuntu-latest and windows-latest

## How agents work here

- Every change follows the project skill `.agents/skills/ub-mode/SKILL.md` (the reduced
  principles: first make it work, then make it right, then follow practice). It was applied at
  the user's request on 2026-12-21, mirrored verbatim from the global
  `~/.agents/skills/ub-mode/`. Where the skill and this file disagree, this file wins:
  the verification checklist (`docs/agent/verification.md`) comes before "commit often",
  and nothing is pushed to the main line against the child-session rules (`CLAUDE.md`).
- Every agent session works in its own worktree, never in a checkout that
  another agent or the user is using.
- After a commit, read `git show --stat HEAD` and confirm it holds only the
  files this session meant to change. Other agents share this branch's
  history; a stray file means the wrong paths were staged.
- Work in progress never lands on `main`: commit on the session's branch and
  land only what was reviewed.
- Merge a reviewed pull request by the commit that was reviewed, not by
  whatever the branch has become: `gh pr merge <pr> --match-head-commit <reviewed sha>`.
- Before asking for review, follow `docs/agent/verification.md`: a test seen
  red then green for the change, the full suite, and a commit body that says
  what was not run. This is slower than skipping it. That is the design while
  the rules are new: speed is a result of the constraints, not a target.

## What needs a human

Attention follows reversibility. What can be undone, the agent decides and
records in the commit body. What cannot, the agent stops and asks:

- A migration with no way back: data or schema that cannot be downgraded.
- A change to UI layout that the user will read as a design decision.
- A security scan hit that would be waived or silenced.
- Banning an author, or any other action against a person.
- Anything that spends real money: a paid account, a paid API call, a purchase.

## Where the rules live

- `docs/agent/code-standards.md`: the rules, each with its incident and
  evidence, and the ones retired.
- `docs/agent/LESSONS.md`: incidents as they happen, before they become rules.
- `docs/agent/verification.md`: what "verified" means here, and the commit body.
- `docs/agent/guards.md`: the guard tests that turn a rule into a test.
- `docs/agent/retro.md`: the nightly read of today's commits.
- `.agents/skills/ub-mode/SKILL.md`: the project copy of the ub-mode skill — how changes
  are made (work → right → practice), applied at the user's request; see the first
  bullet under "How agents work here" for precedence.

`CLAUDE.md` points here. There is no second copy of the rules.

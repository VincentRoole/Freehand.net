# Guards

A guard is a test that decides a rule, so that nobody has to remember it. It
moves entropy out of behaviour (every agent being careful) into the environment
(one test that fails whoever forgets). A rule in `code-standards.md` that gains
a guard is retired there as "made structural" and the guard becomes the rule.

## Naming

- **`TestEvery*`** (Rust `test_every_*`, JS `every …`, C# `TestEvery…`): walks a complete set and
  asserts a property of every member. Nothing joins the set without meeting
  the property. Example: every source file is declared by a module.
- **`TestNo*`** (`test_no_*`, JS `no …`, C# `TestNo…`): scans the tree and asserts a banned
  pattern is absent. It catches a mistake coming back. Example: no test is
  left `.only()`.
- **`*Budget*`**: measures a number (dependencies, size, allocations, latency)
  and asserts it stays under a budget. It catches drift, not one mistake.

Name a guard after what it decides, not after the incident. The incident goes
in the comment above it.

## Every guard has a twin

A guard is written together with the smallest change that turns it red: a file
added, a line pasted. Break the thing by hand once and watch the guard fail
before trusting it, and keep the twin in the comment above the test (or as a
fixture beside it), so the next agent can prove the guard is alive in a
minute. A guard that has never been red is a guess.

## A guard that is not in CI is no guard

A guard runs under the project's normal test command (AGENTS.md), with no
flag, build tag or environment variable. If it is too slow for the suite, make
it faster, or delete it. A guard nobody runs is prose with extra steps.

## Budgets

A `*Budget*` guard pins a number that will be exceeded one day. Raising it is
allowed and is a decision with an owner. The commit that raises it says who
agreed and to what, and the test keeps the record:

```go
// Budget raised 2026-12-19: <owner> agreed to <N> for <reason> (issue #123).
// Lower it back when <condition>.
```

A raise with no owner recorded is reverted on sight.

## This repository's guards

The project's normal test command is `dotnet test --project tests/Freehand.Tests/Freehand.Tests.csproj -c Release --no-build`
(AGENTS.md); every guard below runs under it, with no flag.

- **`TestEveryProjectOnDiskIsListedInTheSolution`** — `tests/Freehand.Tests/RepositoryGuardTests.cs`,
  written 2026-12-21. Decides: every `.csproj` under `src/` and `tests/` is listed in `Freehand.slnx`.
  A project missing from the solution is never built or tested by CI (`dotnet build Freehand.slnx`
  builds only what the solution lists), and nothing else in the repo catches that. Twin: drop
  `src/Freehand.Scratch/Freehand.Scratch.csproj` containing `<Project Sdk="Microsoft.NET.Sdk" />`
  and the guard fails naming that path; delete it and it goes green. Seen red and green 2026-12-21.

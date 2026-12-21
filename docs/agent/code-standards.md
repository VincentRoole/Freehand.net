# Code standards

A rule is here because it was broken once and that cost something. Every agent
reads this file at the start of a session, so it stays short enough to read.

## The ladder

Before writing a rule here, climb down:

1. **Structure.** Can the mistake be made impossible: a type, a lint, a schema,
   a wrapper API, a build step? Do that and write nothing here.
2. **Test.** Can a test catch it? Write the guard (`docs/agent/guards.md`) and
   leave a one-line pointer here.
3. **Prose.** Only what neither can reach. A prose rule answers, in its row,
   why it is still prose (`Not yet a test because:`). An answer that has not
   changed in weeks is a test waiting to be written.

## Active rules

One row per rule, in this fixed format:

| Rule | Why | Evidence | Seen | Not yet a test because |
| --- | --- | --- | --- | --- |
| _What to do or not do, in one decidable sentence._ | _The failure it prevents, in terms of what broke._ | _commit `<sha>` · issue `#<n>` · `<date>`_ | _N× — the dates it recurred_ | _The reason it is prose, or the guard that covers it (`tests/...`)_ |

_No rows yet. The first incident goes to `LESSONS.md`; it is promoted here once
it has been seen on three different days._

## Promotion

An incident is written in `LESSONS.md` the day it happens. It becomes a rule
here when the same failure has been seen on **three different days** (`Seen 3×`
with three dates behind it). One occurrence is an anecdote; three is a pattern
the next agent will hit too. The row keeps its evidence when it moves.

## Retirement

A rule leaves the table for one of two reasons, and the reason is written:

- **Made structural.** A lint, a type, a build step or a guard now makes the
  mistake impossible. Name what replaced it; the prose would only drift from
  the mechanism.
- **No hits.** Nothing tripped over it for 90 days and no incident cites it. A
  rule nobody bumps into costs every reader attention for nothing.

Move the row to **Retired** with the date and the reason. Do not delete it: the
record of what was tried, and why it was dropped, is evidence too.

## Retired

| Rule | Retired | Because |
| --- | --- | --- |
| | _`<date>`_ | _Made structural by `<guard or lint>` · or no hits since `<date>`_ |

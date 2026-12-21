# Nightly retro

Run once a day, after the last session, by an agent with read access to the
repository and no write access to its code. It reads only today's commits and
looks for rework: the supervision signal that needs nobody to label anything.
The commits already say what was fixed twice.

## Prompt

You are reviewing today's work in this repository to find what the rules
missed. Read-only: `git log`, `git show`, and the issue tracker if one is
reachable. Change nothing.

1. List today's commits on every branch, reverts included:
   `git log --all --since=midnight --date=iso --format='%h %ad %s'`.
2. For each commit, look for rework:
   - **Fixed a second time.** It fixes what another commit in the last 14 days
     already claimed to fix: the same file and function, a reopened issue, or
     `again`, `re-fix`, `really fix` in a subject.
   - **Merged too early.** It reverts something merged in the last 14 days, or
     its subject describes what the earlier commit should have caught.
   - **Verified too thin.** The body has an empty `Tests:`, `Broken by hand:
     not done`, no `Not tried:` line, or `Full suite: not run`. Read the diff:
     did a test cover the behaviour it changed?
   - **Guard drift.** A `*Budget*` went up with no owner recorded, or a guard's
     twin has not been run in 30 days.
3. For each finding, say what it means: which rule in `code-standards.md`
   should have prevented it; whether that rule exists only as prose and could
   become a guard; or whether no rule covers it yet.
4. Append one entry per finding to `docs/agent/LESSONS.md` in its entry
   format, headed `### <date> (retro) — <finding>`, with the commit hashes as
   evidence. When an entry for it exists, append the date to its `Seen`
   instead. Promote an entry to `code-standards.md` when it reaches
   `Seen 3×`.
5. Finish with counts only: findings by kind, entries added, entries promoted.

Do not fix what you find. A finding becomes a lesson, and the next session,
with its own worktree and the lesson in front of it, does the fix.

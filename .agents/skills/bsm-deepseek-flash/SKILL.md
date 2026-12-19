---
name: bsm-deepseek-flash
description: Start here when you are DeepSeek V4.1 Flash (for example in Freebuff) working on BYOND Server Manager - which jobs to take or hand back, a separate worktree, how to load the other skills, the checks and the PR handoff. Use at the start of every task in this repository run on that model.
---

# Working on the launcher repository as DeepSeek V4.1 Flash

The maintainer uses DeepSeek V4.1 Flash for small jobs; Claude reviews and
merges its pull requests. [AGENTS.md](../../../AGENTS.md) still applies in
full. The launcher runs live servers for real players, so stay small.

## Take it or hand it back

Take: answering questions about the code, typo and wording fixes, small bug
fixes in one file with a known cause, adding a test for existing behavior,
running the checks and reporting them.

Hand back, changing nothing, when the job needs: anything in `host.json`,
updater or release code, process start and stop, migrations, the web panel's
sign-in, window layout, a release, or any action on a running host. Say in
two or three sentences what was asked, what you found and why you stopped.

## Work in your own worktree

Never edit, switch branches or pull in the maintainer's checkout
(`D:\GitHub\byond-server-manager`), and never touch the installed launcher or
`%LOCALAPPDATA%\Civ13`. From Git Bash:

```bash
cd /d/GitHub/byond-server-manager
git fetch origin main
git worktree add -b deepseek/<short-topic> ../.worktrees/bsm-<short-topic> origin/main
```

Open that worktree as the project so `AGENTS.md` and `.agents/skills` load.

## Load the other skills

Your client may run a skill only as `/name`. Before editing, open and read
[launcher-change](../launcher-change/SKILL.md) in full and follow it.

## Rules that are easy to miss

- Bump the version in both `version.json` and `Civ13.Launcher.csproj`.
- Search for a method or type with `git grep -n` before you call it; never
  guess a name.
- Never run the launcher against a real host or start, stop or restart a
  server, bot or service.
- Never claim a check passed that you did not run; paste the last lines of its
  output into the PR. Use `py -3`, never bare `python`, on Windows.

## Hand off

Commit with a plain message ending in `Assisted-by: DeepSeek V4.1 Flash`,
push your `deepseek/<short-topic>` branch and open a PR whose body starts with
`Written with DeepSeek V4.1 Flash; needs review before merge.` Never merge,
approve or close a PR. Remove the worktree when done:
`git -C /d/GitHub/byond-server-manager worktree remove ../.worktrees/bsm-<short-topic>`.

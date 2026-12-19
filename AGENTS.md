# BYOND Server Manager - Agent guide

This repository holds the Civ13 launcher (`tools/opendream-client/`, the
Windows app in `native/`) and the server-management library
(`tools/server-management/`). One launcher serves several BYOND games
(Civ13 and Pocket Stronghold 13). Read [README.md](README.md) and
[MIGRATION.md](MIGRATION.md) before editing.

## Every task

- Start with one sentence naming the task's scope, deliverable and stopping
  point.
- Existing hosts must keep working with no manual step. Never rename
  `%LOCALAPPDATA%\Civ13` or move files out of it, never change `host.json`
  without still accepting schema 1, and never look for host scripts relative
  to the launcher; use the paths in `host.json`. A change that breaks one of
  these ships with an automatic migration and a test.
- The host scripts the launcher drives (`scripts/gaia-host`,
  `scripts/shard-group`, `scripts/windows/host`, `tools/transfer_storage`)
  live in Civ13/Civ13. A launcher change that needs a host-script change
  needs a Civ13 PR too.
- Civ13/Civ13 still carries a copy of these launcher folders until its
  removal PR lands. Until then make the same launcher change in both
  repositories.
- Source PR work grants no merge, release, deployment, restart or credential
  authority. The maintainer publishes releases. Servers and bots the launcher
  manages start and stop only through the launcher, never ad-hoc scripts.
- Keep credentials, hostnames, private configuration and player data out of
  the repository, PRs and logs you paste.
- Run the checks for what you touched (see `launcher-change`) and list exact
  commands and results in the PR. Actions stay pinned to full commit SHAs
  with the version in a comment.
- Keep existing formatting, use "-" instead of em dashes, and preserve
  unrelated work.

## Skills

Procedures live in `.agents/skills/<name>/SKILL.md`. Open the file by its
link when its trigger matches; some clients only run a skill as `/name`.

| Skill | Use when |
| --- | --- |
| [`bsm-deepseek-flash`](.agents/skills/bsm-deepseek-flash/SKILL.md) | You are DeepSeek V4.1 Flash (for example in Freebuff): read it at the start of every task |
| [`launcher-change`](.agents/skills/launcher-change/SKILL.md) | Any change to the launcher, the manager library or their tests: version bump, compatibility and checks |
| [`launcher-release`](.agents/skills/launcher-release/SKILL.md) | Preparing a launcher release for the maintainer to publish, and checking it afterwards |

---
name: launcher-release
description: Prepare a launcher release for the maintainer to publish from this repository and check it afterwards - version, notes, the prefilled release link, the deploy workflow and the update feed. Use when a merged launcher change should reach installed launchers.
---

# Launcher releases

The maintainer publishes every release; agents prepare it and check it.

1. The version is already bumped in the merged PR (`version.json` and
   `Civ13.Launcher.csproj` agree). Releases are tagged `launcher-v<version>`
   on `main`.
2. Write release notes for hosts and players: what changed, in plain words,
   and any step a host must take (normally none). Name the merged PRs.
3. To stage the verified `Civ13.exe` artifact from a successful
   `native-launcher.yml` run onto an unpublished draft release before
   publishing, dispatch `.github/workflows/native-launcher-draft.yml` with
   `source_commit`, `build_run_id`, and `draft_release_id`.
4. Give the maintainer numbered steps with a prefilled link:
   `https://github.com/valzargaming/byond-server-manager/releases/new?tag=launcher-v<version>&target=<main SHA>&title=Launcher%20<version>`
   and the notes to paste.
5. Publishing runs `native-launcher-release.yml`, which builds, verifies and
   uploads `Civ13.exe` and updates `native-launcher-channel.json` on the
   `native-launcher-updates` branch (`native/release.py`). Check the run
   succeeded, then check the feed serves the new version:
   `https://raw.githubusercontent.com/valzargaming/byond-server-manager/native-launcher-updates/native-launcher-channel.json`.
   If raw CDN cache briefly lags behind the publish commit (~5 min), confirm
   the branch contents immediately with
   `gh api repos/valzargaming/byond-server-manager/contents/native-launcher-channel.json?ref=native-launcher-updates`
   and match `sha256` against the uploaded `Civ13.exe` release asset digest,
   then re-check the raw URL once cached edges refresh.
6. Installed launchers from 1.5.67 read both this feed and Civ13/Civ13's and
   install the newer valid release; older ones only read Civ13's
   (MIGRATION.md).

Never create a tag or release yourself unless the maintainer asks, and never
re-use a version that was already tagged.

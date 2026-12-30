# Releasing MasselGUARD

The one checklist for a release. What still needs testing is in [`HANDOVER.md`](../../HANDOVER.md).

## 1. Version numbers

From 5 on a release is a single number (5, 6, 7...). `N` below is that number.

- `UpdateChecker.cs`: `CurrentVersion` = `N` **and** a line for `N` in `_codenames`.
- `BUILD.bat`: `VERSION` = `N` **and** `CODENAME`. The build adds `.0` for the assembly version and a build stamp.
- `MasselGUARD.csproj` and `MasselGUARDcli/MasselGUARDcli.csproj`: `Version` and `InformationalVersion` = `N`, `AssemblyVersion` and `FileVersion` = `N.0.0.0`.
- The version line in `CLAUDE.md`, `HANDOVER.md`, `docs/CLIManual.md` and `docs/dev/Reference.md`.

The version in the code and the release tag must be the same version, or the app keeps offering the same update. `UpdateChecker.ParseVersion` reads `7`, `7.0` and `7.0.0` as the same.

## 2. Texts

- `docs/WHATSNEW.md`: a new `## vN - <Codename>` entry on top. **Keep this file name and folder**: the app downloads it from the `main` branch for Settings > About > What's New, and older versions do so too. Move the oldest entries to `docs/WHATSNEW-archive.md` when the file gets long.
- `docs/release-body-N.md`: the text for the GitHub release. It can be deleted once the release is published, because GitHub keeps the text.
- Bring `docs/MANUAL.md`, `docs/CLIManual.md` and the README up to date.

## 3. Checks

1. Both projects build with 0 errors.
2. `MasselGUARDcli selftest` has no failures, in a normal and in an administrator terminal ([what it covers](CliSelfTest.md)).
3. All 12 `lang/*.json` have the same keys.
4. The open tests in `HANDOVER.md`, and for changes to the background service the [manual test plan](ServiceBackend-Design.md#10-manual-test-plan-real-machine).
5. An update from the previous release.

## 4. Build and publish

1. Run a plain `BUILD.bat`. It writes both zips and both checksum files to `dist\`.
2. **`main`**: What's New in the app, the README people see first and `SECURITY.md` all come from `main`. Bring it up to date with the release, or What's New stays at the previous version.
3. Create the GitHub release with the title `MasselGUARD N - <Codename>` and the tag `N.0`: no `v`, and **with the dot**, because installed 4.x copies cannot read a tag without one.
4. Upload all four files: `MasselGUARD-x64.zip`, `MasselGUARD-x64.zip.sha256`, `MasselGUARD-arm64.zip` and `MasselGUARD-arm64.zip.sha256`. The in-app updater refuses a release without the matching `.sha256`.

A test build published as a **pre-release** stays hidden from the in-app updater.

## 5. After publishing

- Run `MasselGUARDcli check-update` once.
- Scoop bucket (`../MasselGUARD-scoop`): check that its automatic update set the version and both hashes, or run `checkver -u`.
- Push `../MasselGUARD-themes` when themes changed.
- Close the issues the release fixes, with a link to it.
- Update `HANDOVER.md`: the current version and the open tests.

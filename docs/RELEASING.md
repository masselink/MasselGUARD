# Releasing MasselGUARD

The one checklist for a release (sections 1-5), then where the project stands and what is still open: [current state](#6-current-state-2026-12-30), [open tests](#7-still-to-test) and [open work and ideas](#8-open-work). How the code works: [`CLAUDE.md`](../CLAUDE.md) and [`Reference.md`](Reference.md).

## 1. Version numbers

From 5 on a release is a single number (5, 6, 7...). `N` below is that number.

- `UpdateChecker.cs`: `CurrentVersion` = `N` **and** a line for `N` in `_codenames`.
- `BUILD.bat`: `VERSION` = `N` **and** `CODENAME`. The build adds `.0` for the assembly version and a build stamp.
- `MasselGUARD.csproj` and `MasselGUARDcli/MasselGUARDcli.csproj`: `Version` and `InformationalVersion` = `N`, `AssemblyVersion` and `FileVersion` = `N.0.0.0`.
- The version line in `CLAUDE.md`, `docs/MANUAL.md`, `docs/CLIManual.md` and `docs/Reference.md`.

The version in the code and the release tag must be the same version, or the app keeps offering the same update. `UpdateChecker.ParseVersion` reads `7`, `7.0` and `7.0.0` as the same.

## 2. Texts

- `docs/WHATSNEW.md`: a new `## vN - <Codename>` entry on top. **Keep this file name and folder**: the app downloads it from the `main` branch for Settings > About > What's New, and older versions do so too. When the file gets long, remove the oldest entries: GitHub Releases keeps their notes.
- `docs/release-body-N.md`: the text for the GitHub release, and nothing else, so that the whole file can be pasted. Delete it once the release is published, because GitHub keeps the text.
- Bring `docs/MANUAL.md`, `docs/CLIManual.md` and the README up to date.

## 3. Checks

1. Both projects build with 0 errors.
2. `MasselGUARDcli selftest` has no failures, in a normal and in an administrator terminal ([what it covers](Reference.md#49-self-test)).
3. All 12 `lang/*.json` have the same keys.
4. The [open tests](#7-still-to-test), and for changes to the background service the [manual test plan](Reference.md#manual-test-plan).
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
- Delete `docs/release-body-N.md`.
- Update sections 6 and 7 below: the current version and the open tests.

## 6. Current state (2026-12-30)

- **7 - Dual-stack Dolphin** is the released version (tag `7.0`, 2026-12-30, [release page](https://github.com/masselink/MasselGUARD/releases/tag/7.0)). It has the fixes and features of issues #68-#87.
- **6 - Mending Meerkat** is the version before it (tag `6.0`, 2026-11-26). There is no work on a next version yet.
- **Passed on Windows for 7** (2026-12-29 and 30): the self-test with and without administrator rights, script approval (#70), the update test (#71), kill switch mode Always and the retry of a failed connect (#75), DNS-only rules (#76), a damaged `config.json` (#79), the public IP condition (#87), most of automation per tunnel group (#85), and no administrator prompt at start with the background service.
- **Tested using emulation, not on real hardware:** #77 (unplugged adapter), #82 (mobile broadband) and #86 (nearby Wi-Fi). The release notes say so. The owner has no Wi-Fi or mobile broadband hardware.

## 7. Still to test

### New in 7

7.0 was released with these still open. A failure here goes into the next version.

- **Re-check the server address (7), switching still untested:** seen working on arm64 without the background service (2026-12-08): the running tunnel can be read (`MasselGUARDcli info <name>` shows the peer), it stays up while being read, and a server that did not answer was noticed after about a minute, with the tunnel and kill switch left in place and the new lookup failing as documented. **Still to do:** make the address in use stop working with a name that has two addresses: the log must say `No reply from ... now trying ...` and traffic must come back. Also with the kill switch on (including whether a new name lookup works in a split tunnel), with the background service, and on x64.
- **Endpoint IP version (7):** **Prefer IPv6** and **IPv6 only** against a dual-stack server, globally and per tunnel, with and without the background service; **IPv6 only** without IPv6 must refuse with the message in the Normal log.
- **Kill switch tunnel traffic (7), real firewall:** with the tunnel up and the kill switch on, ping through it must keep answering, and an enabled `MasselGUARD_KS_Allow_WG_<name>` rule must exist (it was never created before 7).
- **Kill switch across processes (7), real firewall:** `connect` in the CLI then `disconnect`; start the app while a CLI-connected tunnel is up (the rules stay); disconnect it from the app; `disconnect-all` after a reboot. Check that the previous outbound policy comes back each time.
- **Kill switch reporting (7, issue #73):** a normal connect with the kill switch logs `[KillSwitch] Enabled`; with Windows Firewall stopped (`net stop mpssvc` is refused on most PCs, so test with a group policy that sets the outbound action, or a VM) the log must show `[KillSwitch] Not in place for ...` instead. With the background service, the same warning must appear in the app's own log.
- **Kill switch with a host name endpoint (7):** traffic passes; also drop and reconnect while outbound traffic is blocked, to confirm the name lookup still works then.
- **Automation per tunnel group (7, issue #85), partly checked.** On Windows the setting on and off, a group left to the user and schedules passed. Still open: rename Work in Settings (the tunnels and the rule's scope must follow), two overlapping schedules of different groups (each tunnel, also one still being retried, must stop when its own window ends), and once with Keep automation running and the window closed (service log).
- **Nearby Wi-Fi (7, issue #86):** turn the setting on, add a rule with a *Nearby Wi-Fi* condition for a network in range, and check that Settings > Automation shows no problem, Test rule ticks it and `MasselGUARDcli network status` lists it as in range. Turn Windows Location off: the setting and the log must show the problem, and the rule must not match (lower rules or the default action decide). A `nearby:` entry in the trusted list must never make a network trusted, in range or not; a nearby rule that disconnects or uses "is not nearby" must show dimmed with the "can be faked" marker and never fire. Also with the Wi-Fi radio off, and on a cable with the office Wi-Fi in range (the real use case).
- **Mobile broadband (7, issue #82):** on a PC with a built-in LTE/5G modem (or a USB modem that shows as WWAN), the network must appear as *Mobile:* in the footer and in `network status` (kind `mobile`), untrusted-network rules and the default action must apply, and *Create a rule from this network* must suggest *Connection type is Mobile broadband*. A Windows VPN (PPP) connection must not show up as a network.
- **DNS restore on an unplugged adapter (7, issue #77):** apply a DNS profile on a dock or USB adapter, unplug it, close MasselGUARD, plug it back and start again: the original DNS must come back. A refused `netsh` change must be logged as a warning. Also untick IPv6 in an adapter's properties, apply a profile and disable it: no "could not" warning, and `dns_state.json` must be gone afterwards. Don't test this by disabling the network adapter inside the VirtualBox VM: Windows crashed there (bluescreen 0x133, probably the virtual network driver).
- **Gateway MAC (7, issue #74):** with a `mac:` trusted entry, move to another network with the same router IP: it must not count as trusted.

### From earlier versions
- **Issue #50 - WireGuard-native stats + last handshake** read from the UAPI management pipe (`TunnelDll.GetWireGuardStats`, NetworkInterface fallback). Built and wired in 4.0.0; confirm on a connected tunnel that the status-dot tooltip shows a "Last handshake" line (no line = it fell back, still shows bytes).
- **Split tunneling** (route/IP-based) exclude/include routing and its kill-switch interplay.
- **Background service (5):** the [manual test plan](Reference.md#manual-test-plan), including a second user, sign-out and sign-in, and automation with the window closed.
- **DNS server list (5):** check every entry of `masselink/MasselGUARD-dnslist` against the provider's own documentation. Mullvad, CleanBrowsing and the family/unfiltered variants are the least sure. Turn on branch protection there: a bad merge reaches users within a day.
- **Translations** of the texts added for the background service and the DNS bypass were never reviewed by a native speaker.

## 8. Open work

### Licensing
`THIRD-PARTY-NOTICES.md` was updated with upstream license information checked on 2026-11-26 (summary in [Reference, section 42](Reference.md#42-licensing--third-party-components)). `LICENSE` (MIT) and the About-page credits are in place. Still open:
- **Compiler runtime in `tunnel.dll`**: it is built with a C compiler (CGO, llvm-mingw). Not yet checked whether runtime code from it is included and needs its own notice.
- **`wireguard.dll` in the source repository**: the Prebuilt Binaries License allows redistribution without written consent only alongside software that uses the DLL solely through the `wireguard.h` API. The app's own calls fit this. Whether storing the DLL next to the source in Git is covered is a judgement call, not legal advice; ask WireGuard LLC if in doubt.

### Ideas, not started

The full designs written for these features are in the Git history: `git show 66849d2:docs/dev/AutomationShortcuts-Design.md` (also `SplitTunneling-Design.md`, `DnsAutomation-Design.md`, `NetworkIdentity-Design.md`, `ServiceBackend-Design.md`).

- **Pause automation for N minutes** (15 minutes, 1 hour, 4 hours): a pause that ends by itself, unlike manual mode. Rules and DNS automation stop acting, what is already connected stays, and at the end the current network is evaluated once. Tray submenu, footer item and a mark in the Automation panel. Runtime only, with an absolute UTC end. Every place that reads `cfg.ManualMode` as "automation off" must also check the pause, a preset that locks *automation* hides it, and the CLI cannot see it.
- **Create a rule from this network**, the remaining entry points: a button on the "no rule matched" toast and a tray item.
- **Background service:** fall back to direct mode when the service stops while the app runs (now it only warns after three missed heartbeats), a list of allowed users in Settings (now CLI only), and translated error texts from the service. On a portable copy the *Install service* button also installs MasselGUARD, which its name does not say.
- Time and weekday conditions in network rules, the Windows network profile name as a condition, a warning for a rule that can never win.
- Code-signing the releases, a browser extension for the DNS bypass, OpenVPN support (large, not planned).

### Parked: per-app split tunneling

Prototyped on WinDivert and reverted (2026-09-10/11). `SplitApps` and the per-app hooks of `ISplitTunnelBackend` are kept, unused, so the config format does not have to change. If revisited:

- WinDivert is dual **LGPLv3 / GPLv3**: take the **LGPLv3** path. Link an unmodified `WinDivert.dll` dynamically, ship its LICENSE and the LGPL/GPL texts, and keep the DLL replaceable by the user.
- Credit Basil (basil00) in About and in `THIRD-PARTY-NOTICES.md`.
- Some virus scanners flag `WinDivert.sys`, so plan for that.
- WinDivert 2.2.2 has no arm64 driver.

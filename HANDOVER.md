# MasselGUARD - Session Handover

**Project:** MasselGUARD - WireGuard + DNS automation manager for Windows (.NET 10; WinExe GUI `MasselGUARD.exe` + console `MasselGUARDcli.exe`).
**Current:** **7 - Dual-stack Dolphin** (endpoint IP version, kill switch with a host name endpoint, the fixes for the 6.0 source review, issues #68-#84, the Nearby Wi-Fi rule condition, #86, automation per tunnel group, #85, and the public IP rule condition, #87; explanation in [`docs/EndpointIpVersion.md`](docs/EndpointIpVersion.md), release text in [`docs/release-body-7.md`](docs/release-body-7.md)) is being prepared on `dev` and is not released yet. The version in code is `7`; the release tag will be `7.0`. **6 - Mending Meerkat** is released (tag `6.0`, 2026-11-26).
**Where to start:** [`docs/Handoff-next-version.md`](docs/Handoff-next-version.md) (state of 5.0, what is left before a release, rules and traps), [`docs/ServiceBackend-Design.md`](docs/ServiceBackend-Design.md), [`docs/ServiceBackend-Security.md`](docs/ServiceBackend-Security.md). Architecture: [`CLAUDE.md`](CLAUDE.md). User-facing history: [`docs/WHATSNEW.md`](docs/WHATSNEW.md).
> **Standing rules (carry every cycle):**
> 1. **`Models/*.cs` stay WPF-free** - shared with the CLI.
> 2. **The CLI lists shared `Services/*.cs` explicitly** in `MasselGUARDcli/MasselGUARDcli.csproj` (it globs Models, not Services) - a new shared Service must be added there.
> 3. **Lang files:** every user-facing string goes through `Lang.T`; new keys go into **all 12** `lang/*.json` with full parity and `{0}` placeholder integrity, validated with the app's own parser (`System.Text.Json`). The activity log, CLI, self-test output and the diagnostics "Copy all" report stay **English** (see the Localization bullet in `CLAUDE.md`).
> 4. **No em-dashes** anywhere in text (UI, lang files, docs, theme descriptions) - use a hyphen.
> 5. **Native DLLs** live in `wireguard-deps\<arch>\`; a release needs **both** `MasselGUARD-x64.zip` and `MasselGUARD-arm64.zip`.
> 6. The user runs `BUILD.bat` and tests the (elevated) app. The assistant keeps changes local and commits only when the user asks, to `dev` only.

---

## 1. Release checklist

The full checklist written for release 5 is in [`docs/Handoff-next-version.md`](docs/Handoff-next-version.md) section 2 and still applies. For 7: the live checks in section 3A below first, then close issues #68-#87 on GitHub with a pointer to the release. In short: run the manual test plan, bump the version everywhere (section 2 below), run a plain `BUILD.bat`, create the GitHub release **with both zips and both `.zip.sha256` files**, bump the Scoop bucket (`../MasselGUARD-scoop`: version + both SHA256 hashes) and push `../MasselGUARD-themes` when themes changed.

---
## 2. Version-bump checklist (every release)

From 5 on a release is a single number (5, 6, 7...). The release tag and the version in the code must be the same version number, or the app keeps offering the same update. Tag releases with a dot (`6.0`) so installed 4.x copies can read the tag. `UpdateChecker.ParseVersion` reads `5`, `5.0` and `5.0.0` as the same version. The FIRST tag is `5.0` (like the existing tags such as `4.6.0`, no `v`; `5.0` is read too) (installed 4.x copies need a tag with a dot to see it); keep the dot on later tags too (`6.0`).

- `UpdateChecker.cs` - `CurrentVersion` **and** `_codenames["5"]`.
- Both csproj files - `Version`, `AssemblyVersion` (`N.0.0.0`), `FileVersion`, `InformationalVersion`.
- `BUILD.bat` - `VERSION` **and** `CODENAME` (the build appends `.0` for the assembly version and `.<YYMMDDHHMM>` for the InformationalVersion).
- Doc headers: the "Current version" line in `CLAUDE.md`, this file, `docs/Handoff-next-version.md`.
- `docs/WHATSNEW.md` - new `## vN - <Codename>` entry on top; `docs/release-body-N.md` for the GitHub release text.
- GitHub release/tag (zips **and** `.zip.sha256` files) + Scoop manifest (user's manual steps).

---
## 3. Open items

### A. Needs a live-tunnel check
- **Security fixes #70 / #71 (7), not built or run yet** (written without a Windows build): run `MasselGUARDcli selftest` elevated and not (suites `ScriptApproval`, `UpdateChecker`). Direct mode: a tunnel with an embedded and a file script; connect before saving it in the editor (log: *Script not run: it was not approved*), save it, connect (runs; the folder in `MASSELGUARD_SCRIPT_DIR`), change the file, connect (refused again). Imported tunnel with scripts: refused; saving it in the editor shows each script and asks before approving it. Edit a tunnel whose script you did not touch after writing another script into `config.json` by hand: the save must ask (with the script shown), not approve silently; a script you changed in the editor is approved without asking. A `.bat` approved from a folder that also holds a `ping.bat`/`netsh.exe` must not run those (it starts in the protected copy folder). Service mode: scripts run without approval. Update: install an older build in Program Files and update elevated; check that `%ProgramData%\MasselGUARD\update\<random>` is used and removed, and nothing is written to `%TEMP%`.
- **Re-check the server address (7), switching still untested:** seen working on arm64 without the background service (2026-12-08): the running tunnel can be read (`MasselGUARDcli info <name>` shows the peer), it stays up while being read, and a server that did not answer was noticed after about a minute, with the tunnel and kill switch left in place and the new lookup failing as documented. **Still to do:** make the address in use stop working with a name that has two addresses: the log must say `No reply from ... now trying ...` and traffic must come back. Also with the kill switch on (including whether a new name lookup works in a split tunnel), with the background service, and on x64.
- **Endpoint IP version (7):** **Prefer IPv6** and **IPv6 only** against a dual-stack server, globally and per tunnel, with and without the background service; **IPv6 only** without IPv6 must refuse with the message in the Normal log.
- **Kill switch tunnel traffic (7), real firewall:** with the tunnel up and the kill switch on, ping through it must keep answering, and an enabled `MasselGUARD_KS_Allow_WG_<name>` rule must exist (it was never created before 7).
- **Kill switch across processes (7), real firewall:** `connect` in the CLI then `disconnect`; start the app while a CLI-connected tunnel is up (the rules stay); disconnect it from the app; `disconnect-all` after a reboot. Check that the previous outbound policy comes back each time.
- **Kill switch reporting (7, issue #73):** a normal connect with the kill switch logs `[KillSwitch] Enabled`; with Windows Firewall stopped (`net stop mpssvc` is refused on most PCs, so test with a group policy that sets the outbound action, or a VM) the log must show `[KillSwitch] Not in place for ...` instead. With the background service, the same warning must appear in the app's own log.
- **Kill switch mode Always blocks from startup (#75), real firewall:** set mode Always with a local tunnel: after start the log says `traffic outside a tunnel is blocked` and a `MasselGUARD_KS_Hold` rule exists; with no tunnel connected nothing gets out, but a tunnel with a host name endpoint still connects (the name lookup goes through Windows' own DNS client rule) and its first handshake is not delayed (`Allow_EP_` rule before the connect); a failed connect keeps the block; switching tunnels leaves no gap; Per tunnel, closing the app and `service stop` lift it and the previous outbound policy comes back. With Keep automation running the block stays after closing the window and after a reboot. Also check DHCP on a new network and a captive portal while blocked (expected: DHCP works through Windows' Core Networking rules, the portal does not).
- **Retry of a failed automatic connect (#75):** make a rule's tunnel fail (unreachable server name) and check the log shows `trying again in 5 s`, then 10, 20 ...; a manual connect/disconnect, Manual mode or another network ends it (`no longer retrying`); the same with the window closed and Keep automation running (service log).
- **Kill switch with a host name endpoint (7):** traffic passes; also drop and reconnect while outbound traffic is blocked, to confirm the name lookup still works then.
- **Issue #50 - WireGuard-native stats + last handshake** read from the UAPI management pipe (`TunnelDll.GetWireGuardStats`, NetworkInterface fallback). Built and wired in 4.0.0; confirm on a connected tunnel that the status-dot tooltip shows a "Last handshake" line (no line = it fell back, still shows bytes).
- **Split tunneling** (route/IP-based) exclude/include routing and its kill-switch interplay.
- **ARM64** build not yet smoke-tested on real ARM64 hardware (DLLs are PE-verified `0xAA64`).

- **Nearby Wi-Fi (7, issue #86), not run on Windows yet:** turn the setting on, add a rule with a *Nearby Wi-Fi* condition for a network in range, and check that Settings > Automation shows no problem, Test rule ticks it and `MasselGUARDcli network status` lists it as in range. Turn Windows Location off: the setting and the log must show the problem, and the rule must not match (lower rules or the default action decide). A `nearby:` entry in the trusted list must never make a network trusted, in range or not; a nearby rule that disconnects or uses "is not nearby" must show dimmed with the "can be faked" marker and never fire. Also with the Wi-Fi radio off, and on a cable with the office Wi-Fi in range (the real use case).
- **To check after the next build:** (1) with the background service installed, start the app twice: the second start must not show an administrator prompt and `%APPDATA%\MasselGUARD\startup.log` must get no new *the service refused this account* line; (2) with automation per group on, two overlapping schedules of different groups: each tunnel (also one still being retried) must stop when its own window ends.
- **Automation per tunnel group (7, issue #85), partly checked on Windows 2026-12-29** (setting on and off, a group left to the user, schedules; still open: rename, Settings and rule dialog, the service): make groups Work and Home with a tunnel each and a rule per group for the same network. With the setting off, the second rule's connect must stop the first tunnel (old behaviour). Turn it on: both tunnels must stay up. A rule without a tunnel set to *Home* must stop only the Home tunnel; the Automation panel shows the group next to Disconnect. Untick Work in Settings: automation must no longer connect or stop it (log, Enhanced level: `which the automation does not touch`). Rename Work in Settings: the tunnels and the rule's scope must follow. Repeat once with Keep automation running and the window closed (service log).
- **Public IP condition (7, issue #87), not run on Windows yet:** turn the setting on with your own lookup address (any https URL that answers with the address as plain text), add a rule *Public IP address is <your address>*. With no tunnel up, Settings must show *This network is seen as ...*, Test rule ticks it and `MasselGUARDcli network status` shows it. Join the network with a tunnel already up: the condition must be unknown and the rule must not match. A wrong URL, an http URL and a URL that answers HTML must show the problem in Settings and the log. The rule dialog must refuse *is not*. With kill switch mode Always and no tunnel, the lookup is blocked: unknown, no match. Check with a proxy or Wireshark that nothing goes out while the setting is off.
- **DNS-only rule (7, issue #76):** with a tunnel connected, a matching rule with only a DNS profile must change DNS and leave the tunnel up; the rules table shows `-` as the action.
- **Mobile broadband (7, issue #82):** on a PC with a built-in LTE/5G modem (or a USB modem that shows as WWAN), the network must appear as *Mobile:* in the footer and in `network status` (kind `mobile`), untrusted-network rules and the default action must apply, and *Create a rule from this network* must suggest *Connection type is Mobile broadband*. A Windows VPN (PPP) connection must not show up as a network.
- **DNS restore on an unplugged adapter (7, issue #77):** apply a DNS profile on a dock or USB adapter, unplug it, close MasselGUARD, plug it back and start again: the original DNS must come back. A refused `netsh` change must be logged as a warning. Also untick IPv6 in an adapter's properties, apply a profile and disable it: no "could not" warning, and `dns_state.json` must be gone afterwards.
- **Gateway MAC (7, issue #74):** with a `mac:` trusted entry, move to another network with the same router IP: it must not count as trusted.
- **Damaged config.json (7, issue #79), GUI not run yet:** put `{ broken` in `%APPDATA%\MasselGUARD\config.json` and start the app: a themed dialog must offer **Quit** / **Start with defaults** and name the `config.json.damaged-<time>` copy; Quit (and Esc) must leave config.json untouched, Start with defaults must write a fresh config.json. `MasselGUARDcli list` must stop with exit 1 and the same copy path. Built and selftested on Linux only (`ConfigService` suite).

### B. Licensing - open items
`THIRD-PARTY-NOTICES.md` was updated with upstream license information checked on 2026-11-26 (summary in `docs/Reference.md` section 42). `LICENSE` (MIT) and the About-page credits are in place. Still open:
- **Compiler runtime in `tunnel.dll`**: it is built with a C compiler (CGO, llvm-mingw). Not yet checked whether runtime code from it is included and needs its own notice.
- **`wireguard.dll` in the source repository**: the Prebuilt Binaries License allows redistribution without written consent only alongside software that uses the DLL solely through the `wireguard.h` API. The app's own calls fit this. Whether storing the DLL next to the source in Git is covered is a judgement call, not legal advice; ask WireGuard LLC if in doubt.

### C. Approved, not built
- **#85** (core only: per-group scope, off by default, no cross-group condition), planned after 7.
- **#87** (a separate option, off by default, with a URL the user enters).
These are not features yet; do not document them as such.

### D. Parked - per-app split tunneling
Prototyped on WinDivert and reverted (2026-09-10/11); the design and findings are in [`docs/SplitTunneling-Design.md`](docs/SplitTunneling-Design.md) §11. If revisited: WinDivert is dual **LGPLv3 / GPLv3** - take the **LGPLv3** path (dynamic-link an unmodified `WinDivert.dll`, ship its LICENSE + LGPL/GPL texts, keep the DLL user-replaceable), credit Basil (basil00) in About + `THIRD-PARTY-NOTICES.md`, plan an AV-allowlisting note, and note WinDivert 2.2.2 has no arm64 driver.

---

## 4. Prior releases (condensed)
- **6 - Mending Meerkat:** tunnel names with spaces, stopping only the right tunnel service, the service install folder fix, complete license files.
- **5 - Background Badger:** the Windows service back-end (no UAC at start, headless automation, timed DNS override and bypass without the window, per-user autostart, machine-encrypted tunnel store, verified updates), the Browse DNS servers picker with an online list (`MasselGUARD-dnslist`), configurable bypass shortcut and default length, Test rule window, clearer DNS leak protection, single-number versions.
- **4.6.0 - Wired Weasel:** wired-network rules (SSID, DNS suffix, gateway MAC, subnet, connection type, adapter), several conditions per rule, rule order = table order, create a rule from the current network, timed DNS bypass with Explorer menu and CLI, lighter on memory, resizable lists.
- **4.5.0 - Resolving Raven:** the UI/settings overhaul (General > Feature settings, split Settings tabs, themeable section icons, Time | Event activity log, drag-reorder, fully translated interface).
- **4.2.0 - Resolving Raven (beta):** DNS automation (per-network resolver, plain or DoH, tunnel-independent), DNS profiles panel + DNS in the charts, connect on start / start minimized, built-in tester, companion (WireGuard-for-Windows) mode removed.
- **4.0.0 - Forking Fox:** route/IP-based split tunneling, non-elevated `help`/`version`/`selftest`, licensing groundwork (MIT `LICENSE`, `THIRD-PARTY-NOTICES.md`), ARM64 `tunnel.dll`.
- **3.9.5 - Selective Serval:** 12 languages, cap usage rings + chart, kill-at-cap, directional trusted-network rules, tunnel export (`.mgconf`/QR).
- **3.9.0 - Adaptive Armadillo:** native x64 + ARM64 builds.
- **3.8.0 - Protective Pangolin:** never shipped standalone (folded into 3.9.0).
- **3.7.1 - Chromatic Chameleon:** last release before the 3.8/3.9 line; installs in the wild may still be on it, hence the legacy `MasselGUARD.zip` bridge.

# MasselGUARD 7 - Dual-stack Dolphin

Paste the text below the line as the description of the GitHub release. Title: **MasselGUARD 7 - Dual-stack Dolphin**, tag: **7.0** (no `v`; keep the dot, or installed 4.x copies cannot read the tag), created from `main`.

Tip: publish a test build as a **pre-release** to keep it hidden from the in-app updater.

Assets to upload (all four, from one plain `BUILD.bat`): `MasselGUARD-x64.zip`, `MasselGUARD-x64.zip.sha256`, `MasselGUARD-arm64.zip`, `MasselGUARD-arm64.zip.sha256`.

---

Choose whether a tunnel reaches its server over IPv4 or IPv6, and use the kill switch with a server given by host name.

## Highlights

**Endpoint IP version**
When a server's name has both an IPv4 and an IPv6 address, WireGuard for Windows always takes IPv4. You can now choose, globally (Settings > WireGuard) or per tunnel (under *Endpoint* in the tunnel editor; the default there is *Use global setting*):
- **WireGuard default (IPv4 first):** as before.
- **Prefer IPv6:** IPv6 when there is an address and a route to it, otherwise IPv4.
- **IPv6 only:** IPv6, or no connection. The log says why.
- **Let Windows decide:** the first address Windows returns.

If a tunnel connects but passes no traffic over IPv6, switch back to the default, or turn on the re-check below.

**Re-check the server address (off by default)**
When a tunnel with a host name endpoint stops answering, for example after moving to a network without IPv6, MasselGUARD can try another address of the server without disconnecting. Turn it on under Settings > WireGuard. It works while the app is running, also in the tray; see [the limits](docs/MANUAL.md#re-check-the-server-address).

**Kill switch**
- **Fixed: the kill switch also blocked the tunnel itself.** Traffic through the tunnel now passes.
- An endpoint given as a **host name** now gets its firewall rule. The name is looked up when you connect, and the tunnel uses the same address the rule allows.
- **`MasselGUARDcli connect` now turns the kill switch on** (it never did before), and `disconnect` turns it off.
- Starting MasselGUARD no longer lifts the kill switch of a tunnel that is still running.
- The log no longer says the kill switch is on when Windows Firewall did not take it (firewall unavailable, block not kept, or a group policy in control). It shows a warning instead, also when the background service is used.
- **Mode Always now really means always:** traffic outside a tunnel is blocked from startup, also while no tunnel is connected (before the first connect, after a failed connect, while switching, after a disconnect). Switch to *Per tunnel* to lift it.

**Security**
- **Scripts run as administrator only when you approved them** (#70): a script you type or change in the editor is approved when you save; a script changed outside the editor, or imported with a tunnel, is skipped until you approve it (saving the tunnel shows it and asks).
- **Updates are unpacked in a protected folder**, no longer in `%TEMP%` (#71).
- How to report a security problem privately: [SECURITY.md](SECURITY.md) (#69).

**Other fixes**
- **No administrator prompt at every start** when the background service is installed: the service refused users who were on its list.
- **Mobile broadband (LTE/5G) counts as a network**, so "untrusted network" rules and the default action apply on mobile data (#82). *Tested using emulation, not on real hardware.*
- **A trusted router MAC no longer carries over** to the next network with the same router address (#74).
- **DNS on an unplugged adapter is restored when it comes back** instead of being forgotten; failed DNS changes are logged as warnings, and an adapter without IPv6 is handled correctly (#77). *Tested using emulation, not on real hardware.*
- **Split tunneling applies to every peer** of a multi-peer config, not only the first (#83).
- **A damaged settings file is no longer replaced without asking** (#79): MasselGUARD keeps a copy and asks whether to quit or start with defaults; settings are written safely, so a crash cannot leave half a file.
- **Overnight schedules use the right day after midnight** (#81): a Monday to Friday 22:00-06:00 rule now runs on Saturday morning, not on Monday morning.
- **More WireGuard configs are accepted** (#80): comments at the end of a line and before `[Interface]`, and search domains in `DNS`. Keys of the wrong length and incomplete IPv4 addresses (`10.0.0`) are refused with a clear message.
- **A theme can no longer freeze the app** with a broken DNS badge path (#78).

**Automation**
- **Fixed: a DNS-only rule disconnected the tunnel.** A rule with a DNS profile and no tunnel now only changes DNS; the next matching rule, the trusted-network rules or the default action decide the tunnel.
- A failed automatic connect is tried again, with waits growing from 5 seconds up to 5 minutes, as long as you stay on that network.
- **Nearby Wi-Fi in rules** (#86, off by default, Settings > Automation): a rule can check that a Wi-Fi network is in range, for example the office Wi-Fi while you are on a cable at your desk. Needs Location on Windows 11; when the list cannot be read the rule does not match and the next rule or the default decides. Because anyone can broadcast a Wi-Fi name, a nearby condition is only used to connect a tunnel or set DNS, never to disconnect or to trust a network. *Tested using emulation, not on real hardware.*
- **Automation per tunnel group** (#85, off by default, Settings > Automation): connecting a tunnel stops only the other tunnels of its group, so tunnels of different groups can run side by side; a rule without a tunnel stops the group you choose; groups you untick are left to you.
- **Public IP address in rules** (#87, off by default, Settings > Automation): recognise a network by the address the internet sees, asked at an https address you enter, once per network and only while no tunnel is up. Unknown means no match, and "is not" cannot be used.

## Upgrading
- **Using pre/post scripts without the background service?** Open each tunnel that has scripts and save it once, or its scripts are skipped. A script that finds its own folder through `%~dp0` should use `%MASSELGUARD_SCRIPT_DIR%`.
- Download the zip for your PC (`x64` or `arm64`), or update from inside the app.
- If you use the **background service**, it must be updated together with the app. An older service ignores the new setting.
- **Check scripts that use `MasselGUARDcli connect`:** a tunnel with the kill switch now blocks other traffic until it is disconnected.
- **Kill switch mode Always:** you are offline until a tunnel connects, also on networks where your rules disconnect. If that is not what you want, use *Per tunnel* and turn the kill switch on for each tunnel.
- Existing tunnels keep the default. Tunnels with the kill switch on and a host name endpoint now have the name looked up before connecting.

Full explanation: [Endpoint IP version](docs/MANUAL.md#endpoint-ip-version-ipv4-or-ipv6). Full details: [WHATSNEW](docs/WHATSNEW.md) and the [manual](docs/MANUAL.md).

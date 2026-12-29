## v7 - Dual-stack Dolphin

You can now choose whether a tunnel reaches its server over **IPv4 or IPv6**, have a tunnel that stops answering try **another server address**, and use the **kill switch** with endpoints given as a host name. [Endpoint IP version explained](EndpointIpVersion.md).

### Re-check the server address
- **New setting, off by default** (Settings > WireGuard): when a tunnel with a host name endpoint sends data and nothing comes back, another address of the server is tried without disconnecting, for example after moving to a network without IPv6.
- Works while MasselGUARD is running, also in the tray. A full tunnel can only try the addresses known when it connected. [Details and limits](EndpointIpVersion.md#re-check-the-server-address).
- `MasselGUARDcli info` shows the address, last handshake and byte counts of a running tunnel.

### Endpoint IP version
- **A new setting** for server names that have both IPv4 and IPv6 addresses. Set it globally (Settings > WireGuard); each tunnel follows it (**Use global setting**) or has its own choice under *Endpoint* in the tunnel editor:
  - **WireGuard default (IPv4 first)** - as before, and the global default.
  - **Prefer IPv6** - IPv6 when there is an address and a route to it, otherwise IPv4, with a warning in the log.
  - **IPv6 only** - IPv6, or no connection, with a log message saying the setting prevents it.
  - **Let Windows decide** - the first address Windows returns.
- Works with and without the background service, and when automation runs while the window is closed.
- Travels with tunnel export and import, and `MasselGUARDcli info` shows it.

### Kill switch
- **Traffic through the tunnel works with the kill switch on** - the rule that allows the tunnel adapter was refused by Windows without any message, so a kill switch blocked everything, the tunnel included. If adding a rule fails now, the log says so.
- **Host name endpoints** - the kill switch now allows the server's address when the endpoint is a host name. Before, only an IP address endpoint got a usable firewall rule.
- With several peers, each server address is allowed.
- **The command line uses it too** - `MasselGUARDcli connect` (also `--all` and `rawconnect`) now turns the kill switch on when the tunnel or the global mode asks for it. Before, it never did. **Check your scripts**: such a tunnel now blocks other traffic until you disconnect it.
- **It can be removed from anywhere** - the app, the service and the command line can each turn off a kill switch another one turned on. `disconnect` and `disconnect-all` also clear one that outlived its tunnel.
- **Starting MasselGUARD no longer lifts the kill switch of a tunnel that is still running.**
- **No more "Enabled" when it is not.** If Windows Firewall cannot be opened, does not keep the outbound block, or is controlled by a group policy, the log shows a warning saying the kill switch is not in place. With the background service, a kill switch the service could not turn on now shows in the app's log too.
- **Mode Always now blocks from startup** (#75): with the kill switch mode on **Always**, traffic outside a tunnel is blocked from the moment MasselGUARD starts, also while no tunnel is connected: before the first connect, after a connect that failed, while switching between tunnels and after a disconnect. Before, it only blocked once a connect had succeeded, so a failed connect left traffic open. Switch to **Per tunnel** (or close MasselGUARD) to lift it. With **Keep automation running** the background service keeps the block while the window is closed.

### Security
- **Scripts no longer run as administrator unless you approved them** ([#70](https://github.com/masselink/MasselGUARD/issues/70)). Without the background service MasselGUARD runs elevated, and a program running as you could add a script to `config.json` that then ran elevated. Now a script runs elevated only when its exact content was approved in the editor: a script you type or change there is approved when you save; a script that was already on the tunnel is shown and you are asked before it is approved (so a program cannot get its script approved just because you later rename the tunnel). **After updating, open each tunnel that has scripts, save it and approve its scripts**, or they are skipped (the log says so). Approved scripts start in their protected copy folder, not in the script's own folder. Scripts run from a protected copy: use `%MASSELGUARD_SCRIPT_DIR%` instead of `%~dp0` to find the script's own folder. Only `.bat`, `.cmd` and `.ps1` files are run, and a script is stopped after 5 minutes. The tunnel editor now says with which rights scripts run.
- **Updates no longer run from `%TEMP%`** ([#71](https://github.com/masselink/MasselGUARD/issues/71)): an elevated update unpacks and runs its batch in a new folder only administrators can change.
- The install folder is taken from the registry when elevated, not from `config.json`.
- A [security policy](../SECURITY.md) says how to report a vulnerability privately ([#69](https://github.com/masselink/MasselGUARD/issues/69)).

### Fixes
- **No administrator prompt at every start with the background service.** The service could not read its own list of allowed users while checking who was calling, so it refused everyone who was not running as administrator and the app fell back to asking for administrator rights. This was already so in version 6.
- **A damaged settings file is no longer replaced without asking** ([#79](https://github.com/masselink/MasselGUARD/issues/79)). When `config.json` cannot be read, MasselGUARD keeps a copy (`config.json.damaged-<date>`) and asks whether to quit or start with default settings; the command line stops with a message. Settings are now written to a temporary file first, so a crash or a full disk can no longer leave half a file, and `"Tunnels": null` no longer stops the app from starting.
- **Overnight schedules use the right day after midnight** ([#81](https://github.com/masselink/MasselGUARD/issues/81)). A Monday to Friday 22:00-06:00 rule now also runs on Saturday until 06:00 (Friday's night) and no longer on Monday until 06:00 (there was no Sunday night). The rule test explains which day a night belongs to.
- **More WireGuard configs are accepted** ([#80](https://github.com/masselink/MasselGUARD/issues/80)): comment lines before `[Interface]`, comments at the end of a line (`Address = 10.0.0.2/32 # home`), and search domains in `DNS` (`DNS = 10.0.0.1, corp.lan`). Keys that do not decode to 32 bytes are now refused with a clear message, and so are IPv4 addresses that are not written in full (`10.0.0`), which used to be read as `10.0.0.0`.
- **A theme can no longer freeze the app** ([#78](https://github.com/masselink/MasselGUARD/issues/78)). A DNS badge path with a number after `Z` (for example `M0 0 Z 1`) made the app hang at every start; such a path is now refused and the default badge is used.

### Networks, DNS and split tunneling
- **Mobile broadband counts as a network** - a built-in LTE/5G modem is now a third kind of network next to Wi-Fi and wired, so "untrusted network" rules and the default action apply on mobile data. A rule can match it with *Connection type is Mobile broadband*; *Create a rule from this network* suggests that condition. Windows' own VPN connections are still ignored. ([#82](https://github.com/masselink/MasselGUARD/issues/82))
- **A trusted router MAC no longer carries over to the next network** - the router's MAC was remembered for a minute by its IP address alone, so a new network with the same router address (often 192.168.1.1) could count as trusted. It is now remembered per adapter and network and forgotten on every network change. ([#74](https://github.com/masselink/MasselGUARD/issues/74))
- **DNS restore on a missing adapter** - when an unplugged dock or USB adapter cannot be restored, MasselGUARD now keeps its saved settings and restores them when the adapter comes back (or at the next start) instead of forgetting them. A DNS change that fails is logged as a warning, not as "applied", and a stuck `netsh` really stops after 5 seconds. An adapter with IPv6 switched off no longer counts as a failed change, and an IPv4-only change leaves the adapter's IPv6 DNS alone. ([#77](https://github.com/masselink/MasselGUARD/issues/77))
- **Split tunneling with several peers** - every `[Peer]` now gets the split, each from its own AllowedIPs. Before, only the first peer did, so excluded traffic could still go through the others. ([#83](https://github.com/masselink/MasselGUARD/issues/83))

### Automation
- **A DNS-only rule keeps the tunnel up** ([#76](https://github.com/masselink/MasselGUARD/issues/76)). A rule with a DNS profile and no tunnel now only changes DNS, as the rule dialog says. Before, it also disconnected the active tunnel and stopped the rules below it, the trusted-network rules and the default action from deciding the tunnel. The next matching rule now decides. A rule with neither a tunnel nor a DNS profile still disconnects.
- The rules table shows **-** in the Action column for such a rule, and the Advanced test says it is skipped for the tunnel.
- **A failed automatic connect is tried again** (#75): when a rule connects a tunnel and that fails (the server name cannot be looked up yet, a captive portal is in the way), MasselGUARD tries again after 5 s, 10 s, 20 s and so on, up to every 5 minutes, for as long as you stay on that network. A new automation decision, another network, Manual mode or connecting or disconnecting a tunnel yourself ends it. Before, it was not tried again until the network changed. The background service does the same while the window is closed.

### Nearby Wi-Fi in rules (issue #86)
- **New setting, off by default** (Settings > Automation): a rule condition **Nearby Wi-Fi** ("Wi-Fi network X is in range", connected or not) Typical use: on a cable at your desk, connect the office tunnel when the office Wi-Fi is in range, which a cable alone cannot show.
- The list of networks in range is read about once a minute, and only while a rule uses it. Only the names the rules ask about are kept.
- **Needs Location:** recent Windows 11 only gives apps the list of nearby networks when Location is on. The setting says so, and the log and the setting show it when the list cannot be read.
- **Unknown is no match:** when the list cannot be read (Location off, Wi-Fi radio off, no Wi-Fi adapter) the condition is unknown and the rule does not match; the next rule or the default action decides, so your protection still applies.
- **A Wi-Fi name can be faked:** anyone can name a hotspot after your network. So a nearby condition is only used in rules that connect a tunnel or set DNS, and only as "is nearby". A rule that disconnects or uses "is not nearby" is not used (shown dimmed), and `nearby:` entries in the trusted list are ignored: a fake hotspot can never switch the untrusted-network protection off.
- Shown in Test rule, the Advanced test (with a field for the networks in range) and `MasselGUARDcli network status`. Not used by headless automation (the service cannot read the list) or while no network is connected.

### Automation per tunnel group (issue #85)
- **New setting, off by default** (Settings > Automation): each tunnel group is its own scope. A rule, the default action or open-network protection that connects a tunnel stops only the other tunnels of that group, so tunnels of different groups can run at the same time.
- A rule without a tunnel stops the group you choose in the rule (all automated groups by default).
- Untick a group in Settings and automation never connects or stops its tunnels.
- Renaming a group takes its tunnels and rules along.

### Public IP address in rules (issue #87)
- **New setting, off by default** (Settings > Automation): a rule condition **Public IP address** and `publicip:` entries in the trusted list, for example to recognise the office by the fixed address of its line.
- MasselGUARD only asks the https address you enter, once per network and only while no tunnel is up. When it cannot ask, the condition is unknown and the rule does not match.
- "Public IP is not" cannot be used: anyone on the local network could block the lookup and switch the protection off that way.

### Command line
- `network status` shows the public IP when a rule uses it.
- `disconnect` and `disconnect-all` report an error (exit code 1) when a tunnel cannot be stopped.
- `connect` with config overrides now keeps the tunnel's split tunneling.

### Upgrading
- Update the **background service** together with the app. An older service ignores the new setting.

---

## v6 - Mending Meerkat

A maintenance release: tunnels with **spaces in their name** can connect, MasselGUARD takes more care about **which tunnel service it stops**, installing the **background service** is easier to get right, and the **third-party licenses** are complete and travel with the app.

### Tunnel names
- **Names with spaces work** - a tunnel such as `2 Block Full` failed with *Cannot start service*: WireGuard takes the tunnel name from the config file name, and refuses spaces. MasselGUARD now uses `2_Block_Full` for the config file, the Windows service, the network adapter and the kill switch, and keeps showing `2 Block Full` everywhere in the app.
- **Names are checked before they cause trouble** - a tunnel name can use the letters A-Z, digits, spaces and `_ = + . -`, up to 32 characters. It cannot start or end with a space or a dot, or be a reserved Windows name such as `CON`.
  - The tunnel editor proposes a valid name when yours is not.
  - Importing converts the name where needed. On the command line, an invalid `--name` is refused with a suggestion; a name taken from the file name is converted.
  - Two names that would share one service, such as `a b` and `a_b`, cannot both be added.
  - A tunnel you already have with other characters (for example `ü` or brackets) now gets a log message that says what is wrong and suggests a name.

### Connecting and disconnecting
- **Only the right service is stopped** - each tunnel service is labelled with the tunnel's own name. MasselGUARD checks that label before it stops or replaces a service, and does not show a tunnel as connected because another tunnel's service is running. When a disconnect is refused or fails, the kill switch stays on, the history entry stays open and the log says why.
- **A connected tunnel cannot be renamed** - the name is locked in the editor until you disconnect.
- **Renaming keeps what points at the tunnel** - the default tunnel, the open-network tunnel, the connect-on-start choice and your automation rules follow the new name. Connection history and data-usage totals stay under the old name.

### Installing the background service
- **A clearer message when the install folder is refused** - it now names the owner, or the account or group with write access, and shows how to fix it.
- **Moved program files are repaired** - a file that was moved into the install folder keeps its old owner and permissions. When you install as administrator and your own account is the only untrusted one on such a file, MasselGUARD resets it to the folder's permissions and checks it again. Any other account or group is still refused.

### Licenses
- **Complete third-party notices** - the license terms of `wireguard.dll` and `tunnel.dll`, and the libraries that were missing from the list.
- **The license files travel with the app** - release zips now include the Apache-2.0 text (`licenses\Apache-2.0.txt`), and the built-in installer copies it, `LICENSE.txt` and `THIRD-PARTY-NOTICES.md` into the install folder.

### For developers
- `tunnel.dll` and `wireguard.dll` for x64 and ARM64 are now part of the repository (`wireguard-deps\<arch>\`), so a fresh clone builds with tunnel support.
- `tunnelbuild.bat` works when you pass it arguments such as `arm64`, and the `tunnel.dll` build no longer depends on cmd searching the current folder.

---

## v5 - Background Badger

MasselGUARD can now do its privileged work in a **Windows service**, so the app starts without a UAC prompt and your network rules keep running when the window is closed. A new **Browse DNS servers** picker replaces the fixed "Add presets" with a searchable, online list of public DNS servers. Without the service everything works exactly as before (portable copies, Scoop and no-service installs keep elevating the app themselves).

**From this release on, versions are a single number**: 5, 6, 7... (the first release tag is `5.0`).

### Background service
- **One-click install** - **Settings > Startup > Background service > Install service** (also offered by the installer and the setup wizard; `MasselGUARDcli service install` does the same). Windows asks for administrator approval once. MasselGUARD then starts without UAC, and actions that really need administrator rights (installing, updating an installed copy) offer to restart it as administrator.
- **Automation keeps running when MasselGUARD is closed** (optional, off by default, Settings > Automation) - the service applies your network rules (connect or disconnect a tunnel, switch DNS) while no window is open, for example before you sign in. MasselGUARD sends its settings to the service whenever they change and the service hands control back when a window is open again; closing MasselGUARD then leaves your tunnels and kill switch in place. Not done by the service: history entries, notifications, data caps, schedule rules and your pre/post connect scripts.
- **A timed DNS override survives closing the window** - "use Google for 5 minutes" is kept by the service: it ends on time even if you close MasselGUARD, and reopening the window picks the countdown up again.
- **The Explorer right-click DNS bypass works without the window, and without a terminal** - the right-click entries no longer open a console window, and with the service they switch DNS and hold it even when MasselGUARD is not running (`MasselGUARDcli dns bypass` does the same from a terminal).
- **Start with Windows without administrator rights** - with the service, "Start with Windows" is a per-user startup entry: no approval to switch it on or off, no UAC at logon. Installing the service moves an existing elevated startup task over.
- **Tunnel configs stay in the service** - a tunnel is connected by name from the service's own machine-encrypted store (`%ProgramData%\MasselGUARD\tunnels`, readable only by SYSTEM and administrators). The window sends a config only when it changed, and no plaintext temp file is written in your profile.
- **Safer by design** - the service refuses to start from a folder that standard users can write to (install MasselGUARD to Program Files), creates its data folders with a fixed owner and permissions, never changes DNS on anything but a connected network adapter, never touches a WireGuard tunnel service it did not create, does not lower a firewall policy it did not set, and keeps stored tunnels and the keep-running automation per user. `MasselGUARDcli service allow --user NAME | deny --user NAME | users` manage who may use the service.

### Browse DNS servers
- **A searchable list of public DNS servers** - a button in the DNS panel and in Settings > DNS. Search by name, provider or feature, filter by what a server blocks (malware, ads, trackers, adult content, social media, gambling, proxies), encrypted-only or "needs your input". Each server shows an explanation, what it blocks and logs (in your language), its addresses and links to its website and privacy policy.
- **Add and remove** - servers already in your list start ticked; tick new ones, untick ones you no longer want, and press **Apply (+N new, -M removed)**. A coloured bar on each row shows what will happen (grey stays, accent new, red removed); removing asks for confirmation first.
- **Servers that need a value from you** (NextDNS: your configuration id) are marked "Needs your input" and show an empty field labelled with its name (`CONFIG_ID`) when you select or tick them; the typed value replaces it in the server address, and a preview line shows the result. The entry can only be added once the field is valid.
- **Test speed** - sends a few DNS queries from your PC to the listed servers (optionally only the ticked ones, for any host name you choose, `masselink.net` by default) and shows each server's response time, with **Fastest first** sorting. Servers with an empty field are not tested.
- **Your own profiles are listed too** - profiles you made yourself appear at the top of the list, marked **custom** (they are not part of Add/Remove), and are included in the speed test.
- **The list lives on GitHub** ([masselink/MasselGUARD-dnslist](https://github.com/masselink/MasselGUARD-dnslist), open to pull requests) and updates without a new app version: an index plus one file per provider, downloaded at most once a day, only the files that changed, all or nothing; invalid entries are skipped. The servers you add are also saved on your PC, so they stay visible and can be removed again when the list cannot be downloaded. Nothing is ever applied automatically. **Settings > Diagnostics > DNS server list** changes the repository. About 40 servers from 17 providers to start with (AdGuard, Applied Privacy, CIRA Canadian Shield, CleanBrowsing, Cloudflare, Control D, DNS.SB, DNS4EU, FFMUC, Google, LibreDNS, Mullvad, NextDNS, OpenDNS, Quad9, UncensoredDNS, Wikimedia).

### DNS bypass
- **Configurable shortcut, new default Ctrl+Alt+D** - the quick DNS bypass shortcut is no longer fixed to **Ctrl+Shift+B**; pressing it again while the bypass runs stops it. Set it in **Settings > DNS > Bypass shortcut** (click the box and press the keys; **Clear** removes it).
- **Work in every app** (optional) - register the shortcut system-wide, so it also works in other programs and while MasselGUARD is hidden in the tray.
- **Default bypass length** - **Settings > DNS > Default bypass length** (5 to 3600 seconds, 60 by default) sets how long the quick bypass stays on when you give no length: the shortcut, the tray and footer item, Shift+Enter on a profile, the right-click menu and the command line without a number.
- **A tray message when the bypass starts, stops or ends**, following the *pop-up on switch* setting. Every DNS change already flushes the Windows DNS cache, so names that were blocked a moment ago resolve again at once.

### Automation and settings
- **Test rule** opens a window with the verdict and a line-by-line explanation (each condition with what the current network has, day and time for schedules, what the rule would do, notes such as "the rule is disabled"); the log gets the same result.
- **Three log levels** - Settings > Activity log > Log level now offers Normal, Enhanced and Debug. Enhanced records what happens on tunnels, networks and automation (rule matches, setting changes, a copy of every notification); Debug adds the technical details and writes a start-up block (version, system, account, how MasselGUARD runs) that is useful in a bug report.
- **Hit counter for DNS profiles** - a **Hits** column in the DNS panel counts how many times a profile was put in use (by hand, by a rule or by a timed override), like the counter of a rule. When you edit a profile, **Times triggered** with **(Re)set counter** (same as a rule) is shown in the editor.
- **Test speed in the DNS profile editor** - a **Test speed** button times the profile as typed (saved or not) and shows the result in a small window.
- **Add current network** (was "From network") on the Automation panel creates a rule from the network you are on.
- **DNS leak protection is clearer** - each of the two Windows policies has a status ("Protected" / "Not protected - Windows default") and one button (**Turn on protection** / **Restore Windows default**), and the section says it applies to the whole PC and needs administrator rights.
- **The release number** is shown next to the name in the title bar, in Settings > About and in the setup wizard.

### Fixes
- **Open Wi-Fi networks are recognised again** - the check that tells a network has no password read the wrong field, so every network looked secured. Open-network protection, the open-network DNS profile and the history warnings now work.
- **No repeated "disconnect" pop-ups** - a rule no longer re-runs, counts a hit or shows its message again when only details of the same network change (a renewed address, the router's MAC resolving late) or when the PC wakes from sleep and joins the same network.
- **The background service stays out of the way while a window is open** - it no longer connects your default tunnel next to the window's own automation.
- **Advanced test** has a **Copy all** button, and the main window's Automation and Activity log boxes start taller and all boxes grow together when you make the window larger.

### Themes
- **New theme: Copper & Gold** - warm burnished copper on deep brown with gold highlights (and a cream-and-bronze light variant), with its own logo, app and tray icons and a brushed-metal background, panels 75% see-through. Install it from **Settings > Appearance > Download themes**.

### Updates and installing
- **Verified updates** - every release now ships a `.sha256` file next to each zip; the in-app updater checks the download against it and refuses an update without one.
- **Updating and installing while things are in use** - the installer and the updater no longer stop with "The process cannot access the file ... because it is being used by another process" when the service, a connected tunnel or a running window holds the installed exe: the old file is renamed aside and removed later.

## v4.6.0 - Wired Weasel

Automation now understands **wired networks**, not just Wi-Fi. Rules can match a network by more than its name, several conditions can be combined, and you can see exactly why a rule did (or did not) fire. The app is also noticeably lighter on memory, and saving settings is much quicker.

**Highlights**
- Rules for **cable and Wi-Fi**, matching on SSID, DNS suffix, gateway MAC, subnet, connection type or the adapter itself
- **Several conditions per rule** (all must hold, any can be negated), with a visible **top-down rule order**
- **Create a rule from the network you are on** with one click, and **Test rule** / **Advanced test** to see which rule fires and why, without touching anything
- **Simple Wi-Fi mode** for people who only want the classic SSID rules
- **Timed DNS bypass** - use a profile such as Google DNS for 10 seconds up to 15 minutes, from the DNS list, the tray menu, a keyboard shortcut or the Windows right-click menu, then go back to automatic
- **Network-change notifications** and a **DNS servers** entry in the footer
- A lot **less memory**, faster saves, and list columns that remember their widths per layout

### Wired networks and Wi-Fi, side by side

- **Rules work on cable too** - an Ethernet connection now triggers rules, trusted-network checks and DNS profiles, the same as Wi-Fi. A PC that only has a cable no longer looks like "no network".
- **Match a network by more than its name** - a rule can match the **Wi-Fi name (SSID)**, the **DNS suffix** the network hands out (for example `corp.example.com`), the **gateway (router) MAC address**, or a **subnet**. DNS suffix, MAC and subnet also work on Wi-Fi, so one rule can cover an office whether you are on cable or radio. A subnet rule can list several subnets (an IPv4 and an IPv6 one), and any of them matches.
- **Fetch instead of typing** - every value has a **Fetch** button that opens a list to pick from: the networks you are connected to **right now**, and, depending on the condition, **other adapters on this PC that are not connected** (a docking-station card that is unplugged is still a valid target) or **recently connected** networks from your history (SSIDs, DNS suffixes, gateway MACs). The three device conditions accept a **comma-separated list** ("any of"), and **Shift+click** in the Fetch list adds a value to the list instead of replacing it. Each network is a group with its own header; for subnets, the bold **All subnets together** row fills in every subnet at once and single IPv4 / IPv6 subnets are listed below it.
- **Trusted networks accept more than SSIDs** - the list can hold `suffix:corp.example.com`, `mac:aa:bb:cc:00:11:22` and `subnet:10.20.0.0/16` entries next to plain Wi-Fi names, and has a Fetch button too.
- **Wi-Fi and cable at the same time** - when both are connected, one network is the **primary network** and it decides which tunnel is used. By default it follows Windows (whichever connection Windows actually uses); in **Settings > Automation > Network matching** you can prefer wired or prefer Wi-Fi. DNS rules are applied to every connected adapter, so nothing is left unprotected when Windows switches between them.
- **Simple Wi-Fi mode** (Settings > Automation, with its explanation next to the switch) - the classic behaviour for people who only use Wi-Fi names. Only Wi-Fi networks are considered, so a docked cable never takes over, and only rules that match a single Wi-Fi name (SSID) are used. Rules with other conditions stay in the list, dimmed and marked "not used in simple mode", but do not fire; the rule dialog offers only the SSID, and the primary-network setting is greyed out. Off by default.
- **Quiet and stable** - bursts of network events (plugging in a dock, a DHCP renewal) are combined into one check, and a change that does not affect your rules does nothing. A Wi-Fi that is connected but still waiting for an address is not treated as a disconnect. The gateway MAC is only looked up when you actually use a MAC rule.

### More than one condition

- **Combine conditions (AND)** - a rule can have several conditions that must all hold on the same network, for example "subnet is 10.20.0.0/16 **and** gateway MAC is aa:bb:..." Add them with **+ Add condition** in the rule dialog.
- **Exclude with "is not"** - each condition can be negated, for example "SSID is Guest **and** gateway MAC is not the hotel's router". A "not" on the gateway MAC is treated as not met until the MAC is known, so it never fires too early.
- **Connection type** - a fifth condition, "connection type is **Wi-Fi** or **Wired**", pick-from-a-list rather than typed. It answers "only over Wi-Fi" or "only over a cable": for example "gateway MAC is the home router **and** connection type is Wi-Fi", or "connection type is Wi-Fi **and** SSID is not Home" for any Wi-Fi except home. You do not need an "any" option: a condition you leave out is simply not checked.
- **Match the device itself** - three more conditions identify the network adapter, the Windows counterpart of Linux `eth0`: **adapter name** (`Ethernet 2`, `Wi-Fi`; exact match), **adapter description** (the hardware model, for example `Realtek USB GbE`; matches when the description contains your text, handy to tell a dock's network card from the built-in one) and **adapter MAC** (the card's own address, not the router's; the most stable way to name one specific card). These are specific to the PC they were created on. System diagnostics and `network status` show each adapter's description and MAC, and the Advanced test has fields for them.
- **Need OR?** Add another rule. Rules are checked top to bottom and the first match wins.
- Existing rules keep working exactly as before.

### Rule order you can see and change

- **First match wins, top-down** - when several network rules match, the first one in the Automation list wins. Drag rows to change the order. There is no hidden priority setting.
- **New `#` column** - the first column shows each rule's position, updates when you drag, and stays the same when you sort the list by another column. The lowest number wins.
- The decision log says which rule won, at which position, and lists any other rules that also matched.

### Create a rule from the network you are on

- **Footer and Add menu** - right-click the network name in the footer, or use the **Add current network** button next to **+ Add**: **Create rule from this network…** opens the rule dialog pre-filled with the condition that identifies that network best (SSID on Wi-Fi; on a cable the DNS suffix, else the gateway MAC, else the subnet) and a suggested name. You only pick the tunnel and/or DNS profile.
- **Already covered?** If a rule already matches that network the menu offers **Edit rule "X" (position N)…** instead, with **Create another rule anyway…** next to it. After saving, a note says when an earlier rule also matches and so wins.

### Test your rules

- **Test rule** (the old Test button, now enabled only when a rule is selected) checks whether the selected rule's requirements are met right now. The result also opens in a window (the log may be hidden): the verdict, a sentence why, each condition with a tick or cross and what the current network has, what the rule would do, and notes such as "rule is disabled" or "manual mode is on"; the activity log gets the same result.
- **Advanced test** - describe a network (Wi-Fi or wired, SSID, open or not, DNS suffix, gateway MAC, subnets), or fetch the current one, and see **which rule would be triggered and why**. The reasoning panel walks through the real order: automation switches, open-network protection, each network rule with every condition marked as holding or failing, trusted-network rules, and the default action, ending in the tunnel and DNS result. Nothing is connected or changed.

### Wired networks in the rest of the app

- **Activity timeline and history** follow the primary network, so wired connections appear as their own segments (named after the DNS suffix, or the adapter), with a plug icon and "Wired" in the hover tooltip. Wi-Fi and wired never overlap in the chart.
- **Footer** shows the primary network: the network name with a plug icon (🔌) on a cable, or the Wi-Fi name with the Wi-Fi icon (📶) on Wi-Fi. A wired network is named after its DNS suffix, or the adapter when it has none.
- **System diagnostics** has two new sections, **Network identity** (every connected network with its SSID, DNS suffix, gateway and gateway MAC, subnets and route metric, and which one is primary) and **Automation rules**, which marks each rule's requirement as met or not met right now.
- **Command line** - new `network status` shows the same picture (read-only, no administrator rights needed) plus what the rules would do, and `wifi-history` also answers to `network-history` and now has a Type column. Add `--json` for scripts.
- The **setup wizard** has a short card about wired and Wi-Fi matching.

### Main window

- **DNS servers in the footer** - a new `🌐` entry between the network and the default-tunnel items shows the DNS servers in use right now: the connected tunnel's own servers, otherwise those of the primary network's adapter (which already carries any DNS-automation override). It shows the first two, with `…` when there are more; hover for the full list and where it comes from. Hidden when no servers are known.
- **"Data usage" column header** - the usage bars or rings of every tunnel row now have a header, lined up with the bars.
- **The Rules column really hides** - turning off **Show Rules column** now removes the column in both the tunnel list and the DNS profile list (before, only the tunnel list lost its numbers, and the empty column left the Connect button partly cut off). The freed space goes to the other columns, and the Connect button is always fully visible.
- **Resize every list column** - in the tunnel list the Status / Data usage and Action columns can be dragged again (also with the Rules column hidden, when the usual drag handles had nothing to grab), and a new handle between **Status** and **Data usage** moves where the usage bars start. The DNS profile list got handles between Type, Rules and Action as well. Widths are remembered **separately for a narrow and a wide list**: a list that shares its row with another panel (WireGuard beside DNS, Automation beside the log) keeps one set of column widths, and the same list alone on its row keeps another, so resizing in one layout no longer upsets the other. They are stored as percentages, so the columns also scale with the window. Column widths saved by earlier versions are not carried over and start from the defaults.
- **Bars or rings moved** - the choice now sits in **Settings > WireGuard > Display**, with the other tunnel-list display options, instead of under Appearance.
- **Tunnel groups explain themselves** - the Tunnel groups section has a short description of what groups are, and every control (name box, colour, up, down, delete) has a tooltip.
- **Clearer toggle names** - the Automation panel, the DNS feature and DNS automation switches have reworded names and descriptions, so it is clear which one does what.
- **Tidier footer** - the status items now sit in the bottom-right corner, the Administrator label is gone, and a marked bypass profile shows as **DNS Bypass: <name>** (click it to use it).
- **Left-aligned column titles** - every column title, and the Hits, Rules and action-button cells under it, line up on the left.

### Use a DNS profile for a moment

- **Timed DNS override** - right-click a profile in the DNS list and choose **For 10 seconds / 1 minute / 5 minutes / 15 minutes**: the profile is used right away (like **Enable**, it overrides rules and a tunnel's DNS) and MasselGUARD goes back to automatic DNS by itself when the time is up. A countdown (`Google · 0:42`) shows in the footer; click it to stop at once. Also in the tray icon's right-click menu, and **Shift+Enter** on the selected profile repeats the last length. It is **optional**: **Settings > DNS > Timed DNS override** switches the menu items off.
- **Bypass profile** - mark one profile as the bypass profile (right-click > **Mark as bypass profile**, or **Settings > DNS > Bypass profile**), for example Google DNS to get past a DNS ad-block. It gets a `⏱` mark in the list and a **DNS Bypass: <name>** item in the footer, and one click on it, **Ctrl+Shift+B**, or the entry **Bypass: <name>** in the tray icon's right-click menu switches to it for the last chosen time; pressing it again stops. Browsers that use their own encrypted DNS (Secure DNS in Chrome and Edge, DoH in Firefox) ignore the Windows resolver, so turn that off for the bypass to work there.
- **Windows right-click menu** (optional, **Settings > DNS > Windows right-click menu**) - adds **DNS bypass (MasselGUARD)** to Windows Explorer's right-click menu on the desktop, a folder's empty space and folders: **For 10 seconds / 1 minute / 5 minutes / 15 minutes** and **Stop now**, without opening MasselGUARD. MasselGUARD has to be running. There is no UAC prompt: the menu runs the command-line tool, which hands the request to the running window. On Windows 11 the entry is under **Show more options**. The command-line tool has the same action: `MasselGUARDcli dns bypass [seconds|stop|toggle]` (no administrator rights needed, MasselGUARD has to be running).

### Lighter and faster

- **Saving settings is much quicker** - the theme used to be loaded twice on every save, and each load rebuilt the whole main window. It is now applied once, and only when the theme, light/dark mode or font actually changed.
- **The chart no longer redraws every second** - it is rebuilt only every few seconds, which saves processor time and memory churn. **Settings > History > Activity chart** has two settings: seconds between redraws **while nothing is connected** (5 to 60, default 10) and **while a tunnel is connected** (1 to 10, default 2). Values outside the limits are corrected, also when typed into `config.json` or imported from a preset. Resizing the window or changing the range or theme still redraws at once.
- **Free memory while in the tray** (Settings > Startup, on by default) - when the window is closed to the tray, MasselGUARD compacts its memory and returns the unused part to Windows, so Task Manager shows the real footprint. The first redraw after reopening can be a little slower.
- Background garbage collection and tiered PGO are switched off, which lowers the idle memory of this small desktop app.

### Fixes

- **Rules hidden in Simple Wi-Fi mode** - trusted-network and schedule rules were shown dimmed as "not used" in Simple Wi-Fi mode even though they still work. Only network rules with other conditions than a single SSID are dimmed now.
- **Cut-off buttons in the lists** - the Connect button (tunnel list), the Enable button (DNS profiles) and the last cell of the Automation table could be clipped by the list's scrollbar. The last column now takes the remaining width.
- **DNS profile list in narrow panels** - a column width saved from a wider window could push Type and Action out of view. Name now goes back to flexible when the other columns no longer fit beside it.
- **Rules column and drag handles** - hiding the Rules column left an empty column behind, and columns next to a hidden column could not be resized (see Main window above).
- **Theme change** - the refresh of the title-bar section icons, taskbar icon and window title now runs first and cannot be skipped by an error in a later step, so icons from the previous theme no longer stay when you switch to a theme without its own.
- **Slow settings save** - see Lighter and faster above.

### Also in this release

- **Notify on network changes** (Settings > Notifications) - a pop-up when the network you are on changes: the new network, whether it is open (with a warning colour), the DNS in use, whether a tunnel is up, and which automation, if any, applied. Choose **Off** (default), **Only when no rule matched** (the networks nothing else would have told you about) or **Always**. It follows the primary network, so dock plug-ins and lease renewals do not repeat it, and it never fires at startup.
- **Themed Fetch menu and dialogs** - the Fetch drop-downs and the validation messages in the rule dialog now follow the theme instead of using plain Windows boxes.
- **Managed presets** can lock the primary-network setting together with the other Automation settings.
- **Upgrading:** column widths saved by earlier versions are not carried over and start from the defaults once (the new layout stores them per layout, as percentages). Nothing else needs migrating; existing rules, profiles and settings keep working.
- Translated in all 12 languages (the activity-log lines and the Advanced test reasoning stay in English so they are easy to share for support).

## v4.5.0 - Resolving Raven

A big interface and settings overhaul: one place to turn features on or off, a consistent main-window layout, a pop-out activity log, and section icons you can theme.

![The "Resolving Raven" theme - MasselGUARD 4.5.0's signature look, with its own section icons](images/resolving-raven-dark-preview.png)

### Features live in one place

- **General > Feature settings** - every feature area (WireGuard, DNS, Automation, Activity log, History) is turned on or off from a single set of cards in General. Each card has an "Enable feature" toggle, a title-bar-button behaviour (show/hide the panel, or disable the feature outright), and a "show button" switch.
- Disabling a feature actually stops its work: turning off **Activity log** stops writing to the log; turning off **History** stops recording history (and, since charts need history, hides the charts with it).
- The per-feature Settings tabs (WireGuard, DNS, Automation, Activity log, History) are grouped under a **Feature settings** heading and dim when their feature is off.
- When every panel is hidden, the main window shows a friendly empty state instead of a blank screen.
- **WireGuard and DNS can both be turned off.** Previously one of the two always had to stay on; now you can run MasselGUARD with any combination of features.

### Settings, reorganised

- Application settings (General, Startup, Appearance, Notifications, Diagnostics, About) are now separate from per-feature settings.
- The old combined "Notifications & history" tab is split three ways: **Notifications** keeps the tray/toast options, a new **History** tab holds the capture toggles + chart range + connection list, and a new **Activity log** tab holds the log level, clear-on-start and max size.
- The old "Advanced" tab is gone; its contents moved to the fitting tabs. The **orphaned tunnel services** scan (leftover `WireGuardTunnel$` services after a crash) now lives in **Diagnostics**, with per-item and Remove All buttons.
- The "Show activity log" option under Appearance is gone; the log is controlled from Feature settings and its title-bar button like every other panel.
- Settings opens larger (wider and taller) so the pages fit without scrolling; the feature tabs in the sidebar show the same section icons as the main window. The tunnel editors are wider too.
- The log level "Debug" is now called **Enhanced**.

### Main window

- **WiFi rules are now "Automation"** throughout the app, with a small robot icon.
- The tunnels panel is titled **WireGuard**, with a total-tunnel counter after the name, then the category tabs.
- **Consistent panel layout** - WireGuard and DNS on top, Automation and Activity log below; whichever panels you show fill the space the same way every time, and a lone panel stretches to full width.
- **Compact rows** - the WireGuard and Automation lists always show at least four entries, and the DNS profiles and activity log beside them scroll instead of making the window taller.
- **Dim section icons** now sit before each panel header (shield, globe, robot, hamburger), matching the title-bar buttons.
- **Expand the activity log** into its own resizable window with the new Expand button; it stays live and shares Clear/Export with the main log.
- **Activity log in Time | Event columns** - wrapped and multi-line entries stay neatly under the Event column, whatever font the theme uses. Times are easier to read: a theme's timestamp colour that is too faint falls back to its normal muted text colour.
- **Clearer lists** - the first column is now "WireGuard tunnel" / "DNS profile name" and gets the most space, the DNS Server column is gone, and the action buttons are right-aligned. Saved column widths are reset once so the new layout applies.
- **Drag to reorder DNS profiles**, like tunnels and Automation rules. All three lists show a drop line and the item lands exactly where the line is.
- The chart mode label now reads **WireGuard timeline**.

### Usage bars and rings for every tunnel

- **Always shown** - every tunnel row now shows its usage for today, this week and this month (as bars or rings), not only tunnels with a cap.
- **Use history** - new per-period option in the tunnel editor (**Options > DATA USAGE**), on by default: the bar measures against the tunnel's **typical usage**, its average over the last 365 days (or over all of its history when that is shorter). This is informational only: no warnings and no *Kill at cap*. The MB box is greyed and shows that typical value.
- **Set a cap from history** - untick *Use history* and the box starts from the typical value, so a cap based on your real usage is one click. Existing caps keep working as before.
- **Clear tooltips** - hovering a bar or ring shows, per period, whether it compares against **your cap** or **history** (with the typical value and how many days it is based on).
- **Hide ring** is now **Hide usage**, since it applies to bars as well.

### Themeable section icons

The built-in shield / globe / robot / bar-chart / hamburger are the default icon set. A theme can now replace any of them with its own artwork (`IconTunnels`, `IconDns`, `IconAutomation`, `IconCharts`, `IconLog` in `theme.json`, path data on a 24x24 grid), applied to the title-bar toggle, the panel header and the Settings sidebar. Icons sit on a fixed 24x24 frame, so custom and built-in icons line up at the same size. The Theme Builder has a new **Section icons** editor with a live preview, and switching themes swaps the icons immediately. The new **Resolving Raven** theme in the Theme Browser shows them off.

### Also in this release

- **Title-bar section buttons** - quick show/hide toggles for WireGuard, DNS, Automation, Charts and the Activity log, next to the settings gear. Each can be set to hide only (the feature keeps running) or hide and disable, and every button can itself be hidden. Your layout is remembered.
- **DNS badge on the tray icon** - when a DNS profile is active, a small shield is drawn over the tray icon; themes control its colour, shape, size, position and transparency.
- **System diagnostics** (Settings > Diagnostics, or the tray) - a one-screen report of your network adapters, active tunnels, DNS in use, plus an optional "check public IP" button. Copy it all with one click.
- **Activity-log file** - optionally keep the log across restarts with a maximum size (older lines roll off), or keep clearing it on start. The Clear button clears the whole log.
- **Rebuilt setup wizard** - the first-run wizard now asks per feature (WireGuard, DNS, Automation, Activity log, History) with the same options you get in General, and everything it sets is also in Settings. The old WiFi step is now the **Automation** step with clearer wording, and the wizard window is larger.
- **Fully translated interface** - the remaining English text (main-window tooltips, chart hover text, the tunnel right-click menu, notifications, the tunnel editors, weekday buttons, the preset export list, the System diagnostics window and several prompts) is now translated in all 12 languages. The activity log and the diagnostics "Copy all" report stay in English so they are easy to share for support.
- **Redesigned About page** - a header card with the theme's logo, version + codename and update status, plus one-click **GitHub**, **Website**, **Report an issue** (opens a GitHub issue with your version details filled in) and **Copy version info** buttons.
- **Standard window behaviour** - double-click the main window's title bar to maximize / restore, drag a maximized window to restore it, and press **Esc** to close Settings and other dialogs (the same as their close / Cancel button). ([#56](https://github.com/masselink/MasselGUARD/issues/56))
- **One startup notification** - the Wi-Fi and DNS notifications raised together at startup (or on a network change) are combined into a single toast.
- **Sturdier history files** - connection and Wi-Fi history are written atomically with a cross-process lock, so two copies of the app can't corrupt them.
- **Text cleanup** - em dashes removed from the interface text in favour of plain punctuation.

### Fixes

- Fixed a crash (`IndexOutOfRangeException` in the layout engine) when switching to some themes.
- Disabling a manually enabled DNS profile now works with one click and hands DNS back to automation.
- Dragging an Automation rule could move a different rule with the same network name; it now always moves the rule you dragged.
- The window height now shrinks back when a chart is turned off, and no empty band is left above Automation / Activity log when the top panels are hidden.
- Section icons now update right after changing theme (previously they kept the old theme's icons until clicked).
- The DNS profile editor showed raw label keys for the IPv4/IPv6 server fields.
- Saving a theme in the Theme Builder no longer drops its custom section icons.
- A tunnel that is both the default-action tunnel and the connect-on-start tunnel no longer connects twice at startup (it logged "Connected" twice).
- No empty band above the history panel when the Automation panel is hidden.
- Right-clicking a tunnel showed only "Show QR code"; the menu to set it as the default-action, open-network or connect-on-start tunnel is back (QR code included).
- The setup wizard offered a kill switch "Off" option that doesn't exist (it behaved like Per tunnel); it now offers Per tunnel / Always, like Settings.
- The WireGuard / DNS feature switches (setup wizard and Settings) could snap back or be drawn in the wrong state, because one of them had to stay on. Both can now be off, and the wizard cards are simply called **WireGuard VPN** and **DNS automation** (no more "...only"). ([#55](https://github.com/masselink/MasselGUARD/issues/55))

## v4.2.0 - Resolving Raven

A big release built around **DNS** - choose which **DNS resolver** each network uses, completely independently of your tunnels - plus a **DNS profiles manager**, DNS in the activity charts, a built-in **diagnostics tester**, new **start-up behaviours**, and a move to a **leaner, WireGuard-only** app.

### DNS automation - rules, with or without a tunnel

MasselGUARD can now set your **DNS server based on the network you join** - even when no tunnel is active. "On any open Wi-Fi, use encrypted DNS." "On the office SSID, use the internal resolver." "Everywhere else, hand DNS back to the network."

- Turn it on under **Settings → DNS** (off by default - nothing changes until you enable it).
- Pick a **Default DNS** for unmatched networks and an **Open-network DNS** for public hotspots, and whether to set **IPv4, IPv6, or both**.
- Attach a resolver to a **specific Wi-Fi rule** (a DNS profile now has its own column in the Wi-Fi-rules list, separate from the tunnel).
- While a tunnel is connected its own DNS normally takes over; when it drops, your DNS rule comes back. Your original DNS is saved first and **restored when you exit** (and recovered automatically if the app was closed unexpectedly).

### Encrypted DNS (DoH) and one-click presets

Define named **DNS profiles** with IPv4/IPv6 servers. **Add presets** drops in the well-known public resolvers - Cloudflare, Google, Quad9, AdGuard, OpenDNS and a NextDNS template - or create your own.

Profiles can use **DNS-over-HTTPS (DoH)** for encrypted lookups (Windows 11). Well-known resolvers work out of the box; for a custom one, paste its DoH template URL. Tick **Require encryption** to *fail closed* - never fall back to plaintext.

### A DNS profiles panel, right on the main window

Next to your tunnels there's now a **DNS PROFILES** panel that matches the Tunnels and Wi-Fi-rules look - **sortable, drag-to-resize columns** (Name · Type · Server · Rules · Action). Each row has an **Enable / Disable** button and a clickable **Rules** count that jumps to the Wi-Fi rules using that profile.

- **Manually enable** a profile and it *sticks* and **overrides the tunnel's DNS** - handy for forcing a resolver on top of an active VPN.
- **Revert to default** puts the interface back to exactly what it was before (e.g. "obtain automatically"), handing DNS back to the tunnel when one is connected.

### DNS in the activity charts

The bottom info panel now has three independent, stackable layers you toggle from a **Charts:** switch - **Timeline**, **Data usage**, and a new **DNS** layer showing which DNS profile (or the actual resolver, e.g. `1.1.1.1`) was active over time, with colour **profile pills**. Hovering any chart also shows the DNS that was in use at that moment.

### Start-up behaviours: connect on start & start minimized

- **Connect on start** - pick one tunnel to **connect automatically when MasselGUARD starts**, from the **Behaviour** button or a tunnel's right-click menu. It shows a 🚀 badge behind the name (alongside ⚡ default-action and 🔓 open-network), and it connects *after* the initial Wi-Fi-rule evaluation so a rule or default action doesn't undo it.
- **Start minimized** (Settings → General) - launch straight to the tray with no window. Combine the two for a silent **connect-and-hide** start-up (no more scheduled-task workarounds).

### Built-in tester (Settings → Diagnostics)

Run **live readiness + connection tests** and read a detailed debug log, now on its own **Diagnostics** tab. The **WireGuard client** test connects an available tunnel, confirms the peer handshake, then disconnects; the **DNS** test spins up a throwaway profile, applies it to the active interface, reads the resolvers back, and restores your settings; the **command-line (CLI)** test launches the bundled `MasselGUARDcli`, checks its version, and runs its built-in self-test. Copy the log with one click.

### Now a lean, WireGuard-only app

MasselGUARD is now a self-contained **WireGuard client** - the older "companion" mode that drove WireGuard-for-Windows services has been **removed** end-to-end (app-mode selector, orphaned-service cleanup and all). Everything runs on MasselGUARD's own bundled WireGuard engine.

- **Import from WireGuard** - bring your existing configs in via a file picker that accepts one or more **`.conf` files or a WireGuard "export to zip"** archive; each is imported as a local tunnel.
- Any leftover companion tunnels from an older version are dropped on first run - just re-import the ones you still want.

### Also in this release

- **Data-usage chart view** - the info panel gained a per-tunnel **Data usage** chart (24h / 7d / 31d) alongside the timeline, with red limit-markers where a cap is reached.
- **`MasselGUARDcli dns status`** - shows your DNS-automation configuration and each interface's current resolvers. Read-only, no Administrator rights needed.
- **Smarter OneDrive warning.** The "running from a cloud-synced folder" advisory previously popped up on *every start* whenever the path merely contained the text "OneDrive". It now appears **only when the location is reliably detected** as cloud-synced - under a real OneDrive root, or a folder actually marked as a cloud placeholder / offline - and stays quiet when the status can't be determined.
- **Fix:** adding a DNS profile to a "→ disconnect" Wi-Fi rule no longer silently stopped it disconnecting - the tunnel action and the DNS profile are now independent (the action stayed "-" before).

---

## v4.0.0 - Forking Fox

The headline is **split tunneling** - decide, per tunnel, which traffic goes *through* the tunnel and which bypasses it.

![The "Forking Fox" theme - MasselGUARD 4.0.0's signature look](images/forking-fox-theme.png)

### Split tunneling (route / IP-based)

Every local tunnel's editor now has a **Split** tab with three modes:

- **Off** - route everything through the tunnel (the classic full tunnel; unchanged default).
- **Exclude these ranges** - a full tunnel *except* the destination IP ranges you list (e.g. keep your printer, LAN or a streaming service on the normal connection).
- **Only these ranges** - the opposite: only the listed ranges go through the tunnel, everything else uses your normal connection (a classic split VPN to specific subnets/services).

List the ranges one per line in **CIDR notation** (`192.168.1.0/24`) or as a single address (`10.0.0.5`); **IPv4 and IPv6** are both supported. Under the hood MasselGUARD computes the tunnel's effective routes for you (the standard WireGuard *AllowedIPs* math) - no manual route tables.

It plays correctly with the **kill switch**: in *Exclude* mode the excluded ranges are still allowed out over your normal connection instead of being blocked. Your split settings also **travel with an exported tunnel** (`.conf` / `.mgconf`) and show up in `MasselGUARDcli info`.

> **Coming later:** *per-app* split tunneling (choose by application rather than IP range) - planned for a later 4.x update.

### Also in this release

- **Cap-killed marker is now red.** When *Kill at cap* disconnects a tunnel, the 🛑 marker by its Connect button is properly coloured.
- **Usage indicator: bars or rings.** Each tunnel's data-cap usage now shows on its row as slim horizontal **bars** (day / week / month, colour-coded, with the exact breakdown on hover) - the new default. The bars now **stretch to use the available width** and **line up across every row** (connected and disconnected) so they read cleanly. Prefer the original compact **rings**? Switch it in **Settings → Appearance**.
- **Live traffic moved to the info panel.** The per-tunnel ↑/↓ figures that used to crowd each tunnel row are now a single **combined ↑/↓ total for all active tunnels**, shown (with a live status dot) in the Timeline / Data-usage panel header - hover it for the per-tunnel breakdown. The rows are cleaner and, in Timeline view, the ◀ ▶ session arrows sit just to the right of that total.
- **Heads-up when running from OneDrive.** If you launch MasselGUARD from a cloud-synced folder (OneDrive), it now warns you that **local tunnels can't start there** - the tunnel service runs as *LocalSystem*, which can't read files in your personal cloud folder (you'd otherwise get a cryptic "Element not found"). Move it to a normal local folder (e.g. `C:\MasselGUARD` or Program Files). Localised in all 12 languages; companion (WireGuard-for-Windows) tunnels are unaffected.
- **Sharper window buttons.** The minimize / maximize / close buttons in the title bar are now crisp vector icons at a uniform size.
- **New "Forking Fox" theme.** A signature theme for this release - a low-poly fox on warm ember tones (dark + light) - in the theme browser under **Settings → Appearance → Download themes…**.
- **Polish.** Wider tunnel dialogs (no more clipped *Kill at cap*), and the Theme Manager's theme list scrolls with the mouse wheel again.
- **Hide a usage ring per period.** Each period (daily / weekly / monthly) in the tunnel editor's DATA-USAGE section now has its own **Hide ring** checkbox, so you can show just the monthly ring, for example. The current-usage figures are also column-aligned now.
- **`MasselGUARDcli help` and `version` no longer need Administrator.** Informational commands run in any terminal; only commands that actually touch the tunnel driver require elevation.
- **Fixed: connecting a local tunnel from the CLI.** `MasselGUARDcli connect <name>` failed for local tunnels because the tunnel service was launched with the wrong host executable and exited immediately; it now starts correctly. Thanks to **Sven Grewe ([@qoreQyaS](https://github.com/qoreQyaS))** for the fix ([#47](https://github.com/masselink/MasselGUARD/pull/47)).

---

## v3.9.5 - Selective Serval

This cycle is about **rules, portability, and languages**.

### Trusted-network rules now work in both directions

A *Trusted networks* rule used to do one fixed thing: connect on untrusted networks, disconnect on trusted ones. Now each trusted rule picks a **direction**:

- **When NOT on a trusted network** → activate its tunnel (protect on public WiFi - typically a **full tunnel**).
- **When on a trusted network** → activate its tunnel (bring something up only on known networks - e.g. a **split tunnel** at home or work).

A rule now acts **only on its own side**; the other side falls through to your other rules and the **Default action** (so the Default always still applies where a rule doesn't). Want both behaviours? Add two trusted rules against the one shared trusted-SSID list - one for on-list, one for off-list. Leaving a rule's tunnel blank disconnects on its side instead of connecting.

---

### Data-usage warnings (daily / weekly / monthly)

The per-tunnel data cap is now a proper **DATA-USAGE WARNINGS** section (in the tunnel editor's *Options*) with **daily, weekly, and monthly** thresholds - set any of them in MB, `0` = off.

When a tunnel's usage for a period crosses its threshold you get a **one-time notification**: a log entry, a tray toast, and the tunnel's row is **highlighted** (a subtle amber tint, with the usage figure turning amber and a tooltip breaking down today / this week / this month). Each warning re-arms at the next period boundary.

By default these are **warnings only** - nothing is disconnected. If you want a hard stop, tick **Kill at cap** (see *Enforce a cap* below) and MasselGUARD disconnects the tunnel when the period's limit is reached. Usage is measured from the connection history you already record (calendar day / week / month, UTC).

**Enforce a cap (disconnect at the limit).** Each period now has a **Kill at cap** checkbox next to its threshold. With it on, the tunnel is **disconnected** the moment its usage crosses that cap - with a log line, a **sticky toast** offering **Ignore & reconnect**, and a **🛑 marker** next to its Connect button (until you next start it) - and it won't auto-reconnect while over budget. The tunnel editor's usage section also shows each period's **current usage** (e.g. `· 320 MB used`) next to its threshold. Trying to (re)connect over the limit asks first:
- **Manually** (window open) → a *"Connect anyway and ignore the limit?"* confirmation.
- **Automatically** (a WiFi rule) → an interactive toast with the usage details and **Connect / Cancel** buttons; if you don't answer it defaults to **Cancel** (respecting the limit).

Choosing *Connect anyway* ignores that cap until the period rolls over, so you're not nagged every second. Enforcement is per-period and opt-in - leave it off for warning-only behaviour.

**See it on a chart.** The bottom info panel now has a **Timeline ⇄ Data usage** switch. In *Data usage*, it draws a **line chart (with dots) of data per tunnel** over the selected range - the same **24h / 7d / 31d** toggle you already use, with hourly points for 24h and daily points for 7d / 31d. The window grows a little in this view so the tunnel list keeps its size. The range doubles as the cap period, so where a tunnel's usage reaches its **daily / weekly / monthly** cap a **red limit-marker ring** appears on that point of its line - and you can read the rest straight off the chart: the line **drops to zero** if the cap disconnected it, or **carries on** if the limit was overruled. Hovering a point breaks down that hour/day per tunnel. The legend is just the tunnel name and its colour; click an entry to show/hide that tunnel.

---

### Export a tunnel

Select a tunnel and use the new **Export** button in the toolbar (next to *Defaults*) to hand the config to another device or keep a backup. Three formats:

- **Plain file (`.conf`)** - a standard WireGuard config. Import it into any WireGuard client, phone or router.
- **Encrypted file (`.mgconf`)** - password-protected with **AES-256-GCM** (key derived from your passphrase). Unlike the at-rest storage format, it's **portable**: open it on any machine with the password. There's no recovery if the password is lost.
- **QR code** - scan straight into the WireGuard mobile app (this is the existing QR export, now reachable from the toolbar too).

**Include MasselGUARD settings** (file formats only) bundles the tunnel's extras - group, scripts, kill switch, auto-reconnect, data cap and notes - alongside the config. They ride along as **readable `# MasselGUARD-…` comment lines** that other WireGuard clients ignore, so the `.conf` stays universally importable, while MasselGUARD restores them on import. (Multi-line values like embedded scripts are base64-wrapped so the file stays valid.) QR codes are standard-only and can't carry the extras.

The tunnel editor's **Raw config** tab now shows those same `# MasselGUARD-…` lines below the config, and you can edit them there - Raw is a full editable view of both the WireGuard config and the MasselGUARD settings.

Importing understands all of it: `.mgconf` files prompt for the password, and any bundled settings are restored automatically. The CLI keeps pace - `MasselGUARDcli import file.mgconf --password <pw>`.

> The exported config contains the tunnel's **private key**. Keep plain and QR exports private; use the encrypted format to share safely. A managed policy that locks *Tunnels* now also disables Export.

---

### Twelve interface languages

MasselGUARD now ships in **twelve languages**. Six are new this release - **Italian, Portuguese (Brazil), Russian, Polish, Turkish, and Chinese (Simplified)** - joining English, Dutch, German, French, Spanish, and Japanese. Each gets its own flag in the picker (Settings → General → Interface language, and the setup wizard).

Alongside the new languages, this release clears a large **translation backlog**: hundreds of strings that had quietly stayed English in the European languages are now translated, and UI that was previously hardcoded is fully localized too - the tunnel **Connect / Disconnect** status and buttons, the entire **Theme Manager** (the theme editor and the community theme browser, plus the *Manage themes* / *Download themes* buttons), the *View preset* section, and the DNS/health tooltips. Switching language updates the whole window live.

**Escape hatch:** hold **Shift** while starting MasselGUARD to reset the interface language to the default (English) - handy if you land in a language you can't read. (The same Shift-at-startup reset already covers a bad font or theme, and there's a reminder of it under the language selector.)

---

### Polish

- **A crisper settings icon.** The main-window gear is now a sharp vector icon instead of a faint text glyph - it stays crisp at any scale and picks up the accent colour on hover like the rest of the toolbar chrome.
- **Usage rings on the tunnel row.** The status line dropped the live ↑↓ traffic figure (it added noise). In its place, a connected tunnel shows a compact set of **concentric usage rings** - **day** (innermost), **week** (middle), **month** (outermost). A ring appears automatically for each cap you've set (the old *Show in row* toggle is gone), fills **0 → 360°** as usage approaches the cap, turns **amber** near the limit and **red** once over it. Hover for the exact per-period breakdown, shown immediately.
- **Smoother tunnel import.** The import file picker now defaults to an **All supported configs** filter, so `.conf`, `.mgconf`, and `.conf.dpapi` files all show at once - no more switching the filter to see encrypted files. And if the imported name already exists, you're asked to **Overwrite**, **Save as new name**, or **Cancel** instead of silently creating a second tunnel with the same name.
- **No more duplicate WiFi rules list.** The rules list was showing in *two* places - the main window and Settings → WiFi. Settings now keeps only the automation settings (default action, open-network protection, trusted networks, manual mode, and the main-window rules panel/column toggles); manage the rules themselves on the main window.
- **Tidier tunnel editor.** The behaviour switches (Default action, Open network protection, Kill switch, Auto-reconnect) and the data-usage warnings moved out of the cramped footer into a dedicated **Options** area - a new tab for local tunnels, an *Options* section for companion tunnels. Scripts are no longer a separate tab either: they're now a **Scripts** section at the bottom of **Fields**, below Peer. Both footers are now just *Cancel / Save*.
- **Fully themed dialogs.** Checkboxes now match the theme (accent checkmark) instead of default Windows chrome - so the whole *Export tunnel* pop-over is themed, and its *Include MasselGUARD settings* box correctly greys out for QR exports (which can't carry settings).
- **Nicer on/off switches.** The toggle switches (tunnel settings, Settings, wizard) got a refresh: a crisp white thumb with a soft shadow that stays clear in the off state, a smooth slide, and a properly dimmed look when a switch is read-only (e.g. *Auto-reconnect - controlled globally*).
- **Themed controls everywhere.** The day-of-week toggles in the Schedule rule editor and the *Scan / Cancel* buttons on the QR-capture overlay now follow the active theme (selected days fill with the accent colour) instead of showing default Windows chrome.

---

## v3.9.0 - Adaptive Armadillo

The headline is **native ARM64 support**. MasselGUARD now ships as two native builds - **x64** and **ARM64** - so it runs at full speed on Windows-on-ARM devices (Snapdragon-based Copilot+ PCs, recent Surface models) instead of under x64 emulation. Alongside it: a fix for auto-generated rule names, and a fresh batch of community themes.

---

### Native ARM64 build

Windows on ARM can *emulate* x64 apps, but a VPN can't lean on that: the **wireguard-NT kernel driver is native and cannot be emulated**, so an emulated x64 build can't bring up local (standalone) tunnels on an ARM machine. The fix is a genuine ARM64 build.

- **Two downloads now** - `MasselGUARD-x64.zip` and `MasselGUARD-arm64.zip`. Grab the one that matches your PC: on a normal Intel/AMD machine that's **x64**; on a Snapdragon / Copilot+ / Windows-on-ARM device it's **arm64**.
- **Local tunnels run natively on ARM64** - the ARM64 build carries ARM64 `tunnel.dll` + `wireguard.dll` and drives the native kernel driver directly. (Companion tunnels - automating the WireGuard for Windows app - already worked under emulation and still do.)
- **Auto-update picks the right one** - the updater downloads the build matching your processor automatically; there's nothing to re-select at update time. Older single-arch releases still resolve to the x64 build.
- **One-click switch if you're on the wrong build** - run the x64 build on an ARM64 PC and MasselGUARD offers, right at startup, to **download the native ARM64 build from GitHub and switch to it automatically** (or "Later", or "Don't remind me"). No cryptic driver failure, no manual download. A wrong-architecture DLL is likewise caught up front rather than crashing the connect.
- **Your architecture is shown** in Settings → About and in the CLI `version` output (`arch: arm64`).

> **Which do I need?** If you're not sure, you're almost certainly on **x64**. ARM64 is only for Windows-on-ARM devices.

---

### Fixes

- **Auto-generated rule names** - creating a WiFi rule by typing the SSID *first* and then choosing a tunnel produced the name "SSID → disconnect" even though a tunnel was selected (an editable-dropdown timing quirk that read the tunnel box a beat too early). The name now reflects the tunnel you actually picked.

---

### Themes

Eight new themes are available in the **Community theme browser** (Settings → Appearance → **Download themes…**) - the first batch to ship **background images** and theme-matched fonts:

- **Aurora Borealis**, **Nebula**, **Ocean Depth**, **Alpine Fog** - atmospheric, calm backdrops
- **Synthwave Sunset** (retro Orbitron display font), **Circuit** (JetBrains Mono), **Carbon Fiber**, **Topographic** - textured, technical looks

Each ships tuned dark *and* light variants, with panel opacity set so text stays readable over the artwork.

---

## v3.8.0 - Protective Pangolin  ·  *(unreleased)*

> *Never shipped as a standalone release - these changes are folded into 3.9.0.*

This release is about **automation** and **managed deployment**. WiFi rules gain new trigger types and an on/off switch, tunnels show live health and data usage, a tunnel config can be handed to a phone as a QR code, and - the headline - a `.masselguard` **policy file** lets you ship a build with locked settings for a company, family, or kiosk.

---

### Automation - new rule types, and an on/off switch

- **Trusted-network auto-protect** - a new rule type that connects a chosen tunnel on *any* WiFi network that isn't in your **trusted list**, and disconnects on a trusted one. Manage the trusted SSIDs in **Settings → WiFi** (one per line, or **"Add current WiFi network"**). It's a smarter default action: "VPN everywhere except my home/office".
- **Scheduled rules** - a rule can now fire on a **day + time window** (e.g. Work 09:00–18:00, Mon–Fri) instead of a network. Overnight windows (22:00–06:00) are supported. Checked on a one-minute timer.
- **Enable / disable a rule** - select a rule and click **Disable** (or **Enable**) below the list. A disabled rule stays in place but is skipped - its row greys out with a `⊘` marker. The tidy way to switch a rule off without deleting it.
- The rules list now shows a **kind icon** in front of each rule - 📶 for a WiFi network, ⏰ for a schedule, 🛡 for trusted-network protection.
- **Fixed** - editing or deleting a trusted/schedule rule from the main-window WiFi panel didn't work (it matched rules by SSID, which those kinds don't have). The panel now operates on the exact rule, and can create every rule type.

---

### Managed preset - ship a locked configuration

A **`.masselguard`** file is a full snapshot of the app's settings that plays two roles depending on where it is:

- **Imported** (Setup wizard, or Advanced → Import) → all settings apply and stay **editable**.
- **Placed next to `MasselGUARD.exe`** → only the settings you marked as **Locked** are **forced and locked** - greyed out with a 🔒 and a *"managed by &lt;policy&gt;"* banner at the top of Settings. The forced values are re-applied on every save, so a hand-edited `config.json` can't override them. `MasselGUARDcli.exe` obeys the same file.

- **Create one** via **Advanced → Import / Export → "Export settings as preset…"**: enter a policy name and tick which settings to lock - grouped by section, with a section header that selects all its items, so you can lock a whole section *or* single settings (e.g. lock the tray notification but not its duration). Tunnel definitions are never included.
- If a locked policy sets a **theme that isn't installed**, the app downloads it from the shared-themes repo on first launch (falling back to system colours if that fails).
- The **managed install** offers to copy the `.masselguard` into the install folder so the installed copy stays locked.

> Soft lock - meant for managed distributions where users don't tamper with the build, not a security boundary against a hostile local user.

---

### Live tunnel health

Each active tunnel now shows a small **health dot** next to its status - green ● when the adapter is up and passing traffic, amber ● when up but idle, red ▲ if the adapter is down while the tunnel is marked active.

### Data usage & monthly caps

- Each tunnel shows this **month's data usage** (aggregated from the connection history you already record).
- Set an optional **monthly data cap (MB)** per tunnel in the tunnel dialog; crossing it raises a one-time warning (log + toast) that re-arms next month.

### QR export

Right-click a local tunnel → **"Show QR code"** to display a scannable QR of its configuration - scan it with the WireGuard mobile app to move the tunnel to a phone. Includes a Save-PNG option and a private-key warning.

---

### Fixes & smaller changes

- **Fixed** - the inline DNS-leak icon stayed visible even when DNS-leak *prevention* was enabled (which contains the leak). It's now hidden in that state, matching the toast/log warnings, which already stayed silent.
- **Config validation** - the "Skip config validation" toggle is back on **Settings → Tunnels**, off by default (validation active). Picking any View preset re-asserts validation on. The per-tunnel skip was removed - the bypass now lives in exactly one place.
- All new interface text is translated across **English, Dutch, German, French, Spanish, and Japanese**.

---

## v3.7.1 - Chromatic Chameleon

- **Settings → About** now surfaces theme updates too, not just app updates - "Check for update" also checks installed themes, and a click-through banner appears here (in addition to the existing Appearance-tab badge) pointing you at Community themes when one is available.
- **Fixed** - the Theme Manager's right-click menu (Apply / Duplicate / Export / Delete) could pop up shifted away from the theme it was opened for, overlapping the main window. It's now anchored directly under the clicked theme.
- **Fixed** - deleting a theme that ships its own font file (e.g. UniFi's bundled Lato) could fail with a "file in use" error, because selecting the theme to right-click it had already loaded that font live. The app now releases it first.
- **Fixed** - updating/reinstalling a theme from Community themes while it was the active theme could later crash with an unhandled `FileNotFoundException` from WPF's text renderer, for the same reason (a stale font reference to files that had just been overwritten). The app now reloads the theme fresh immediately after the update completes.
- **Fixed** - a theme's custom app icon (`appIcon`) showed correctly in the system tray and momentarily in flyouts, but the taskbar button kept showing the default icon after startup, and even after fixing that, could appear tiny or go blank. Root causes: (1) the taskbar button's icon is cached at registration and needs an explicit refresh; (2) a real multi-resolution `.ico` was being collapsed through a single-frame re-encode, so the taskbar's bigger icon slot got a stretched, undersized bitmap; (3) the native icon handles handed to Windows could be garbage-collected out from under it once nothing else referenced them. All three are fixed - the taskbar button now updates reliably with a correctly-sized icon.
- **Fixed** - Settings → About showed the "Running ahead of / Update available" pill beside the version title, truncating it for longer codenames. It now sits on its own row, right-aligned, between the build stamp and "Last checked" lines.
- Tray icon tooltip and the window's actual title (what Alt-Tab, the taskbar hover tooltip, and Task Manager read - separate from the custom in-window title bar) now both lead with the theme's app name consistently - "*&lt;app name&gt;* - WireGuard VPN Client" when idle, "*&lt;app name&gt;* - &lt;tunnel&gt; active" when connected - and stay in sync immediately on a theme switch instead of only updating on the next tunnel status change.
- **Install** (from a portable copy) now copies only what's actually needed to run - the two exes, `lang\`, and the tunnel DLLs - instead of everything found next to the portable exe. Debug symbols (`.pdb`), the first-run `install-dotnet.bat` helper, and legacy cruft like an old exe-relative `theme\` folder from before themes moved to `%APPDATA%` no longer get carried into new installs. Existing installs are left as-is - this only changes what a fresh install/update copies going forward.
- **Fixed** - the Theme Manager's right-click menu (Apply / Duplicate / Export / Delete) rendered with the plain default Windows look instead of the app's theme. Added a themed style for it (dark surface, themed border, hover highlight), and - since a code-created `ContextMenu` doesn't reliably pick up an implicit style automatically - assigned it explicitly too.
- **Fixed** - picking a different theme in Settings → Appearance while in Light or Dark mode could preview the *wrong* colour variant (resolved from the raw Windows dark/light setting instead of the mode you'd actually picked in Settings) until you toggled the mode pill or hit Save. The picker now respects the mode you chose, same as the Dark/Light preview buttons already did.
- **Fixed** - several labels across the Theme Manager (color-row names, "Light"/"Dark" headers, "Tray menu"/"Tray menu preview" section labels, the sidebar theme list, the ● LIVE indicator) and a couple on the main window (the hidden-tunnel-count badge) were colored once, when first built, and never updated again - so they could go unreadable after previewing a different theme, since the app replaces each color resource with a new object on every theme change rather than updating it in place. All now stay live.
- The Theme Manager footer gained a **Close** button next to Save, matching the title-bar ✕ (prompts to save if there are unsaved changes).

---

## v3.7.0 - Chromatic Chameleon

Theming is the headline of this release: the old Theme Builder is now a full **Theme Manager** with a community theme browser, every image asset (not just colours) is dark/light aware, and individual colours can carry their own transparency. Alongside it, the first-run wizard gained a "Choose your view" step so new users aren't dropped into a full-featured UI they didn't ask for.

---

### Theme Manager (formerly Theme Builder)

- **Renamed and reorganized.** The old scattered New / Duplicate / Export / Delete buttons moved to a right-click context menu on the theme list; the footer is now just Undo/Redo · Live indicator · Cancel · Save.
- **"+ Add theme" dialog** - one entry point for Create (from the current theme, from two images, or as a copy of any existing theme), Import from a `.zip`, and browsing Community themes.
- **Community themes** - a dedicated **"Download themes…"** shortcut in Settings → Appearance jumps straight to the browser (or reach it via Manage themes… → Community themes). Cards show name, author, description, tags, and a search box + tag-filter chips.
  - **Click a preview to zoom it** - enlarges to a full-size overlay; a magnifying-glass hint appears on hover. Closable via the ✕, the backdrop, or Escape. The Dark/Light preview toggle keeps working while zoomed, and the zoomed image stays in sync with it.
  - **Reinstall / overwrite** - previously-installed themes can now be redownloaded to pick up upstream changes, with a confirmation that local edits will be lost.
  - **Update detection** - the repo tags each theme with a version timestamp; an installed theme whose repo copy has since changed shows an **"Update"** button (instead of plain "Reinstall") the next time you open the browser. Installed themes are also checked automatically alongside the regular app-update check, surfacing a small badge in Settings → Appearance when one or more have updates waiting.
  - **Hold Shift** to fall back to plain Windows colours if a theme's preview (or the Manager's own live-edited state) becomes unreadable.
- **Unified theme storage** - all themes, downloaded or hand-made, now live together in one `%APPDATA%\MasselGUARD\themes\` folder. Older split `custom_themes\` / `shared-themes\` folders are merged in automatically on first launch.
- Closing the Theme Manager (or the community browser) now returns focus to **Settings → Appearance** instead of leaving you at the main window.

---

### Every image asset is now dark/light sensitive

Logo, app icon, background image, and both tray icons (connected/disconnected) each get **two independent pickers** - Light and Dark - instead of one shared image. A legacy theme with only a single shared image still works: it seeds both sides on load, and saving migrates it to the dual format automatically. `logoWidth`/`logoHeight`, background stretch, and background opacity stay shared, since those are layout numbers rather than images.

- **App icon now drives the taskbar/Alt-Tab icon**, not just the tray - previously only the tray icon updated when a theme changed; the taskbar button now follows it too, falling back to the compiled default icon when a theme doesn't set one.

---

### Per-colour transparency

Three colours that are meant to be translucent overlays - **List row hover**, **Tray menu hover**, and **Highlight** - get their own transparency sliders in a new **Transparency** section (split out from the old combined "Window" section, which now covers header + status-bar layout only). Dragging a slider rewrites that colour's alpha byte (`#AARRGGBB`) through the same live-preview pipeline as everything else, so it previews instantly and survives Undo/Redo.

---

### Typography - header font + a font size that actually reaches the app

- **New "Header font" field** in the Theme Manager's Typography section - a separate typeface for the title bar app name and section/column headers, independent of the body font. Leave it blank to keep using the body font (the default for every existing theme).
- **The Font size override now actually affects the whole app.** Previously it only reached the tunnel list and WiFi-rule rows; every button, column header, footer label, and dialog elsewhere in the app hardcoded its own literal size and ignored the setting. All of these now scale off the theme's font size (or the override, when one is set) through four consistent tiers - Tiny / Small / body / Header. Window-chrome glyphs (minimize/maximize/close, the settings gear, scroll chevrons) intentionally stay fixed-size, since they're icons rather than text.

---

### Setup wizard - "Choose your view"

A new step lets you pick how much of the interface you want on first run, instead of discovering the History/Tunnels/WiFi visibility toggles later:

| Preset | Shows |
|---|---|
| **Simple** | Tunnels + WiFi rules (panel and column). No timeline, no activity log. |
| **Manual** | Tunnels + activity log. No timeline, no WiFi rules - and turns off WiFi automation, since rules don't apply without it. |
| **Expert** | Everything. |
| **Custom** | Advances to its own dedicated step with the same four toggles shown individually and full-size, instead of a hard-to-notice panel you had to scroll to. |

- The **WiFi Automation** step is now skipped entirely (in both Next and Back) once WiFi rules are disabled - nothing left to configure there.
- The Custom-details step is likewise only reachable by explicitly picking "Custom" - every other preset skips straight past it.
- Every value stays freely editable afterward, either individually in Settings or by re-applying a preset from the same **Simple / Manual / Expert** buttons now available at the top of **Settings → General**.
- Step 1 (Language & Appearance) gained a full **theme picker** - every installed theme, including anything just downloaded - plus its own "Download more themes…" shortcut, so a theme you grab mid-wizard is immediately selectable.
- Fixed the wizard's footer buttons (Skip/Back/Next) rendering visibly different from the rest of the app - they were stretched to fill the footer bar with no vertical padding; now sized and centred like every other button.

---

### Settings - appearance quality-of-life

- **Dark/Light/Follow-system now applies immediately** in Settings → Appearance instead of waiting for Save. If you close the window with it still unsaved, a prompt asks whether to keep the change or discard it.
- The **timeline range** (24h / 7d / 31d) and the individual History-tab visibility toggles now persist immediately when changed, instead of only on the next full Save.
- The Theme Manager's global **Invert** checkbox moved next to the "Copy all → Dark/Light" buttons it modifies (was oddly placed next to the Dark/Light pill) and is now labelled **"Copy inverted colour."**

---

### Fixes

- **Double resize grip** - the main window showed two overlapping resize-grip glyphs in the corner; removed the redundant custom one (WPF already draws its own for this window style) and retired the now-dead "Resize grip" theme toggle.
- Timeline segment colours are derived from the active theme's Accent colour (golden-angle hue rotation), so any number of tunnels/SSIDs get distinct, theme-matching colours automatically, and they recolour live on theme switch.
- The WiFi-rules panel now reclaims its space immediately when hidden, instead of leaving an empty gap.

---

### Language

- **Japanese** added - six languages total (English, Dutch, German, French, Spanish, Japanese), including its own flag in the picker.

---

### Security

- Theme asset paths (background image, app icon, tray icons, logo) in `theme.json` are now constrained to the theme's own folder - a downloaded/untrusted theme can no longer point the app at files elsewhere on disk via a rooted path or `..` traversal.
- `FlushDns` now launches `ipconfig.exe` by its full `System32` path instead of a bare command name, closing off a PATH-hijack route for the elevated process.

---

## v3.6.0 - Dangerous Donkey

### Settings reorganized - 7 tabs

The settings window has been restructured around clear domains: *General → Tunnels → WiFi → Appearance → History → Advanced → About*.

| Tab | Now contains |
|---|---|
| **General** | Language, app mode, Start with Windows, confirm disconnect on exit |
| **Tunnels** *(was Tunnel Groups)* | Group management, auto-reconnect mode, kill switch mode, config validation, display options (tunnel count, empty groups, DNS indicator) |
| **WiFi** *(merges WiFi Rules + Default Action)* | SSID rules, disable-rules toggle, default action, open network protection, rules display options |
| **Appearance** | Theme, font, notifications, show activity log |
| **Advanced** | Maintenance only: import/export, log level, installation, WireGuard client, orphaned services |

The WiFi tab reads top-to-bottom in the same order the app evaluates a network change: rules first, then the default action when no rule matches, plus open network protection.

---

### Companion tunnels - WireGuard app awareness

Tunnels connected or disconnected outside MasselGUARD (WireGuard for Windows app, CLI) are now fully tracked:

- **Activity log** - external transitions are logged: `Connected: <name> via WireGuard app` / `Disconnected: <name> via WireGuard app`.
- **History & timeline** - externally started sessions appear in the connection history and activity timeline (source: *WireGuard app*); externally dropped sessions are closed properly instead of staying open forever.
- **Deactivating a tunnel in the WireGuard app is recognised as deliberate** - MasselGUARD logs it and skips auto-reconnect instead of fighting the WireGuard app over the tunnel. A genuine service crash still reconnects.

---

### Unified dual-variant theme system

The theme architecture has been completely redesigned. Instead of maintaining separate dark and light theme files, every theme is now a **single file** that contains both colour variants.

#### New theme format

```json
{
  "name": "My Theme",
  "fontFamily": "Segoe UI",
  "cornerRadius": 6,
  "dark": {
    "colorWindowBg": "#0E1117",
    "colorAccent":   "#58A6FF"
  },
  "light": {
    "colorWindowBg": "#F6F8FA",
    "colorAccent":   "#0969DA"
  }
}
```

- Root level holds **structural settings only** - font, corner radius, window chrome, status bar, background image, logo.
- `"dark"` and `"light"` sections hold the colour fields for each mode.
- Either section can be omitted. The app **auto-generates** the missing side at load time using HSL lightness inversion - nothing is written to disk.
- Any colour field omitted from a section falls back to the Windows system palette for that slot.

#### What this means for users

- Theme selection is now a **single picker** - choose one theme, the app applies the dark or light colours based on Settings → Appearance → System mode (Light / Dark / Auto).
- Custom themes survive a mode switch automatically.
- Built-in themes: **Grey** and **High Contrast** - plus **System (Windows colors)**, which uses the Windows accent palette and is the default.
- Custom themes live in `%APPDATA%\MasselGUARD\themes\` so they survive app updates.

#### Colour auto-generation

When only one variant is defined, the other is derived at load time:

| Neutral colours (saturation < 15 %) | Straight invert - `L → 1 − L` in HSL |
|---|---|
| Chromatic colours (accents, status, danger) | Invert L then clamp to 0.30 – 0.75 |
| Background fields | Invert L then clamp to 0.06 – 0.94 |

---

### Settings - Appearance tab redesigned

- **Single theme picker** replaces the separate dark/light ComboBoxes and the "Use custom theme" toggle.
- **System mode pill** (Light / Dark / Auto) stays, now controls which colour variant of the selected theme is shown.
- **System (Windows colors)** is included in the picker as a first-class option - no separate toggle needed.
- **▶ Dark / ▶ Light preview buttons** - try either colour variant of the selected theme for 10 seconds before saving.

---

### Tunnel connect - reliability improvements

#### Pre-flight config validation

Config files are now validated **before** the WireGuard service is created. Catches common mistakes that would cause a silent exit:

| Field | Check |
|---|---|
| `PrivateKey` / `PublicKey` / `PresharedKey` | 44-character base64 (32-byte key) |
| `Address` / `AllowedIPs` | Valid CIDRs; IPv6 group count with fix suggestion |
| `DNS` | Valid IP addresses |
| `MTU` | 576 – 9000 |
| `ListenPort` / `PersistentKeepalive` | 1 – 65535 |
| `Endpoint` | `host:port` format |
| Required fields | PrivateKey, Address, PublicKey, Endpoint |

Example fix suggestion: `fd00:dead:beef:4/64` → *"4 of 8 groups. Did you mean: `fd00:dead:beef::4/64`?"*

#### Skip-validation options

- **Per-tunnel** - "⚠ Skip config validation" toggle in the tunnel Edit and Add dialogs.
- **Global override** - Settings → Tunnels → Config validation section.

#### False-positive connect detection fixed

Previously, a failed tunnel start and a successful one both left the service in `Stopped` state, making them indistinguishable. After detecting `Stopped`, the app now waits 300 ms and probes the WireGuard management pipe (`\\.\pipe\WireGuard\<name>`) and the network adapter. If neither is found the failure is logged clearly with a pointer to the Windows Event Log.

#### Orphaned service cleanup

When a tunnel fails to start, the `WireGuardTunnel$<name>` SCM entry is now always cleaned up before throwing, preventing orphaned service entries.

#### Config source priority fixed

`stored.Path` (the `.conf.dpapi` file) is now checked before the legacy inline `stored.Config` blob. Prevents a stale inline blob from being used when a valid file exists alongside it. Priority order:

1. `stored.Path` → `.conf.dpapi` file (DPAPI decrypt)
2. `stored.Path` → plain `.conf` file
3. `stored.Config` → legacy inline DPAPI blob
4. `stored.Config` → raw plaintext (very old builds)

#### BOM handling

- Temp conf files are written without BOM (`UTF-8 NoBOM`).
- `StripBom()` helper is applied to all decrypted content before writing.
- Prevents tunnel.dll (Go) from failing to parse a config that starts with a UTF-8 BOM byte sequence.

#### Diagnostic conf log

After writing the temp conf, a debug line is logged:
```
[DBG] Conf written: 456 bytes, BOM=False, first line=[Interface]
```

---

### Auto-reconnect

- Tunnels that drop unexpectedly (sleep/wake, network blip, service crash) are automatically reconnected.
- **3 retry attempts** with increasing backoff: 5 s, 10 s, 15 s. Gives up cleanly after the third failure.
- Only fires on *unexpected* drops - intentional disconnects (user click, WiFi rule, CLI) and clean deactivations via the WireGuard app are never retried.
- **Global mode** in Settings → Tunnels:
  - **Off** - disabled globally.
  - **Per tunnel** - each tunnel has its own toggle in the Edit dialog.
  - **Always** - every tunnel reconnects regardless of the per-tunnel toggle (default).
- When mode is **Off**, the per-tunnel toggle is hidden in the Edit dialog.
- When mode is **Always**, the toggle shows as disabled with *(controlled globally)*.
- Activity log entries: dropped → reconnecting (attempt N/3) → reconnected ✓ or giving up.
- Each attempt waits for the connect to actually finish before reporting success or failure.

---

### Setup wizard expanded

The wizard now covers the most important behaviour settings, so a fresh install is fully configured in one pass:

- Auto-reconnect mode (Off / Per tunnel / Always)
- DNS leak indicator and tray notifications
- Start with Windows and confirm disconnect on exit
- History capture (connections / WiFi)
- The WiFi step **explains how rules work** - WiFi rules, default action, and open network protection, with a typical-use example - since rules themselves are created after the wizard, once tunnels exist
- A **summary page** at the end shows every chosen setting before finishing.

---

### Language picker - country flags

The language selector (Settings → General and the wizard) now shows a country flag next to each language name. Flags are 20×15 PNG files in `lang\flags\`, referenced by a `_flag` key in each language file - include one when adding your own language.

---

### What's New - rendered Markdown

The What's New panel on the About tab now renders the release notes as formatted Markdown (headings, tables, bold) instead of plain text. Notes are fetched live from GitHub; when offline, a fallback panel links to the project pages.

---

### Updated dependencies

- `tunnel.dll` rebuilt from wireguard-windows source (v1.1).
- `wireguard.dll` updated to wireguard-NT v1.1.
- DLL validation at connect time checks file size to distinguish wireguard-NT from the WireGuard-for-Windows stub.
- `install-dotnet.bat` helper included - checks for the .NET 10 Desktop Runtime and offers to install it when missing.

---

### Directory ACL hardening

- `%APPDATA%\MasselGUARD\` is now restricted to the current user only on first write.
- Removes the default Administrators read-access inherited from `%APPDATA%`.
- Applies retroactively to existing installations on the first Settings save after updating.
- Inheritable - `tunnels\` subfolder and all history/config files inside are covered automatically.

---

## v3.5.0 - Hypersonic Quokka

### Activity timeline

- A canvas panel above the footer showing tunnel and WiFi activity over the last 24 h, 7 d, or 31 d.
- **Tunnel bar** - one stacked bar for all tunnels; each session is a coloured segment per tunnel.
- **WiFi band** - one row per distinct SSID in the time window, coloured per SSID. Shown only when WiFi capture and Show WiFi are both on.
- Time axis with tick marks and timestamps.
- **Hover tooltip** - at any X position shows everything active at that time:
  - Tunnel: name, connected-since / range, duration, live KB/s when near now.
  - WiFi: SSID, time, duration, 🔒 secured / ⚠ open.
- **`< >` navigation** - step through tunnel sessions; tooltip pins to each midpoint and shows the active WiFi SSID.
- Panel auto-hides when both Show toggles are off.

### Settings - History

- New dedicated tab for controlling what is recorded and displayed.
- **Capture** (independent): Connections → `tunnel_history.json` · WiFi (SSID) → `wifi_history.json`
- **Show** (independent, disabled when capture is off): Tunnel connections · WiFi (SSID)
- Time range pill: Last 24 hours · Last 7 days · Last 31 days

### Tunnel config file storage

- Configs are now stored as individual DPAPI-encrypted `.conf.dpapi` files in `%APPDATA%\MasselGUARD\tunnels\`.
- `config.json` stores only the file path - no key material.
- Existing inline-encrypted entries are migrated automatically on first launch.

### CLI - new commands

- `connect --all` - connect all tunnels at once (optionally scoped with `--group <name>`).
- `info <name>` - type, group, uptime, last connected timestamp and trigger source.
- `log [n]` - last *n* activity log entries (default 20). Reads `tunnel_history.json` - no duplication.
- `check-update` - live check against GitHub; exit code 1 when update available.

### CLI - new flags

- `--group <name>` - scope `list` / `connect --all` / `disconnect-all` to one group.
- `--active` - filter `list` to connected tunnels only.
- `--logtype normal|extended` - log detail level.

---

## v3.3.0 - Camouflaged Koala

### Release codenames

- Each version now has a codename shown in the About page, CLI `version` output, and BUILD.bat banner.

### About page - version block

- Version label shows the full product name, version, and codename on one line with build stamp and author below.

### CLI improvements

- `version` output matches the About page format and includes author, website, and cached update status.
- Added `--list` alias for `list` and `--status` alias for `status`.
- `--json` output for `version` now includes an `update_status` field.

### Version and build number separated

- Version (Major.Minor.Patch) is now static in source - BUILD.bat no longer modifies `UpdateChecker.cs`.
- The time-based build stamp (YYMMDDHHMM) is injected at compile time via MSBuild's `InformationalVersion` property.
- In IDE / Debug builds without BUILD.bat the build line is hidden.

### Bug fixes

- DNS badge (🔒 DNS / ⚠ DNS) now disappears immediately when a tunnel is disconnected via CLI or any external trigger.

---

## v3.2.5

### Update available badge

- A ↑ button in Accent colour appears in the title bar whenever a newer version is available.
- Clicking it opens Settings → About directly.
- Badge appears immediately on startup if a newer version was already known; disappears once up to date.

### Bug fixes

- Update check frequency (On start / Daily / Weekly / Manual) is now correctly saved when pressing Save in Settings → About.

---

## v3.2.0

### Kill switch

- **Per-tunnel kill switch** - blocks all non-tunnel outbound traffic via Windows Firewall when a tunnel is active.
- **Global "Always" mode** - forced on for every tunnel; the per-tunnel toggle is hidden.
- Firewall rules use the `MasselGUARD_KS_` prefix and are removed cleanly on exit; stale rules from a crash are cleaned up at startup.
- Toggle in the tunnel edit dialog; global mode in Settings → Advanced.

### Activity log (Extended mode)

- A grey continuation line under each disconnect entry showing session duration and bandwidth (↑ sent / ↓ received).

### Settings - history table

- Completely rewritten with custom header bar and DataTemplate rows.
- Hover and selection use theme `ListHover` / `ListSelected` colours - no Aero highlight.
- Hover tooltip shows full connected-at timestamp, duration, and trigger.

### Settings - WiFi rules table

- Rules table matches the main window: five columns (Name | SSID | Action | Hits | Tunnel).

### Settings - Import / Export

- Export and import confirmation dialogs are fully themed.
- After a successful import a themed prompt offers to restart immediately.
- Version mismatch warnings show proper translated text in all five languages.

### About tab - What's New panel

- Release notes fetched live from GitHub and displayed inline in Settings → About.
- Offline fallback shows a styled panel with clickable links to GitHub and masselink.net.

### WiFi rule edit dialog

- Shows the rule's hit counter.
- **(Re)set counter** button - type a number to set, 0 to clear.
- Counter changes are recorded in the activity log: `Counter: 42 → 10`.

### Window close

- X button (or Alt+F4) hides to tray. **Shift+X** performs a clean exit.

---

## v3.1.0

### Auto-update

- One-click update: downloads `MasselGUARD.zip` from GitHub, extracts, overwrites, and relaunches.
- Progress shown inline: Downloading… / Extracting… / Applying…
- Shift+Check Now force-installs the latest release (for testing).
- Version comparison ignores the build timestamp so a local dev build is never mistaken for an older version.
- Update status badges: ↑ update available · 🚀 running ahead · ✓ up to date · - never checked

### Themed dialogs

- All update-related prompts use the app theme instead of the system MessageBox.

### About tab - What's New panel

- Release notes fetched live from GitHub; offline fallback with clickable links.

---

## v3.0.1

### Bug fixes

- Fixed two error dialogs appearing after applying an update (harmless WPF shutdown artifact).
- Theme preview cancel now correctly reverts to Windows system colours when no custom theme was active.

### Appearance

- System theme label in Settings renamed to "System theme".
- Preview / revert buttons have a fixed width so adjacent controls don't shift.
- Activity log collapse button (») enlarged for easier clicking.

### Startup

- Holding Shift at startup resets both the font override and the custom theme if either caused a problem.

---

## v3.0.0

### Custom appearance system

- Toggle between Windows 11 system colours and custom theme files, independently for dark and light mode.
- System mode pill: Auto / Light / Dark.
- Theme preview: applies for 10 seconds then auto-reverts. No accidental permanent changes.

### Font override

- Pick any installed font from a per-typeface preview dropdown.
- Font size slider (8–18 pt) with 10-second preview.

### Activity log toggle

- ☰ button in the tunnel header opens the log panel; » collapses it.
- Setting persisted across sessions.

### Confirm on close

- Optional confirmation dialog before disconnecting active tunnels on exit.

### Update check frequency

- On start / Daily / Weekly / Manual pill selector in Settings.

### Shift+startup emergency reset

- Holding Shift at launch resets font and/or theme overrides if either is causing a display problem.

---

## v2.9.0

### Architecture

- Full MVVM rewrite - Models / Services / ViewModels / Views.

### Tunnel list improvements

- Drag-to-reorder tunnels.
- Uptime counter in status column.
- ⚡ default action and 🔓 open network protection badges shown inline after the tunnel name.
- Rules column - click to highlight matching WiFi rules.

### WiFi Rules panel

- Added to the main window (left panel, optional).
- Columns: Name | SSID | Action | Hits | Tunnel.
- Hits counter persisted in config, accent colour when > 0.
- Rule Name field with auto-generation from SSID + tunnel.
- Drag-to-reorder rules.

### Defaults button

- Single toolbar button to set both the default action tunnel and open network protection tunnel.

### Custom WPF toast notifications

- Fully themed, slides in from bottom-right, auto-closes.
- Category label (WiFi Rule / Open Network / Default Action).
- Configurable duration (3 / 5 / 10 / 15 / 30 s).

### Double-fire prevention

- WiFi rules fire exactly once per network switch.

---

## v2.5.0

### Settings redesign

- Expanded from 3 tabs to 6: General / Appearance / Default Action / WiFi Rules / Advanced / About.
- Fully deferred save; Cancel reverts everything including live previews.

### Pre/post scripts

- Every tunnel can run a `.bat` or `.ps1` script at four hook points: before/after connect, before/after disconnect.

### Two new built-in themes

- High Contrast Dark and High Contrast Light - suited for low-vision users and high-brightness environments.
- Total built-in themes: six.

### Tray icon badge

- Green counter badge showing the number of active tunnels.

### Import / Export settings

- Export to `.masselguard` file; import with version mismatch warning. Unknown fields are safely ignored.

### Log levels simplified

- Normal (OK + Warn) and Extended (everything). No more log file written to disk.

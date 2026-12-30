# Endpoint IP version: IPv4 or IPv6 to your server

*New in MasselGUARD 7 - Dual-stack Dolphin.*

## In short

If your server's host name has both an IPv4 and an IPv6 address, you can choose which one a tunnel uses. The setting is called **Endpoint IP version**. There is one **global** setting, and each tunnel either follows it or has its own choice.

- **Global:** Settings > WireGuard > **Endpoint IP version**. It starts as *WireGuard default (IPv4 first)*.
- **Per tunnel:** under **Endpoint** on the **Fields** tab of the tunnel editor. It starts as *Use global setting*.

This is about the **outer** connection: how your encrypted packets travel to the server. It does not change what goes **through** the tunnel. A tunnel that connects over IPv4 can still carry IPv6 traffic, and the other way round; that is decided by the `Address` and `AllowedIPs` lines in the config.

## Why it exists

WireGuard for Windows always picks IPv4 when a name has both, and has no setting to change it. MasselGUARD uses the same WireGuard components, so it behaved the same way.

You might want IPv6 when, for example:

- your IPv4 connection is behind carrier-grade NAT and IPv6 is the more direct route;
- the server is easier to reach, or faster, over IPv6;
- you want to test the IPv6 side of your server.

## The choices

| Choice | Which address is used |
|---|---|
| **Use global setting** (tunnels only) | Whatever the global setting says. This is what new and existing tunnels use. |
| **WireGuard default (IPv4 first)** | IPv4 if the name has one, otherwise IPv6. This is how it worked before. |
| **Prefer IPv6** | IPv6 if the name has one **and** this PC has a route to it, otherwise IPv4. The log warns when it uses IPv4. |
| **IPv6 only** | IPv6 if the name has one and this PC has a route to it. Otherwise the tunnel **does not connect**, and the log says why. |
| **Let Windows decide** | The first address in the order Windows returns. Windows ranks addresses by its own rules, which take your network into account. |

The setting only matters for a **host name**, also with *IPv6 only*. If the endpoint is already an IP address (`203.0.113.5:51820` or `[2001:db8::5]:51820`), that address is used.

## How it works

1. When you connect, MasselGUARD looks up the host name.
2. It picks an address according to your choice.
3. It writes that address into the temporary copy of the config that WireGuard reads.

Your stored config keeps the host name, so exports and edits are unchanged. The name is looked up again on every connect, including an automatic reconnect. While the tunnel stays connected it is only looked up again with [Re-check the server address](#re-check-the-server-address) on.

With the default choice and no kill switch, MasselGUARD does not look up anything: WireGuard gets your config as it is.

If the lookup fails, the host name is left in place and WireGuard tries it itself, which means its own IPv4-first choice applies to that connection. With **IPv6 only**, the tunnel does not connect instead.

## When IPv6 only refuses

The activity log shows this at the **Normal** level:

> Not connecting: no usable IPv6 address for vpn.example.com. An IPv4 address is available, but the Endpoint IP version setting (IPv6 only) prevents connecting.

To connect anyway, choose **Prefer IPv6** or the default, for that tunnel or globally. `MasselGUARDcli connect` prints the same message and exits with `1`.

## With the kill switch

The kill switch blocks outbound traffic and then allows what the tunnel needs, including the packets to your server. A firewall rule can only name IP addresses, not host names.

So when the kill switch is on, MasselGUARD looks up the name **even with the default choice**, uses that address for the tunnel and allows exactly that address. With several peers, each peer's address is allowed. Only the address in use is allowed: with **Prefer IPv6**, the server's IPv4 address stays blocked.

Before version 7, a host name endpoint did not get a usable firewall rule.

If the name cannot be looked up while the kill switch is on, there is no address to allow. The log warns about this, and the tunnel will pass no traffic. Disconnect and connect again once name lookup works.

Good to know about the kill switch in general:

- It covers IPv4 and IPv6.
- It changes the firewall's default for outbound traffic. Outbound allow rules that already exist (built into Windows, or added by programs) still apply.
- It works the same with `MasselGUARDcli connect`; `disconnect` turns it off.

## Re-check the server address

A connected tunnel keeps sending to the address it started with. That address can stop working: you move from a network with IPv6 to one without it, or your server gets a new IP address (dynamic DNS). **Re-check the server address when a tunnel stops answering** handles this without disconnecting. It is **off** by default: Settings > WireGuard, in the same card as Endpoint IP version.

It applies to local tunnels whose endpoint is a **host name**.

**When it acts.** All of these must be true:

- the tunnel has been sending for at least 30 seconds and nothing came back;
- the last handshake is 150 seconds old or older, or it is from before a recent network change;
- the PC has a network.

An idle tunnel sends nothing, so it is left alone.

**What it does**, in this order:

1. It tries another address that the name had when you connected, following your Endpoint IP version choice and skipping addresses this PC has no route to.
2. When those are used up, it looks the name up again and tries what is new.
3. When nothing is left, it reconnects the tunnel, but only if auto-reconnect is on for it **and** the kill switch is off. Otherwise the log asks you to disconnect and connect again.

After that it waits five minutes before another round. With the kill switch on, the firewall rule is updated to the new address before the switch. The log shows, at the **Normal** level:

> vpn: No reply from vpn.example.com at 2001:db8::5; now trying 203.0.113.5.

**Limits**

- It works while MasselGUARD is running, also in the tray, for tunnels that the app connected after you turned the setting on. Not for `MasselGUARDcli connect`, automation by the background service after you have exited the app, tunnels that were already up when the app started, or companion tunnels.
- A **full tunnel** (`AllowedIPs = 0.0.0.0/0`) that has stopped answering also blocks the new name lookup, so only the addresses saved at connect time can be tried. A new dynamic DNS address then needs a reconnect.
- With the background service, the installed service must be the same version as the app.

`MasselGUARDcli info <name>` shows each peer's current address, last handshake and byte counts for a running tunnel (elevated).

## Check which address is used

Set the log level to **Enhanced** (Settings > Activity log), then connect.

- Without the background service: `Endpoint vpn.example.com -> 2001:db8::5`
- With the background service: `Endpoint address: 2001:db8::5`

With **Prefer IPv6** and no usable IPv6 address, the log also warns, at the Normal level: `No usable IPv6 address for vpn.example.com; using IPv4.`

With the kill switch on, you can look at the firewall rule in an elevated PowerShell:

```powershell
Get-NetFirewallRule -DisplayName 'MasselGUARD_KS_Allow_EP_*' | Get-NetFirewallAddressFilter
```

To see which addresses a name has:

```powershell
Resolve-DnsName vpn.example.com
```

## Troubleshooting

| What you see | Likely cause and what to do |
|---|---|
| Connected, but no traffic after choosing IPv6 | A route exists but the server cannot be reached over it: the server does not listen on IPv6, or a firewall in between drops it. Switch back to the default, or turn on **Re-check the server address**, which tries the other addresses. |
| Still IPv4 with **Prefer IPv6** | The name has no IPv6 (`AAAA`) record, or this PC has no IPv6 route. Check with `Resolve-DnsName`. |
| The setting seems to have no effect, or `invalid endpoint IP version`, with the background service | The installed service is older than the app. Update it, for example by installing the new version over the old one. |
| The setting is not shown | The tunnel is a companion tunnel. The WireGuard app resolves those itself. |

## Command line and files

- `MasselGUARDcli info <name>` shows `Endpoint IP:` when the tunnel has its own choice or the global one is not the default; with `--json`, `endpoint_ip` is the mode in use and `endpoint_ip_setting` the tunnel's choice.
- `MasselGUARDcli connect` follows the Endpoint IP version setting.
- `EndpointRefresh` in `config.json` is the re-check setting (`false` by default).
- A tunnel export with MasselGUARD settings carries a tunnel's own choice as `# MasselGUARD-EndpointIpVersion: ipv6` (or `default`, `ipv6only`, `windows`); *Use global setting* is not written. Other WireGuard clients ignore the line.
- In `config.json` it is `EndpointIpVersion`: globally `default`, `ipv6`, `ipv6only` or `windows`; per tunnel also `global`.

For the implementation, see [Reference, section 46](dev/Reference.md#46-endpoint-resolution).

# Endpoint IP version: IPv4 or IPv6 to your server

*New in MasselGUARD 7 - Dual-stack Dolphin.*

## In short

If your server's host name has both an IPv4 and an IPv6 address, you can now choose which one a tunnel uses. The setting is called **Endpoint IP version**, you find it under **Endpoint** on the **Fields** tab of the tunnel editor, and it is set per tunnel.

This is about the **outer** connection: how your encrypted packets travel to the server. It does not change what goes **through** the tunnel. A tunnel that connects over IPv4 can still carry IPv6 traffic, and the other way round; that is decided by the `Address` and `AllowedIPs` lines in the config.

## Why it exists

WireGuard for Windows always picks IPv4 when a name has both, and has no setting to change it. MasselGUARD uses the same WireGuard components, so it behaved the same way.

You might want IPv6 when, for example:

- your IPv4 connection is behind carrier-grade NAT and IPv6 is the more direct route;
- the server is easier to reach, or faster, over IPv6;
- you want to test the IPv6 side of your server.

## The three choices

| Choice | Which address is used |
|---|---|
| **WireGuard default (IPv4 first)** | IPv4 if the name has one, otherwise IPv6. This is how it worked before, and it is what existing tunnels use. |
| **Prefer IPv6** | IPv6 if the name has one **and** this PC has a route to it, otherwise the same as the default. |
| **Let Windows decide** | The first address in the order Windows returns. Windows ranks addresses by its own rules, which take your network into account. |

The setting only matters for a **host name**. If the endpoint is already an IP address (`203.0.113.5:51820` or `[2001:db8::5]:51820`), that address is used.

## How it works

1. When you connect, MasselGUARD looks up the host name.
2. It picks an address according to your choice.
3. It writes that address into the temporary copy of the config that WireGuard reads.

Your stored config keeps the host name, so exports and edits are unchanged. The name is looked up again on every connect, including an automatic reconnect. It is not looked up again while the tunnel stays connected.

With the default choice and no kill switch, MasselGUARD does not look up anything: WireGuard gets your config as it is.

If the lookup fails, the host name is left in place and WireGuard tries it itself, which means its own IPv4-first choice applies to that connection.

## With the kill switch

The kill switch blocks outbound traffic and then allows what the tunnel needs, including the packets to your server. A firewall rule can only name IP addresses, not host names.

So when the kill switch is on, MasselGUARD looks up the name **even with the default choice**, uses that address for the tunnel and allows exactly that address. With several peers, each peer's address is allowed. Only the address in use is allowed: with **Prefer IPv6**, the server's IPv4 address stays blocked.

Before version 7, a host name endpoint did not get a usable firewall rule.

If the name cannot be looked up while the kill switch is on, there is no address to allow. The log warns about this, and the tunnel will pass no traffic. Disconnect and connect again once name lookup works.

Good to know about the kill switch in general:

- It covers IPv4 and IPv6.
- It changes the firewall's default for outbound traffic. Outbound allow rules that already exist (built into Windows, or added by programs) still apply.
- It works the same with `MasselGUARDcli connect`; `disconnect` turns it off.

## Check which address is used

Set the log level to **Enhanced** (Settings > Activity log), then connect.

- Without the background service: `Endpoint vpn.example.com -> 2001:db8::5`
- With the background service: `Endpoint address: 2001:db8::5`

With **Prefer IPv6** and no usable IPv6 address, the log without the service also says `No reachable IPv6 address for vpn.example.com; using IPv4.`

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
| Connected, but no traffic after choosing IPv6 | A route exists but the server cannot be reached over it: the server does not listen on IPv6, or a firewall in between drops it. Switch back to the default. MasselGUARD does not fall back by itself. |
| Still IPv4 with **Prefer IPv6** | The name has no IPv6 (`AAAA`) record, or this PC has no IPv6 route. Check with `Resolve-DnsName`. |
| The setting seems to have no effect with the background service | The installed service is older than the app. Update it, for example by installing the new version over the old one. |
| The setting is not shown | The tunnel is a companion tunnel. The WireGuard app resolves those itself. |

## Command line and files

- `MasselGUARDcli info <name>` shows `Endpoint IP:` when the setting is not the default; with `--json` the field is `endpoint_ip`.
- `MasselGUARDcli connect` follows the setting.
- A tunnel export with MasselGUARD settings carries it as `# MasselGUARD-EndpointIpVersion: ipv6` (or `windows`). Other WireGuard clients ignore the line.
- In `config.json` it is `EndpointIpVersion`: `default`, `ipv6` or `windows`.

For the implementation, see [Reference, section 46](Reference.md#46-endpoint-resolution).

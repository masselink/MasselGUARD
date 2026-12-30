# Security policy

MasselGUARD runs with administrator rights, or as a LocalSystem service, and changes VPN, DNS and firewall settings. A security problem in it can matter, so please report one privately rather than in a public issue.

## Reporting a vulnerability

Use GitHub's private reporting: open the [**Security** tab](https://github.com/masselink/MasselGUARD/security) of this repository and click **Report a vulnerability** ([direct link](https://github.com/masselink/MasselGUARD/security/advisories/new)). The report stays between you and the maintainer until a fix is published.

Please include:

- the MasselGUARD version (Settings > About, or `MasselGUARDcli version`) and whether the background service is installed
- what an attacker needs first (for example: a standard user account on the PC, a file the user imports, access to the network)
- what they get (for example: administrator or SYSTEM rights, a tunnel's private key, traffic outside the tunnel)
- steps to reproduce, or the place in the source

Please do not open a public issue, discussion or pull request that describes an unfixed vulnerability.

## What to expect

- A first reply within **7 days**.
- An assessment and, for a confirmed problem, a planned fix within **30 days**. Complicated problems can take longer; you will hear how it is going.
- Credit in the release notes and the advisory, unless you prefer not to be named.

## Supported versions

Only the **latest release** gets security fixes. Fixes are developed on the `dev` branch and published in the next release; the in-app updater offers it. Older versions are not patched.

## Scope

In scope: the MasselGUARD app (`MasselGUARD.exe`), the command line (`MasselGUARDcli.exe`), the background service (`MasselGUARDsvc`), the updater, and the release files published here.

Out of scope:

- The risks listed as accepted in [`docs/dev/ServiceBackend-Security.md`](docs/dev/ServiceBackend-Security.md#accepted-risks-and-things-left-on-purpose), for example that a user the administrator allowed to use the service can connect tunnels and set DNS, that the update checksum comes from the same release as the zip (it is not a signature), and that in direct mode with Start with Windows the app runs elevated without a UAC prompt for that account.
- Anything that already needs administrator rights on the PC.
- Problems in WireGuard itself (`tunnel.dll`, `wireguard.dll`, the WireGuard for Windows app): report those to the [WireGuard project](https://www.wireguard.com/#contact).
- Themes and DNS server lists from other repositories: report those in their own repository, unless MasselGUARD itself handles them unsafely.

The security design and its review log are in [`docs/dev/ServiceBackend-Security.md`](docs/dev/ServiceBackend-Security.md).

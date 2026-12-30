using System;
using System.Collections.Generic;
using System.Linq;

namespace MasselGUARD.Models
{
    /// <summary>String values for a network rule's "Match by" (string enums, like the rest of the config).</summary>
    public static class NetworkMatchBy
    {
        public const string Ssid       = "ssid";
        public const string DnsSuffix  = "dnssuffix";
        public const string GatewayMac = "gatewaymac";
        public const string Subnet     = "subnet";
        /// <summary>How the network is connected: value "wifi" or "wired" (<see cref="NetworkIdentity.Kind"/>).</summary>
        public const string ConnectionType = "conntype";
        /// <summary>The adapter's name in Windows ("Ethernet 2", "Wi-Fi"): the closest thing to Linux eth0. Exact match.</summary>
        public const string AdapterName = "adaptername";
        /// <summary>The adapter's hardware description ("Realtek USB GbE Family Controller"). "Contains" match.</summary>
        public const string AdapterDesc = "adapterdesc";
        /// <summary>The adapter's OWN MAC address (not the router's). Exact match.</summary>
        public const string AdapterMac  = "adaptermac";
        /// <summary>A Wi-Fi network (SSID) that is in range, connected or not (issue #86). A fact about the PC's
        /// surroundings, not about one adapter. Needs <c>AppConfig.NearbyWifiEnabled</c>; while the scan cannot run
        /// the condition is unknown (see <see cref="NetworkIdentity.NearbySsids"/>).</summary>
        public const string NearbySsid  = "nearby";
        /// <summary>The address the internet sees (issue #87): one or more IPs / CIDR ranges, any of them fits. Needs
        /// <c>AppConfig.PublicIpEnabled</c> and a lookup address; unknown while it could not be asked (see
        /// <see cref="NetworkIdentity.PublicIp"/>). Only on the primary network.</summary>
        public const string PublicIp    = "publicip";

        public static bool IsKnown(string? v) =>
            v is Ssid or DnsSuffix or GatewayMac or Subnet or ConnectionType or AdapterName or AdapterDesc or AdapterMac or NearbySsid or PublicIp;
    }

    /// <summary>String values for <c>AppConfig.PrimaryNetworkMode</c>.</summary>
    public static class PrimaryNetworkModes
    {
        /// <summary>The adapter with the best default route wins (what Windows actually uses).</summary>
        public const string Windows = "windows";
        /// <summary>A connected wired adapter always wins over Wi-Fi.</summary>
        public const string Wired   = "wired";
        /// <summary>A connected Wi-Fi adapter always wins over wired.</summary>
        public const string Wifi    = "wifi";
    }

    /// <summary>
    /// Everything we can learn about one connected adapter without an outbound request
    /// (see docs/dev/NetworkIdentity-Design.md, section 2.1). WPF-free; shared with the CLI.
    /// </summary>
    public record NetworkIdentity(
        string AdapterId,                 // NetworkInterface.Id ("{GUID}"): key for per-adapter DNS
        string AdapterName,               // display only ("Ethernet 2", "Wi-Fi")
        string Kind,                      // "wifi" | "wired" | "mobile"
        string? Ssid,                     // wifi only
        bool IsOpen,                      // wifi only; always false for wired
        string? DnsSuffix,                // connection-specific suffix, lower-cased ("corp.example.com")
        string? GatewayMac,               // normalised "aa:bb:cc:dd:ee:ff"; null until resolved
        string? Gateway,                  // default gateway IP, informational
        IReadOnlyList<string> Subnets,    // CIDRs in network form, e.g. "10.20.4.0/24"
        string? DhcpServer,               // informational
        int RouteMetric,                  // default-route metric; int.MaxValue = no default route
        bool IsPrimary)
    {
        public const string KindWifi  = "wifi";
        public const string KindWired = "wired";
        /// <summary>Mobile broadband (built-in LTE/5G modem, Windows' Wwanpp adapters). No SSID, no gateway MAC.</summary>
        public const string KindMobile = "mobile";

        /// <summary>The adapter's hardware description (e.g. "Intel(R) Ethernet Connection I219-V"). Init-only
        /// (not positional) so existing constructors keep working.</summary>
        public string? AdapterDescription { get; init; }

        /// <summary>The adapter's own MAC, normalised "aa:bb:cc:dd:ee:ff". Not the gateway's.</summary>
        public string? AdapterMac { get; init; }

        /// <summary>Wi-Fi networks in range (issue #86), the same list on every adapter of a snapshot. Only the SSIDs
        /// that a rule or trusted entry asks about are kept, so a busy street does not look like a network change.
        /// NULL = UNKNOWN (the feature is off, there is no Wi-Fi adapter, the radio is off, or Windows refused the
        /// scan because Location is off): a "nearby" condition is then neither true nor false.</summary>
        public IReadOnlyList<string>? NearbySsids { get; init; }

        /// <summary>The public address the internet sees on this network (issue #87), normalised. Set on the PRIMARY
        /// network only, from a lookup made while no tunnel was up. NULL = UNKNOWN (the feature is off, nothing uses it,
        /// the lookup failed, or a tunnel was already up when the network appeared): a "public IP" condition is then
        /// neither true nor false.</summary>
        public string? PublicIp { get; init; }

        public bool IsWifi  => Kind == KindWifi;
        public bool IsWired => Kind == KindWired;
        public bool IsMobile => Kind == KindMobile;

        /// <summary>The icon shown for a network kind: plug for wired, phone for mobile broadband, else Wi-Fi.</summary>
        public static string KindIcon(string? kind) =>
            string.Equals(kind, KindWired,  StringComparison.OrdinalIgnoreCase) ? "🔌" :
            string.Equals(kind, KindMobile, StringComparison.OrdinalIgnoreCase) ? "📱" : "📶";

        /// <summary>Language key of a network kind's name (DiagKindWired / DiagKindMobile / DiagKindWifi).</summary>
        public static string KindLangKey(string? kind) =>
            string.Equals(kind, KindWired,  StringComparison.OrdinalIgnoreCase) ? "DiagKindWired" :
            string.Equals(kind, KindMobile, StringComparison.OrdinalIgnoreCase) ? "DiagKindMobile" : "DiagKindWifi";

        /// <summary>Stable one-line summary of every identity field, used to detect that a new
        /// snapshot is identical to the previous one (no action, no log noise).</summary>
        public string Fingerprint() => string.Join("|",
            AdapterId, Kind, Ssid ?? "", IsOpen ? "1" : "0", DnsSuffix ?? "", GatewayMac ?? "",
            Gateway ?? "", string.Join(",", Subnets), IsPrimary ? "P" : "-", AdapterDescription ?? "", AdapterMac ?? "",
            NearbySsids == null ? "?" : string.Join(",", NearbySsids), PublicIp ?? "?");
    }

    /// <summary>The connected physical adapters at one moment, with the primary one flagged.</summary>
    public record NetworkSnapshot(IReadOnlyList<NetworkIdentity> Adapters)
    {
        public static readonly NetworkSnapshot Empty = new(Array.Empty<NetworkIdentity>());

        /// <summary>The network that decides the (global) tunnel action; null when nothing is connected.</summary>
        public NetworkIdentity? Primary => Adapters.FirstOrDefault(a => a.IsPrimary);

        public bool IsEmpty => Adapters.Count == 0;

        /// <summary>Same adapters, same identities, same primary as <paramref name="other"/>.</summary>
        public bool SameAs(NetworkSnapshot? other) =>
            other != null && Fingerprint() == other.Fingerprint();

        public string Fingerprint() => string.Join(";",
            Adapters.OrderBy(a => a.AdapterId, StringComparer.Ordinal).Select(a => a.Fingerprint()));
    }
}

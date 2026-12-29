using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace MasselGUARD.Cli
{
    /// <summary>
    /// Helpers for building and patching WireGuard .conf text.
    /// Used by CLI rawconnect (build from scratch) and connect overrides (patch existing).
    ///
    /// WireGuard .conf format:
    ///   [Interface]
    ///   PrivateKey = &lt;base64&gt;
    ///   Address    = 10.0.0.2/32
    ///   DNS        = 1.1.1.1
    ///
    ///   [Peer]
    ///   PublicKey       = &lt;base64&gt;
    ///   PresharedKey    = &lt;base64&gt;   (optional)
    ///   Endpoint        = host:port
    ///   AllowedIPs      = 0.0.0.0/0, ::/0
    ///   PersistentKeepalive = 25      (optional)
    /// </summary>
    internal static class WireGuardConf
    {
        // ── Known field → section mapping (case-insensitive key) ─────────────
        private static readonly HashSet<string> InterfaceFields =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "PrivateKey", "Address", "DNS", "ListenPort",
                "Table", "MTU", "PreUp", "PostUp", "PreDown", "PostDown",
            };

        private static readonly HashSet<string> PeerFields =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "PublicKey", "PresharedKey", "Endpoint", "AllowedIPs",
                "PersistentKeepalive",
            };

        // ── Build a .conf from scratch ────────────────────────────────────────

        /// <summary>
        /// Builds a complete WireGuard .conf text from the supplied parameters.
        /// Only non-null/non-empty values are written.
        /// </summary>
        public static string Build(
            string  privateKey,
            string  publicKey,
            string  endpoint,
            string? address      = null,
            string? dns          = null,
            string? allowedIPs   = null,
            string? presharedKey = null,
            int?    keepalive    = null)
        {
            var sb = new StringBuilder();

            sb.AppendLine("[Interface]");
            sb.AppendLine($"PrivateKey = {privateKey.Trim()}");
            if (!string.IsNullOrWhiteSpace(address))
                sb.AppendLine($"Address = {address.Trim()}");
            if (!string.IsNullOrWhiteSpace(dns))
                sb.AppendLine($"DNS = {dns.Trim()}");

            sb.AppendLine();

            sb.AppendLine("[Peer]");
            sb.AppendLine($"PublicKey = {publicKey.Trim()}");
            if (!string.IsNullOrWhiteSpace(presharedKey))
                sb.AppendLine($"PresharedKey = {presharedKey.Trim()}");
            sb.AppendLine($"Endpoint = {endpoint.Trim()}");
            sb.AppendLine($"AllowedIPs = {(string.IsNullOrWhiteSpace(allowedIPs) ? "0.0.0.0/0, ::/0" : allowedIPs.Trim())}");
            if (keepalive.HasValue)
                sb.AppendLine($"PersistentKeepalive = {keepalive.Value}");

            return sb.ToString();
        }

        // ── Patch fields in an existing .conf ─────────────────────────────────

        /// <summary>
        /// Patches specific key=value pairs in an existing .conf string.
        /// Keys that already exist are replaced in-place.
        /// Keys that don't exist are appended to the correct section.
        /// Keys not in either known set are appended to [Interface].
        /// </summary>
        public static string Patch(string conf, Dictionary<string, string> overrides)
        {
            if (overrides.Count == 0) return conf;

            var lines      = new List<string>(conf.Split('\n'));
            var remaining  = new Dictionary<string, string>(overrides, StringComparer.OrdinalIgnoreCase);

            // First pass: replace existing lines
            for (int i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].TrimStart();
                var eqPos   = trimmed.IndexOf('=');
                if (eqPos <= 0) continue;

                var key = trimmed[..eqPos].Trim();
                if (remaining.TryGetValue(key, out var newVal))
                {
                    lines[i] = $"{key} = {newVal}";
                    remaining.Remove(key);
                    if (remaining.Count == 0) break;
                }
            }

            // Second pass: append any fields that didn't exist yet
            if (remaining.Count > 0)
            {
                // Find section boundaries
                int interfaceLine = -1, peerLine = -1;
                for (int i = 0; i < lines.Count; i++)
                {
                    var t = lines[i].Trim();
                    if (t.Equals("[Interface]", StringComparison.OrdinalIgnoreCase)) interfaceLine = i;
                    if (t.Equals("[Peer]",      StringComparison.OrdinalIgnoreCase)) peerLine = i;
                }

                foreach (var kv in remaining)
                {
                    bool isPeer = PeerFields.Contains(kv.Key);
                    int  insertAfter;

                    if (isPeer && peerLine >= 0)
                    {
                        // Insert at end of [Peer] section (before next empty line or end of file)
                        insertAfter = FindSectionEnd(lines, peerLine);
                    }
                    else if (!isPeer && interfaceLine >= 0)
                    {
                        insertAfter = FindSectionEnd(lines, interfaceLine);
                    }
                    else
                    {
                        // Append to end
                        lines.Add($"{kv.Key} = {kv.Value}");
                        continue;
                    }

                    lines.Insert(insertAfter, $"{kv.Key} = {kv.Value}");
                }
            }

            return string.Join('\n', lines);
        }

        // ── Read a private key from --privkey or --privkeyfile ────────────────

        /// <summary>
        /// Resolves a private-key argument.
        /// If value starts with '@', treats the rest as a file path and reads from it.
        /// Otherwise returns the value directly (and warns that it appears in ps/logs).
        /// Returns (key, warning) where warning is non-null when the key was inline.
        /// </summary>
        public static (string key, string? warning) ResolveKey(string value)
        {
            if (value.StartsWith("@", StringComparison.Ordinal))
            {
                var path = value[1..].Trim();
                if (!System.IO.File.Exists(path))
                    throw new System.IO.FileNotFoundException($"Key file not found: {path}");
                return (System.IO.File.ReadAllText(path).Trim(), null);
            }
            return (value,
                "⚠  WARNING: private key supplied on the command line is visible in process " +
                "listings and shell history. Use --privkeyfile <path> for safer key loading.");
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        private static int FindSectionEnd(List<string> lines, int sectionStart)
        {
            for (int i = sectionStart + 1; i < lines.Count; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("[")) return i;       // next section - insert before it
                if (string.IsNullOrEmpty(t)) return i; // blank line - insert before it
            }
            return lines.Count; // end of file
        }

        // ── Pre-flight validation ─────────────────────────────────────────────

        /// <summary>
        /// A validation failure: a short main <see cref="Message"/> (shown in accent colour)
        /// and an optional longer <see cref="Detail"/> with fix suggestions (shown in grey).
        /// </summary>
        public sealed record ValidationError(string Message, string? Detail = null);

        /// <summary>
        /// Validates a plaintext WireGuard config before writing the temp file.
        /// Returns null on success, or a <see cref="ValidationError"/> describing what failed.
        /// </summary>
        public static ValidationError? Validate(string conf)
        {
            if (string.IsNullOrWhiteSpace(conf))
                return new ValidationError("Config is empty.");

            // Strip BOM if present
            conf = conf.TrimStart('﻿');

            // WireGuard ignores everything after a '#' on any line (issue #80): a config may start
            // with comment lines and a value may carry an inline "# comment".
            var lines        = Array.ConvertAll(conf.Split('\n'), StripComment);
            var firstContent = Array.Find(lines, l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";

            if (!firstContent.Equals("[Interface]", StringComparison.OrdinalIgnoreCase))
                return new ValidationError(
                    $"Config must start with [Interface] - found: '{firstContent}'.",
                    "Only comment lines (starting with #) and blank lines may come before the header.");

            bool hasInterface  = false;
            bool hasPrivateKey = false;
            bool hasAddress    = false;
            bool hasPeer       = false;
            bool hasPublicKey  = false;
            bool hasEndpoint   = false;
            string section     = "";

            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();

                if (line.StartsWith('['))
                {
                    section = line.ToLowerInvariant();
                    if (section == "[interface]") hasInterface  = true;
                    if (section == "[peer]")      hasPeer       = true;
                    continue;
                }

                if (!line.Contains('=')) continue;

                var eq  = line.IndexOf('=');
                var key = line[..eq].Trim();
                var val = line[(eq + 1)..].Trim();
                if (string.IsNullOrEmpty(val)) continue;

                // ── [Interface] fields ────────────────────────────────────────
                if (section == "[interface]")
                {
                    if (key.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPrivateKey = true;
                        var err = ValidateBase64Key(key, val, 32);
                        if (err != null) return err;
                    }
                    else if (key.Equals("Address", StringComparison.OrdinalIgnoreCase))
                    {
                        hasAddress = true;
                        var err = ValidateCidrList(key, val);
                        if (err != null) return err;
                    }
                    else if (key.Equals("DNS", StringComparison.OrdinalIgnoreCase))
                    {
                        var err = ValidateDnsList(key, val);
                        if (err != null) return err;
                    }
                    else if (key.Equals("MTU", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(val, out var mtu) || mtu < 576 || mtu > 9000)
                            return new ValidationError(
                                $"MTU = '{val}' is invalid. Must be 576–9000.",
                                "Typical WireGuard MTU is 1420; use 1280 for IPv6 compatibility.");
                    }
                    else if (key.Equals("ListenPort", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(val, out var port) || port < 1 || port > 65535)
                            return new ValidationError(
                                $"ListenPort = '{val}' is invalid.",
                                "Must be a number between 1 and 65535.");
                    }
                }

                // ── [Peer] fields ─────────────────────────────────────────────
                else if (section == "[peer]")
                {
                    if (key.Equals("PublicKey", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPublicKey = true;
                        var err = ValidateBase64Key(key, val, 32);
                        if (err != null) return err;
                    }
                    else if (key.Equals("PresharedKey", StringComparison.OrdinalIgnoreCase))
                    {
                        var err = ValidateBase64Key(key, val, 32);
                        if (err != null) return err;
                    }
                    else if (key.Equals("AllowedIPs", StringComparison.OrdinalIgnoreCase))
                    {
                        var err = ValidateCidrList(key, val);
                        if (err != null) return err;
                    }
                    else if (key.Equals("Endpoint", StringComparison.OrdinalIgnoreCase))
                    {
                        hasEndpoint = true;
                        var err = ValidateEndpoint(val);
                        if (err != null) return err;
                    }
                    else if (key.Equals("PersistentKeepalive", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!int.TryParse(val, out var ka) || ka < 1 || ka > 65535)
                            return new ValidationError(
                                $"PersistentKeepalive = '{val}' is invalid.",
                                "Must be 1–65535 (seconds). Typical value: 25.");
                    }
                }
            }

            // Required field checks
            if (!hasInterface)  return new ValidationError("Config is missing the [Interface] section.");
            if (!hasPrivateKey) return new ValidationError(
                "Missing PrivateKey in [Interface].",
                "Generate a key pair via Settings → Keypairs.");
            if (!hasAddress)    return new ValidationError(
                "Missing Address in [Interface].",
                "Example: Address = 10.0.0.2/32");
            if (!hasPeer)       return new ValidationError("Config is missing at least one [Peer] section.");
            if (!hasPublicKey)  return new ValidationError("Missing PublicKey in [Peer].");
            if (!hasEndpoint)   return new ValidationError(
                "Missing Endpoint in [Peer].",
                "Example: Endpoint = vpn.example.com:51820");

            return null; // all good
        }

        // ── Validation helpers ────────────────────────────────────────────────

        private static ValidationError? ValidateCidrList(string fieldName, string value)
        {
            foreach (var part in value.Split(','))
            {
                var cidr = part.Trim();
                if (string.IsNullOrEmpty(cidr)) continue;

                var slash = cidr.IndexOf('/');
                if (slash < 0)
                {
                    if (!TryParseIp(cidr, out _))
                        return new ValidationError($"{fieldName}: '{cidr}' is not a valid IP address.");
                    continue;
                }

                var ipPart     = cidr[..slash];
                var prefixPart = cidr[(slash + 1)..];

                if (!TryParseIp(ipPart, out var ip))
                {
                    if (ipPart.Contains(':') && !ipPart.Contains("::"))
                    {
                        var groups = ipPart.Split(':').Length;
                        if (groups < 8)
                        {
                            var suggestion = SuggestIpv6Fix(ipPart, prefixPart);
                            return new ValidationError(
                                $"{fieldName}: '{cidr}' - '{ipPart}' is not valid ({groups} of 8 IPv6 groups).",
                                $"Use '::' to fill missing groups." +
                                (suggestion != null ? $" Did you mean: {suggestion}?" : ""));
                        }
                    }
                    return new ValidationError($"{fieldName}: '{cidr}' - '{ipPart}' is not a valid IP address.");
                }

                if (!int.TryParse(prefixPart, out var prefix))
                    return new ValidationError($"{fieldName}: '{cidr}' - '/{prefixPart}' is not a valid prefix length.");

                int maxPrefix = ip.AddressFamily ==
                    System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                if (prefix < 0 || prefix > maxPrefix)
                    return new ValidationError(
                        $"{fieldName}: '{cidr}' - /{prefix} is out of range.",
                        $"Valid range: 0–{maxPrefix} for {(maxPrefix == 128 ? "IPv6" : "IPv4")}.");
            }
            return null;
        }

        /// <summary>The line without its "# comment" (WireGuard drops everything after '#').</summary>
        private static string StripComment(string line)
        {
            int hash = line.IndexOf('#');
            return hash < 0 ? line : line[..hash];
        }

        /// <summary>
        /// DNS takes IP addresses and, like wg-quick and WireGuard for Windows, host names, which
        /// are used as DNS search domains (issue #80). A name must be a valid DNS name.
        /// </summary>
        private static ValidationError? ValidateDnsList(string fieldName, string value)
        {
            foreach (var part in value.Split(','))
            {
                var addr = part.Trim();
                if (string.IsNullOrEmpty(addr)) continue;
                if (TryParseIp(addr, out _)) continue;
                if (IsDnsName(addr)) continue;
                return new ValidationError(
                    $"{fieldName}: '{addr}' is not a valid IP address or search domain.",
                    "DNS takes server addresses (1.1.1.1) and search domains (corp.example).");
            }
            return null;
        }

        /// <summary>An IPv6 address, or an IPv4 address written in full: four decimal numbers without
        /// leading zeros, as WireGuard wants it. .NET alone also takes short forms and reads "10.0.0" as
        /// 10.0.0.0, which hides a typo (issue #80).</summary>
        internal static bool TryParseIp(string s, out System.Net.IPAddress ip)
        {
            if (System.Net.IPAddress.TryParse(s, out ip!) &&
                (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || ip.ToString() == s))
                return true;
            ip = System.Net.IPAddress.None;
            return false;
        }

        /// <summary>A host or domain name: labels of letters, digits, '-' and '_' (1-63 chars, no
        /// '-' at either end), separated by dots, at most 253 chars; one trailing dot allowed. The last
        /// label is never only digits: that is a mistyped IPv4 address ("10.0.0"), not a name.</summary>
        internal static bool IsDnsName(string s)
        {
            if (s.EndsWith('.')) s = s[..^1];
            if (s.Length == 0 || s.Length > 253) return false;
            foreach (var label in s.Split('.'))
            {
                if (label.Length == 0 || label.Length > 63) return false;
                if (label[0] == '-' || label[^1] == '-') return false;
                foreach (var c in label)
                    if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_'))
                        return false;
            }
            return !s[(s.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit);
        }

        private static ValidationError? ValidateBase64Key(string fieldName, string value, int expectedBytes)
        {
            if (value.Length != 44)
                return new ValidationError(
                    $"{fieldName} has {value.Length} characters - expected 44.",
                    "WireGuard keys are base64-encoded 32-byte values. Generate a key pair via Settings → Keypairs.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); }
            catch
            {
                return new ValidationError(
                    $"{fieldName} is not valid base64.",
                    "Generate a valid key pair via Settings → Keypairs.");
            }
            if (bytes.Length != expectedBytes)
                return new ValidationError(
                    $"{fieldName} decodes to {bytes.Length} bytes - expected {expectedBytes}.",
                    "WireGuard keys are base64-encoded 32-byte values (44 characters ending in '=').");
            return null;
        }

        private static ValidationError? ValidateEndpoint(string value)
        {
            var lastColon = value.LastIndexOf(':');
            if (lastColon < 0)
                return new ValidationError(
                    $"Endpoint '{value}' is invalid - expected host:port format.",
                    "Example: vpn.example.com:51820 or 192.0.2.1:51820");

            var portStr = value[(lastColon + 1)..];
            if (!int.TryParse(portStr, out var port) || port < 1 || port > 65535)
                return new ValidationError(
                    $"Endpoint '{value}' - port '{portStr}' is invalid.",
                    "Port must be a number between 1 and 65535.");

            var host = value[..lastColon].Trim('[', ']');
            if (string.IsNullOrWhiteSpace(host))
                return new ValidationError($"Endpoint '{value}' is missing the host part.");
            if (host.All(c => char.IsAsciiDigit(c) || c == '.') && !TryParseIp(host, out _))
                return new ValidationError(
                    $"Endpoint '{value}' - '{host}' is not a valid IP address.",
                    "An IPv4 address has four numbers, for example 192.0.2.1:51820.");

            return null;
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        /// <summary>Validation cases for issue #80 and the basics. Pure: no files, no network.</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();

            // 32 zero bytes / 31 zero bytes in base64 (44 chars each).
            const string Key   = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
            const string Key31 = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==";

            string Conf(string iface = "", string peer = "", string head = "") =>
                head +
                "[Interface]\n" +
                $"PrivateKey = {Key}\n" +
                "Address = 10.0.0.2/32\n" + iface +
                "\n[Peer]\n" +
                $"PublicKey = {Key}\n" +
                "Endpoint = vpn.example.com:51820\n" +
                "AllowedIPs = 0.0.0.0/0, ::/0\n" + peer;

            void Ok(string name, string conf)
            {
                var err = Validate(conf);
                if (err == null) pass++;
                else { fail++; failures.Add($"{name}: rejected ({err.Message})"); }
            }
            void Bad(string name, string conf, string want)
            {
                var err = Validate(conf);
                if (err != null && err.Message.Contains(want, StringComparison.OrdinalIgnoreCase)) pass++;
                else { fail++; failures.Add($"{name}: got '{err?.Message ?? "accepted"}', want an error with '{want}'"); }
            }

            Ok ("plain",                      Conf());
            Ok ("crlf",                       Conf().Replace("\n", "\r\n"));
            Ok ("dns-ip",                     Conf("DNS = 1.1.1.1, 2606:4700:4700::1111\n"));
            Ok ("dns-search-domain",          Conf("DNS = 10.0.0.1, corp.lan\n"));
            Ok ("dns-search-domain-dotted",   Conf("DNS = 10.0.0.1, corp.example.com.\n"));
            Bad("dns-garbage",                Conf("DNS = 10.0.0.1, not a domain!\n"), "DNS");
            Bad("dns-bad-label",              Conf("DNS = -corp.lan\n"), "DNS");
            Ok ("inline-comment-address",     Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.0.2/32 # home"));
            Ok ("inline-comment-allowedips",  Conf().Replace("AllowedIPs = 0.0.0.0/0, ::/0", "AllowedIPs = 0.0.0.0/0, ::/0#all"));
            Ok ("inline-comment-endpoint",    Conf().Replace("Endpoint = vpn.example.com:51820", "Endpoint = vpn.example.com:51820   # nl-1"));
            Ok ("leading-comment",            Conf(head: "# my provider\n# generated 2026-12-17\n\n"));
            Ok ("leading-bom-comment",        "\uFEFF" + Conf(head: "# my provider\n"));
            Ok ("masselguard-settings-lines", Conf(head: "# MasselGUARD-Group: Work\n"));
            Ok ("comment-only-value",         Conf("MTU = # unset\n"));
            Bad("starts-with-peer",           "# x\n[Peer]\nPublicKey = " + Key + "\n", "[Interface]");
            Bad("commented-out-privatekey",   Conf().Replace($"PrivateKey = {Key}", $"# PrivateKey = {Key}"), "PrivateKey");
            Bad("address-bad",                Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.0.2/33"), "Address");
            Bad("address-short",              Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.0/24"), "Address");
            Bad("address-short-no-prefix",    Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.2"), "Address");
            Bad("address-leading-zero",       Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.0.02/32"), "Address");
            Ok ("address-ipv6",               Conf().Replace("Address = 10.0.0.2/32", "Address = 10.0.0.2/32, FD00:0:0::2/64"));
            Bad("allowedips-short",           Conf().Replace("AllowedIPs = 0.0.0.0/0", "AllowedIPs = 192.168/16"), "AllowedIPs");
            Bad("dns-short",                  Conf("DNS = 10.0.0\n"), "DNS");
            Bad("dns-too-long",               Conf("DNS = 10.0.0.1.1\n"), "DNS");
            Bad("endpoint-short",             Conf().Replace("Endpoint = vpn.example.com:51820", "Endpoint = 192.0.2:51820"), "Endpoint");
            Ok ("endpoint-ipv4",              Conf().Replace("Endpoint = vpn.example.com:51820", "Endpoint = 192.0.2.1:51820"));
            Ok ("endpoint-ipv6",              Conf().Replace("Endpoint = vpn.example.com:51820", "Endpoint = [2001:db8::1]:51820"));
            Bad("key-31-bytes",               Conf().Replace($"PublicKey = {Key}", $"PublicKey = {Key31}"), "31 bytes");
            Bad("key-short",                  Conf().Replace($"PublicKey = {Key}", "PublicKey = AAAA"), "expected 44");
            Bad("psk-31-bytes",               Conf(peer: $"PresharedKey = {Key31}\n"), "PresharedKey");

            void Name(string n, bool want)
            { if (IsDnsName(n) == want) pass++; else { fail++; failures.Add($"IsDnsName('{n}'): got {!want}"); } }
            Name("corp.lan", true); Name("a", true); Name("x_y.example", true); Name("example.com.", true);
            Name("10.in-addr.arpa", true); Name("10.0.0", false); Name("10", false); Name("", false); Name(".", false); Name("a..b", false); Name("bad-.lan", false); Name("sp ace", false);
            Name(new string('a', 64) + ".lan", false);

            return (pass, fail, failures);
        }

        /// <summary>
        /// Tries to suggest a corrected IPv6 address by inserting '::' before the last group.
        /// E.g. 'fd00:dead:beef:4' → 'fd00:dead:beef::4'.
        /// </summary>
        private static string? SuggestIpv6Fix(string ipPart, string prefixPart)
        {
            var groups = ipPart.Split(':');
            if (groups.Length < 2) return null;
            // Insert :: between everything before the last group and the last group
            var prefix   = string.Join(":", groups[..^1]);
            var lastGroup = groups[^1];
            var candidate = $"{prefix}::{lastGroup}/{prefixPart}";
            // Verify the suggestion is actually valid
            if (System.Net.IPAddress.TryParse($"{prefix}::{lastGroup}", out _))
                return candidate;
            return null;
        }
    }
}

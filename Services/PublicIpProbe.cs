using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MasselGUARD.Services
{
    /// <summary>
    /// Issue #87: "which address does the internet see?" for the "public IP address" rule condition. The only outbound
    /// request the network identity makes, so it is held to a strict shape:
    ///   - off by default (<c>AppConfig.PublicIpEnabled</c>), and only the https address the user typed is asked
    ///     (<c>AppConfig.PublicIpLookupUrl</c>); the app fills nothing in;
    ///   - https only, no proxy, no redirects, no cookies, a 5 s timeout and at most 256 bytes read;
    ///   - the answer must be exactly one public IPv4 or IPv6 address as plain text, else it is "unknown".
    /// The window asks once per network, and only while no tunnel is up (a full tunnel would answer with the VPN's
    /// address); the result is kept for that network until it changes. Unknown never matches a condition.
    /// The parsing and URL checks are PURE and self-tested; <see cref="RunAsync"/> does the request.
    /// </summary>
    public static class PublicIpProbe
    {
        public const int MaxBodyBytes = 256;
        public const int MaxUrlLength = 300;
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        /// <summary>The outcome of one lookup: <see cref="Ip"/> (normalised) or a short English <see cref="Problem"/>.</summary>
        public sealed record Result(string? Ip, string? Problem);

        /// <summary>Null when <paramref name="url"/> may be asked, else why not (English, for the log and Settings).</summary>
        public static string? CheckUrl(string? url)
        {
            var u = (url ?? "").Trim();
            if (u.Length == 0) return "no lookup address is set";
            if (u.Length > MaxUrlLength) return "the lookup address is too long";
            if (u.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch))) return "the lookup address contains spaces or control characters";
            if (!Uri.TryCreate(u, UriKind.Absolute, out var uri)) return "the lookup address is not a valid address";
            if (uri.Scheme != Uri.UriSchemeHttps) return "the lookup address must start with https://";
            if (!string.IsNullOrEmpty(uri.UserInfo)) return "the lookup address must not contain a user name or password";
            if (string.IsNullOrEmpty(uri.Host)) return "the lookup address has no host name";
            if (!string.IsNullOrEmpty(uri.Fragment)) return "the lookup address must not contain a # part";
            return null;
        }

        /// <summary>The answer as one normalised public address, or null. Exactly one token of plain text: a strict
        /// dotted IPv4 (four numbers 0-255) or an IPv6 address. Private, loopback, link-local, carrier-grade NAT,
        /// multicast and unspecified addresses are refused: the internet never sees those, so such an answer is wrong.</summary>
        public static string? ParseAnswer(string? body)
        {
            var t = (body ?? "").Trim();
            if (t.Length == 0 || t.Length > 64 || t.Any(char.IsWhiteSpace)) return null;
            IPAddress? ip;
            if (t.Contains(':'))
            {
                if (t.Contains('%') || !IPAddress.TryParse(t, out ip) || ip.AddressFamily != AddressFamily.InterNetworkV6) return null;
                if (ip.IsIPv4MappedToIPv6) return null;
            }
            else
            {
                var parts = t.Split('.');
                if (parts.Length != 4) return null;
                var bytes = new byte[4];
                for (int i = 0; i < 4; i++)
                {
                    var p = parts[i];
                    if (p.Length == 0 || p.Length > 3 || !p.All(char.IsAsciiDigit)) return null;
                    if (p.Length > 1 && p[0] == '0') return null;   // no octal-looking leading zeros
                    int v = int.Parse(p, CultureInfo.InvariantCulture);
                    if (v > 255) return null;
                    bytes[i] = (byte)v;
                }
                ip = new IPAddress(bytes);
            }
            return IsPublic(ip) ? ip.ToString() : null;
        }

        /// <summary>An address the internet can see as a sender.</summary>
        public static bool IsPublic(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6None)) return false;
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 10 || b[0] == 0 || b[0] == 127 || b[0] >= 224) return false;            // private, "this", loopback, multicast/reserved
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;
                if (b[0] == 192 && b[1] == 168) return false;
                if (b[0] == 169 && b[1] == 254) return false;                                        // link-local
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false;                          // carrier-grade NAT
                return true;
            }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal) return false;
                return true;
            }
            return false;
        }

        /// <summary>Ask <paramref name="url"/> once. Never throws; a failure comes back as a Problem.</summary>
        public static async Task<Result> RunAsync(string? url, CancellationToken ct = default)
        {
            var bad = CheckUrl(url);
            if (bad != null) return new(null, bad);
            try
            {
                using var handler = new HttpClientHandler
                {
                    UseProxy          = false,   // a proxy would answer with ITS address
                    AllowAutoRedirect = false,   // only the address the user typed is asked
                    UseCookies        = false,
                };
                using var http = new HttpClient(handler) { Timeout = Timeout };
                using var req = new HttpRequestMessage(HttpMethod.Get, url!.Trim());
                req.Headers.UserAgent.ParseAdd("MasselGUARD");
                req.Headers.Accept.ParseAdd("text/plain");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode != 200) return new(null, $"the lookup address answered HTTP {(int)resp.StatusCode}");

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buf = new byte[MaxBodyBytes + 1];
                int total = 0, n;
                while (total < buf.Length && (n = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct).ConfigureAwait(false)) > 0)
                    total += n;
                if (total > MaxBodyBytes) return new(null, "the answer is too long for a plain address");
                var ip = ParseAnswer(Encoding.UTF8.GetString(buf, 0, total));
                return ip == null ? new(null, "the answer is not one public IP address as plain text") : new(ip, null);
            }
            catch (TaskCanceledException) { return new(null, "no answer within 5 seconds"); }
            catch (HttpRequestException ex) { return new(null, "the lookup failed: " + (ex.InnerException?.Message ?? ex.Message)); }
            catch (Exception ex) { return new(null, "the lookup failed: " + ex.Message); }
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();
            void Check(string name, bool ok) { if (ok) pass++; else { fail++; failures.Add(name); } }

            // URL: https only, nothing hidden in it.
            Check("url-ok",           CheckUrl("https://ip.example.net/") == null && CheckUrl(" https://ip.example.net/plain?x=1 ") == null);
            Check("url-empty",        CheckUrl("") != null && CheckUrl(null) != null);
            Check("url-http",         CheckUrl("http://ip.example.net/") != null);
            Check("url-other-scheme", CheckUrl("file:///c:/x") != null && CheckUrl("ftp://x/") != null);
            Check("url-userinfo",     CheckUrl("https://user:pw@ip.example.net/") != null);
            Check("url-fragment",     CheckUrl("https://ip.example.net/#x") != null);
            Check("url-space",        CheckUrl("https://ip.example.net/a b") != null);
            Check("url-relative",     CheckUrl("/ip") != null && CheckUrl("ip.example.net") != null);
            Check("url-long",         CheckUrl("https://ip.example.net/" + new string('a', MaxUrlLength)) != null);

            // Answer: exactly one public address.
            Check("ans-v4",           ParseAnswer("203.0.113.7") == "203.0.113.7");
            Check("ans-v4-newline",   ParseAnswer("203.0.113.7\r\n") == "203.0.113.7");
            Check("ans-v6",           ParseAnswer("2001:db8::1") == "2001:db8::1");
            Check("ans-v6-upper",     ParseAnswer("2001:DB8:0:0::1") == "2001:db8::1");
            Check("ans-two",          ParseAnswer("203.0.113.7 198.51.100.1") == null);
            Check("ans-html",         ParseAnswer("<html>203.0.113.7</html>") == null);
            Check("ans-json",         ParseAnswer("{\"ip\":\"203.0.113.7\"}") == null);
            Check("ans-short-v4",     ParseAnswer("1") == null && ParseAnswer("1.2.3") == null);   // IPAddress.Parse would take "1"
            Check("ans-octal",        ParseAnswer("010.1.1.1") == null);
            Check("ans-big",          ParseAnswer("256.1.1.1") == null);
            Check("ans-private",      ParseAnswer("192.168.1.5") == null && ParseAnswer("10.0.0.1") == null && ParseAnswer("172.20.0.1") == null);
            Check("ans-cgnat",        ParseAnswer("100.64.1.1") == null);
            Check("ans-loopback",     ParseAnswer("127.0.0.1") == null && ParseAnswer("::1") == null);
            Check("ans-linklocal",    ParseAnswer("169.254.1.1") == null && ParseAnswer("fe80::1") == null);
            Check("ans-ula",          ParseAnswer("fd00::1") == null);
            Check("ans-scope",        ParseAnswer("2001:db8::1%5") == null);
            Check("ans-mapped",       ParseAnswer("::ffff:203.0.113.7") == null);
            Check("ans-empty",        ParseAnswer("") == null && ParseAnswer(null) == null);
            Check("ans-172-edge",     ParseAnswer("172.15.0.1") == "172.15.0.1" && ParseAnswer("172.32.0.1") == "172.32.0.1");

            // A bad URL is refused before anything is sent.
            var r = RunAsync("http://ip.example.net/").GetAwaiter().GetResult();
            Check("run-refuses-http", r.Ip == null && r.Problem != null && r.Problem.Contains("https"));

            return (pass, fail, failures);
        }
    }
}

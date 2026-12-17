using System;
using System.Collections.Generic;
using System.Globalization;

namespace MasselGUARD.Services
{
    /// <summary>Receives the drawing steps of an SVG path (see <see cref="SvgPathReader"/>).</summary>
    internal interface ISvgPathSink
    {
        void StartFigure();
        void Line(float x1, float y1, float x2, float y2);
        void Bezier(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3);
        void Close();
    }

    /// <summary>
    /// Minimal SVG path-data ("d" attribute) reader: M/L/H/V/C/S/Q/T/A/Z (absolute and relative).
    /// Quadratics and arcs become cubic béziers. Pure and WPF/GDI-free so the CLI selftest can run
    /// it; <c>SvgPathParser</c> (GUI) feeds it into a GDI+ GraphicsPath for the DNS badge.
    /// Always terminates: every loop step must consume a token, else the data is refused.
    /// </summary>
    internal static class SvgPathReader
    {
        /// <summary>Walks <paramref name="d"/> into <paramref name="sink"/>. Returns false on
        /// empty or invalid path data (the caller then falls back to its default shape).</summary>
        public static bool Read(string? d, ISvgPathSink sink)
        {
            if (string.IsNullOrWhiteSpace(d)) return false;
            try
            {
                var toks = Tokenize(d);
                if (toks.Count == 0) return false;

                float cx = 0, cy = 0, sx = 0, sy = 0;   // current point, subpath start
                float lastCx = 0, lastCy = 0; bool haveCubic = false;   // last cubic ctrl (for S)
                float lastQx = 0, lastQy = 0; bool haveQuad = false;    // last quad ctrl (for T)
                char cmd = '\0';
                int i = 0;

                float N() => toks[i].isCmd ? throw new FormatException("number expected") : toks[i++].num;

                while (i < toks.Count)
                {
                    int before = i;
                    if (toks[i].isCmd) { cmd = toks[i].cmd; i++; }
                    bool rel = char.IsLower(cmd);
                    switch (char.ToUpperInvariant(cmd))
                    {
                        case 'M':
                        {
                            float x = N(), y = N(); if (rel) { x += cx; y += cy; }
                            cx = sx = x; cy = sy = y;
                            sink.StartFigure();
                            cmd = rel ? 'l' : 'L';   // subsequent pairs are implicit line-to
                            haveCubic = haveQuad = false;
                            break;
                        }
                        case 'L':
                        {
                            float x = N(), y = N(); if (rel) { x += cx; y += cy; }
                            sink.Line(cx, cy, x, y); cx = x; cy = y;
                            haveCubic = haveQuad = false;
                            break;
                        }
                        case 'H':
                        {
                            float x = N(); if (rel) x += cx;
                            sink.Line(cx, cy, x, cy); cx = x;
                            haveCubic = haveQuad = false;
                            break;
                        }
                        case 'V':
                        {
                            float y = N(); if (rel) y += cy;
                            sink.Line(cx, cy, cx, y); cy = y;
                            haveCubic = haveQuad = false;
                            break;
                        }
                        case 'C':
                        {
                            float x1 = N(), y1 = N(), x2 = N(), y2 = N(), x = N(), y = N();
                            if (rel) { x1 += cx; y1 += cy; x2 += cx; y2 += cy; x += cx; y += cy; }
                            sink.Bezier(cx, cy, x1, y1, x2, y2, x, y);
                            lastCx = x2; lastCy = y2; haveCubic = true; haveQuad = false; cx = x; cy = y;
                            break;
                        }
                        case 'S':
                        {
                            float x2 = N(), y2 = N(), x = N(), y = N();
                            if (rel) { x2 += cx; y2 += cy; x += cx; y += cy; }
                            float x1 = haveCubic ? 2 * cx - lastCx : cx;
                            float y1 = haveCubic ? 2 * cy - lastCy : cy;
                            sink.Bezier(cx, cy, x1, y1, x2, y2, x, y);
                            lastCx = x2; lastCy = y2; haveCubic = true; haveQuad = false; cx = x; cy = y;
                            break;
                        }
                        case 'Q':
                        {
                            float qx = N(), qy = N(), x = N(), y = N();
                            if (rel) { qx += cx; qy += cy; x += cx; y += cy; }
                            AddQuad(sink, cx, cy, qx, qy, x, y);
                            lastQx = qx; lastQy = qy; haveQuad = true; haveCubic = false; cx = x; cy = y;
                            break;
                        }
                        case 'T':
                        {
                            float x = N(), y = N(); if (rel) { x += cx; y += cy; }
                            float qx = haveQuad ? 2 * cx - lastQx : cx;
                            float qy = haveQuad ? 2 * cy - lastQy : cy;
                            AddQuad(sink, cx, cy, qx, qy, x, y);
                            lastQx = qx; lastQy = qy; haveQuad = true; haveCubic = false; cx = x; cy = y;
                            break;
                        }
                        case 'A':
                        {
                            float rx = N(), ry = N(), rot = N(), laf = N(), sf = N(), x = N(), y = N();
                            if (rel) { x += cx; y += cy; }
                            AddArc(sink, cx, cy, rx, ry, rot, laf != 0, sf != 0, x, y);
                            cx = x; cy = y; haveCubic = haveQuad = false;
                            break;
                        }
                        case 'Z':
                        {
                            // Z takes no numbers, so a number right after it is invalid path data
                            // (issue #78: "M0 0 Z 1" used to loop forever because nothing was read).
                            if (i < toks.Count && !toks[i].isCmd) return false;
                            sink.Close(); cx = sx; cy = sy;
                            haveCubic = haveQuad = false;
                            break;
                        }
                        default:
                            return false;   // unknown command → bail, use default
                    }
                    if (i == before) return false;   // nothing consumed: never spin on bad data
                }
                return true;
            }
            catch { return false; }
        }

        private static void AddQuad(ISvgPathSink p, float x0, float y0, float qx, float qy, float x, float y)
        {
            // Quadratic → cubic bézier.
            float c1x = x0 + 2f / 3f * (qx - x0), c1y = y0 + 2f / 3f * (qy - y0);
            float c2x = x  + 2f / 3f * (qx - x),  c2y = y  + 2f / 3f * (qy - y);
            p.Bezier(x0, y0, c1x, c1y, c2x, c2y, x, y);
        }

        private static void AddArc(ISvgPathSink path, float x1, float y1, float rx, float ry,
                                   float phiDeg, bool largeArc, bool sweep, float x2, float y2)
        {
            if (rx == 0 || ry == 0) { path.Line(x1, y1, x2, y2); return; }
            rx = Math.Abs(rx); ry = Math.Abs(ry);
            double phi = phiDeg * Math.PI / 180.0;
            double cosP = Math.Cos(phi), sinP = Math.Sin(phi);
            double dx = (x1 - x2) / 2.0, dy = (y1 - y2) / 2.0;
            double x1p =  cosP * dx + sinP * dy;
            double y1p = -sinP * dx + cosP * dy;
            double rx2 = rx * rx, ry2 = ry * ry, x1p2 = x1p * x1p, y1p2 = y1p * y1p;
            double lambda = x1p2 / rx2 + y1p2 / ry2;
            if (lambda > 1) { double s = Math.Sqrt(lambda); rx = (float)(rx * s); ry = (float)(ry * s); rx2 = rx * rx; ry2 = ry * ry; }
            double sign = (largeArc != sweep) ? 1 : -1;
            double num = rx2 * ry2 - rx2 * y1p2 - ry2 * x1p2;
            if (num < 0) num = 0;
            double co = sign * Math.Sqrt(num / (rx2 * y1p2 + ry2 * x1p2));
            double cxp =  co * rx * y1p / ry;
            double cyp = -co * ry * x1p / rx;
            double cx = cosP * cxp - sinP * cyp + (x1 + x2) / 2.0;
            double cy = sinP * cxp + cosP * cyp + (y1 + y2) / 2.0;
            double th1 = AngleBetween(1, 0, (x1p - cxp) / rx, (y1p - cyp) / ry);
            double dth = AngleBetween((x1p - cxp) / rx, (y1p - cyp) / ry, (-x1p - cxp) / rx, (-y1p - cyp) / ry);
            if (!sweep && dth > 0) dth -= 2 * Math.PI;
            else if (sweep && dth < 0) dth += 2 * Math.PI;

            int segs = Math.Max(1, (int)Math.Ceiling(Math.Abs(dth) / (Math.PI / 2)));
            double delta = dth / segs;
            double t = 8.0 / 3.0 * Math.Sin(delta / 4) * Math.Sin(delta / 4) / Math.Sin(delta / 2);
            double px = x1, py = y1;
            for (int s = 0; s < segs; s++)
            {
                double a1 = th1 + s * delta, a2 = th1 + (s + 1) * delta;
                double cosA1 = Math.Cos(a1), sinA1 = Math.Sin(a1), cosA2 = Math.Cos(a2), sinA2 = Math.Sin(a2);
                double ex = cosP * rx * cosA2 - sinP * ry * sinA2 + cx;
                double ey = sinP * rx * cosA2 + cosP * ry * sinA2 + cy;
                double d1x = -rx * cosP * sinA1 - ry * sinP * cosA1;
                double d1y = -rx * sinP * sinA1 + ry * cosP * cosA1;
                double d2x = -rx * cosP * sinA2 - ry * sinP * cosA2;
                double d2y = -rx * sinP * sinA2 + ry * cosP * cosA2;
                path.Bezier((float)px, (float)py,
                               (float)(px + t * d1x), (float)(py + t * d1y),
                               (float)(ex - t * d2x), (float)(ey - t * d2y),
                               (float)ex, (float)ey);
                px = ex; py = ey;
            }
        }

        private static double AngleBetween(double ux, double uy, double vx, double vy)
        {
            double dot = ux * vx + uy * vy;
            double len = Math.Sqrt((ux * ux + uy * uy) * (vx * vx + vy * vy));
            double a = Math.Acos(Math.Max(-1, Math.Min(1, len == 0 ? 1 : dot / len)));
            return (ux * vy - uy * vx < 0) ? -a : a;
        }

        private static List<(bool isCmd, char cmd, float num)> Tokenize(string d)
        {
            var list = new List<(bool, char, float)>();
            int i = 0, n = d.Length;
            while (i < n)
            {
                char c = d[i];
                if (char.IsWhiteSpace(c) || c == ',') { i++; continue; }
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) { list.Add((true, c, 0f)); i++; continue; }

                int start = i;
                if (c == '+' || c == '-') i++;
                bool dot = false, exp = false;
                while (i < n)
                {
                    char q = d[i];
                    if (q >= '0' && q <= '9') i++;
                    else if (q == '.' && !dot && !exp) { dot = true; i++; }
                    else if ((q == 'e' || q == 'E') && !exp) { exp = true; i++; if (i < n && (d[i] == '+' || d[i] == '-')) i++; }
                    else break;
                }
                if (i == start) { i++; continue; }   // no progress → skip a stray char
                if (float.TryParse(d.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                    list.Add((false, '\0', val));
            }
            return list;
        }

        // ── Self-test (run via `MasselGUARDcli selftest`) ─────────────────────

        private sealed class CountSink : ISvgPathSink
        {
            public int Figures, Lines, Beziers, Closes;
            public void StartFigure() => Figures++;
            public void Line(float x1, float y1, float x2, float y2) => Lines++;
            public void Bezier(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3) => Beziers++;
            public void Close() => Closes++;
        }

        /// <summary>Parser cases, including the hang of issue #78. Each case runs on a worker
        /// with a time limit, so a regression shows up as a failure instead of a hung selftest.</summary>
        public static (int passed, int failed, List<string> failures) RunSelfTest()
        {
            int pass = 0, fail = 0;
            var failures = new List<string>();

            void Case(string name, string? d, bool wantOk, Func<CountSink, bool>? shape = null)
            {
                var sink = new CountSink();
                bool ok = false;
                var task = System.Threading.Tasks.Task.Run(() => ok = Read(d, sink));
                if (!task.Wait(TimeSpan.FromSeconds(2)))
                { fail++; failures.Add($"{name}: did not finish (endless loop)"); return; }
                if (ok != wantOk)
                { fail++; failures.Add($"{name}: got {(ok ? "accepted" : "refused")}, want {(wantOk ? "accepted" : "refused")}"); return; }
                if (ok && shape != null && !shape(sink))
                { fail++; failures.Add($"{name}: figures {sink.Figures}, lines {sink.Lines}, beziers {sink.Beziers}, closes {sink.Closes}"); return; }
                pass++;
            }

            Case("empty",                 "",                 false);
            Case("null",                  null,               false);
            Case("triangle",              "M0 0 L10 0 L5 8 Z", true, s => s.Figures == 1 && s.Lines == 2 && s.Closes == 1);
            Case("implicit-lineto",       "M0 0 10 0 5 8z",   true, s => s.Lines == 2 && s.Closes == 1);
            Case("two-subpaths",          "M0 0 H4 V4 Z M6 6 h2 v2 z", true, s => s.Figures == 2 && s.Lines == 4 && s.Closes == 2);
            Case("cubic-smooth",          "M0 0 C1 1 2 1 3 0 S5 -1 6 0", true, s => s.Beziers == 2);
            Case("quad-smooth",           "M0 0 Q1 1 2 0 T4 0", true, s => s.Beziers == 2);
            Case("arc",                   "M2 12 A10 10 0 0 1 22 12", true, s => s.Beziers >= 2);
            Case("z-then-number",         "M0 0 Z 1",         false);   // issue #78
            Case("z-then-pair",           "M0 0 L1 1 Z 1 2",  false);
            Case("rel-z-then-number",     "m0 0 l1 1 z 5",    false);
            Case("number-first",          "1 2 3",            false);
            Case("unknown-command",       "M0 0 X1 1",        false);
            Case("missing-numbers",       "M0 0 L1",          false);
            Case("z-then-command",        "M0 0 L1 1 Z M2 2 L3 3", true, s => s.Figures == 2 && s.Closes == 1);
            return (pass, fail, failures);
        }
    }
}

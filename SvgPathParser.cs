using System.Drawing.Drawing2D;
using MasselGUARD.Services;

namespace MasselGUARD
{
    /// <summary>
    /// SVG path data ("d" attribute) → GDI+ <see cref="GraphicsPath"/>, used to render a
    /// theme-supplied DNS badge silhouette. The parsing is <see cref="SvgPathReader"/> (pure,
    /// selftested); this only draws its steps. Returns null on empty/invalid input so callers
    /// can fall back to a built-in default.
    /// </summary>
    internal static class SvgPathParser
    {
        public static GraphicsPath? Parse(string? d)
        {
            var sink = new GdiSink();
            if (!SvgPathReader.Read(d, sink)) { sink.Path.Dispose(); return null; }
            return sink.Path;
        }

        private sealed class GdiSink : ISvgPathSink
        {
            public GraphicsPath Path { get; } = new();
            public void StartFigure() => Path.StartFigure();
            public void Line(float x1, float y1, float x2, float y2) => Path.AddLine(x1, y1, x2, y2);
            public void Bezier(float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
                => Path.AddBezier(x0, y0, x1, y1, x2, y2, x3, y3);
            public void Close() => Path.CloseFigure();
        }
    }
}

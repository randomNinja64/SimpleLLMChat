using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    // Model output is data only. Never load XAML, HTML, links or external resources.
    internal sealed partial class Diagram
    {
        internal const int MaxSource = 50000, MaxEdges = 5000, MaxNodes = 10000, MaxDepth = 100;
        private int work = 1500000;
        private readonly Brush ink, paper;
        private readonly Typeface font;
        private readonly double size;
        private DrawingContext dc;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

        private Diagram(Brush foreground, Brush background, FontFamily family, double fontSize)
        {
            ink = foreground;
            paper = background;
            font = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            size = fontSize;
        }

        private static void Require(bool valid)
        {
            if (!valid) throw new FormatException("Unsupported or invalid Mermaid syntax.");
        }

        private void Spend(int count)
        {
            work -= count;
            Require(work >= 0);
        }

        internal static DrawingImage Render(string source, Brush foreground, Brush background,
            FontFamily family, double fontSize)
        {
            Require(source.Length <= MaxSource);
            var lines = source.Split('\n').Select(x => x.Trim())
                .Where(x => x.Length > 0 && !x.StartsWith("%%")).ToList();
            if (lines.FirstOrDefault() == "---")
            {
                int end = lines.IndexOf("---", 1);
                Require(end > 0);
                lines.RemoveRange(0, end + 1);
            }
            Require(lines.Count > 0);
            var d = new Diagram(foreground, background, family, fontSize);
            var group = new DrawingGroup();
            using (d.dc = group.Open())
            {
                string type = Regex.Match(lines[0], @"^[\w-]+").Value;
                switch (type)
                {
                    case "pie": d.Pie(lines); break;
                    case "xychart":
                    case "xychart-beta": d.Chart(lines); break;
                    case "sequenceDiagram": d.Sequence(lines); break;
                    case "graph":
                    case "flowchart":
                    case "stateDiagram":
                    case "stateDiagram-v2":
                    case "classDiagram":
                    case "erDiagram": d.Graph(lines, type); break;
                    default: throw new NotSupportedException("Unsupported Mermaid diagram type.");
                }
            }
            var bounds = group.Bounds;
            Require(!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0);
            bounds.Inflate(10, 10);
            group.Children.Insert(0, new GeometryDrawing(background, null, new RectangleGeometry(bounds)));
            var image = new DrawingImage(group);
            if (image.CanFreeze) image.Freeze();
            return image;
        }

        private static string Clean(string text)
        {
            return Regex.Replace(text.Trim().Trim('"', '\x60'), @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        }

        private FormattedText Text(string text, double wrap = 320)
        {
            Spend(text.Length + 1);
            return new FormattedText(text, Invariant, FlowDirection.LeftToRight, font, size, ink)
            { MaxTextWidth = wrap };
        }

        private void Label(string text, double x, double y, bool mask = false, double wrap = 320)
        {
            if (text.Length == 0) return;
            var t = Text(text, wrap);
            var p = new Point(x - t.Width / 2, y - t.Height / 2);
            if (mask) dc.DrawRectangle(paper, null, new Rect(p.X - 2, p.Y, t.Width + 4, t.Height));
            dc.DrawText(t, p);
        }

        private Pen Stroke(bool dashed = false)
        {
            var pen = new Pen(ink, 1.5);
            if (dashed) pen.DashStyle = DashStyles.Dash;
            return pen;
        }

        private void Line(double x, double y, double x2, double y2, bool dashed = false, Brush color = null)
        {
            dc.DrawLine(color == null ? Stroke(dashed) : new Pen(color, 2.5), new Point(x, y), new Point(x2, y2));
        }

        private void Polygon(Brush fill, params Point[] points)
        {
            var path = new StreamGeometry();
            using (var ctx = path.Open())
            {
                ctx.BeginFigure(points[0], true, true);
                ctx.PolyLineTo(points.Skip(1).ToArray(), true, false);
            }
            dc.DrawGeometry(fill, Stroke(), path);
        }

        private void Arrow(Point tip, Point from, bool hollow = false, bool diamond = false)
        {
            var v = from - tip;
            if (v.Length < 0.01) return;
            v.Normalize();
            var side = new Vector(v.Y, -v.X) * 5;
            var a = tip + v * 10;
            if (diamond) Polygon(hollow ? paper : ink, tip, a + side, tip + v * 20, a - side);
            else Polygon(hollow ? paper : ink, tip, a + side, a - side);
        }
    }
}

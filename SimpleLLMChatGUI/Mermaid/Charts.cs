using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    internal sealed partial class Diagram
    {
        private Brush Accent(int i)
        {
            Brush[] colors = { Brushes.SteelBlue, Brushes.DarkOrange, Brushes.MediumSeaGreen,
                Brushes.MediumPurple, Brushes.IndianRed, Brushes.Goldenrod, Brushes.DarkTurquoise };
            Color c = ((SolidColorBrush)colors[i % colors.Length]).Color;
            Color f = (ink as SolidColorBrush ?? Brushes.Black).Color;
            return new SolidColorBrush(Color.FromRgb((byte)((3 * c.R + f.R) / 4),
                (byte)((3 * c.G + f.G) / 4), (byte)((3 * c.B + f.B) / 4)));
        }

        private static double Number(string token)
        {
            double n = double.Parse(token.Trim(), System.Globalization.NumberStyles.Float, Invariant);
            Require(!double.IsInfinity(n) && !double.IsNaN(n));
            return n;
        }

        private void Pie(List<string> lines)
        {
            var slices = new List<KeyValuePair<string, double>>();
            string title = "";
            bool data = lines[0].StartsWith("pie showData");
            lines[0] = lines[0].Substring(data ? 12 : 3).Trim();
            foreach (var line in lines)
            {
                if (line == "") continue;
                if (line.StartsWith("title ")) { title = Clean(line.Substring(6)); continue; }
                var m = Regex.Match(line, "^\"([^\"]+)\"\\s*:\\s*(.+)$");
                Require(m.Success);
                double n = Number(m.Groups[2].Value);
                Require(n >= 0);
                slices.Add(new KeyValuePair<string, double>(m.Groups[1].Value, n));
            }
            double total = slices.Sum(p => p.Value);
            Require(total > 0 && !double.IsInfinity(total));
            Label(title, 120, -15);
            double angle = -Math.PI / 2, y = 0;
            Point start = new Point(120, 10);
            // Miter joins on narrow slices can spike past the center.
            var border = new Pen(paper, 1) { LineJoin = PenLineJoin.Round };
            for (int i = 0; i < slices.Count; ++i)
            {
                var item = slices[i];
                double ratio = item.Value / total;
                angle += ratio * 2 * Math.PI;
                var end = new Point(120 + 110 * Math.Cos(angle), 120 + 110 * Math.Sin(angle));
                var color = Accent(i);
                if (ratio == 1) dc.DrawEllipse(color, Stroke(), new Point(120, 120), 110, 110);
                else if (ratio > 0)
                {
                    var shape = new StreamGeometry();
                    using (var ctx = shape.Open())
                    {
                        ctx.BeginFigure(new Point(120, 120), true, true);
                        ctx.LineTo(start, true, false);
                        ctx.ArcTo(end, new Size(110, 110), 0, ratio > .5, SweepDirection.Clockwise, true, false);
                    }
                    dc.DrawGeometry(color, border, shape);
                }
                start = end;
                var label = Text(item.Key + "  " + ratio.ToString("P1", Invariant)
                    + (data ? " (" + item.Value.ToString(Invariant) + ")" : ""));
                dc.DrawRectangle(color, null, new Rect(245, y + 3, size, size));
                dc.DrawText(label, new Point(255 + size, y));
                y += label.Height + 7;
            }
        }

        private void Chart(List<string> lines)
        {
            Require(lines[0] == "xychart" || lines[0] == "xychart-beta");
            string title = "", xTitle = "", yTitle = "";
            string[] ticks = null;
            double? min = null, max = null, xMin = null, xMax = null;
            var series = new List<KeyValuePair<string, double[]>>();
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("title ")) { title = Clean(line.Substring(6)); continue; }
                var m = Regex.Match(line, @"^(x-axis|y-axis|bar|line)\s*(?:""([^""]*)""\s*)?(.*)$");
                Require(m.Success);
                string key = m.Groups[1].Value, arg = m.Groups[3].Value;
                if (key == "x-axis") xTitle = m.Groups[2].Value;
                if (key == "y-axis") yTitle = m.Groups[2].Value;
                if (arg.StartsWith("[") && arg.EndsWith("]"))
                {
                    var parts = arg.Substring(1, arg.Length - 2).Split(',');
                    if (key == "x-axis") ticks = parts.Select(Clean).ToArray();
                    else
                    {
                        Require(key == "bar" || key == "line");
                        series.Add(new KeyValuePair<string, double[]>(key, parts.Select(Number).ToArray()));
                    }
                }
                else
                {
                    Require(key.EndsWith("axis"));
                    if (arg == "") continue;
                    var ends = Regex.Split(arg, "-->");
                    Require(ends.Length == 2);
                    double a = Number(ends[0]), b = Number(ends[1]);
                    Require(a < b && !double.IsInfinity(b - a));
                    if (key == "x-axis") { xMin = a; xMax = b; }
                    else { min = a; max = b; }
                }
            }
            Require(series.Count > 0);
            int count = series[0].Value.Length;
            Require(series.All(s => s.Value.Length == count) && (ticks == null || ticks.Length == count));
            double low = series.Min(s => s.Value.Min()), high = series.Max(s => s.Value.Max());
            double lo = min ?? Math.Min(low, 0), hi = max ?? Math.Max(high, 0);
            if (lo == hi) hi++;
            Require(low >= lo && high <= hi && !double.IsInfinity(hi - lo));
            double step = Math.Max(50, 440.0 / count), width = step * count, height = Math.Max(200, 12 * size);
            Func<double, double> y = v => height * ((hi - v) / (hi - lo));
            Label(title, width / 2, -Text(title).Height / 2 - 10);
            var axis = Text(yTitle);
            dc.DrawText(axis, new Point(-axis.Width - 10, -axis.Height - size));
            for (int i = 0; i <= 4; i++)
            {
                double v = lo + (hi - lo) * (i / 4.0);
                var label = Text(v.ToString("G4", Invariant));
                dc.DrawText(label, new Point(-label.Width - 8, y(v) - label.Height / 2));
                dc.PushOpacity(.25);
                Line(0, y(v), width, y(v));
                dc.Pop();
            }
            double zero = y(Math.Max(lo, Math.Min(hi, 0)));
            Line(0, 0, 0, height);
            Line(0, zero, width, zero);
            double bottom = height;
            for (int i = 0; i < count; i++)
            {
                string tick = ticks != null ? ticks[i] : xMin.HasValue ?
                    (xMin.Value + (xMax.Value - xMin.Value) * (i / (double)Math.Max(1, count - 1))).ToString("G4", Invariant)
                    : (i + 1).ToString();
                var t = Text(tick, step - 4);
                dc.DrawText(t, new Point((i + .5) * step - t.Width / 2, height + 5));
                bottom = Math.Max(bottom, height + 5 + t.Height);
            }
            Label(xTitle, width / 2, bottom + Text(xTitle).Height / 2 + 5);
            int bars = series.Count(s => s.Key == "bar"), bar = 0;
            double bw = step * .75 / Math.Max(1, bars);
            foreach (int index in Enumerable.Range(0, series.Count).OrderBy(i => series[i].Key))
            {
                var s = series[index];
                Brush color = Accent(index);
                for (int i = 0; i < count; i++)
                {
                    double x = (i + .5) * step, value = y(s.Value[i]);
                    if (s.Key == "bar")
                        dc.DrawRectangle(color, null, new Rect(x - step * .375 + bar * bw, Math.Min(zero, value), bw, Math.Abs(zero - value)));
                    else
                    {
                        if (i > 0) Line(x - step, y(s.Value[i - 1]), x, value, false, color);
                        dc.DrawEllipse(color, null, new Point(x, value), 3, 3);
                    }
                }
                if (s.Key == "bar") bar++;
            }
        }
    }
}

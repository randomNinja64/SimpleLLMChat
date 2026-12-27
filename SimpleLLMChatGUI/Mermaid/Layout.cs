using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    internal sealed partial class Diagram
    {
        // Rank acyclic paths first. Break cycles at the next unplaced vertex in source order.
        private void Layout(string direction, bool er)
        {
            var ordered = nodes.Values.ToList();
            var ready = new Queue<Node>(ordered.Where(n => n.Incoming == 0));
            int seed = 0;
            while (seed < ordered.Count)
            {
                if (ready.Count == 0)
                {
                    if (ordered[seed].Incoming >= 0) ready.Enqueue(ordered[seed]);
                    seed++;
                }
                while (ready.Count > 0)
                {
                    var n = ready.Dequeue();
                    n.Incoming = -1;
                    foreach (var child in n.Next)
                    {
                        if (child.Incoming < 0) continue;
                        child.Rank = Math.Max(child.Rank, n.Rank + 1);
                        if (--child.Incoming == 0) ready.Enqueue(child);
                    }
                }
            }
            bool horizontal = direction == "LR" || direction == "RL";
            bool reverse = direction == "BT" || direction == "RL";
            foreach (var n in ordered)
            {
                if (n.Group != "") n.Title = n.Group + "\n" + n.Title;
                var title = Text(n.Title);
                n.W = Math.Max(54, title.Width + 28);
                n.H = title.Height + 22;
                if (n.Members.Count > 0)
                {
                    var members = Text(string.Join("\n", n.Members));
                    n.W = Math.Max(n.W, members.Width + 24);
                    n.H += members.Height + 14;
                }
                if (n.Shape == "{") { n.W *= 1.9; n.H *= 1.8; }
                if (n.Shape == "((") n.H = n.W = Math.Max(n.W, n.H) * 1.2;
                if (n.Shape == "[(") n.H += 14;
            }
            double gap = 64;
            foreach (var e in edges)
            {
                var t = Text(e.Label, 180);
                gap = Math.Max(gap, (horizontal ? t.Width : t.Height) + 48);
            }
            double offset = 0;
            foreach (var layer in ordered.GroupBy(n => n.Rank).OrderBy(g => g.Key))
            {
                double depth = layer.Max(n => horizontal ? n.W : n.H);
                double cross = -(layer.Sum(n => horizontal ? n.H : n.W) + (layer.Count() - 1) * 60) / 2;
                foreach (var n in layer)
                {
                    double span = horizontal ? n.H : n.W;
                    double pos = (offset + depth / 2) * (reverse ? -1 : 1);
                    n.X = horizontal ? pos : cross + span / 2;
                    n.Y = horizontal ? cross + span / 2 : pos;
                    cross += span + 60;
                }
                offset += depth + gap;
            }
            double outside = ordered.Max(n => horizontal ? n.Box.Bottom : n.Box.Right);
            int detours = 0;
            foreach (var e in edges)
            {
                var a = e.A;
                var b = e.B;
                bool detour = b.Rank != a.Rank + 1;
                var points = new List<Point>();
                if (detour)
                {
                    double lane = outside + 40 + 30 * detours++;
                    if (horizontal)
                    {
                        points.Add(new Point(a.X, a.Box.Bottom));
                        points.Add(new Point(a.X, lane));
                        points.Add(new Point(b.X + (a == b ? 22 : 0), lane));
                        points.Add(new Point(b.X + (a == b ? 22 : 0), b.Box.Bottom));
                    }
                    else
                    {
                        points.Add(new Point(a.Box.Right, a.Y));
                        points.Add(new Point(lane, a.Y));
                        points.Add(new Point(lane, b.Y + (a == b ? 14 : 0)));
                        points.Add(new Point(b.Box.Right, b.Y + (a == b ? 14 : 0)));
                    }
                }
                else if (horizontal)
                {
                    points.Add(new Point(reverse ? a.Box.Left : a.Box.Right, a.Y));
                    points.Add(new Point(reverse ? b.Box.Right : b.Box.Left, b.Y));
                }
                else
                {
                    points.Add(new Point(a.X, reverse ? a.Box.Top : a.Box.Bottom));
                    points.Add(new Point(b.X, reverse ? b.Box.Bottom : b.Box.Top));
                }
                for (int i = 1; i < points.Count; i++)
                    dc.DrawLine(Stroke(e.Link.Contains(".")), points[i - 1], points[i]);
                int end = points.Count - 1;
                if (!er)
                {
                    if ("<*o".Contains(e.Link[0])) Arrow(points[0], points[1], e.Link.StartsWith("<|") || e.Link.StartsWith("o"), !e.Link.StartsWith("<"));
                    if (">*o".Contains(e.Link.Last())) Arrow(points[end], points[end - 1], e.Link.EndsWith("|>") || e.Link.EndsWith("o"), !e.Link.EndsWith(">"));
                }
                var mid = points[end / 2] + (points[end / 2 + 1] - points[end / 2]) * .5;
                Label(e.Label, mid.X, mid.Y, true, 180);
                if (er)
                {
                    Cardinality(e.Left, points[0], points[1]);
                    Cardinality(e.Right, points[end], points[end - 1]);
                }
                else
                {
                    Label(e.Left, points[0].X + (horizontal ? 20 : 17), points[0].Y + (horizontal ? -12 : 18), true);
                    Label(e.Right, points[end].X + (horizontal ? -20 : 17), points[end].Y + (horizontal ? -12 : -18), true);
                }
            }
            foreach (var n in ordered)
            {
                var r = n.Box;
                if (n.Shape == "{") Polygon(paper, new Point(n.X, r.Top), new Point(r.Right, n.Y), new Point(n.X, r.Bottom), new Point(r.Left, n.Y));
                else if (n.Shape == "{{") Polygon(paper, new Point(r.Left, n.Y), new Point(r.Left + 10, r.Top),
                    new Point(r.Right - 10, r.Top), new Point(r.Right, n.Y), new Point(r.Right - 10, r.Bottom), new Point(r.Left + 10, r.Bottom));
                else if (n.Shape == "((") dc.DrawEllipse(paper, Stroke(), new Point(n.X, n.Y), n.W / 2, n.H / 2);
                else
                {
                    double radius = n.Shape == "([" ? n.H / 2 : n.Shape == "(" ? 10 : 2;
                    dc.DrawRoundedRectangle(paper, Stroke(), r, radius, radius);
                    if (n.Shape == "[(") dc.DrawEllipse(paper, Stroke(), new Point(n.X, r.Top + 5), n.W / 2, 5);
                }
                if (n.Members.Count == 0) Label(n.Title, n.X, n.Y);
                else
                {
                    double h = Text(n.Title).Height + 18;
                    Label(n.Title, n.X, r.Top + h / 2);
                    Line(r.Left, r.Top + h, r.Right, r.Top + h);
                    dc.DrawText(Text(string.Join("\n", n.Members)), new Point(r.Left + 12, r.Top + h + 8));
                }
            }
        }

        private void Cardinality(string symbol, Point tip, Point other)
        {
            var v = other - tip;
            if (v.Length < 1) return;
            v.Normalize();
            var side = new Vector(v.Y, -v.X) * 6;
            if (symbol.Contains("{") || symbol.Contains("}"))
            {
                dc.DrawLine(Stroke(), tip + side, tip + v * 11);
                dc.DrawLine(Stroke(), tip - side, tip + v * 11);
            }
            else dc.DrawLine(Stroke(), tip + v * 7 + side, tip + v * 7 - side);
            if (symbol.Contains("o")) dc.DrawEllipse(paper, Stroke(), tip + v * 17, 4, 4);
            else dc.DrawLine(Stroke(), tip + v * 14 + side, tip + v * 14 - side);
        }
    }
}

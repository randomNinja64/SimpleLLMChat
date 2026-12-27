using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;

namespace SimpleLLMChatGUI
{
    internal sealed partial class Diagram
    {
        private void Sequence(List<string> lines)
        {
            Require(lines[0] == "sequenceDiagram");
            bool numbered = false;
            foreach (var line in lines.Skip(1))
            {
                if (line == "autonumber") { numbered = true; continue; }
                var actor = Regex.Match(line, @"^(?:participant|actor)\s+([\w.-]+)(?:\s+as\s+(.+))?$");
                if (actor.Success)
                {
                    Node n = Get(actor.Groups[1].Value);
                    if (actor.Groups[2].Success) n.Title = Clean(actor.Groups[2].Value);
                    continue;
                }
                var m = Regex.Match(line, @"^([\w.-]+?)\s*(--?>>?|--?x|--?\))\s*[-+]?([\w.-]+)\s*:\s*(.*)$");
                Require(m.Success);
                Connect(Get(m.Groups[1].Value), Get(m.Groups[3].Value), m.Groups[2].Value,
                    (numbered ? (edges.Count + 1) + ". " : "") + m.Groups[4].Value);
            }
            Require(nodes.Count > 0);
            double step = Math.Max(150, nodes.Values.Max(n => Text(n.Title).Width) + 40);
            double h = nodes.Values.Max(n => Text(n.Title).Height) + 18;
            foreach (var e in edges) step = Math.Max(step, Text(e.Label).Width + 36);
            double bottom = h + edges.Sum(e => Text(e.Label).Height + (e.A == e.B ? 60 : 32)) + 20;
            double x = 0;
            foreach (var n in nodes.Values)
            {
                n.X = x;
                Line(x, h, x, bottom, true);
                foreach (double top in new[] { 0.0, bottom })
                {
                    dc.DrawRoundedRectangle(paper, Stroke(), new Rect(x - step / 2 + 8, top, step - 16, h), 5, 5);
                    Label(n.Title, x, top + h / 2);
                }
                x += step;
            }
            double y = h;
            foreach (var e in edges)
            {
                double labelHeight = Text(e.Label).Height;
                y += labelHeight + 32;
                double a = e.A.X, b = e.B.X;
                Label(e.Label, a == b ? a + step / 2 : (a + b) / 2, y - labelHeight / 2 - 7, true);
                bool dashed = e.Link.StartsWith("--");
                if (a == b)
                {
                    Line(a, y, a + 48, y, dashed);
                    Line(a + 48, y, a + 48, y + 28, dashed);
                    a += 48;
                    y += 28;
                }
                Line(a, y, b, y, dashed);
                if (e.Link.EndsWith("x"))
                {
                    Line(b - 4, y - 4, b + 4, y + 4);
                    Line(b - 4, y + 4, b + 4, y - 4);
                }
                else Arrow(new Point(b, y), new Point(a, y), !e.Link.EndsWith(">>"));
            }
        }
    }
}

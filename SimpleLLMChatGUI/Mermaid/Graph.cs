using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;

namespace SimpleLLMChatGUI
{
    internal sealed partial class Diagram
    {
        private sealed class Node
        {
            public string Title, Shape = "[", Group = "";
            public readonly List<string> Members = new List<string>();
            public readonly List<Node> Next = new List<Node>();
            public int Rank, Incoming;
            public double X, Y, W, H;
            public Rect Box { get { return new Rect(X - W / 2, Y - H / 2, W, H); } }
        }

        private sealed class Edge
        {
            public Node A, B;
            public string Link, Label, Left = "", Right = "";
        }

        private readonly Dictionary<string, Node> nodes = new Dictionary<string, Node>();
        private readonly List<Edge> edges = new List<Edge>();
        private string group = "";

        private Node Get(string id)
        {
            Node n;
            if (!nodes.TryGetValue(id, out n))
            {
                Require(nodes.Count < MaxNodes);
                nodes.Add(id, n = new Node { Title = id, Group = group });
            }
            return n;
        }

        private void Connect(Node a, Node b, string link, string label, string left = "", string right = "")
        {
            Require(edges.Count < MaxEdges);
            edges.Add(new Edge { A = a, B = b, Link = link, Label = Clean(label), Left = left, Right = right });
            a.Next.Add(b);
            b.Incoming++;
        }

        private static readonly Regex FlowNode = new Regex(@"\G\s*([\w.]+(?:-[\w.]+)*)(\[\(|\(\(|\{\{|\(\[|\[|\(|\{)?");
        private static readonly Regex FlowLink = new Regex(
            @"\G\s*(?:(--|==|-\.)\s+(\S+(?:\s+\S+)*?)\s+(-->|==>|\.->)|(<?(?:--+|==+|-\.-)>?))(?:\s*\|([^|]*)\|)?\s*");

        private void Flow(string line)
        {
            int pos = 0;
            Node last = null;
            string link = "", label = "";
            while (true)
            {
                var match = FlowNode.Match(line, pos);
                Require(match.Success);
                var n = Get(match.Groups[1].Value);
                pos = match.Index + match.Length;
                string shape = match.Groups[2].Value;
                if (shape != "")
                {
                    string end = shape == "[" ? "]" : shape == "(" ? ")" : shape == "{" ? "}" :
                        shape == "((" ? "))" : shape == "[(" ? ")]" : shape == "([" ? "])" : "}}";
                    int stop = line.IndexOf(end, pos, StringComparison.Ordinal);
                    Require(stop >= pos);
                    n.Shape = shape;
                    n.Title = Clean(line.Substring(pos, stop - pos));
                    pos = stop + end.Length;
                }
                if (last != null) Connect(last, n, link, label);
                if (pos == line.Length) return;
                var edge = FlowLink.Match(line, pos);
                Require(edge.Success);
                last = n;
                pos = edge.Index + edge.Length;
                link = edge.Groups[3].Value + edge.Groups[4].Value;
                label = edge.Groups[2].Value + edge.Groups[5].Value;
            }
        }

        private static IEnumerable<string> Statements(string line)
        {
            int start = 0;
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                if (line[i] == '"') quoted = !quoted;
                if (!quoted && line[i] == ';')
                {
                    yield return line.Substring(start, i - start);
                    start = i + 1;
                }
            }
            yield return line.Substring(start);
        }

        private void Graph(List<string> lines, string type)
        {
            bool flow = type == "flowchart" || type == "graph";
            bool state = type.StartsWith("stateDiagram");
            bool er = type == "erDiagram";
            string direction = "TD";
            Node body = null;
            var groups = new Stack<string>();
            var statements = lines.SelectMany(Statements).Select(l => l.Trim())
                .Where(l => l.Length > 0).ToList();
            string header = statements[0].Substring(type.Length).Trim();
            if (flow && header != "") direction = header;
            else Require(header == "");
            foreach (string line in statements.Skip(1))
            {
                if (body != null)
                {
                    if (line == "}") body = null;
                    else body.Members.Add(line);
                    continue;
                }
                if (Regex.IsMatch(line, @"^(?:style|classDef|linkStyle|click)\s") || (flow && line.StartsWith("class "))) continue;
                if (line.StartsWith("direction ")) { direction = line.Substring(10).Trim(); continue; }
                if (flow)
                {
                    if (line.StartsWith("subgraph "))
                    {
                        Require(groups.Count < MaxDepth);
                        groups.Push(group);
                        string name = line.Substring(9).Trim();
                        int open = name.IndexOf('[');
                        if (open >= 0 && name.EndsWith("]")) name = name.Substring(open + 1, name.Length - open - 2);
                        group = (group == "" ? "" : group + " / ") + Clean(name);
                        Spend(group.Length);
                    }
                    else if (line == "end") { Require(groups.Count > 0); group = groups.Pop(); }
                    else Flow(Regex.Replace(line, @":::[\w-]+", ""));
                    continue;
                }
                if (state)
                {
                    var alias = Regex.Match(line, "^state \"(.+)\" as ([\\w.-]+)$");
                    if (alias.Success) { Get(alias.Groups[2].Value).Title = alias.Groups[1].Value; continue; }
                    var transition = Regex.Match(line, @"^(\[\*\]|[\w.-]+?)\s*-->\s*(\[\*\]|[\w.-]+)(?:\s*:\s*(.*))?$");
                    if (transition.Success)
                    {
                        string a = transition.Groups[1].Value, b = transition.Groups[2].Value;
                        Node from = Get(a == "[*]" ? " Start" : a), to = Get(b == "[*]" ? " End" : b);
                        if (a == "[*]") from.Shape = "((";
                        if (b == "[*]") to.Shape = "((";
                        Connect(from, to, "-->", transition.Groups[3].Value);
                        continue;
                    }
                }
                var entity = Regex.Match(line, @"^(?:class\s+|state\s+)?([\w.]+(?:-[\w.]+)*)\s*(\{)?$");
                if (entity.Success)
                {
                    var n = Get(entity.Groups[1].Value);
                    if (entity.Groups[2].Success) body = n;
                    continue;
                }
                var relation = Regex.Match(line,
                    @"^(\w+)\s*(?:""([^""]*)""\s*)?([<>|*o{}+]{0,2}(?:--|\.\.)[<>|*o{}+]{0,2})(?:\s*""([^""]*)"")?\s*(\w+)(?:\s*:\s*(.*))?$");
                if (relation.Success && !state)
                {
                    var g = relation.Groups;
                    string link = g[3].Value;
                    string[] parts = Regex.Split(link, @"--|\.\.");
                    Require(parts.Length == 2);
                    if (er) Require(Regex.IsMatch(parts[0], @"^(\|\||\|o|\}o|\}\|)$") &&
                        Regex.IsMatch(parts[1], @"^(\|\||o\||o\{|\|\{)$"));
                    Connect(Get(g[1].Value), Get(g[5].Value), link, g[6].Value,
                        er ? parts[0] : g[2].Value, er ? parts[1] : g[4].Value);
                    continue;
                }
                var member = Regex.Match(line, @"^([\w.-]+)\s*:\s*(.+)$");
                Require(member.Success && !er);
                Get(member.Groups[1].Value).Members.Add(member.Groups[2].Value);
            }
            Require(nodes.Count > 0 && body == null && groups.Count == 0);
            Require(new[] { "TD", "TB", "BT", "LR", "RL" }.Contains(direction));
            Layout(direction, er);
        }
    }
}

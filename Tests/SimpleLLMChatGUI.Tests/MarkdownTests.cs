using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    // Capture the viewer request without opening a modal dialog in the renderer tests.
    internal static class ImagePreview
    {
        internal static byte[] LastImage;
        internal static void Open(System.Windows.Controls.Image image, Func<byte[]> getBytes)
        {
            LastImage = getBytes();
        }
    }
}

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// MarkdownHandler, compiled into the tests (the GUI is x86-only): each case renders markdown into a FlowDocument and
    /// compares a compact description of the result. Formatted text reads {format:text},
    /// formats in the order a=url, code, b, i, s.
    /// </summary>
    internal static class MarkdownTests
    {
        public static void Run()
        {
            Case("markdown.bold_contains_italic", "**bold *it* bold**", "{b:bold }{b,i:it}{b: bold}");
            Case("markdown.italic_contains_bold", "*it **bold** it*", "{i:it }{b,i:bold}{i: it}");
            Case("markdown.strike_contains_bold", "~~strike **bold**~~", "{s:strike }{b,s:bold}");
            Case("markdown.bold_italic", "***both*** and ___both___", "{b,i:both} and {b,i:both}");
            Case("markdown.underscores", "__bold__ and _it_", "{b:bold} and {i:it}");
            Case("markdown.snake_case_plain", "snake_case_name and file_path_here", "snake_case_name and file_path_here");
            Case("markdown.spaced_asterisks_plain", "2 * 3 * 4", "2 * 3 * 4");
            Case("markdown.bold_around_bare_url", "**see https://x.com/a**",
                "{b:see }{a=https://x.com/a,b:https://x.com/a}");
            Case("markdown.url_with_underscores", "https://x.com/a_b_c and more",
                "{a=https://x.com/a_b_c:https://x.com/a_b_c} and more");
            Case("markdown.bold_link_text", "[**bold link**](https://x.com)", "{a=https://x.com,b:bold link}");
            Case("markdown.bold_around_link", "**[t](https://x.com)**", "{a=https://x.com,b:t}");
            Case("markdown.bold_italic_around_link", "***[t](https://x.com)***", "{a=https://x.com,b,i:t}");
            Case("markdown.link_in_bold_sentence", "**read [docs](https://x.com) now**",
                "{b:read }{a=https://x.com,b:docs}{b: now}");
            Case("markdown.code_keeps_markers", "`a*b*c` and *it*", "{code:a*b*c} and {i:it}");
            Case("markdown.bold_around_code", "**`code` inside**", "{code,b:code}{b: inside}");
            Case("markdown.code_in_link_text", "[`f()`](https://x.com)", "{a=https://x.com,code:f()}");
            Case("markdown.link_with_parentheses", "[Foo](https://en.wikipedia.org/wiki/Foo_(bar))",
                "{a=https://en.wikipedia.org/wiki/Foo_(bar):Foo}");
            Case("markdown.bare_url_with_parentheses", "see https://en.wikipedia.org/wiki/Foo_(bar).",
                "see {a=https://en.wikipedia.org/wiki/Foo_(bar):https://en.wikipedia.org/wiki/Foo_(bar)}.");
            Case("markdown.bare_url_in_parentheses", "(see https://x.com/a)", "(see {a=https://x.com/a:https://x.com/a})");
            Case("markdown.non_http_link_literal", "[x](javascript:alert(1))", "[x](javascript:alert(1))");
            Case("markdown.private_use_chars_kept", " `c` ", " {code:c} ");
            Case("markdown.header_inline", "## **Bold** title", "h2:{b:Bold} title");
            Case("markdown.unclosed_markers_literal", "**open and *half and ~~none", "**open and *half and ~~none");
            Case("markdown.italic_ends_bold", "**note: *x***", "{b:note: }{b,i:x}");
            Case("markdown.two_spans_one_line", "*a* and **b** and ~~c~~", "{i:a} and {b:b} and {s:c}");

            TestRunner.Run("markdown.many_stray_asterisks_fast", () =>
            {
                string line = string.Join(" ", Enumerable.Repeat("a * b ** c", 400).ToArray());
                var sw = System.Diagnostics.Stopwatch.StartNew();
                OnSta(() => Describe(Render(line)));
                TestAssert.True(sw.ElapsedMilliseconds < 2000, "rendered in " + sw.ElapsedMilliseconds + " ms");
            });

            Case("markdown.tilde_fence", "~~~\n**not bold**\n~~~\n*it*", "\ncode:**not bold**\n\n{i:it}");
            Case("markdown.tilde_inside_backtick_fence", "```\n~~~\nstill code\n```", "\ncode:~~~\ncode:still code\n");
            Case("markdown.backtick_fence_info", "```python\nx = 1\n```", "\ncode:x = 1\n");

            Case("markdown.table_cells",
                "| A | B |\n|---|---|\n| **x** | [l](https://x.com) |",
                "table\n|A|B|\n|{b:x}|{a=https://x.com:l}|");

            TestRunner.Run("markdown.mermaid_render", () => OnSta(() =>
            {
                foreach (string source in new[] {
                    "flowchart TD\nA[Start] --> B{OK?}\nB -->|No| A\nB -->|Yes| C[End]",
                    "graph LR; A-->B-->C",
                    "stateDiagram-v2\n[*] --> Idle\nIdle --> Active : start\nActive --> [*]",
                    "sequenceDiagram\nparticipant A as Alice\nA->>B: Hello\nB-->>A: Hi",
                    "classDiagram\nclass A {\n+Run()\n}\nA \"1\" --> \"*\" B",
                    "erDiagram\nUSER ||--o{ SESSION : owns",
                    "pie showData\ntitle Usage\n\"Free\" : 10\n\"Used\" : 12",
                    "xychart-beta\nx-axis [Jan,Feb]\ny-axis \"Usage\" 0 --> 10\nbar [3,4]\nline [4,5]"
                })
                {
                    var image = Diagram.Render(source,System.Windows.Media.Brushes.White,
                        System.Windows.Media.Brushes.Black,new System.Windows.Media.FontFamily("Arial"),14);
                    TestAssert.True(image.Width > 0 && image.Height > 0,source);
                    TestAssert.True(((DrawingGroup)image.Drawing).Children.Count > 1, source);
                }
                return true;
            }));

            TestRunner.Run("markdown.mermaid_pie_center", () => OnSta(() =>
            {
                var image = Diagram.Render("pie\n\"Windows\":36.2\n\"Android\":31.9\n\"iOS\":19.4\n" +
                    "\"macOS\":9.6\n\"Linux\":2.2\n\"Other\":0.7", Brushes.Black, Brushes.White,
                    new FontFamily("Arial"), 12);
                var wedges = ((DrawingGroup)image.Drawing).Children.OfType<GeometryDrawing>()
                    .Where(d => d.Geometry is StreamGeometry).ToList();
                TestAssert.True(wedges.Count == 6, "Expected six pie slices");
                TestAssert.True(wedges.All(d => !d.Geometry.StrokeContains(d.Pen, new Point(120, 123))),
                    "Slice borders should not extend below the center into Android");
                return true;
            }));

            TestRunner.Run("markdown.mermaid_fences", () => OnSta(() =>
            {
                foreach (bool markdown in new[] {true,false})
                foreach (bool enabled in new[] {true,false})
                {
                    var doc = new FlowDocument();
                    foreach (string line in "**before**\n~~~mermaid\ngraph LR\nA-->B\n~~~\n```mermaid\npie\n\"x\" : 1\n```\n```mermaid\ninvalid\n```\n~~~mermaid\ngraph TD\nA-->B".Split('\n'))
                        doc.Blocks.Add(new Paragraph(new Run(line)));
                    int processed = 0;
                    MarkdownHandler.FormatChat(doc,ref processed,markdown,enabled);
                    MarkdownHandler.FormatChat(doc,ref processed,markdown,enabled);
                    TestAssert.Equal(enabled ? 2 : 0,doc.Blocks.OfType<BlockUIContainer>().Count(),"complete valid diagrams");
                    if (!markdown) TestAssert.Contains(Describe(doc),"**before**","plain text");
                    TestAssert.Contains(Describe(doc),"invalid","source fallback");
                }
                return true;
            }));

            TestRunner.Run("markdown.mermaid_theme", () => OnSta(() =>
            {
                var doc = new FlowDocument();
                foreach (string line in new[] { "You: ~~~mermaid", "graph TD", "A --> B", "~~~" })
                    doc.Blocks.Add(new Paragraph(new Run(line)));
                doc.Blocks.Add(new Paragraph(new Run("after")));
                int processed = 0;
                MarkdownHandler.FormatChat(doc, ref processed, true, true);
                var view = (MermaidView)doc.Blocks.OfType<BlockUIContainer>().Single().Child;
                view.Resources["ChatBackgroundColorBrush"] = System.Windows.Media.Brushes.Navy;
                view.Resources["ChatTextColorBrush"] = System.Windows.Media.Brushes.Yellow;
                ImagePreview.LastImage = null;
                var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent };
                view.RaiseEvent(click);
                TestAssert.True(click.Handled, "diagram handled the click");
                using (var stream = new MemoryStream(ImagePreview.LastImage))
                {
                    var frame = System.Windows.Media.Imaging.BitmapFrame.Create(stream);
                    TestAssert.True(frame.PixelWidth > 0 && frame.PixelHeight > 0, "viewer PNG");
                }
                var drawing = (DrawingGroup)((DrawingImage)view.Source).Drawing;
                var shapes = drawing.Children.OfType<GeometryDrawing>();
                TestAssert.True(shapes.Any(s => s.Brush is SolidColorBrush &&
                    ((SolidColorBrush)s.Brush).Color == Colors.Navy), "chat background");
                TestAssert.True(shapes.Any(s => s.Pen != null && s.Pen.Brush is SolidColorBrush &&
                    ((SolidColorBrush)s.Pen.Brush).Color == Colors.Yellow), "chat foreground");
                TestAssert.Contains(Describe(doc), "You:", "kept speaker");
                TestAssert.Contains(Describe(doc), "after", "kept trailing text");
                return true;
            }));

            TestRunner.Run("markdown.mermaid_limits", () => OnSta(() =>
            {
                foreach (string source in new[] {
                    "graph TD\nA[" + new string('a', 50000) + "]",
                    "graph TD\n" + string.Concat(Enumerable.Repeat("A-->B\n", 5001)),
                    "graph TD\n" + string.Concat(Enumerable.Repeat("subgraph x\n", 101)) +
                        "A-->B\n" + string.Concat(Enumerable.Repeat("end\n", 101)),
                    "pie\n\"bad\" : NaN",
                    "xychart\nx-axis [a,b]\nbar [1]"
                })
                {
                    bool rejected = false;
                    try
                    {
                        Diagram.Render(source, System.Windows.Media.Brushes.Black, System.Windows.Media.Brushes.White,
                            new System.Windows.Media.FontFamily("Arial"), 12);
                    }
                    catch (FormatException) { rejected = true; }
                    TestAssert.True(rejected, "reject " + source.Substring(0, 12));
                }
                return true;
            }));

            TestRunner.Run("markdown.table_width_uses_display_text", () =>
            {
                double[] widths = OnSta(() =>
                {
                    FlowDocument doc = Render("| A | B |\n|---|---|\n| [ab](https://example.com/a/very/long/path/here) | abcdefghij |");
                    Table table = doc.Blocks.OfType<Table>().Single();
                    return table.Columns.Select(c => c.Width.Value).ToArray();
                });
                TestAssert.True(widths[0] < widths[1],
                    "link column narrower than text column: " + string.Join(", ", widths.Select(w => w.ToString()).ToArray()));
            });

            TestRunner.Run("markdown.rule_follows_theme", () =>
            {
                string kind = OnSta(() =>
                {
                    FlowDocument doc = Render("---");
                    object value = doc.Blocks.FirstBlock.ReadLocalValue(Block.BorderBrushProperty);
                    return value == null ? "null" : value.GetType().Name;
                });
                TestAssert.Contains(kind, "ResourceReference", "border brush is a theme resource reference");
            });
        }

        private static void Case(string name, string markdown, string expected)
        {
            TestRunner.Run(name, () =>
            {
                string actual = OnSta(() => Describe(Render(markdown)));
                TestAssert.Equal(expected, actual, "rendered " + markdown.Replace("\n", "\\n"));
            });
        }

        /// <summary>One paragraph per line, as the chat view builds them, then the markdown pass.</summary>
        private static FlowDocument Render(string markdown)
        {
            var doc = new FlowDocument();
            foreach (string line in markdown.Split('\n'))
                doc.Blocks.Add(new Paragraph(new Run(line)));
            int processed = 0;
            MarkdownHandler.ProcessMarkdown(doc, ref processed);
            return doc;
        }

        private static string Describe(FlowDocument doc)
        {
            var lines = new List<string>();
            foreach (Block block in doc.Blocks)
            {
                Paragraph paragraph = block as Paragraph;
                if (paragraph != null)
                {
                    lines.Add(DescribeParagraph(paragraph));
                    continue;
                }

                Table table = block as Table;
                if (table != null)
                {
                    lines.Add("table");
                    foreach (TableRow row in table.RowGroups.SelectMany(g => g.Rows))
                        lines.Add("|" + string.Join("|", row.Cells.Select(c =>
                            string.Join("<br>", c.Blocks.OfType<Paragraph>().Select(DescribeInlines).ToArray())).ToArray()) + "|");
                    continue;
                }

                lines.Add("[" + block.GetType().Name + "]");
            }
            return string.Join("\n", lines.ToArray());
        }

        private static string DescribeParagraph(Paragraph paragraph)
        {
            string prefix = "";
            if (paragraph.Tag is int)
                prefix = "h" + (int)paragraph.Tag + ":";
            else if (paragraph.ReadLocalValue(TextElement.FontFamilyProperty) != DependencyProperty.UnsetValue)
                prefix = "code:";
            return prefix + DescribeInlines(paragraph);
        }

        private static string DescribeInlines(Paragraph paragraph)
        {
            var sb = new StringBuilder();
            string currentKey = null;
            var text = new StringBuilder();
            foreach (Run run in LeafRuns(paragraph.Inlines))
            {
                string key = FormatKey(run);
                if (key != currentKey)
                {
                    Flush(sb, currentKey, text);
                    currentKey = key;
                }
                text.Append(run.Text);
            }
            Flush(sb, currentKey, text);
            return sb.ToString();
        }

        private static void Flush(StringBuilder sb, string key, StringBuilder text)
        {
            if (text.Length == 0)
                return;
            sb.Append(string.IsNullOrEmpty(key) ? text.ToString() : "{" + key + ":" + text + "}");
            text.Clear();
        }

        private static IEnumerable<Run> LeafRuns(InlineCollection inlines)
        {
            foreach (Inline inline in inlines)
            {
                Run run = inline as Run;
                if (run != null)
                {
                    yield return run;
                    continue;
                }
                Span span = inline as Span;
                if (span != null)
                    foreach (Run inner in LeafRuns(span.Inlines))
                        yield return inner;
            }
        }

        /// <summary>Formatting from the run up to (not including) its paragraph; the nearest local value wins.</summary>
        private static string FormatKey(Run run)
        {
            string link = null;
            bool code = false, strike = false;
            FontWeight? weight = null;
            FontStyle? style = null;

            for (DependencyObject node = run; node != null && !(node is Paragraph); node = LogicalTreeHelper.GetParent(node))
            {
                Hyperlink hyperlink = node as Hyperlink;
                if (hyperlink != null && link == null)
                    link = hyperlink.NavigateUri.OriginalString;
                if (node is Span && !(node is Hyperlink) &&
                    node.ReadLocalValue(TextElement.FontFamilyProperty) != DependencyProperty.UnsetValue)
                    code = true;
                if (weight == null && node.ReadLocalValue(TextElement.FontWeightProperty) != DependencyProperty.UnsetValue)
                    weight = (FontWeight)node.GetValue(TextElement.FontWeightProperty);
                if (style == null && node.ReadLocalValue(TextElement.FontStyleProperty) != DependencyProperty.UnsetValue)
                    style = (FontStyle)node.GetValue(TextElement.FontStyleProperty);
                TextDecorationCollection decorations = node.ReadLocalValue(Inline.TextDecorationsProperty) as TextDecorationCollection;
                if (decorations != null && decorations.Any(d => d.Location == TextDecorationLocation.Strikethrough))
                    strike = true;
            }

            var parts = new List<string>();
            if (link != null) parts.Add("a=" + link);
            if (code) parts.Add("code");
            if (weight == FontWeights.Bold) parts.Add("b");
            if (style == FontStyles.Italic) parts.Add("i");
            if (strike) parts.Add("s");
            return string.Join(",", parts.ToArray());
        }

        /// <summary>WPF content elements need an STA thread.</summary>
        private static T OnSta<T>(Func<T> func)
        {
            T result = default(T);
            Exception error = null;
            var thread = new Thread(() =>
            {
                try { result = func(); }
                catch (Exception ex) { error = ex; }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error is TestSkipException || error is TestFailureException)
                throw error;
            if (error != null)
                throw new TestFailureException(error.GetType().Name + ": " + error.Message);
            return result;
        }
    }
}

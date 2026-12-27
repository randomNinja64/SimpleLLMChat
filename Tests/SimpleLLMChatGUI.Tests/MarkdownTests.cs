using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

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
            TestRunner.Run("gui.image_preview", () => OnSta(() =>
            {
                var source = BitmapSource.Create(1200, 800, 96, 96,
                    System.Windows.Media.PixelFormats.Gray8, null, new byte[1200 * 800], 1200);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(source));
                using (var stream = new MemoryStream())
                {
                    encoder.Save(stream);
                    var preview = ImagePreview.Create(Convert.ToBase64String(stream.ToArray()));
                    preview.Measure(new Size(900, double.PositiveInfinity));
                    TestAssert.True(Math.Abs(preview.DesiredSize.Width - 600) < 0.01 && preview.DesiredSize.Height == 400, "height cap");
                    preview.Measure(new Size(300, double.PositiveInfinity));
                    TestAssert.True(Math.Abs(preview.DesiredSize.Height - 200) < 0.01 && preview.DesiredSize.Width == 300, "narrow chat");

                    Window viewer = ImagePreview.CreateViewer(null, stream.ToArray());
                    var scroll = ((DockPanel)viewer.Content).Children.OfType<ScrollViewer>().Single();
                    var image = (Image)scroll.Content;
                    Action click = () => image.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                        { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
                    click();
                    TestAssert.True(image.Width == 1200 && image.Height == 800, "full resolution");
                    TestAssert.True(scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto, "scrollable");
                    click();
                    TestAssert.True(double.IsNaN(image.Width) && double.IsNaN(image.Height), "fit again");
                    viewer.Close();
                }
                var gif = ImagePreview.Create("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
                gif.Measure(new Size(900, 600));
                TestAssert.True(gif.DesiredSize == new Size(1, 1), "small GIF stays small " + gif.DesiredSize);
                TestAssert.True(ImagePreview.Create("AQID") is TextBlock, "bad image fallback");
                return true;
            }));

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

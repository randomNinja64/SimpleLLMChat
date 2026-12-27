using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Kept the same as NyoCoder's MarkdownHandler apart from the app-specific block at the
    /// end of the class; change both together. C# 4 style, as NyoCoder builds with VS 2010.
    /// </summary>
    public static class MarkdownHandler
    {
        private static readonly Regex HeaderPattern = new Regex(@"^(#{1,6})\s+(.+)$", RegexOptions.Compiled);
        // Emphasis: the content is group "c" and may not start or end with whitespace ("2 * 3 * 4"
        // stays plain). Markers may not touch word characters, so snake_case stays plain.
        // Bold italic: ***text*** or ___text___
        private static readonly Regex BoldItalicPattern = new Regex(@"(?<![a-zA-Z0-9_])(\*\*\*|___)(?!\s)(?<c>.+?)(?<!\s)\1(?![a-zA-Z0-9_])", RegexOptions.Compiled);
        // Bold: **text** or __text__, not adjacent to the same marker character
        private static readonly Regex BoldPattern = new Regex(@"(?<![a-zA-Z0-9_])(?<!\*)\*\*(?!\s)(?<c>.+?)(?<!\s)\*\*(?![a-zA-Z0-9_])(?!\*)|(?<![a-zA-Z0-9_])(?<!_)__(?!\s)(?<c>.+?)(?<!\s)__(?![a-zA-Z0-9_])(?!_)", RegexOptions.Compiled);
        // Italic: *text* or _text_; neither marker may be part of a doubled marker, so the
        // italic in "*a **b** c*" closes at the last "*", not inside "**".
        private static readonly Regex ItalicPattern = new Regex(@"(?<![a-zA-Z0-9_])(?<!\*)\*(?![\s*])(?<c>.+?)(?<![\s*])\*(?![a-zA-Z0-9_])(?!\*)|(?<![a-zA-Z0-9_])(?<!_)_(?![\s_])(?<c>.+?)(?<![\s_])_(?![a-zA-Z0-9_])(?!_)", RegexOptions.Compiled);
        private static readonly Regex StrikethroughPattern = new Regex(@"~~(?!\s)(?<c>.+?)(?<!\s)~~", RegexOptions.Compiled);
        // Tried at each position in this order; the earliest match wins, ties go to the first listed.
        private static readonly Regex[] EmphasisPatterns = { BoldItalicPattern, BoldPattern, ItalicPattern, StrikethroughPattern };
        private static readonly Regex InlineCodePattern = new Regex(@"`([^`]+)`", RegexOptions.Compiled);
        // Link target in (...): one capture group; allows balanced parentheses such as Wikipedia's Foo_(bar).
        private const string LinkUrl = @"((?:[^()]|\([^()]*\))+)";
        private static readonly Regex LinkPattern = new Regex(@"\[([^\[\]]+)\]\(" + LinkUrl + @"\)", RegexOptions.Compiled);
        // Bare URL; parentheses only as balanced pairs, so "(see https://x.com)" stops before the ")".
        // Never ends in punctuation or an emphasis marker ("**see https://x.com**"), and never
        // takes in an inline placeholder (private use characters, see InlineAtoms).
        private static readonly Regex BareUrlPattern = new Regex(@"https?://(?:[^\s<>""'()\[\]{}-]|\([^\s<>""'()\[\]{}-]*\))+(?<![.,;:!?*_~])", RegexOptions.Compiled);
        private static readonly Regex HorizontalRulePattern = new Regex(@"^(?:(?:-\s*){3,}|(?:\*\s*){3,}|(?:_\s*){3,})$", RegexOptions.Compiled);
        // Table delimiter row: cells of dashes with optional alignment colons, e.g. | :--- | ---: |
        private static readonly Regex TableDelimiterPattern = new Regex(@"^\|?\s*:?-+:?\s*(?:\|\s*:?-+:?\s*)*\|?$", RegexOptions.Compiled);
        private static readonly Regex TableLineBreakPattern = new Regex(@"<br\s*/?>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        // Code fence: ``` or ~~~ with an optional info string (a backtick info string may not contain backticks).
        private static readonly Regex CodeFencePattern = new Regex(@"^(?:([^`]*:\s*)?(`{3,})([^`]*)|([^`~]*:\s*)?(~{3,})(.*))$", RegexOptions.Compiled);

        /// <summary>
        /// H1–H6 size relative to the document base font size.
        /// </summary>
        private static readonly double[] HeaderMultipliers = { 2.0, 1.667, 1.5, 1.333, 1.167, 1.0 };

        /// <summary>
        /// Renders markdown in blocks at or after <paramref name="startBlockIndex"/>, then
        /// advances that index to the document's block count so later passes skip already-handled content.
        /// </summary>
        public static void ProcessMarkdown(FlowDocument document, ref int startBlockIndex)
        {
            if (document == null)
                return;

            List<Block> blocks = document.Blocks.ToList();
            if (startBlockIndex < 0)
                startBlockIndex = 0;
            if (startBlockIndex > blocks.Count)
                startBlockIndex = blocks.Count;

            int activeFenceLength = 0;
            char activeFenceChar = '\0';

            for (int i = startBlockIndex; i < blocks.Count; i++)
            {
                Paragraph paragraph = blocks[i] as Paragraph;
                if (paragraph == null)
                    continue;

                string paragraphText = ParagraphText(paragraph);
                string trimmedText = paragraphText.Trim();

                char fenceChar;
                int fenceLength;
                bool hasInfoString;
                if (TryParseCodeFence(trimmedText, out fenceChar, out fenceLength, out hasInfoString))
                {
                    if (activeFenceLength == 0)
                    {
                        // Opening fence can include an optional language/info string.
                        activeFenceLength = fenceLength;
                        activeFenceChar = fenceChar;
                        int fenceIdx = paragraphText.IndexOf(fenceChar);
                        string prefix = fenceIdx > 0 ? paragraphText.Substring(0, fenceIdx).TrimEnd() : null;
                        paragraph.Inlines.Clear();
                        if (!string.IsNullOrEmpty(prefix))
                            paragraph.Inlines.Add(new Run(prefix));
                        continue;
                    }

                    // Closing fence must use the opening character, have no info string,
                    // and be at least the opening fence length.
                    if (fenceChar == activeFenceChar && !hasInfoString && fenceLength >= activeFenceLength)
                    {
                        activeFenceLength = 0;
                        activeFenceChar = '\0';
                        paragraph.Inlines.Clear();
                        continue;
                    }
                }

                // Skip processing inside fenced code blocks (thinking/tool bodies are
                // BlockUIContainer expanders, not paragraphs, so they are skipped above).
                if (activeFenceLength > 0)
                {
                    paragraph.SetResourceReference(TextElement.BackgroundProperty, CodeBackgroundKey);
                    ApplyCodeFont(paragraph, paragraph.Inlines);
                    continue;
                }

                // Tables: a header row, a delimiter row, then body rows, one paragraph each.
                int tableEnd = TryProcessTable(document, blocks, i, trimmedText);
                if (tableEnd >= 0)
                {
                    i = tableEnd;
                    continue;
                }

                // Process horizontal rules as paragraph-level separators
                if (ProcessHorizontalRule(paragraph, trimmedText))
                    continue;

                // Streaming insertion leaves many Runs per line; merge before regex matching.
                ConsolidateRuns(paragraph);
                trimmedText = ParagraphText(paragraph).Trim();

                // Process headers first (paragraph-level formatting)
                ProcessHeaders(paragraph, trimmedText, document);

                ApplyInlineFormatting(paragraph);
            }

            // Tables replace several paragraphs with one block, so count the live document.
            startBlockIndex = document.Blocks.Count;
        }

        /// <summary>
        /// Inline code, links, and emphasis within one paragraph.
        /// </summary>
        private static void ApplyInlineFormatting(Paragraph paragraph)
        {
            foreach (Run run in paragraph.Inlines.OfType<Run>().ToList())
            {
                List<Inline> inlines = FormatInlineText(run.Text);
                Run single = inlines.Count == 1 ? inlines[0] as Run : null;
                if (single != null && single.Text == run.Text)
                    continue;

                foreach (Inline inline in inlines)
                    paragraph.Inlines.InsertBefore(run, inline);
                paragraph.Inlines.Remove(run);
            }
        }

        /// <summary>
        /// Code spans and links become placeholders first, so emphasis can wrap them without
        /// splitting them (<c>**see https://x.com**</c>) and never looks inside code. Emphasis is
        /// then applied outermost first, each match a <see cref="Span"/> formatted recursively,
        /// so nesting works either way round.
        /// </summary>
        private static List<Inline> FormatInlineText(string text)
        {
            if (string.IsNullOrEmpty(text))
                return new List<Inline> { new Run(text ?? string.Empty) };

            var atoms = new InlineAtoms(text);
            string s = InlineCodePattern.Replace(text, m => atoms.Add(CreateCodeSpan(m.Groups[1].Value)));
            s = LinkPattern.Replace(s, m =>
            {
                Uri uri;
                if (!TryParseLinkUri(m.Groups[2].Value.Trim(), out uri))
                    return m.Value;
                // Link text can itself hold emphasis and code: [**bold**](url), [`f()`](url).
                return atoms.Add(CreateHyperlink(FormatEmphasis(m.Groups[1].Value, atoms), uri));
            });
            s = BareUrlPattern.Replace(s, m =>
            {
                Uri uri;
                return TryParseLinkUri(m.Value, out uri)
                    ? atoms.Add(CreateHyperlink(new List<Inline> { new Run(m.Value) }, uri))
                    : m.Value;
            });
            return FormatEmphasis(s, atoms);
        }

        private static List<Inline> FormatEmphasis(string s, InlineAtoms atoms)
        {
            var result = new List<Inline>();
            int pos = 0;
            while (pos < s.Length)
            {
                Match best = null;
                int bestKind = -1;
                for (int k = 0; k < EmphasisPatterns.Length; k++)
                {
                    Match m = EmphasisPatterns[k].Match(s, pos);
                    if (m.Success && (best == null || m.Index < best.Index))
                    {
                        best = m;
                        bestKind = k;
                    }
                }
                if (best == null)
                    break;

                atoms.AddText(result, s.Substring(pos, best.Index - pos));
                Span span = CreateEmphasisSpan(EmphasisPatterns[bestKind]);
                foreach (Inline inner in FormatEmphasis(best.Groups["c"].Value, atoms))
                    span.Inlines.Add(inner);
                result.Add(span);
                pos = best.Index + best.Length;
            }
            atoms.AddText(result, s.Substring(pos));
            return result;
        }

        private static Span CreateEmphasisSpan(Regex pattern)
        {
            if (pattern == BoldItalicPattern)
                return new Span { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic };
            if (pattern == BoldPattern)
                return new Span { FontWeight = FontWeights.Bold };
            if (pattern == ItalicPattern)
                return new Span { FontStyle = FontStyles.Italic };
            return new Span { TextDecorations = TextDecorations.Strikethrough };
        }

        private static Span CreateCodeSpan(string code)
        {
            var codeSpan = new Span(new Run(code));
            codeSpan.SetResourceReference(TextElement.BackgroundProperty, CodeBackgroundKey);
            ApplyCodeFont(codeSpan, codeSpan.Inlines);
            return codeSpan;
        }

        /// <summary>
        /// Finished inlines (code spans, links) stood in for by one private use character each,
        /// skipping any such characters the text already has so those stay as they are.
        /// </summary>
        private sealed class InlineAtoms
        {
            private readonly Dictionary<char, Inline> _atoms = new Dictionary<char, Inline>();
            private readonly HashSet<char> _inText = new HashSet<char>();
            private char _next = '';

            public InlineAtoms(string text)
            {
                foreach (char c in text)
                    if (c >= '' && c <= '')
                        _inText.Add(c);
            }

            public string Add(Inline inline)
            {
                while (_inText.Contains(_next))
                    _next++;
                char placeholder = _next++;
                _atoms[placeholder] = inline;
                return placeholder.ToString();
            }

            /// <summary>Plain text as runs, with placeholders swapped back for their inlines.</summary>
            public void AddText(List<Inline> target, string text)
            {
                int start = 0;
                for (int i = 0; i < text.Length; i++)
                {
                    Inline atom;
                    if (!_atoms.TryGetValue(text[i], out atom))
                        continue;
                    if (i > start)
                        target.Add(new Run(text.Substring(start, i - start)));
                    target.Add(atom);
                    _atoms.Remove(text[i]);
                    start = i + 1;
                }
                if (start < text.Length)
                    target.Add(new Run(text.Substring(start)));
            }
        }

        /// <summary>
        /// If the paragraph at <paramref name="index"/> starts a pipe table, replaces it and
        /// its rows with a <see cref="Table"/> and returns the index of the last row consumed;
        /// otherwise returns -1.
        /// </summary>
        private static int TryProcessTable(FlowDocument document, List<Block> blocks, int index, string headerText)
        {
            if (headerText.IndexOf('|') < 0 || index + 1 >= blocks.Count)
                return -1;

            Paragraph delimiterParagraph = blocks[index + 1] as Paragraph;
            if (delimiterParagraph == null)
                return -1;

            string delimiterText = ParagraphText(delimiterParagraph).Trim();
            if (delimiterText.IndexOf('|') < 0 || !TableDelimiterPattern.IsMatch(delimiterText))
                return -1;

            List<string> header = SplitTableRow(headerText);
            List<string> delimiters = SplitTableRow(delimiterText);
            if (header.Count != delimiters.Count)
                return -1;

            int columnCount = header.Count;
            var rows = new List<List<string>> { header };
            int last = index + 1;
            for (int j = index + 2; j < blocks.Count; j++)
            {
                Paragraph rowParagraph = blocks[j] as Paragraph;
                if (rowParagraph == null)
                    break;
                string rowText = ParagraphText(rowParagraph).Trim();
                char fenceChar;
                int fenceLength;
                bool hasInfoString;
                if (rowText.Length == 0 || rowText.IndexOf('|') < 0 ||
                    TryParseCodeFence(rowText, out fenceChar, out fenceLength, out hasInfoString))
                    break;
                rows.Add(SplitTableRow(rowText));
                last = j;
            }

            Table table = BuildTable(rows, ParseAlignments(delimiters), columnCount);
            document.Blocks.InsertBefore(blocks[index], table);
            for (int j = index; j <= last; j++)
                document.Blocks.Remove(blocks[j]);

            return last;
        }

        private static Table BuildTable(List<List<string>> rows, TextAlignment[] alignments, int columnCount)
        {
            var table = new Table
            {
                CellSpacing = 0,
                Margin = new Thickness(0, 4, 0, 4),
                BorderThickness = new Thickness(1, 1, 0, 0)
            };
            table.SetResourceReference(Block.BorderBrushProperty, TextBrushKey);

            // Longest displayed line per column (after markdown is rendered and <br> splits).
            var longest = new int[columnCount];

            var group = new TableRowGroup();
            table.RowGroups.Add(group);
            for (int r = 0; r < rows.Count; r++)
            {
                var tableRow = new TableRow();
                if (r == 0)
                    tableRow.FontWeight = FontWeights.Bold;

                for (int c = 0; c < columnCount; c++)
                {
                    string cellText = c < rows[r].Count ? rows[r][c] : string.Empty;
                    var cell = new TableCell
                    {
                        BorderThickness = new Thickness(0, 0, 1, 1),
                        Padding = new Thickness(4, 2, 4, 2),
                        TextAlignment = alignments[c]
                    };
                    cell.SetResourceReference(TableCell.BorderBrushProperty, TextBrushKey);

                    // Models use <br> for line breaks inside cells.
                    foreach (string line in TableLineBreakPattern.Split(cellText))
                    {
                        var cellParagraph = new Paragraph(new Run(line.Trim())) { Margin = new Thickness(0) };
                        ApplyInlineFormatting(cellParagraph);
                        cell.Blocks.Add(cellParagraph);
                        longest[c] = Math.Max(longest[c], ParagraphText(cellParagraph).Length);
                    }
                    tableRow.Cells.Add(cell);
                }
                group.Rows.Add(tableRow);
            }

            // Columns share the width in proportion to their longest cell, within limits.
            for (int c = 0; c < columnCount; c++)
            {
                double weight = Math.Max(3, Math.Min(40, longest[c]));
                table.Columns.Add(new TableColumn { Width = new GridLength(weight, GridUnitType.Star) });
            }

            return table;
        }

        /// <summary>
        /// Splits a pipe table row into trimmed cells. Outer pipes are optional, <c>\|</c> is a
        /// literal pipe, and pipes inside inline code do not split.
        /// </summary>
        private static List<string> SplitTableRow(string row)
        {
            string text = row.Trim();
            if (text.StartsWith("|", StringComparison.Ordinal))
                text = text.Substring(1);
            if (text.EndsWith("|", StringComparison.Ordinal) && !text.EndsWith("\\|", StringComparison.Ordinal))
                text = text.Substring(0, text.Length - 1);

            var cells = new List<string>();
            var current = new System.Text.StringBuilder();
            bool inCode = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '\\' && i + 1 < text.Length && text[i + 1] == '|')
                {
                    current.Append('|');
                    i++;
                    continue;
                }
                if (ch == '`')
                    inCode = !inCode;
                if (ch == '|' && !inCode)
                {
                    cells.Add(current.ToString().Trim());
                    current.Length = 0;
                    continue;
                }
                current.Append(ch);
            }
            cells.Add(current.ToString().Trim());
            return cells;
        }

        private static TextAlignment[] ParseAlignments(List<string> delimiters)
        {
            var alignments = new TextAlignment[delimiters.Count];
            for (int i = 0; i < delimiters.Count; i++)
            {
                string cell = delimiters[i];
                bool left = cell.StartsWith(":", StringComparison.Ordinal);
                bool right = cell.EndsWith(":", StringComparison.Ordinal);
                alignments[i] = left && right ? TextAlignment.Center
                    : right ? TextAlignment.Right
                    : TextAlignment.Left;
            }
            return alignments;
        }

        private static string ParagraphText(Paragraph paragraph)
        {
            return new TextRange(paragraph.ContentStart, paragraph.ContentEnd).Text;
        }

        private static void ConsolidateRuns(Paragraph paragraph)
        {
            List<Run> runs = paragraph.Inlines.OfType<Run>().ToList();
            if (runs.Count <= 1 || runs.Count != paragraph.Inlines.Count)
                return;

            var sb = new System.Text.StringBuilder();
            foreach (Run run in runs)
                sb.Append(run.Text);

            paragraph.Inlines.Clear();
            paragraph.Inlines.Add(new Run(sb.ToString()));
        }

        private static void ProcessHeaders(Paragraph paragraph, string trimmedText, FlowDocument document)
        {
            Match headerMatch = HeaderPattern.Match(trimmedText);
            if (!headerMatch.Success)
                return;

            int headerLevel = headerMatch.Groups[1].Value.Length; // Number of # characters
            string headerText = headerMatch.Groups[2].Value.Trim();

            // Tag so ApplyHeaderFontSizes can rescale when the chat font size changes.
            paragraph.Tag = headerLevel;
            double baseFontSize = document != null && document.FontSize > 0
                ? document.FontSize
                : DefaultFontSize();
            paragraph.FontSize = baseFontSize * HeaderMultipliers[Math.Min(headerLevel, 6) - 1];
            paragraph.FontWeight = FontWeights.Bold;

            // Replace the paragraph content with just the header text (without the # markers)
            // This allows inline formatting to be processed on the header text afterwards
            paragraph.Inlines.Clear();
            paragraph.Inlines.Add(new Run(headerText));
        }

        /// <summary>
        /// Recomputes markdown header font sizes from the document base size.
        /// Needed because headers store an absolute <see cref="TextElement.FontSize"/> that
        /// does not inherit when <see cref="FlowDocument.FontSize"/> changes.
        /// </summary>
        public static void ApplyHeaderFontSizes(FlowDocument document, double baseFontSize)
        {
            if (document == null || baseFontSize <= 0)
                return;

            foreach (Block block in document.Blocks)
            {
                Paragraph paragraph = block as Paragraph;
                if (paragraph == null || !(paragraph.Tag is int))
                    continue;

                int headerLevel = (int)paragraph.Tag;
                if (headerLevel < 1 || headerLevel > HeaderMultipliers.Length)
                    continue;

                paragraph.FontSize = baseFontSize * HeaderMultipliers[headerLevel - 1];
            }
        }

        /// <summary>Only http and https links are made clickable.</summary>
        private static bool TryParseLinkUri(string url, out Uri uri)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                return true;
            uri = null;
            return false;
        }

        /// <summary>
        /// Weight and style are left unset so a link takes them from the emphasis around it.
        /// </summary>
        private static Hyperlink CreateHyperlink(List<Inline> content, Uri uri)
        {
            var hyperlink = new Hyperlink
            {
                NavigateUri = uri,
                Cursor = Cursors.Hand
            };
            foreach (Inline inline in content)
                hyperlink.Inlines.Add(inline);
            hyperlink.SetResourceReference(TextElement.ForegroundProperty, TextBrushKey);
            AttachTooltip(hyperlink, uri.AbsoluteUri);
            hyperlink.PreviewMouseLeftButtonDown += OnHyperlinkClick;
            return hyperlink;
        }

        private static void AttachTooltip(Hyperlink hyperlink, string text)
        {
            hyperlink.ToolTip = text;
            ToolTipService.SetInitialShowDelay(hyperlink, 1000);
            ToolTipService.SetPlacement(hyperlink, PlacementMode.Mouse);
        }

        private static void OnHyperlinkClick(object sender, MouseButtonEventArgs e)
        {
            Hyperlink hyperlink = sender as Hyperlink;
            if (hyperlink != null && hyperlink.NavigateUri != null)
            {
                Process.Start(new ProcessStartInfo(hyperlink.NavigateUri.AbsoluteUri) { UseShellExecute = true });
                e.Handled = true;
            }
        }

        private static bool ProcessHorizontalRule(Paragraph paragraph, string trimmedText)
        {
            if (!HorizontalRulePattern.IsMatch(trimmedText))
                return false;

            paragraph.Inlines.Clear();
            paragraph.Margin = new Thickness(0, 3, 0, 3);
            paragraph.SetResourceReference(Block.BorderBrushProperty, TextBrushKey);
            paragraph.BorderThickness = new Thickness(0, 1, 0, 0);
            paragraph.Padding = new Thickness(0);
            paragraph.LineHeight = 1;
            paragraph.FontSize = 1;
            paragraph.Inlines.Add(new Run(" "));

            return true;
        }

        private static bool TryParseCodeFence(string trimmedText, out char fenceChar, out int fenceLength, out bool hasInfoString)
        {
            fenceChar = '\0';
            fenceLength = 0;
            hasInfoString = false;

            Match match = CodeFencePattern.Match(trimmedText);
            if (!match.Success)
                return false;

            bool backtick = match.Groups[2].Success;
            string fence = backtick ? match.Groups[2].Value : match.Groups[5].Value;
            string info = backtick ? match.Groups[3].Value : match.Groups[6].Value;
            fenceChar = fence[0];
            fenceLength = fence.Length;
            hasInfoString = info.Trim().Length > 0;
            return true;
        }

        // ---- App-specific: everything above is the same in SimpleLLMChat and NyoCoder. ----

        internal static void FormatChat(FlowDocument document, ref int processed, bool markdown, bool mermaid)
        {
            if (processed == document.Blocks.Count) return;
            if (mermaid) RenderDiagrams(document, processed);
            if (markdown) ProcessMarkdown(document, ref processed);
            else processed = document.Blocks.Count;
        }

        private static void RenderDiagrams(FlowDocument document, int start)
        {
            var blocks = document.Blocks.ToList();
            int opening = -1, length = 0;
            char marker = '\0';
            bool diagram = false;
            for (int i = start; i < blocks.Count; i++)
            {
                Paragraph paragraph = blocks[i] as Paragraph;
                if (paragraph == null) { opening = -1; continue; }
                string line = ParagraphText(paragraph).Trim();
                char ch;
                int count;
                bool info;
                if (!TryParseCodeFence(line, out ch, out count, out info)) continue;
                if (opening < 0)
                {
                    opening = i;
                    marker = ch;
                    length = count;
                    diagram = string.Equals(line.Substring(line.IndexOf(ch) + count).Trim(),
                        "mermaid", StringComparison.OrdinalIgnoreCase);
                }
                else if (ch == marker && count >= length && !info)
                {
                    if (diagram)
                    {
                        string source = string.Join("\n", blocks.GetRange(opening + 1, i - opening - 1)
                            .Cast<Paragraph>().Select(ParagraphText));
                        MermaidView.Replace(document, blocks, opening, i, source);
                    }
                    opening = -1;
                }
            }
        }

        /// <summary>Theme brush for links, rules and table borders.</summary>
        private static readonly object TextBrushKey = "ChatTextColorBrush";

        /// <summary>Theme brush behind code blocks and inline code.</summary>
        private static readonly object CodeBackgroundKey = "CodeBlockBackgroundColorBrush";

        /// <summary>
        /// Code font on a code block paragraph or inline code span, following the code block
        /// font setting. Streaming insertion freezes the chat font onto each inline as a local
        /// value; clear those so they inherit it.
        /// </summary>
        private static void ApplyCodeFont(TextElement element, InlineCollection inlines)
        {
            element.SetResourceReference(TextElement.FontFamilyProperty, FontHandler.CodeBlockFontFamilyKey);
            foreach (Inline inline in inlines)
                inline.ClearValue(TextElement.FontFamilyProperty);
        }

        /// <summary>Header base size when the document has none.</summary>
        private static double DefaultFontSize()
        {
            return FontHandler.GetFontSize();
        }
    }
}

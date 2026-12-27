using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimpleLLMChatGUI
{
    internal sealed class MermaidView : Image
    {
        private readonly string source;

        internal static void Replace(FlowDocument document, List<Block> blocks, int first, int last, string source)
        {
            var opening = (Paragraph)blocks[first];
            var raw = new TextRange(opening.ContentStart, opening.ContentEnd).Text;
            int marker = raw.IndexOfAny(new[] { '`', '~' });
            string prefix = (marker < 0 ? raw : raw.Substring(0, marker)).TrimEnd();
            MermaidView view;
            try { view = new MermaidView(source, document.FontSize, document.FontFamily); }
            catch (Exception ex)
            {
                blocks[Math.Min(first + 1, last)].ToolTip = ex is NotSupportedException ? ex.Message :
                    "Cannot render Mermaid diagram. Showing source.";
                return;
            }
            if (prefix.Length > 0)
            {
                opening.Inlines.Clear();
                opening.Inlines.Add(new Run(prefix));
                first++;
            }
            document.Blocks.InsertBefore(blocks[first], new BlockUIContainer(view));
            for (int i = first; i <= last; i++) document.Blocks.Remove(blocks[i]);
        }

        private MermaidView(string text, double fontSize, FontFamily family)
        {
            source = text;
            Margin = new Thickness(0, 5, 0, 5);
            SetResourceReference(TextElement.BackgroundProperty, "ChatBackgroundColorBrush");
            SetResourceReference(TextElement.ForegroundProperty, "ChatTextColorBrush");
            Draw(fontSize, family);
            Stretch = Stretch.Uniform;
            StretchDirection = StretchDirection.DownOnly;
            MaxHeight = 400;
            Cursor = Cursors.Hand;
            HorizontalAlignment = HorizontalAlignment.Left;
            ToolTip = "Open Image";
            PreviewMouseLeftButtonDown += (sender, e) =>
            {
                e.Handled = true;
                ImagePreview.Open(this, Png);
            };
        }

        private void Draw(double size, FontFamily family)
        {
            var fg = (Brush)GetValue(TextElement.ForegroundProperty) ?? Brushes.Black;
            Source = Diagram.Render(source, fg.CloneCurrentValue(),
                ((Brush)GetValue(TextElement.BackgroundProperty) ?? Brushes.White).CloneCurrentValue(), family, size);
        }

        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            if (Source == null) return;
            if (e.Property == TextElement.ForegroundProperty || e.Property == TextElement.BackgroundProperty ||
                e.Property == TextElement.FontSizeProperty || e.Property == TextElement.FontFamilyProperty)
            {
                // A failed redraw should keep the last good preview.
                try { Draw((double)GetValue(TextElement.FontSizeProperty), (FontFamily)GetValue(TextElement.FontFamilyProperty)); }
                catch (Exception ex) { ToolTip = ex.Message; }
            }
        }

        private byte[] Png()
        {
            var src = Source;
            double scale = Math.Min(2, Math.Min(4096 / src.Width, 4096 / src.Height));
            var rect = new Rect(0, 0, src.Width * scale, src.Height * scale);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(rect.Width), (int)Math.Ceiling(rect.Height), 96, 96, PixelFormats.Pbgra32);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) dc.DrawImage(src, rect);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream())
            {
                encoder.Save(stream);
                return stream.ToArray();
            }
        }
    }
}

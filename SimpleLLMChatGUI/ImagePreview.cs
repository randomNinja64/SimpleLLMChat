using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimpleLLMChatGUI
{
    internal static class ImagePreview
    {
        private const int PreviewHeight = 400;

        // Decode only the first frame. A released turn retains just its base64 data.
        internal static BitmapImage Decode(byte[] bytes, bool preview)
        {
            using (var stream = new MemoryStream(bytes, false))
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.StreamSource = stream;
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                if (preview)
                {
                    var frame = BitmapFrame.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    if (frame.PixelHeight > PreviewHeight)
                        bitmap.DecodePixelHeight = PreviewHeight;
                    stream.Position = 0;
                }
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
        }

        internal static void Open(Image image, Func<byte[]> getBytes)
        {
            Window owner = Window.GetWindow(image);
            try { new ImageViewer(owner, getBytes()).ShowDialog(); }
            catch (Exception ex) { MessageBox.Show(owner, ex.Message, "Image Preview"); }
        }

        internal static FrameworkElement Create(string base64)
        {
            try
            {
                var image = new Image
                {
                    Source = Decode(Convert.FromBase64String(base64), true),
                    MaxHeight = PreviewHeight,
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Cursor = Cursors.Hand,
                    ToolTip = "Open Image"
                };
                image.PreviewMouseLeftButtonDown += (sender, e) =>
                {
                    e.Handled = true;
                    Open(image, () => Convert.FromBase64String(base64));
                };
                return image;
            }
            catch (Exception)
            {
                var fallback = new TextBlock { Text = "[Image unavailable]" };
                fallback.SetResourceReference(TextBlock.ForegroundProperty, "ChatTextColorBrush");
                return fallback;
            }
        }
    }
}

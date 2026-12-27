using Microsoft.Win32;
using System;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace SimpleLLMChatGUI
{
    internal partial class ImageViewer : Window
    {
        private readonly byte[] _original;
        private readonly string _extension;

        internal ImageViewer(Window owner, byte[] bytes)
        {
            InitializeComponent();
            Owner = owner;
            FontHandler.ApplyFontToWindow(this);
            Width = Math.Min(960, SystemParameters.WorkArea.Width * 0.9);
            Height = Math.Min(720, SystemParameters.WorkArea.Height * 0.9);

            _original = bytes;
            var bitmap = ImagePreview.Decode(bytes, false);
            _extension = Extension(bytes);
            Picture.Source = bitmap;
            ImageInfo.Text = string.Format("{0} \u00D7 {1}   {2}   {3:N0} bytes",
                bitmap.PixelWidth, bitmap.PixelHeight, _extension.ToUpperInvariant(), bytes.Length);
        }

        private void SaveAs_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                FileName = "image." + _extension,
                DefaultExt = "." + _extension,
                Filter = "Image (*." + _extension + ")|*." + _extension
            };
            if (dialog.ShowDialog(this) != true) return;
            try { File.WriteAllBytes(dialog.FileName, _original); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Save Image"); }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape) Close();
        }

        private static string Extension(byte[] bytes)
        {
            if (bytes[0] == 0xff) return "jpg";
            if (bytes[0] == 0x89) return "png";
            if (bytes[0] == 'G') return "gif";
            if (bytes[0] == 'B') return "bmp";
            if (bytes[0] == 'I' || bytes[0] == 'M') return "tif";
            return "bin";
        }
    }
}

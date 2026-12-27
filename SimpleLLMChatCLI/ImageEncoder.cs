using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace SimpleLLMChatCLI
{
    internal static class ImageEncoder
    {
        private const int MaxDimension = 2048;
        private const string DefaultMime = "image/png";

        public static string ReadFile(string path, out string mime, ref string content)
        {
            mime = GuessMime(path);
            return Prepare(File.ReadAllBytes(path), null, ref mime, ref content);
        }

        internal static string Prepare(string base64, ref string mime, ref string content)
        {
            if (string.IsNullOrEmpty(base64)) return null;
            return Prepare(null, base64, ref mime, ref content);
        }

        private static string Prepare(byte[] bytes, string base64, ref string mime, ref string content)
        {
            if (string.IsNullOrEmpty(mime)) mime = DefaultMime;
            bool oversized = false;
            bool gif = string.Equals(mime, "image/gif", StringComparison.OrdinalIgnoreCase);

            try
            {
                using (var source = new MemoryStream(bytes ?? Convert.FromBase64String(base64)))
                using (var image = Image.FromStream(source, false, false))
                {
                    int longest = Math.Max(image.Width, image.Height);
                    oversized = longest > MaxDimension;
                    if (oversized) return Resize(image, longest, out mime);
                    if (gif) return Encode(image, false, out mime);
                }
            }
            catch (Exception)
            {
                // Pass through unsupported formats (e.g. WebP on XP), but never a known oversized image.
                if (gif || oversized)
                {
                    mime = null;
                    string error = gif ? "[GIF could not be decoded]" : "[Image could not be resized]";
                    content = string.IsNullOrEmpty(content) ? error : content + "\n" + error;
                    return null;
                }
            }

            return base64 ?? Convert.ToBase64String(bytes);
        }

        private static string Resize(Image image, int longest, out string mime)
        {
            // Screenshot coordinates use these same rounded pixel dimensions.
            double scale = (double)MaxDimension / longest;
            int width = Math.Max(1, (int)Math.Round(image.Width * scale));
            int height = Math.Max(1, (int)Math.Round(image.Height * scale));
            using (var resized = new Bitmap(width, height))
            {
                using (var graphics = Graphics.FromImage(resized))
                using (var attributes = new ImageAttributes())
                {
                    graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    graphics.DrawImage(image, new Rectangle(0, 0, width, height),
                        0, 0, image.Width, image.Height, GraphicsUnit.Pixel, attributes);
                }
                return Encode(resized, image.RawFormat.Guid == ImageFormat.Jpeg.Guid, out mime);
            }
        }

        private static string Encode(Image image, bool jpeg, out string mime)
        {
            using (var output = new MemoryStream())
            {
                image.Save(output, jpeg ? ImageFormat.Jpeg : ImageFormat.Png);
                mime = jpeg ? "image/jpeg" : DefaultMime;
                return Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
            }
        }

        private static string GuessMime(string path)
        {
            if (string.IsNullOrEmpty(path))
                return DefaultMime;

            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".jpg":
                case ".jpeg":
                    return "image/jpeg";
                case ".gif":
                    return "image/gif";
                case ".webp":
                    return "image/webp";
                case ".bmp":
                    return "image/bmp";
                case ".tif":
                case ".tiff":
                    return "image/tiff";
                default:
                    return DefaultMime;
            }
        }
    }
}

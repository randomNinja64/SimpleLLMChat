using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SimpleLLMChatGUI.Tests
{
    internal static class ImageViewerTests
    {
        private const int Wait = 10000;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        private static ValuePattern WaitForFilename(AutomationElement dialog)
        {
            var timer = Stopwatch.StartNew();
            var edits = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
            while (timer.ElapsedMilliseconds < Wait)
            {
                foreach (AutomationElement edit in dialog.FindAll(TreeScope.Descendants, edits))
                {
                    object pattern;
                    if (!edit.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) continue;
                    var value = (ValuePattern)pattern;
                    if (!value.Current.IsReadOnly && (edit.Current.AutomationId == "1001" ||
                        value.Current.Value == "image.png" || value.Current.Value == "image"))
                        return value;
                }
                Thread.Sleep(50);
            }
            throw new TestFailureException("Save As filename field not found");
        }

        public static void Run()
        {
            TestRunner.Run("gui.image_preview", () =>
            {
                using (var server = new FakeOpenAiServer())
                using (var ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("image received");
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1");
                    File.WriteAllText(ws.Combine("colors.ini"),
                        "windowbackgroundcolor=#202020\r\nchatbackgroundcolor=#303030\r\nlabeltextcolor=#FFFFFF\r\n");
                    File.WriteAllText(ws.Combine("layout.ini"), "windowwidth=820\r\nwindowheight=760\r\n");
                    string path = ws.Combine("large image.png");
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(BitmapFrame.Create(BitmapSource.Create(2400, 1600, 96, 96,
                        PixelFormats.Gray8, null, new byte[2400 * 1600], 2400)));
                    using (var stream = File.Create(path)) png.Save(stream);

                    using (var gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("/image \"" + path + "\" describe", 30000);
                        TestAssert.True(gui.WaitForChatText("image received", Wait), "image reply");
                        var preview = FindImage(gui.ChatList);
                        var bounds = preview.Current.BoundingRectangle;
                        TestAssert.True(bounds.Width <= gui.ChatList.Current.BoundingRectangle.Width, "preview fits chat");
                        TestAssert.True(bounds.Height > 0 && Math.Abs(bounds.Width / bounds.Height - 1.5) < 0.02,
                            "preview aspect ratio " + bounds);
                        GuiDriver.ClickAtCenter(preview);
                        var viewer = gui.WaitForDialog("Image Preview", Wait);
                        TestAssert.Contains(GuiDriver.GetValue(viewer, "ImageInfo"), "2048 \u00d7 1365", "model dimensions");
                        const int GWL_EXSTYLE = -20, WS_EX_APPWINDOW = 0x40000;
                        int style = GetWindowLong(new IntPtr(viewer.Current.NativeWindowHandle), GWL_EXSTYLE);
                        TestAssert.True((style & WS_EX_APPWINDOW) != 0, "taskbar button");
                        var picture = FindImage(viewer).Current.BoundingRectangle;
                        TestAssert.True(viewer.Current.BoundingRectangle.Contains(picture) && picture.Height > 0
                            && Math.Abs(picture.Width / picture.Height - 1.5) < 0.02, "image fits viewer " + picture);

                        GuiDriver.Click(viewer, "Save As...");
                        var dialog = gui.WaitForDialog("Save As", Wait);
                        string saved = ws.Combine("saved.png");
                        // XP's common dialog can expose a different edit ID. Identify
                        // the filename by the default supplied by ImageViewer.
                        var filename = WaitForFilename(dialog);
                        filename.SetValue(saved);
                        TestAssert.Equal(saved, filename.Current.Value, "save destination");
                        // The shell also assigns ID 1 to items in the folder view.
                        GuiDriver.Click(dialog, "Save");
                        TestAssert.True(GuiDriver.WaitForClosed(dialog, Wait), "save dialog closed");
                        var timer = Stopwatch.StartNew();
                        while (!File.Exists(saved) && timer.ElapsedMilliseconds < Wait) Thread.Sleep(50);
                        TestAssert.Contains(server.ChatBodies[0], "data:image/png;base64," +
                            Convert.ToBase64String(File.ReadAllBytes(saved)), "saved model image");
                        GuiDriver.PressEscape(viewer);
                        TestAssert.True(GuiDriver.WaitForClosed(viewer, Wait), "Escape closes viewer");
                    }
                }
            });

            TestRunner.Run("gui.image_preview_small_and_invalid", () =>
            {
                using (var server = new FakeOpenAiServer())
                using (var ws = Program.PackageGuiWorkspace())
                {
                    server.StreamDelayMs = 0;
                    server.EnqueueContent("small image received");
                    server.EnqueueContent("invalid image received");
                    Program.WriteGuiIni(ws.Path, server.BaseUrl + "/v1",
                        new System.Collections.Generic.Dictionary<string, string> { { "chattitlesbymodel", "0" } });
                    string gif = ws.Combine("small.gif");
                    File.WriteAllBytes(gif, Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw=="));
                    string invalid = ws.Combine("invalid.png");
                    File.WriteAllBytes(invalid, new byte[] { 1, 2, 3 });
                    using (var gui = new GuiDriver(ws.Path))
                    {
                        gui.WaitUntilReady(30000);
                        gui.SendTurn("/image \"" + gif + "\" small", 30000);
                        TestAssert.True(gui.WaitForChatText("small image received", Wait), "GIF reply");
                        var bounds = FindImage(gui.ChatList).Current.BoundingRectangle;
                        TestAssert.True(bounds.Width > 0 && bounds.Width <= 4 && bounds.Height > 0 && bounds.Height <= 4,
                            "one-pixel GIF stays small at desktop DPI: " + bounds);
                        gui.SendTurn("/image \"" + invalid + "\" invalid", 30000);
                        TestAssert.True(gui.WaitForChatText("[Image unavailable]", Wait), "bad image fallback");
                        TestAssert.True(gui.WaitForChatText("invalid image received", Wait), "chat still usable");
                    }
                }
            });
        }

        private static AutomationElement FindImage(AutomationElement root)
        {
            var image = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image));
            if (image == null) throw new TestFailureException("Missing image");
            return image;
        }
    }
}

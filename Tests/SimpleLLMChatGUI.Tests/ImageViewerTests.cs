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
                        var preview = ChatImage(gui);
                        var bounds = preview.Current.BoundingRectangle;
                        TestAssert.True(bounds.Width <= gui.ChatList.Current.BoundingRectangle.Width, "preview fits chat");
                        TestAssert.True(bounds.Height > 0 && Math.Abs(bounds.Width / bounds.Height - 1.5) < 0.02,
                            "preview aspect ratio " + bounds);
                        GuiDriver.ClickAtCenter(preview);
                        var viewer = gui.WaitForDialog("Image Preview", Wait);
                        TestAssert.Contains(GuiDriver.GetValue(viewer, "ImageInfo"), "2400 \u00d7 1600", "original dimensions");
                        const int GWL_EXSTYLE = -20, WS_EX_APPWINDOW = 0x40000;
                        int style = GetWindowLong(new IntPtr(viewer.Current.NativeWindowHandle), GWL_EXSTYLE);
                        TestAssert.True((style & WS_EX_APPWINDOW) != 0, "taskbar button");
                        var picture = ById(viewer, "Viewport");
                        var viewport = (ScrollPattern)picture.GetCurrentPattern(ScrollPattern.Pattern);
                        GuiDriver.ClickAtCenter(picture);
                        WaitForZoom(viewport, true);
                        GuiDriver.ClickAtCenter(picture);
                        WaitForZoom(viewport, false);

                        GuiDriver.Click(viewer, "Save As...");
                        var dialog = gui.WaitForDialog("Save As", Wait);
                        string saved = ws.Combine("saved.png");
                        // The shell also assigns ID 1 to items in the folder view.
                        GuiDriver.SetText(dialog, "1001", saved);
                        TestAssert.Equal(saved, GuiDriver.GetValue(dialog, "1001"), "save destination");
                        GuiDriver.Click(dialog, "Save");
                        TestAssert.True(GuiDriver.WaitForClosed(dialog, Wait), "save dialog closed");
                        var timer = Stopwatch.StartNew();
                        while (!File.Exists(saved) && timer.ElapsedMilliseconds < Wait) Thread.Sleep(50);
                        TestAssert.True(File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(path)), "original image saved");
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
                        var bounds = ChatImage(gui).Current.BoundingRectangle;
                        TestAssert.True(bounds.Width > 0 && bounds.Width <= 4 && bounds.Height > 0 && bounds.Height <= 4,
                            "one-pixel GIF stays small at desktop DPI: " + bounds);
                        gui.SendTurn("/image \"" + invalid + "\" invalid", 30000);
                        TestAssert.True(gui.WaitForChatText("[Image unavailable]", Wait), "bad image fallback");
                        TestAssert.True(gui.WaitForChatText("invalid image received", Wait), "chat still usable");
                    }
                }
            });
        }

        private static AutomationElement ChatImage(GuiDriver gui)
        {
            var image = gui.ChatList.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Image));
            if (image == null) throw new TestFailureException("Missing inline image");
            return image;
        }

        private static AutomationElement ById(AutomationElement root, string id)
        {
            var element = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, id));
            if (element == null) throw new TestFailureException("Missing viewer control: " + id);
            return element;
        }

        private static void WaitForZoom(ScrollPattern viewport, bool actualSize)
        {
            var timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < Wait)
            {
                if (viewport.Current.HorizontallyScrollable == actualSize &&
                    viewport.Current.VerticallyScrollable == actualSize) return;
                Thread.Sleep(100);
            }
            throw new TestFailureException(actualSize ? "Expected scrollable image" : "Expected image to fit");
        }
    }
}

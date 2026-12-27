using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace SimpleLLMChatGUI.Tests
{
    /// <summary>
    /// Drives SimpleLLMChatGUI.exe via UI Automation.
    /// </summary>
    public sealed class GuiDriver : IDisposable
    {
        private Process _gui;
        private AutomationElement _window;
        private readonly string _workDir;
        private readonly Dictionary<string, AutomationElement> _controls = new Dictionary<string, AutomationElement>();

        public Process GuiProcess { get { return _gui; } }

        public GuiDriver(string workDir)
        {
            _workDir = workDir;
            string exe = Path.Combine(workDir, "SimpleLLMChatGUI.exe");
            if (!File.Exists(exe))
                throw new TestFailureException("GUI EXE missing: " + exe);

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = exe,
                // Settings, layout and chats live in the test folder; the GUI passes this on to its CLI.
                Arguments = "--data-dir \"" + workDir.TrimEnd('\\') + "\"",
                WorkingDirectory = workDir,
                UseShellExecute = false
            };
            _gui = Process.Start(psi);
            if (_gui == null)
                throw new TestFailureException("Failed to start GUI");

            _window = WaitForWindow(_gui, 30000);
            if (_window == null)
                throw new TestFailureException("GUI window never appeared");
        }

        public void WaitUntilReady(int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                AutomationElement send = FindById("sendButton");
                if (send != null && send.Current.IsEnabled)
                    return;
                Thread.Sleep(100);
            }
            throw new TestFailureException("sendButton never became enabled (CLI not ready?)");
        }

        public void SendTurn(string text, int timeoutMs)
        {
            Submit(text);
            WaitForTurnComplete(timeoutMs);
        }

        /// <summary>Types a message and presses Send without waiting for the reply.</summary>
        public void Submit(string text)
        {
            AutomationElement input = FindById("chatInput");
            if (input == null)
                throw new TestFailureException("chatInput not found");
            input.SetFocus();
            TypeInput(text);
            AutomationElement send = FindById("sendButton");
            if (send == null)
                throw new TestFailureException("sendButton not found");

            InvokePattern invoke = send.GetCurrentPattern(InvokePattern.Pattern) as InvokePattern;
            if (invoke == null)
                throw new TestFailureException("sendButton does not support InvokePattern");
            invoke.Invoke();
        }

        /// <summary>Puts <paramref name="text"/> in the chat input without sending it.</summary>
        public void TypeInput(string text)
        {
            InputValue().SetValue(text ?? "");
        }

        /// <summary>The text in the chat input.</summary>
        public string ReadInput()
        {
            return InputValue().Current.Value;
        }

        private ValuePattern InputValue()
        {
            AutomationElement input = FindById("chatInput");
            if (input == null)
                throw new TestFailureException("chatInput not found");
            ValuePattern value = input.GetCurrentPattern(ValuePattern.Pattern) as ValuePattern;
            if (value == null)
                throw new TestFailureException("chatInput does not support ValuePattern");
            return value;
        }

        public void WaitForTurnComplete(int timeoutMs)
        {
            // Wait until the button leaves Send (Stop or Steer while generating) and comes
            // back to it. Fast replies can flip Send→Stop→Send between polls; also accept
            // "still Send after a short settle" only if we never saw busy.
            Stopwatch sw = Stopwatch.StartNew();
            bool sawBusy = false;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                string label = ReadSendButton();
                if (label == null)
                {
                    Thread.Sleep(50);
                    continue;
                }
                if (label != "Send")
                {
                    sawBusy = true;
                }
                else if (sawBusy)
                {
                    return;
                }
                else if (sw.ElapsedMilliseconds > 1500)
                {
                    // Never observed busy; treat as complete after settle.
                    return;
                }
                Thread.Sleep(50);
            }
            throw new TestFailureException("Turn did not complete within " + timeoutMs + " ms");
        }

        /// <summary>The send button's label: Send, or while generating Steer or Stop. Null if not found.</summary>
        public string ReadSendButton()
        {
            AutomationElement send = FindById("sendButton");
            return send == null ? null : send.Current.Name;
        }

        /// <summary>Waits until the send button reads <paramref name="label"/>.</summary>
        public bool WaitForSendButton(string label, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (ReadSendButton() == label)
                    return true;
                Thread.Sleep(50);
            }
            return false;
        }

        /// <summary>
        /// Text of every loaded chat turn: document text plus the labels and
        /// bodies of collapsible blocks.
        /// </summary>
        public string ReadChatText()
        {
            StringBuilder sb = new StringBuilder();
            AutomationElement list = FindById("chatList");
            if (list == null)
                return "";

            foreach (AutomationElement el in list.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            {
                try
                {
                    object pattern;
                    if (el.TryGetCurrentPattern(TextPattern.Pattern, out pattern))
                        sb.AppendLine(((TextPattern)pattern).DocumentRange.GetText(-1));
                    else if (el.Current.ControlType == ControlType.Text)
                        sb.AppendLine(el.Current.Name);
                }
                catch (ElementNotAvailableException)
                {
                    // turn re-rendered mid-walk
                }
            }
            return sb.ToString();
        }

        public AutomationElement ChatList { get { return FindById("chatList"); } }

        public static void PressEscape(AutomationElement dialog)
        {
            const int WM_KEYDOWN = 0x100, WM_KEYUP = 0x101;
            IntPtr hwnd = new IntPtr(dialog.Current.NativeWindowHandle);
            PostMessage(hwnd, WM_KEYDOWN, new IntPtr(27), IntPtr.Zero);
            PostMessage(hwnd, WM_KEYUP, new IntPtr(27), IntPtr.Zero);
        }

        public bool WaitForChatText(string needle, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (ReadChatText().IndexOf(needle, StringComparison.Ordinal) >= 0)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>What the tool approval dialog showed, captured before it was answered.</summary>
        public sealed class ApprovalPrompt
        {
            public string Header;
            public string Arguments;
            public System.Windows.Rect Dialog;
            public System.Windows.Rect ApproveButton;
            public System.Windows.Rect DenyButton;
            public bool ButtonsOffscreen;

            public string Text { get { return Header + Arguments; } }
        }

        /// <summary>
        /// Waits for the GUI's tool approval dialog, presses Yes or No, and returns
        /// what it showed and where.
        /// </summary>
        public ApprovalPrompt AnswerApproval(bool yes, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                AutomationElement dialog = FindApprovalDialog();
                AutomationElement approve = FindIn(dialog, "ApproveButton");
                AutomationElement deny = FindIn(dialog, "DenyButton");
                AutomationElement arguments = FindIn(dialog, "ArgumentsText");
                if (approve != null && deny != null && arguments != null)
                {
                    StringBuilder header = new StringBuilder();
                    foreach (AutomationElement label in dialog.FindAll(
                        TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
                        header.AppendLine(label.Current.Name);

                    ApprovalPrompt prompt = new ApprovalPrompt
                    {
                        Header = header.ToString(),
                        Arguments = ((ValuePattern)arguments.GetCurrentPattern(ValuePattern.Pattern)).Current.Value,
                        Dialog = dialog.Current.BoundingRectangle,
                        ApproveButton = approve.Current.BoundingRectangle,
                        DenyButton = deny.Current.BoundingRectangle,
                        ButtonsOffscreen = approve.Current.IsOffscreen || deny.Current.IsOffscreen
                    };

                    AutomationElement button = yes ? approve : deny;
                    ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
                    return prompt;
                }
                Thread.Sleep(100);
            }
            throw new TestFailureException("Approval dialog did not appear within " + timeoutMs + " ms");
        }

        /// <summary>True if the tool approval dialog is open now.</summary>
        public bool IsApprovalDialogOpen()
        {
            return FindApprovalDialog() != null;
        }

        private AutomationElement FindApprovalDialog()
        {
            Condition isDialog = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, _gui.Id),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "ApprovalDialog"));
            return AutomationElement.RootElement.FindFirst(TreeScope.Children, isDialog)
                ?? _window.FindFirst(TreeScope.Descendants, isDialog);
        }

        /// <summary>
        /// Waits until the sidebar row titled <paramref name="title"/> reports <paramref name="status"/>
        /// ("Replying", "Waiting for approval", "New reply", or "" when idle).
        /// </summary>
        public bool WaitForHistoryStatus(string title, string status, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (ReadHistoryStatus(title) == status)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>The status of the sidebar row titled <paramref name="title"/>, or null if there is none.</summary>
        public string ReadHistoryStatus(string title)
        {
            AutomationElement list = FindById("historyList");
            try
            {
                AutomationElement item = list == null ? null : list.FindFirst(TreeScope.Children, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, title)));
                return item == null ? null : item.Current.ItemStatus;
            }
            catch (ElementNotAvailableException)
            {
                return null;   // The sidebar rebuilt its rows meanwhile.
            }
        }

        /// <summary>
        /// The control with this automation id; the one on screen when several share it (each
        /// mode's page in Options has its own, and hidden pages stay in the tree off screen).
        /// </summary>
        private static AutomationElement FindIn(AutomationElement root, string automationId)
        {
            if (root == null)
                return null;
            AutomationElementCollection all = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            foreach (AutomationElement element in all)
            {
                if (!element.Current.IsOffscreen)
                    return element;
            }
            return all.Count > 0 ? all[0] : null;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static void UseDevicePixels()
        {
            // XP has no DPI virtualization or SetProcessDPIAware entry point.
            if (Environment.OSVersion.Version.Major >= 6)
                SetProcessDPIAware();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr handle);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(int action, int param, ref NativeRect rect, int winIni);

        private struct NativeRect { public int Left, Top, Right, Bottom; }

        /// <summary>
        /// The primary screen's work area in device pixels, the same units as UI
        /// Automation's bounding rectangles.
        /// </summary>
        public static System.Windows.Rect PrimaryWorkArea()
        {
            // Unaware processes get scaled values at high DPI; UIA reports real pixels.
            UseDevicePixels();
            const int SPI_GETWORKAREA = 0x0030;
            NativeRect r = new NativeRect();
            SystemParametersInfo(SPI_GETWORKAREA, 0, ref r, 0);
            return new System.Windows.Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        public Process FindCliProcess()
        {
            List<Process> processes = CliProcesses();
            return processes.Count > 0 ? processes[0] : null;
        }

        /// <summary>How many CLIs this GUI is running: one per running chat.</summary>
        public int CountCliProcesses()
        {
            return CliProcesses().Count;
        }

        /// <summary>Waits until this GUI runs <paramref name="count"/> CLIs (a closed chat's takes a moment to exit).</summary>
        public bool WaitForCliCount(int count, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (CountCliProcesses() == count)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>
        /// Asks the window to close, as its close button does, without waiting: a confirmation
        /// it shows would block a UI Automation close until answered.
        /// </summary>
        public void RequestClose()
        {
            const int WM_CLOSE = 0x0010;
            PostMessage(new IntPtr(_window.Current.NativeWindowHandle), WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        private List<Process> CliProcesses()
        {
            List<Process> found = new List<Process>();
            foreach (Process p in Process.GetProcessesByName("SimpleLLMChatCLI"))
            {
                try
                {
                    string path = p.MainModule.FileName;
                    if (path != null &&
                        path.StartsWith(_workDir, StringComparison.OrdinalIgnoreCase)
                        && !p.HasExited)
                        found.Add(p);
                }
                catch
                {
                    // access denied / exited
                }
            }
            return found;
        }

        /// <summary>The mode dropdown's entries, top to bottom, joined by '|'.</summary>
        public string ReadModes()
        {
            AutomationElement selector = ModeSelector();
            ExpandCollapsePattern expand = (ExpandCollapsePattern)selector.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            expand.Expand();   // The items exist in the automation tree only once shown.
            try
            {
                StringBuilder sb = new StringBuilder();
                Condition items = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);
                foreach (AutomationElement item in selector.FindAll(TreeScope.Descendants, items))
                {
                    if (sb.Length > 0)
                        sb.Append('|');
                    sb.Append(item.Current.Name);
                }
                return sb.ToString();
            }
            finally
            {
                expand.Collapse();
            }
        }

        /// <summary>The mode the dropdown shows.</summary>
        public string ReadMode()
        {
            SelectionPattern selection = (SelectionPattern)ModeSelector().GetCurrentPattern(SelectionPattern.Pattern);
            AutomationElement[] selected = selection.Current.GetSelection();
            return selected.Length > 0 ? selected[0].Current.Name : null;
        }

        public bool WaitForMode(string mode, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (ReadMode() == mode)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>Picks <paramref name="mode"/> in the dropdown, as a user would.</summary>
        public void SelectMode(string mode)
        {
            AutomationElement selector = ModeSelector();
            ExpandCollapsePattern expand = (ExpandCollapsePattern)selector.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            expand.Expand();
            try
            {
                Condition byName = new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, mode));
                AutomationElement item = selector.FindFirst(TreeScope.Descendants, byName);
                if (item == null)
                    throw new TestFailureException("Mode not in the dropdown: " + mode);
                ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            }
            finally
            {
                expand.Collapse();
            }
        }

        /// <summary>Clicks Options and returns its window.</summary>
        public AutomationElement OpenOptions(int timeoutMs)
        {
            Click(_window, "Options");
            return WaitForDialog("Options", timeoutMs);
        }

        /// <summary>Opens Scheduled Tasks with the clock button.</summary>
        public AutomationElement OpenTasks(int timeoutMs)
        {
            Click(_window, "tasksButton");
            return WaitForDialog("Scheduled Tasks", timeoutMs);
        }

        /// <summary>Checks or unchecks the check box with this automation id.</summary>
        public static void SetChecked(AutomationElement root, string automationId, bool on)
        {
            AutomationElement box = FindIn(root, automationId);
            if (box == null)
                throw new TestFailureException("Check box not found: " + automationId);
            TogglePattern toggle = (TogglePattern)box.GetCurrentPattern(TogglePattern.Pattern);
            if ((toggle.Current.ToggleState == ToggleState.On) != on)
                toggle.Toggle();
        }

        /// <summary>A window of the GUI's titled <paramref name="title"/> (Options, its prompts, message boxes).</summary>
        public AutomationElement WaitForDialog(string title, int timeoutMs)
        {
            Condition isDialog = new AndCondition(
                new PropertyCondition(AutomationElement.ProcessIdProperty, _gui.Id),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
                new PropertyCondition(AutomationElement.NameProperty, title));

            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                AutomationElement dialog =
                    AutomationElement.RootElement.FindFirst(TreeScope.Children, isDialog)
                    ?? _window.FindFirst(TreeScope.Descendants, isDialog);
                if (dialog != null)
                {
                    // XP can keep returning stale UI Automation properties after close.
                    // Capture the handle while the dialog is still open.
                    CacheRequest cache = new CacheRequest();
                    cache.Add(AutomationElement.NativeWindowHandleProperty);
                    return dialog.GetUpdatedCache(cache);
                }
                Thread.Sleep(100);
            }
            throw new TestFailureException("\"" + title + "\" window did not appear within " + timeoutMs + " ms");
        }

        /// <summary>Waits for a window found by <see cref="WaitForDialog"/> to close.</summary>
        public static bool WaitForClosed(AutomationElement dialog, int timeoutMs)
        {
            IntPtr handle = new IntPtr(dialog.Cached.NativeWindowHandle);
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                try
                {
                    if (handle != IntPtr.Zero ? !IsWindow(handle) :
                        dialog.Current.IsOffscreen && dialog.Current.BoundingRectangle.IsEmpty)
                        return true;
                }
                catch (ElementNotAvailableException)
                {
                    return true;
                }
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>Presses the button in <paramref name="root"/> with this automation id, or else this name.</summary>
        public static void Click(AutomationElement root, string idOrName)
        {
            AutomationElement button = FindIn(root, idOrName) ?? root.FindFirst(TreeScope.Descendants,
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                    new PropertyCondition(AutomationElement.NameProperty, idOrName)));
            if (button == null)
                throw new TestFailureException("Button not found: " + idOrName);
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }

        /// <summary>Types into the text box with this automation id (replacing its text).</summary>
        public static void SetText(AutomationElement root, string automationId, string text)
        {
            AutomationElement box = FindIn(root, automationId);
            if (box == null)
                throw new TestFailureException("Text box not found: " + automationId);
            ((ValuePattern)box.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);
        }

        /// <summary>A control's text: a text box's value, or the name (text) of a label or button.</summary>
        public static string GetValue(AutomationElement root, string automationId)
        {
            AutomationElement element = FindIn(root, automationId);
            if (element == null)
                throw new TestFailureException("Control not found: " + automationId);
            object pattern;
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
                return ((ValuePattern)pattern).Current.Value;
            return element.Current.Name;
        }

        /// <summary>
        /// True when a control with this automation id is on screen. Hidden pages (other modes'
        /// in Options) keep theirs in the automation tree, off screen.
        /// </summary>
        public static bool IsShown(AutomationElement root, string automationId)
        {
            foreach (AutomationElement element in root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, automationId)))
            {
                if (!element.Current.IsOffscreen)
                    return true;
            }
            return false;
        }

        public static bool IsEnabled(AutomationElement root, string automationId)
        {
            AutomationElement element = FindIn(root, automationId);
            if (element == null)
                throw new TestFailureException("Control not found: " + automationId);
            return element.Current.IsEnabled;
        }

        /// <summary>Selects the radio button with this automation id.</summary>
        public static void SelectRadio(AutomationElement root, string automationId)
        {
            AutomationElement radio = FindIn(root, automationId);
            if (radio == null)
                throw new TestFailureException("Radio button not found: " + automationId);
            ((SelectionItemPattern)radio.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }

        public static bool IsSelected(AutomationElement root, string automationId)
        {
            AutomationElement element = FindIn(root, automationId);
            if (element == null)
                throw new TestFailureException("Control not found: " + automationId);
            object pattern;
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
                return ((TogglePattern)pattern).Current.ToggleState == ToggleState.On;
            return ((SelectionItemPattern)element.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected;
        }

        /// <summary>Picks <paramref name="item"/> in the combo box with this automation id.</summary>
        public static void SelectComboItem(AutomationElement root, string automationId, string item)
        {
            AutomationElement combo = FindIn(root, automationId);
            if (combo == null)
                throw new TestFailureException("Combo box not found: " + automationId);
            ExpandCollapsePattern expand = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
            expand.Expand();   // The items exist in the automation tree only once shown.
            try
            {
                AutomationElement entry = combo.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, item)));
                if (entry == null)
                    throw new TestFailureException("Not in " + automationId + ": " + item);
                ((SelectionItemPattern)entry.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            }
            finally
            {
                expand.Collapse();
            }
        }

        /// <summary>Selects the entry named <paramref name="item"/> in the list with this automation id.</summary>
        public static void SelectListItem(AutomationElement root, string automationId, string item)
        {
            AutomationElement list = FindIn(root, automationId);
            AutomationElement entry = list == null ? null : list.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, item)));
            if (entry == null)
                throw new TestFailureException("Not in " + automationId + ": " + item);
            ((SelectionItemPattern)entry.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }

        /// <summary>The item the combo box with this automation id shows.</summary>
        public static string ComboSelection(AutomationElement root, string automationId)
        {
            AutomationElement combo = FindIn(root, automationId);
            if (combo == null)
                throw new TestFailureException("Combo box not found: " + automationId);
            AutomationElement[] selected = ((SelectionPattern)combo.GetCurrentPattern(SelectionPattern.Pattern)).Current.GetSelection();
            return selected.Length > 0 ? selected[0].Current.Name : null;
        }

        /// <summary>Every label in <paramref name="root"/>, one per line: what a person reads in a dialog.</summary>
        public static string ReadAllText(AutomationElement root)
        {
            StringBuilder sb = new StringBuilder();
            foreach (AutomationElement label in root.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
                sb.AppendLine(label.Current.Name);
            return sb.ToString();
        }

        /// <summary>
        /// Waits for a message box titled <paramref name="title"/>, returns what it says, and
        /// presses <paramref name="button"/> to close it.
        /// </summary>
        public string AnswerMessageBox(string title, string button, int timeoutMs)
        {
            AutomationElement box = WaitForDialog(title, timeoutMs);
            string text = ReadAllText(box);
            Click(box, button);
            WaitForClosed(box, timeoutMs);
            return text;
        }

        /// <summary>Closes a window as its close button would.</summary>
        public static void CloseWindow(AutomationElement window)
        {
            ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
        }

        /// <summary>Selects the first tree item named <paramref name="name"/> (Options' categories).</summary>
        public static void SelectTreeItem(AutomationElement root, string name)
        {
            AutomationElement item = root.FindFirst(TreeScope.Descendants, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
                new PropertyCondition(AutomationElement.NameProperty, name)));
            if (item == null)
                throw new TestFailureException("Tree item not found: " + name);
            ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
        }

        /// <summary>True while a reply is generating (the send button reads Stop or Steer).</summary>
        public bool IsGenerating()
        {
            string label = ReadSendButton();
            return label != null && label != "Send";
        }

        private AutomationElement ModeSelector()
        {
            AutomationElement selector = FindById("modeSelector");
            if (selector == null)
                throw new TestFailureException("modeSelector not found");
            return selector;
        }

        /// <summary>Opens or closes the history sidebar (the History toggle button).</summary>
        public void ToggleHistory()
        {
            AutomationElement button = FindById("historyButton");
            if (button == null)
                throw new TestFailureException("historyButton not found");
            ((TogglePattern)button.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
        }

        /// <summary>Clicks New Chat.</summary>
        public void NewChat()
        {
            Condition byName = new PropertyCondition(AutomationElement.NameProperty, "New Chat");
            AutomationElement button = _window.FindFirst(TreeScope.Descendants, byName);
            if (button == null)
                throw new TestFailureException("New Chat button not found");
            ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }

        /// <summary>
        /// The sidebar's entries, top to bottom, as "title" or "title*" for the
        /// selected one (the open chat, unless the arrow keys moved it).
        /// </summary>
        public string ReadHistory()
        {
            AutomationElement list = FindById("historyList");
            if (list == null)
                return null;
            StringBuilder sb = new StringBuilder();
            Condition items = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem);
            try
            {
                foreach (AutomationElement item in list.FindAll(TreeScope.Children, items))
                {
                    SelectionItemPattern selection = item.GetCurrentPattern(SelectionItemPattern.Pattern) as SelectionItemPattern;
                    if (sb.Length > 0)
                        sb.Append('|');
                    sb.Append(item.Current.Name);
                    if (selection != null && selection.Current.IsSelected)
                        sb.Append('*');
                }
            }
            catch (ElementNotAvailableException)
            {
                return null;   // The sidebar rebuilt its rows mid-read; the caller reads again.
            }
            return sb.ToString();
        }

        /// <summary>Opens the sidebar chat titled <paramref name="title"/> with a mouse click, as a user would.</summary>
        public void OpenHistory(string title)
        {
            AutomationElement list = FindById("historyList");
            AutomationElement item = list == null ? null : list.FindFirst(TreeScope.Children, new AndCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.NameProperty, title)));
            if (item == null)
                throw new TestFailureException("Chat not in the sidebar: " + title);

            ClickAtCenter(item);
        }

        public static void ClickAtCenter(AutomationElement item)
        {
            System.Windows.Rect r = item.Current.BoundingRectangle;
            UseDevicePixels();   // Bounding rectangles are in device pixels.
            SetCursorPos((int)(r.Left + r.Width / 2), (int)(r.Top + r.Height / 2));
            const int MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
            mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
            mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, IntPtr.Zero);
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern void mouse_event(int flags, int dx, int dy, int data, IntPtr extraInfo);

        public bool WaitForHistory(string expected, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (ReadHistory() == expected)
                    return true;
                Thread.Sleep(100);
            }
            return false;
        }

        /// <summary>
        /// A control of the main window, by automation id. Found once, then kept: the window's
        /// controls live as long as it does, and a search walks the chat list, which can miss
        /// while switching chats swaps every turn in it.
        /// </summary>
        private AutomationElement FindById(string automationId)
        {
            if (_window == null) return null;

            AutomationElement element;
            if (_controls.TryGetValue(automationId, out element))
            {
                try
                {
                    string unused = element.Current.AutomationId;   // Throws once the control is gone.
                    return element;
                }
                catch (ElementNotAvailableException)
                {
                    _controls.Remove(automationId);
                }
            }

            Condition cond = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            element = _window.FindFirst(TreeScope.Descendants, cond);
            if (element != null)
                _controls[automationId] = element;
            return element;
        }

        private static AutomationElement WaitForWindow(Process process, int timeoutMs)
        {
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                process.Refresh();
                if (process.HasExited)
                    throw new TestFailureException("GUI exited early with code " + process.ExitCode);
                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    AutomationElement el = AutomationElement.FromHandle(process.MainWindowHandle);
                    if (el != null)
                        return el;
                }
                Thread.Sleep(100);
            }
            return null;
        }

        public void Dispose()
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName("SimpleLLMChatCLI"))
                {
                    try
                    {
                        string path = null;
                        try { path = p.MainModule.FileName; } catch { }
                        if (path != null && path.StartsWith(_workDir, StringComparison.OrdinalIgnoreCase))
                            p.Kill();
                    }
                    catch { }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch { }

            if (_gui != null)
            {
                try
                {
                    if (!_gui.HasExited)
                        _gui.Kill();
                }
                catch { }
                try { _gui.Dispose(); } catch { }
                _gui = null;
            }
        }
    }
}

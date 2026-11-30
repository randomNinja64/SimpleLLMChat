using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Scheduled tasks (see ScheduledTasks): the list, and the selected task's settings. A
    /// change is kept until Save, which writes task.ini and registers the task with Windows
    /// Task Scheduler (or removes it, when it is disabled). New Task, Rename and Delete take
    /// effect at once.
    /// </summary>
    public partial class TasksWindow : Window
    {
        private static readonly TaskRepeatUnit[] Units =
        {
            TaskRepeatUnit.Minutes, TaskRepeatUnit.Hours, TaskRepeatUnit.Days, TaskRepeatUnit.Weeks, TaskRepeatUnit.Months
        };

        private readonly ObservableCollection<string> _tasks = new ObservableCollection<string>();

        // MonthWeekdayCombo's days, from the culture's first day of the week.
        private readonly DayOfWeek[] _weekdays = new DayOfWeek[7];

        // Runs started with Run Now, by task name, until they exit.
        private readonly Dictionary<string, Process> _running = new Dictionary<string, Process>(StringComparer.OrdinalIgnoreCase);

        // The task the page shows, or null.
        private string _current;

        // Unsaved changes on the page; Save is enabled while there are.
        private bool Dirty
        {
            get { return SaveButton.IsEnabled; }
            set { SaveButton.IsEnabled = value; }
        }

        // True while code, not the user, fills the page or the list.
        private bool _loading;

        public TasksWindow()
        {
            InitializeComponent();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            FontHandler.ApplyFontToWindow(this);
            TaskList.ItemsSource = _tasks;
            foreach (TaskRepeatUnit unit in Units)
                UnitCombo.Items.Add(unit.ToString().ToLowerInvariant());
            for (int week = 1; week < ScheduledTask.MonthWeekNames.Length; week++)
                MonthWeekCombo.Items.Add(ScheduledTask.MonthWeekNames[week]);
            DateTimeFormatInfo format = CultureInfo.CurrentCulture.DateTimeFormat;
            for (int i = 0; i < 7; i++)
            {
                _weekdays[i] = (DayOfWeek)(((int)format.FirstDayOfWeek + i) % 7);
                MonthWeekdayCombo.Items.Add(format.GetDayName(_weekdays[i]));
            }
            Options.RestrictToDigits(IntervalBox);
            Options.RestrictToDigits(MonthDayBox);

            // Any change marks the page unsaved.
            foreach (TextBox box in new[] { IntervalBox, StartTimeBox, MonthDayBox, PromptBox, WorkingDirectoryBox, OutputFileBox })
                box.TextChanged += (s, a) => Changed();
            EnabledCheck.Checked += (s, a) => Changed();
            EnabledCheck.Unchecked += (s, a) => Changed();
            foreach (RadioButton radio in new[] { RepeatRadio, OnceRadio, LogonRadio, MonthDayRadio, MonthWeekRadio, AppendRadio, ReplaceRadio })
                radio.Checked += (s, a) => Changed();
            foreach (ComboBox combo in new[] { UnitCombo, ModeCombo, MonthWeekCombo, MonthWeekdayCombo })
                combo.SelectionChanged += (s, a) => Changed();
            StartDatePicker.SelectedDateChanged += (s, a) => Changed();

            RefreshList(null);
        }

        // --- List ---

        /// <summary>Rereads the tasks folder and selects <paramref name="select"/> (else the first task).</summary>
        private void RefreshList(string select)
        {
            List<string> names;
            try
            {
                names = ScheduledTasks.List();
            }
            catch (Exception ex)
            {
                ShowError("Failed to read the tasks folder: " + ex.Message);
                names = new List<string>();
            }

            _loading = true;
            _tasks.Clear();
            string selected = null;
            foreach (string name in names)
            {
                _tasks.Add(name);
                if (string.Equals(name, select, StringComparison.OrdinalIgnoreCase))
                    selected = name;
            }
            if (selected == null && names.Count > 0)
                selected = names[0];
            TaskList.SelectedItem = selected;
            _loading = false;

            TaskListEmptyText.Visibility = names.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowTask(selected);
        }

        private void TaskList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string picked = TaskList.SelectedItem as string;
            if (_loading || string.Equals(picked, _current, StringComparison.Ordinal))
                return;

            if (!ConfirmLeave())
            {
                // Stay on the task with the unsaved changes (ignored above, as it is the current one).
                TaskList.SelectedItem = _current;
                return;
            }
            ShowTask(picked);
        }

        private void TaskList_KeyDown(object sender, KeyEventArgs e)
        {
            if (_current == null)
                return;
            if (e.Key == Key.F2)
                RenameTask();
            else if (e.Key == Key.Delete)
                DeleteTask();
            else
                return;
            e.Handled = true;
        }

        // Built when it opens, on a task only.
        private void TaskList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            DependencyObject node = e.OriginalSource as DependencyObject;
            while (node != null && !(node is ListBoxItem))
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

            // Right-clicking selects the item first; a cancelled switch leaves another one showing.
            if (node == null || !string.Equals(((ListBoxItem)node).DataContext as string, _current, StringComparison.Ordinal))
            {
                e.Handled = true;
                return;
            }

            ContextMenu menu = TaskList.ContextMenu;
            menu.Items.Clear();
            menu.Items.Add(MenuItemFor("Rename...", RenameTask));
            menu.Items.Add(MenuItemFor("Delete", DeleteTask));
            menu.Items.Add(new Separator());
            MenuItem run = MenuItemFor("Run Now", RunNow);
            run.IsEnabled = !_running.ContainsKey(_current);
            menu.Items.Add(run);
        }

        private static MenuItem MenuItemFor(string header, Action action)
        {
            MenuItem item = new MenuItem { Header = header };
            item.Click += (s, a) => action();
            return item;
        }

        // --- Page ---

        private void ShowTask(string name)
        {
            _current = name;
            Dirty = false;
            bool shown = name != null;
            TaskPage.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            NoTaskText.Visibility = shown ? Visibility.Collapsed : Visibility.Visible;
            if (!shown)
                return;

            ScheduledTask task;
            try
            {
                task = ScheduledTask.Load(name);
            }
            catch (Exception ex)
            {
                ShowError("Failed to read the task: " + ex.Message);
                task = ScheduledTask.CreateDefault(name);
            }

            _loading = true;
            TaskHeading.Content = name;
            NameBox.Text = name;
            EnabledCheck.IsChecked = task.Enabled;
            RepeatRadio.IsChecked = task.Schedule == TaskScheduleKind.Repeat;
            OnceRadio.IsChecked = task.Schedule == TaskScheduleKind.Once;
            LogonRadio.IsChecked = task.Schedule == TaskScheduleKind.AtLogon;
            IntervalBox.Text = task.Interval.ToString(CultureInfo.InvariantCulture);
            UnitCombo.SelectedIndex = Array.IndexOf(Units, task.Unit);
            StartDatePicker.SelectedDate = task.Start.Date;
            StartTimeBox.Text = task.Start.ToString("HH':'mm", CultureInfo.InvariantCulture);
            MonthDayRadio.IsChecked = task.MonthWeek == 0;
            MonthWeekRadio.IsChecked = task.MonthWeek > 0;
            MonthDayBox.Text = task.MonthDay.ToString(CultureInfo.InvariantCulture);
            MonthWeekCombo.SelectedIndex = Math.Max(0, task.MonthWeek - 1);
            MonthWeekdayCombo.SelectedIndex = Array.IndexOf(_weekdays, task.MonthWeekday);
            PromptBox.Text = task.Prompt;
            WorkingDirectoryBox.Text = task.WorkingDirectory;
            OutputFileBox.Text = task.OutputFile;
            AppendRadio.IsChecked = !task.OverwriteOutput;
            ReplaceRadio.IsChecked = task.OverwriteOutput;

            List<string> modes;
            try { modes = ModeRegistry.List(); }
            catch (Exception) { modes = new List<string> { ModeRegistry.DefaultName }; }
            string mode = ModeRegistry.Resolve(task.Mode);
            if (mode == null)
            {
                modes.Add(task.Mode);   // Shown as it is; Save says it is gone.
                mode = task.Mode;
            }
            ModeCombo.ItemsSource = modes;
            ModeCombo.SelectedItem = mode;
            _loading = false;

            UpdateScheduleUi();
            RefreshStatus();
        }

        private void Changed()
        {
            if (_loading || _current == null)
                return;
            Dirty = true;
            UpdateScheduleUi();
        }

        /// <summary>Shows and enables the fields the schedule uses.</summary>
        private void UpdateScheduleUi()
        {
            bool repeat = RepeatRadio.IsChecked == true;
            IntervalBox.IsEnabled = repeat;
            UnitCombo.IsEnabled = repeat;
            bool logon = LogonRadio.IsChecked == true;
            StartSection.Visibility = logon ? Visibility.Collapsed : Visibility.Visible;
            MonthlySection.Visibility = repeat && UnitCombo.SelectedIndex == Array.IndexOf(Units, TaskRepeatUnit.Months)
                ? Visibility.Visible : Visibility.Collapsed;
            MonthDayBox.IsEnabled = MonthDayRadio.IsChecked == true;
            MonthWeekCombo.IsEnabled = MonthWeekdayCombo.IsEnabled = MonthWeekRadio.IsChecked == true;
        }

        /// <summary>The task as the page shows it, or null with why the page can't be read.</summary>
        private ScheduledTask ReadPage(out string error)
        {
            error = null;
            var task = new ScheduledTask
            {
                Name = _current,
                Enabled = EnabledCheck.IsChecked == true,
                Schedule = OnceRadio.IsChecked == true ? TaskScheduleKind.Once
                    : LogonRadio.IsChecked == true ? TaskScheduleKind.AtLogon
                    : TaskScheduleKind.Repeat,
                Unit = UnitCombo.SelectedIndex >= 0 ? Units[UnitCombo.SelectedIndex] : TaskRepeatUnit.Days,
                MonthWeek = MonthWeekRadio.IsChecked == true ? MonthWeekCombo.SelectedIndex + 1 : 0,
                MonthWeekday = MonthWeekdayCombo.SelectedIndex >= 0 ? _weekdays[MonthWeekdayCombo.SelectedIndex] : DayOfWeek.Monday,
                Prompt = PromptBox.Text,
                Mode = ModeCombo.SelectedItem as string ?? ModeRegistry.DefaultName,
                WorkingDirectory = WorkingDirectoryBox.Text.Trim(),
                OutputFile = OutputFileBox.Text.Trim(),
                OverwriteOutput = ReplaceRadio.IsChecked == true
            };
            bool monthly = task.Unit == TaskRepeatUnit.Months && task.Schedule == TaskScheduleKind.Repeat;

            int monthDay;
            if (int.TryParse(MonthDayBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out monthDay))
                task.MonthDay = monthDay;
            else if (monthly && task.MonthWeek == 0)
            {
                error = "Enter the day of the month the task runs on.";
                return null;
            }

            int interval;
            if (!int.TryParse(IntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out interval))
            {
                if (task.Schedule == TaskScheduleKind.Repeat)
                {
                    error = "Enter how often the task runs.";
                    return null;
                }
                interval = 1;
            }
            task.Interval = interval;

            DateTime time;
            if (!DateTime.TryParseExact(StartTimeBox.Text.Trim(), new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            {
                error = "Enter the start time as hours and minutes, e.g. 09:00 or 17:30.";
                return null;
            }
            DateTime date = StartDatePicker.SelectedDate ?? DateTime.Today;
            task.Start = date.Date.AddHours(time.Hour).AddMinutes(time.Minute);
            return task;
        }

        // --- Status ---

        /// <summary>Next run (from Task Scheduler) and last run (lastrun.ini), read off the UI thread.</summary>
        private void RefreshStatus()
        {
            string name = _current;
            if (name == null)
                return;

            ScheduledTask task;
            try { task = ScheduledTask.Load(name); }
            catch (Exception) { return; }

            bool running = _running.ContainsKey(name);
            RunNowButton.IsEnabled = !running;
            OpenOutputButton.IsEnabled = File.Exists(task.ResolvedOutputFile());
            NextRunText.Text = running ? "Running now..." : "Next run: checking...";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                SchedulerStatus status;
                ScheduledTaskRun last;
                try { status = WindowsTaskScheduler.Query(name); }
                catch (Exception) { status = new SchedulerStatus(); }
                try { last = ScheduledTaskRun.Load(name); }
                catch (Exception) { last = null; }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!string.Equals(name, _current, StringComparison.Ordinal))
                        return;
                    if (_running.ContainsKey(name))
                        NextRunText.Text = "Running now...";
                    else
                        NextRunText.Text = NextRunLine(task, status);
                    LastRunText.Text = last == null
                        ? "Last run: never"
                        : "Last run: " + last.Time.ToString("g", CultureInfo.CurrentCulture) + ", " + last.Result;
                }));
            });
        }

        private static string NextRunLine(ScheduledTask task, SchedulerStatus status)
        {
            if (!task.Enabled)
                return "Next run: none (disabled)";
            if (!status.Registered)
                return "Next run: not scheduled. Press Save to schedule it.";
            if (task.Schedule == TaskScheduleKind.AtLogon)
                return "Next run: at logon";
            string next = (status.NextRun ?? string.Empty).Trim();
            if (next.Length == 0 || next.Equals("N/A", StringComparison.OrdinalIgnoreCase))
                return "Next run: none";
            return "Next run: " + next;
        }

        // --- Buttons ---

        private void NewTaskButton_Click(object sender, RoutedEventArgs e)
        {
            NewTask();
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            Save();
        }

        private void RunNowButton_Click(object sender, RoutedEventArgs e)
        {
            RunNow();
        }

        private void RenameButton_Click(object sender, RoutedEventArgs e)
        {
            RenameTask();
        }

        private void DeleteButton_Click(object sender, RoutedEventArgs e)
        {
            DeleteTask();
        }

        private void BrowseWorkingDirectory_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = "Folder the task runs in:";
                string current = Environment.ExpandEnvironmentVariables(WorkingDirectoryBox.Text.Trim());
                if (Directory.Exists(current))
                    dialog.SelectedPath = current;
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                    WorkingDirectoryBox.Text = dialog.SelectedPath;
            }
        }

        private void BrowseOutputFile_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
                OverwritePrompt = false,
                FileName = OutputFileBox.Text.Trim().Length > 0 ? Path.GetFileName(OutputFileBox.Text.Trim()) : "responses.txt"
            };
            if (dialog.ShowDialog(this) == true)
                OutputFileBox.Text = dialog.FileName;
        }

        private void OpenOutputButton_Click(object sender, RoutedEventArgs e)
        {
            if (_current == null)
                return;
            string path = ScheduledTask.Load(_current).ResolvedOutputFile();
            try
            {
                Process.Start(path);
            }
            catch (Exception ex)
            {
                ShowError("Failed to open the response log: " + ex.Message);
            }
        }

        // --- Actions ---

        private void NewTask()
        {
            if (!ConfirmLeave())
                return;
            string name = NamePrompt.Show(this, "New Task", "Name:", string.Empty, n => ScheduledTasks.ValidateName(n));
            if (name == null)
                return;

            try
            {
                ScheduledTask.CreateDefault(name).Save();
            }
            catch (Exception ex)
            {
                ShowError("Failed to create the task: " + ex.Message);
                return;
            }

            RefreshList(name);
            // Not scheduled until saved with a prompt.
            Dirty = true;
            PromptBox.Focus();
        }

        /// <summary>Saves the page and registers the task (or removes it, disabled). False when nothing was saved.</summary>
        private bool Save()
        {
            string error;
            ScheduledTask task = ReadPage(out error);
            if (task != null && task.Enabled)
                error = task.Validate();
            if (task == null || error != null)
            {
                ShowError(error);
                return false;
            }

            try
            {
                task.Save();
            }
            catch (Exception ex)
            {
                ShowError("Failed to save the task: " + ex.Message);
                return false;
            }
            Dirty = false;

            string problem;
            Cursor = Cursors.Wait;
            try
            {
                problem = task.Enabled ? WindowsTaskScheduler.Register(task, this) : WindowsTaskScheduler.Unregister(task.Name);
            }
            finally
            {
                Cursor = null;
            }
            if (problem != null)
            {
                MessageBox.Show(this,
                    "The task was saved, but " + (task.Enabled ? "it couldn't be scheduled" : "it couldn't be removed from Task Scheduler")
                    + ":\n\n" + problem,
                    "Scheduled Tasks", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            RefreshStatus();
            return true;
        }

        /// <summary>Runs the task now (saving first), in the background as Task Scheduler would.</summary>
        private void RunNow()
        {
            string name = _current;
            if (name == null || _running.ContainsKey(name))
                return;
            if (Dirty && !Save())
                return;

            ScheduledTask task = ScheduledTask.Load(name);
            string problem = task.Validate();
            if (problem != null)
            {
                ShowError(problem);
                return;
            }

            Process process;
            try
            {
                var info = new ProcessStartInfo(WindowsTaskScheduler.CliPath, WindowsTaskScheduler.CliArguments(name))
                {
                    WorkingDirectory = task.ResolvedWorkingDirectory(),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                process = new Process { StartInfo = info, EnableRaisingEvents = true };
                process.Exited += (s, a) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _running.Remove(name);
                    process.Dispose();
                    if (string.Equals(name, _current, StringComparison.Ordinal))
                        RefreshStatus();
                }));
                process.Start();
            }
            catch (Exception ex)
            {
                ShowError("Failed to start the task: " + ex.Message);
                return;
            }
            _running[name] = process;
            RefreshStatus();
        }

        private void RenameTask()
        {
            string oldName = _current;
            if (oldName == null || !CanChange(oldName) || !ConfirmLeave())
                return;
            string newName = NamePrompt.Show(this, "Rename Task", "Name:", oldName, n => ScheduledTasks.ValidateName(n, oldName));
            if (newName == null || string.Equals(newName, oldName, StringComparison.Ordinal))
                return;

            ScheduledTask task = ScheduledTask.Load(oldName);
            string problem = WindowsTaskScheduler.Unregister(oldName);
            try
            {
                MoveFolder(ScheduledTasks.DirectoryFor(oldName), ScheduledTasks.DirectoryFor(newName),
                    string.Equals(oldName, newName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex)
            {
                ShowError("Failed to rename the task: " + ex.Message);
                if (task.Enabled)
                    WindowsTaskScheduler.Register(task, this);   // Back as it was.
                return;
            }

            task.Name = newName;
            if (problem == null && task.Enabled)
                problem = WindowsTaskScheduler.Register(task, this);
            RefreshList(newName);
            if (problem != null)
                MessageBox.Show(this, "The task was renamed, but Task Scheduler couldn't be updated:\n\n" + problem,
                    "Scheduled Tasks", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private void DeleteTask()
        {
            string name = _current;
            if (name == null || !CanChange(name))
                return;
            MessageBoxResult answer = MessageBox.Show(this,
                "Delete \"" + name + "\"? Its folder is deleted too, with the response log if it is kept there.",
                "Delete Task", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;

            string problem = WindowsTaskScheduler.Unregister(name);
            if (problem != null)
            {
                ShowError("Failed to remove the task from Task Scheduler: " + problem);
                return;
            }
            try
            {
                Directory.Delete(ScheduledTasks.DirectoryFor(name), true);
            }
            catch (Exception ex)
            {
                ShowError("Failed to delete the task's folder: " + ex.Message);
            }
            RefreshList(null);
        }

        /// <summary>A task that is running can't be renamed or deleted: the run writes into its folder.</summary>
        private bool CanChange(string name)
        {
            if (!_running.ContainsKey(name))
                return true;
            MessageBox.Show(this, "\"" + name + "\" is running. Wait for it to finish.",
                "Scheduled Tasks", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        private static void MoveFolder(string from, string to, bool caseOnly)
        {
            if (!caseOnly)
            {
                Directory.Move(from, to);
                return;
            }
            string temp = from + ".renaming-" + Guid.NewGuid().ToString("N");
            Directory.Move(from, temp);
            try
            {
                Directory.Move(temp, to);
            }
            catch
            {
                Directory.Move(temp, from);
                throw;
            }
        }

        /// <summary>Before leaving a task with unsaved changes: save them, drop them, or stay (false).</summary>
        private bool ConfirmLeave()
        {
            if (!Dirty)
                return true;
            MessageBoxResult answer = MessageBox.Show(this, "Save changes to \"" + _current + "\"?",
                "Scheduled Tasks", MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Yes);
            if (answer == MessageBoxResult.Cancel)
                return false;
            if (answer == MessageBoxResult.Yes)
                return Save();
            ShowTask(_current);   // Back to what is saved.
            return true;
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (!ConfirmLeave())
                e.Cancel = true;
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

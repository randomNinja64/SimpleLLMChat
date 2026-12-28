using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Options: Application's pages (globalsettings.ini), then a branch per mode (its
    /// mode.ini; see <see cref="ModeEditor"/>). OK and Apply save both. Adding, renaming
    /// and deleting a mode take effect at once, whatever button closes the window.
    /// </summary>
    public partial class Options : Window, INotifyPropertyChanged
    {
        private readonly Func<ProcessHandler> _processHandler;
        private readonly bool _setupMode;
        private readonly List<string> _availableTools;
        private readonly List<ToolOptionDefinition> _toolOptions;
        private readonly List<string> _systemFonts;
        private readonly List<ModeEditor> _modes = new List<ModeEditor>();

        // Setup: the page shown (its tree item; the tree itself is hidden).
        private TreeViewItem _setupStep;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>Settings were saved (OK, Apply, Index Now): reload them.</summary>
        public event Action Applied;

        /// <summary>A mode was renamed (old name, new name); its folder has already moved.</summary>
        public event Action<string, string> ModeRenamed;

        /// <summary>A mode was deleted.</summary>
        public event Action<string> ModeDeleted;

        /// <summary>Whether a chat in the named mode is replying: the mode can't be renamed or deleted until it ends.</summary>
        public Func<string, bool> IsReplyingIn { get; set; }

        public Options()
            : this((Func<ProcessHandler>)null)
        {
        }

        /// <param name="processHandler">The CLI process, for Index Now and Clear Index (it is replaced when the chat restarts).</param>
        public Options(Func<ProcessHandler> processHandler)
            : this(processHandler, false)
        {
        }

        /// <param name="setupMode">
        /// First-run setup: pages are stepped through with Back/Next, the connection comes
        /// first, and tool pages are left out when no tools are installed.
        /// </param>
        private Options(Func<ProcessHandler> processHandler, bool setupMode)
        {
            _processHandler = processHandler;
            _setupMode = setupMode;
            InitializeComponent();
            DataContext = this;

            // Setup hides the tree, so it does not need the extra width.
            // Set before the window is shown so it is centered at this size.
            if (setupMode)
            {
                MinWidth = 620;
                MaxWidth = 660;
                Width = 620;
            }

            AppearanceItem.Tag = AppearancePage;
            RagItem.Tag = RagPage;
            SystemItem.Tag = SystemPage;
            ToolsItem.Tag = ToolsPage;

            string toolsDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tools");
            _availableTools = ToolOptionsRegistry.LoadToolDisplayNames(toolsDir);
            _toolOptions = ToolOptionsRegistry.LoadOptionsFromDirectory(toolsDir);

            _systemFonts = Fonts.SystemFontFamilies
                .Select(f => f.Source)
                .OrderBy(f => f)
                .ToList();
            _systemFonts.Insert(0, "Default");

            InitializeDefaults();
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            FontHandler.ApplyFontToWindow(this);

            LoadSettings(App.Config);
            RestrictToDigits(ChatHistoryLimitTextBox);
            RestrictToDigits(MaxContextImagesTextBox);
            RestrictToDigits(MaxSessionsTextBox);

            List<string> modes;
            try
            {
                modes = ModeRegistry.List();
            }
            catch (Exception ex)
            {
                ShowError("Failed to read the modes folder: " + ex.Message);
                modes = new List<string>();
            }
            foreach (string mode in modes)
                AddEditor(mode);
            PlaceIndexPanel();

            // Modes start collapsed, but a lone Default has nothing to tell apart from:
            // its pages (model, prompt, tools) are shown.
            if (_modes.Count == 1)
                _modes[0].Node.IsExpanded = true;

            if (_setupMode)
                EnterSetupMode();
            else
                AppearanceItem.IsSelected = true;

            IndexingStatusHub.Updated += OnIndexingStatusUpdated;
            RefreshIndexingStatusUi();
            Closed += Options_Closed;

            // Wait for the initial bindings to populate the controls.
            if (_setupMode) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                ContentGrid.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(SettingsChanged), true);
                ContentGrid.AddHandler(PasswordBox.PasswordChangedEvent, new RoutedEventHandler(SettingsChanged), true);
                ContentGrid.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler(SettingsChanged), true);
                ContentGrid.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler(SettingsChanged), true);
                ContentGrid.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler(SettingsChanged), true);
            }));
        }

        private void SettingsChanged(object sender, RoutedEventArgs e)
        {
            // Mode renames take effect immediately.
            if (e.OriginalSource is TextBox box && box.IsReadOnly)
                return;

            ApplyButton.IsEnabled = true;
        }

        // --- Buttons ---

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (ApplyChanges())
                DialogResult = true;
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyChanges();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        /// <summary>Writes globalsettings.ini and every mode's mode.ini, then raises <see cref="Applied"/>.</summary>
        private bool ApplyChanges()
        {
            try
            {
                SaveGlobalSettings();
                ModeRegistry.EnsureDefault();
                foreach (ModeEditor mode in _modes)
                    mode.Save();
            }
            catch (Exception ex)
            {
                ShowError("Failed to save settings: " + ex.Message);
                return false;
            }

            ApplyButton.IsEnabled = false;
            if (Applied != null)
                Applied();
            return true;
        }

        private void ChooseColorsButton_Click(object sender, RoutedEventArgs e)
        {
            var colorsForm = new ColorsForm
            {
                Owner = this
            };
            colorsForm.ShowDialog();
        }

        internal string PickModel(string providerName, string currentModel)
        {
            var provider = FindProvider(providerName);
            return ModelChooserDialog.Pick(
                this,
                provider?.ServerUrl.Trim(),
                provider?.ApiKey,
                currentModel,
                "A provider must be selected before listing models.");;
        }

        private void JevModelListButton_Click(object sender, RoutedEventArgs e)
        {
            string baseUrl = JevModelsBaseUrl(JevBaseUrl);
            string picked = ModelChooserDialog.Pick(
                this,
                baseUrl,
                JevApiKeyPasswordBox.Password,
                JevModel,
                "Enter a Jev-compatible URL before listing models.");
            if (picked != null)
                JevModel = picked;
        }

        private void EmbeddingsModelListButton_Click(object sender, RoutedEventArgs e)
        {
            var provider = FindProvider(ActiveEditor?.Provider);
            string baseUrl = EmbeddingsEndpoint;
            if (string.IsNullOrEmpty(baseUrl))
                baseUrl = provider?.ServerUrl;
            if (baseUrl != null)
                baseUrl = baseUrl.Trim();

            string apiKey = EmbeddingsApiKeyPasswordBox.Password;
            if (string.IsNullOrEmpty(apiKey))
                apiKey = provider?.ApiKey ?? "";

            string picked = ModelChooserDialog.Pick(
                this,
                baseUrl,
                apiKey,
                EmbeddingsModel,
                "Enter an embeddings endpoint (or configure an LLM server) before listing models.");
            if (picked != null)
                EmbeddingsModel = picked;
        }

        // --- The tree ---

        /// <summary>
        /// Shows the selected item's page. Application and Modes have no pages of their own:
        /// they open their first item (Appearance, Default). Picking a mode expands it.
        /// </summary>
        private void CategoryTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            // Fires during InitializeComponent, before the pages exist.
            if (ContentGrid == null || _setupMode)
                return;

            var item = CategoryTree.SelectedItem as TreeViewItem;
            if (item == ApplicationItem || item == ModesItem)
            {
                TreeViewItem first = item == ApplicationItem ? AppearanceItem
                    : DefaultEditor != null ? DefaultEditor.Node : null;
                if (first != null)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        item.IsExpanded = true;
                        first.IsSelected = true;
                    }));
                }
                return;
            }

            ShowPage(item != null ? item.Tag as UIElement : null);

            // A mode opens when picked and stays open; modes start collapsed.
            ModeEditor owner = EditorFor(item);
            if (owner != null)
                owner.Node.IsExpanded = true;
        }

        private void ShowPage(UIElement page)
        {
            foreach (UIElement child in ContentGrid.Children)
                child.Visibility = Visibility.Collapsed;
            if (page != null)
                page.Visibility = Visibility.Visible;
        }

        /// <summary>The mode whose branch <paramref name="item"/> is in, or null.</summary>
        private ModeEditor EditorFor(TreeViewItem item)
        {
            if (item == null)
                return null;
            foreach (ModeEditor mode in _modes)
            {
                if (item == mode.Node || mode.Node.Items.Contains(item))
                    return mode;
            }
            return null;
        }

        private ModeEditor DefaultEditor
        {
            get { return _modes.FirstOrDefault(m => m.IsDefault); }
        }

        private ModeEditor AddEditor(string name)
        {
            var mode = new ModeEditor(this, name, _availableTools, _toolOptions);
            mode.RefreshProviders(_providers, ProviderFor(mode));
            foreach (FrameworkElement page in mode.Pages)
                ContentGrid.Children.Add(page);
            if (!mode.IsDefault)
                AttachModeMenu(mode);
            _modes.Add(mode);
            PlaceInTree(mode);
            return mode;
        }

        /// <summary>Puts the mode's branch in order under Modes: Default, then by name.</summary>
        private void PlaceInTree(ModeEditor mode)
        {
            var selected = CategoryTree.SelectedItem as TreeViewItem;
            ModesItem.Items.Remove(mode.Node);

            int index = 0;
            foreach (ModeEditor other in _modes)
            {
                if (other != mode && (other.IsDefault
                    || (!mode.IsDefault && string.Compare(other.Name, mode.Name, StringComparison.OrdinalIgnoreCase) < 0)))
                    index++;
            }
            ModesItem.Items.Insert(index, mode.Node);

            // Removing the branch dropped the tree's selection if it was in it.
            if (selected != null && EditorFor(selected) == mode)
            {
                selected.IsSelected = false;
                selected.IsSelected = true;
            }
        }

        // Rename and Delete on the mode's own item; its pages' items have no menu.
        private void AttachModeMenu(ModeEditor mode)
        {
            var rename = new MenuItem { Header = "Rename..." };
            rename.Click += (s, e) => RenameMode(mode);
            var delete = new MenuItem { Header = "Delete" };
            delete.Click += (s, e) => DeleteMode(mode);

            mode.Node.ContextMenu = new ContextMenu();
            mode.Node.ContextMenu.Items.Add(rename);
            mode.Node.ContextMenu.Items.Add(delete);
            mode.Node.ContextMenuOpening += (s, e) =>
            {
                if (ItemFrom(e.OriginalSource as DependencyObject) != mode.Node)
                    e.Handled = true;
            };
        }

        private static TreeViewItem ItemFrom(DependencyObject node)
        {
            while (node != null && !(node is TreeViewItem))
                node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
            return node as TreeViewItem;
        }

        // --- Modes ---

        private void AddModeButton_Click(object sender, RoutedEventArgs e)
        {
            string name = NamePrompt.Show(this, "Add Mode", "Name:", string.Empty, n => ModeRegistry.ValidateName(n));
            if (name == null)
                return;

            try
            {
                ModeRegistry.Create(name, DefaultProvider);
            }
            catch (Exception ex)
            {
                ShowError("Failed to add the mode: " + ex.Message);
                return;
            }
            AddEditor(name).Node.IsSelected = true;
        }

        internal void RenameMode(ModeEditor mode)
        {
            if (mode.IsDefault || BlockedWhileGenerating(mode, "renaming"))
                return;

            string oldName = mode.Name;
            string name = NamePrompt.Show(this, "Rename Mode", "Name:", oldName, n => ModeRegistry.ValidateName(n, oldName));
            if (name == null || string.Equals(name, oldName, StringComparison.Ordinal))
                return;

            try
            {
                ModeRegistry.Rename(oldName, name);
            }
            catch (Exception ex)
            {
                ShowError("Failed to rename the mode: " + ex.Message);
                return;
            }

            mode.SetName(name);
            PlaceInTree(mode);
            if (ModeRenamed != null)
                ModeRenamed(oldName, name);
        }

        internal void DeleteMode(ModeEditor mode)
        {
            if (mode.IsDefault || BlockedWhileGenerating(mode, "deleting"))
                return;

            MessageBoxResult answer = MessageBox.Show(this,
                "Delete \"" + mode.Name + "\"? Deleting a mode will permanently delete all of its settings and data.",
                "Delete Mode", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes)
                return;

            try
            {
                ModeRegistry.Delete(mode.Name);
            }
            catch (Exception ex)
            {
                ShowError("Failed to delete the mode: " + ex.Message);
                // Partly deleted: without its mode.ini, it is no longer a mode.
                if (File.Exists(ModeRegistry.IniPathFor(mode.Name)))
                    return;
            }

            bool wasSelected = EditorFor(CategoryTree.SelectedItem as TreeViewItem) == mode;
            ModesItem.Items.Remove(mode.Node);
            foreach (FrameworkElement page in mode.Pages)
                ContentGrid.Children.Remove(page);
            _modes.Remove(mode);

            if (ModeDeleted != null)
                ModeDeleted(mode.Name);
            PlaceIndexPanel();   // It was on this mode's page if the CLI was in it.
            if (wasSelected && DefaultEditor != null)
                DefaultEditor.Node.IsSelected = true;
        }

        /// <summary>
        /// A mode can't be renamed or deleted while a chat in it is replying: that would
        /// move or remove its folder under it.
        /// </summary>
        private bool BlockedWhileGenerating(ModeEditor mode, string action)
        {
            if (IsReplyingIn == null || !IsReplyingIn(mode.Name))
                return false;

            ShowError("\"" + mode.Name + "\" is in use. Please wait for generation using this mode to complete before "
                + action + " it.");
            return true;
        }

        private ModeEditor ActiveEditor => _modes.FirstOrDefault(m =>
            string.Equals(m.Name, App.Mode, StringComparison.OrdinalIgnoreCase)) ?? DefaultEditor;

        /// <summary>Puts the index status on the RAG page of the mode the CLI is in.</summary>
        private void PlaceIndexPanel()
        {
            ModeEditor active = ActiveEditor;
            if (active == null)
                return;

            var parent = RagIndexPanel.Parent as Panel;
            if (parent == active.IndexHost)
                return;
            if (parent != null)
                parent.Children.Remove(RagIndexPanel);
            active.IndexHost.Children.Add(RagIndexPanel);
            RagIndexPanel.Visibility = _setupMode ? Visibility.Collapsed : Visibility.Visible;
        }

        // --- First-run setup ---

        /// <summary>
        /// Shows Options as the first-run setup wizard when globalsettings.ini does not exist.
        /// Returns true when the user finished setup and the settings were written.
        /// </summary>
        public static bool ShowSetupIfNeeded(Window owner)
        {
            if (!App.NeedsOnboarding)
                return false;

            var setup = new Options(null, true);
            if (owner != null)
                setup.Owner = owner;
            return setup.ShowDialog() == true;
        }

        private void EnterSetupMode()
        {
            Title = "SimpleLLMChat Setup";
            SetupHeader.Visibility = Visibility.Visible;

            // Step by step: the pages take the full width.
            CategoryTree.Visibility = Visibility.Collapsed;
            Grid.SetColumn(ContentGrid, 0);
            Grid.SetColumnSpan(ContentGrid, 2);

            // The header shows the step title, so drop each page's own heading.
            foreach (object page in ContentGrid.Children)
            {
                Label heading = FindPageHeading(page as DependencyObject);
                if (heading != null)
                    heading.Visibility = Visibility.Collapsed;
            }

            ProviderSelector.Visibility = Visibility.Collapsed;
            SetupProviderName.Visibility = Visibility.Visible;
            ProviderTypeLabel.Content = "Type:";
            ProviderUrlLabel.Content = "URL:";
            CreateProvider("");
            DefaultEditor.HideName();

            // Back / Next / Cancel; Next becomes Finish on the last step.
            AddModeButton.Visibility = Visibility.Collapsed;
            ApplyButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Visible;
            NextButton.Visibility = Visibility.Visible;
            NextButton.IsDefault = true;
            SaveButton.Visibility = Visibility.Collapsed;
            SaveButton.IsDefault = false;

            ShowSetupStep(SetupSteps()[0]);
        }

        /// <summary>
        /// The connection first (it is all that's needed to chat), then Default's model and
        /// prompt, the rest, and tools last. Nothing in tools\ means no tool pages; a tool
        /// package's page is a step while one of its tools is on.
        /// </summary>
        private List<TreeViewItem> SetupSteps()
        {
            ModeEditor mode = DefaultEditor;
            var steps = new List<TreeViewItem> { ProvidersItem, mode.Node, SystemItem, AppearanceItem, RagItem, mode.RagNode };
            if (_availableTools.Count > 0)
            {
                steps.Add(mode.ToolsNode);
                steps.AddRange(mode.PackageNodes.Where(n => n.Visibility == Visibility.Visible));
                steps.Add(ToolsItem);
            }
            return steps;
        }

        private void ShowSetupStep(TreeViewItem step)
        {
            _setupStep = step;
            ShowPage(step.Tag as UIElement);

            List<TreeViewItem> steps = SetupSteps();
            int index = steps.IndexOf(step);
            Label heading = FindPageHeading(step.Tag as DependencyObject);
            SetupStepTitle.Text = string.Format("{0} ({1} of {2})",
                heading != null ? heading.Content : step.Header, index + 1, steps.Count);
            BackButton.IsEnabled = index > 0;
            NextButton.Content = index >= steps.Count - 1 ? "Finish" : "Next >";
        }

        /// <summary>A page's bold section heading: the first size-14 Label in it.</summary>
        private static Label FindPageHeading(DependencyObject node)
        {
            if (node == null)
                return null;
            var label = node as Label;
            if (label != null && label.FontSize == 14)
                return label;
            foreach (object child in LogicalTreeHelper.GetChildren(node))
            {
                Label found = FindPageHeading(child as DependencyObject);
                if (found != null)
                    return found;
            }
            return null;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            List<TreeViewItem> steps = SetupSteps();
            int index = steps.IndexOf(_setupStep);
            if (index > 0)
                ShowSetupStep(steps[index - 1]);
        }

        private void NextButton_Click(object sender, RoutedEventArgs e)
        {
            List<TreeViewItem> steps = SetupSteps();
            int index = steps.IndexOf(_setupStep);
            if (_setupStep == ProvidersItem && !FinishProviderSetup())
                return;
            if (index >= steps.Count - 1)
                SaveButton_Click(sender, e);
            else
                ShowSetupStep(steps[index + 1]);
        }

        // --- Index ---

        private void Options_Closed(object sender, EventArgs e)
        {
            signIn?.Cancel();
            IndexingStatusHub.Updated -= OnIndexingStatusUpdated;
        }

        private void OnIndexingStatusUpdated()
        {
            RefreshIndexingStatusUi();
        }

        private void RefreshIndexingStatusUi()
        {
            IndexingStatusSnapshot status = IndexingStatusHub.GetSnapshot();
            if (IndexingStatusBrief != null)
                IndexingStatusBrief.Text = status.BriefText ?? "Index: (unknown)";
            if (IndexingStatusDetail != null)
                IndexingStatusDetail.Text = status.DetailText ?? string.Empty;
            if (BuildIndexButton != null)
                BuildIndexButton.IsEnabled = !status.IsBusy;
            if (ClearIndexButton != null)
                ClearIndexButton.IsEnabled = !status.IsBusy;
        }

        // Saving reloads the CLI (or starts it), which indexes.
        private void BuildIndexButton_Click(object sender, RoutedEventArgs e)
        {
            ApplyChanges();
        }

        private void ClearIndexButton_Click(object sender, RoutedEventArgs e)
        {
            ProcessHandler process = _processHandler != null ? _processHandler() : null;
            if (process != null && process.IsProcessRunning)
                process.SendInput("/clearindex");
            else
                MessageBox.Show(this, "Start a chat session first so the CLI can clear the index.", "RAG", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // --- Helpers ---

        internal static void RestrictToDigits(TextBox textBox)
        {
            textBox.PreviewTextInput += (s, e) => { e.Handled = !e.Text.All(char.IsDigit); };
            DataObject.AddPastingHandler(textBox, (s, e) =>
            {
                if (e.DataObject.GetDataPresent(DataFormats.Text))
                {
                    string text = (string)e.DataObject.GetData(DataFormats.Text);
                    if (!text.All(char.IsDigit)) e.CancelCommand();
                }
                else e.CancelCommand();
            });
        }

        private void ShowError(string message)
        {
            MessageBox.Show(this, message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private static string JevModelsBaseUrl(string decisionUrl)
        {
            string url = decisionUrl != null ? decisionUrl.Trim().TrimEnd('/') : string.Empty;
            const string suffix = "/systemone";
            if (url.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                url = url.Substring(0, url.Length - suffix.Length).TrimEnd('/');
            return url;
        }

        protected virtual void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

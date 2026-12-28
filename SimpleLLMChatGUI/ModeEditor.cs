using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// One mode in Options: its branch of the tree and the mode.ini it saves. The mode's own,
    /// RAG and Tools pages are XAML (ModePage, ModeRagPage, ModeToolsPage) bound to its
    /// <see cref="ModeSettings"/>. What comes from the manifests in tools\ is built here: a row
    /// per tool on the Tools page, and a page per tool package with options, shown while one
    /// of the package's tools is on. Keys Options doesn't show (options of a package removed
    /// from tools\, hand-added keys) are kept as they are.
    /// </summary>
    internal sealed class ModeEditor
    {
        private const string TimeoutToolTip = "Timeout in seconds; 0 or blank = no timeout";

        private readonly Options _options;
        private readonly List<string> _availableTools;
        private readonly List<ToolOptionDefinition> _toolOptions;
        private readonly Dictionary<string, string> _stored;
        private readonly ModeSettings _settings;
        private readonly ModePage _modePage;

        // Radio button groups are window-wide, so each mode's need their own names.
        private readonly string _groupPrefix = "toolmode_" + Guid.NewGuid().ToString("N") + "_";

        private readonly List<FrameworkElement> _pages = new List<FrameworkElement>();
        private readonly List<ToolModeRow> _toolModeRows = new List<ToolModeRow>();
        private readonly Dictionary<string, TextBox> _toolTimeoutControls = new Dictionary<string, TextBox>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FrameworkElement> _toolOptionControls = new Dictionary<string, FrameworkElement>(StringComparer.OrdinalIgnoreCase);
        private readonly List<PackagePage> _packagePages = new List<PackagePage>();

        /// <summary>A tool package's options page: its tree node and heading.</summary>
        private sealed class PackagePage
        {
            public string Package;
            public TreeViewItem Node;
            public Label Heading;
        }

        public string Name { get { return _settings.Name; } }
        public string Provider { get { return _settings.Provider; } }

        public void RefreshProviders(IEnumerable<LlmProvider> providers, string selection)
        {
            var box = _modePage.ProviderBox;
            box.Items.Clear();
            _settings.Provider = selection;
            foreach (var provider in providers)
            {
                var item = new ComboBoxItem { Content = provider.Name, Tag = provider.Name };
                box.Items.Add(item);
                if (string.Equals(provider.Name, selection, StringComparison.OrdinalIgnoreCase))
                    box.SelectedItem = item;
            }
            if (box.SelectedIndex < 0 && !string.IsNullOrEmpty(selection))
            {
                var missing = new ComboBoxItem { Content = selection + " (missing)", Tag = selection, IsEnabled = false };
                box.Items.Add(missing);
                box.SelectedItem = missing;
            }
        }

        public bool IsDefault { get { return _settings.IsDefault; } }

        /// <summary>The mode's tree node; its page shows the mode's own settings.</summary>
        public TreeViewItem Node { get; private set; }
        public TreeViewItem RagNode { get; private set; }
        public TreeViewItem ToolsNode { get; private set; }

        /// <summary>Where the index status goes when this is the mode the CLI is in (its knowledge is what gets indexed).</summary>
        public StackPanel IndexHost { get; private set; }

        public IEnumerable<FrameworkElement> Pages { get { return _pages; } }

        /// <summary>The tool package pages, in tree order; hidden ones have every tool of the package off.</summary>
        public IEnumerable<TreeViewItem> PackageNodes { get { return _packagePages.Select(p => p.Node); } }

        public ModeEditor(Options options, string name, List<string> availableTools, List<ToolOptionDefinition> toolOptions)
        {
            _options = options;
            _availableTools = availableTools;
            _toolOptions = toolOptions;

            string ini = ModeRegistry.IniPathFor(name);
            _stored = IniFileHandler.LoadIni(ini);
            var config = new ConfigHandler(AppPaths.GlobalSettingsPath, ini);
            _settings = new ModeSettings(name, config);

            _modePage = AddPage(new ModePage());
            // Default can't be renamed or deleted: it has no buttons.
            if (IsDefault)
            {
                _modePage.RenameButton.Visibility = Visibility.Collapsed;
                _modePage.DeleteButton.Visibility = Visibility.Collapsed;
            }
            _modePage.RenameButton.Click += (s, e) => _options.RenameMode(this);
            _modePage.DeleteButton.Click += (s, e) => _options.DeleteMode(this);
            _modePage.ProviderBox.SelectionChanged += (s, e) =>
            {
                if (_modePage.ProviderBox.SelectedItem is ComboBoxItem item)
                    _settings.Provider = (string)item.Tag;
            };
            _modePage.ModelListButton.Click += (s, e) =>
            {
                string picked = _options.PickModel(Provider, _settings.Model);
                if (picked != null)
                    _settings.Model = picked;
            };

            ModeRagPage ragPage = AddPage(new ModeRagPage());
            IndexHost = ragPage.IndexHost;

            ModeToolsPage toolsPage = AddPage(new ModeToolsPage());
            toolsPage.AllAlwaysRunButton.Click += (s, e) => SelectAll(ToolModeChoice.AlwaysRun);
            toolsPage.AllAutoButton.Click += (s, e) => SelectAll(ToolModeChoice.Auto);
            toolsPage.AllAskMeButton.Click += (s, e) => SelectAll(ToolModeChoice.Manual);
            toolsPage.AllOffButton.Click += (s, e) => SelectAll(ToolModeChoice.Off);
            _toolsPage = toolsPage;
            RefreshTools(config);

            Node = new TreeViewItem { Header = name, Tag = _modePage };
            RagNode = new TreeViewItem { Header = "RAG", Tag = ragPage };
            ToolsNode = new TreeViewItem { Header = "Tools", Tag = toolsPage };
            Node.Items.Add(RagNode);
            Node.Items.Add(ToolsNode);
            BuildPackagePages(config);

            UpdatePackageNodes();
        }

        /// <summary>Hides the name (first-run setup, where it is always Default).</summary>
        public void HideName()
        {
            _modePage.NameSection.Visibility = Visibility.Collapsed;
        }

        /// <summary>After a rename: the tree, headings and name box show <paramref name="name"/>.</summary>
        public void SetName(string name)
        {
            _settings.Name = name;
            Node.Header = name;
            foreach (PackagePage page in _packagePages)
                page.Heading.Content = _settings.HeadingFor(page.Package);
        }

        /// <summary>A page in the Options content area: hidden until its tree item is selected.</summary>
        private T AddPage<T>(T page) where T : FrameworkElement
        {
            page.DataContext = _settings;
            page.Margin = new Thickness(0, 0, 0, 10);
            page.Visibility = Visibility.Collapsed;
            _pages.Add(page);
            return page;
        }

        // --- Tool rows ---

        /// <summary>
        /// A row per tool with Always Run / Auto / Ask Me / Off and a timeout box, loaded from
        /// the mode. A tool on both approval lists loads as Auto.
        /// </summary>
        private readonly ModeToolsPage _toolsPage;

        internal void RefreshTools(ConfigHandler config = null)
        {
            var rows = _toolsPage.ToolRows;
            var choices = new Dictionary<string,ToolModeRow>(StringComparer.OrdinalIgnoreCase);
            foreach (var existing in _toolModeRows) choices[existing.ToolName] = existing;
            var timeouts = _toolTimeoutControls.ToDictionary(p => p.Key, p => p.Value.Text, StringComparer.OrdinalIgnoreCase);
            rows.Children.Clear();
            _toolModeRows.Clear();
            _toolTimeoutControls.Clear();
            config = config ?? new ConfigHandler(AppPaths.GlobalSettingsPath, ModeRegistry.IniPathFor(Name));
            if (_availableTools.Count == 0)
            {
                var empty = new TextBlock { Text = "No tools installed.", Margin = new Thickness(2, 4, 2, 4) };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "LabelTextColorBrush");
                rows.Children.Add(empty);
                return;
            }

            var enabledTools = new HashSet<string>(config.GetList(AppSettings.EnabledTools), StringComparer.OrdinalIgnoreCase);
            var autoTools = new HashSet<string>(config.GetList(AppSettings.AutoApprovalTools), StringComparer.OrdinalIgnoreCase);
            var manualTools = new HashSet<string>(config.GetList(AppSettings.ToolsRequiringApproval), StringComparer.OrdinalIgnoreCase);

            foreach (string displayName in _availableTools)
            {
                string toolName;
                if (!_options.McpIds.TryGetValue(displayName, out toolName)) toolName = BareToolName(displayName);
                string group = _groupPrefix + _toolModeRows.Count;

                var line = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                for (int i = 0; i < 6; i++)
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var name = new TextBlock
                {
                    Text = displayName,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = displayName,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 8, 0)
                };
                name.SetResourceReference(TextBlock.ForegroundProperty, "LabelTextColorBrush");
                line.Children.Add(name);

                var row = new ToolModeRow
                {
                    ToolName = toolName,
                    Package = PackageOf(displayName),
                    AlwaysRun = MakeToolModeChoice("Always Run", group, line, 1),
                    Auto = MakeToolModeChoice("Auto", group, line, 2),
                    Manual = MakeToolModeChoice("Ask Me", group, line, 3),
                    Off = MakeToolModeChoice("Off", group, line, 4)
                };

                if (autoTools.Contains(toolName))
                    row.StoredApproval = ToolModeChoice.Auto;
                else if (manualTools.Contains(toolName))
                    row.StoredApproval = ToolModeChoice.Manual;
                else
                    row.StoredApproval = ToolModeChoice.AlwaysRun;

                bool enabled = enabledTools.Contains(toolName) || enabledTools.Contains(displayName);
                ToolModeRow previous;
                if (choices.TryGetValue(toolName, out previous))
                {
                    row.StoredApproval = previous.ApprovalToSave;
                    row.Select(previous.Selected);
                }
                else row.Select(enabled ? row.StoredApproval : ToolModeChoice.Off);

                // A package's page shows while one of its tools is on.
                row.Off.Checked += (s, e) => UpdatePackageNodes();
                row.Off.Unchecked += (s, e) => UpdatePackageNodes();

                string timeout = config.GetConfigValue("tooltimeout." + toolName.ToLowerInvariant());
                if (timeouts.ContainsKey(toolName)) timeout = timeouts[toolName];
                var timeoutLabel = new TextBlock
                {
                    Text = "Timeout (s):",
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(14, 0, 4, 0),
                    ToolTip = TimeoutToolTip
                };
                timeoutLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelTextColorBrush");
                Grid.SetColumn(timeoutLabel, 5);
                line.Children.Add(timeoutLabel);

                var timeoutBox = new TextBox
                {
                    Text = string.IsNullOrEmpty(timeout) ? "0" : timeout,
                    Width = 40,
                    Height = 21,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalContentAlignment = HorizontalAlignment.Right,
                    ToolTip = TimeoutToolTip
                };
                Options.RestrictToDigits(timeoutBox);
                Grid.SetColumn(timeoutBox, 6);
                line.Children.Add(timeoutBox);
                _toolTimeoutControls[toolName] = timeoutBox;

                rows.Children.Add(line);
                _toolModeRows.Add(row);
            }
            UpdatePackageNodes();
        }

        private static RadioButton MakeToolModeChoice(string text, string group, Grid line, int column)
        {
            var choice = new RadioButton
            {
                Content = text,
                GroupName = group,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            Grid.SetColumn(choice, column);
            line.Children.Add(choice);
            return choice;
        }

        private void SelectAll(ToolModeChoice choice)
        {
            foreach (ToolModeRow row in _toolModeRows)
                row.Select(choice);
        }

        // --- Tool package pages ---

        private void BuildPackagePages(ConfigHandler config)
        {
            foreach (var group in ToolOptionGroups())
            {
                var stack = new StackPanel { Margin = new Thickness(8, 0, 8, 0) };
                var heading = new Label { Content = _settings.HeadingFor(group.Key), FontWeight = FontWeights.Bold, FontSize = 14 };
                stack.Children.Add(heading);

                var textOpts = group.Where(o => o.Type != "bool").OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase).ToList();
                var boolOpts = group.Where(o => o.Type == "bool").OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase).ToList();

                foreach (var opt in textOpts)
                {
                    stack.Children.Add(new Label { Content = opt.Label + ":" });
                    var textBox = new TextBox { Text = OptionValue(config, opt), Height = 23 };
                    stack.Children.Add(textBox);
                    _toolOptionControls[opt.Name] = textBox;
                }

                if (boolOpts.Count > 0)
                {
                    if (textOpts.Count > 0)
                        stack.Children.Add(new Border { Height = 8 });

                    foreach (var opt in boolOpts)
                    {
                        string value = OptionValue(config, opt);
                        var checkBox = new CheckBox
                        {
                            Content = opt.Label,
                            Margin = new Thickness(0, 4, 0, 0),
                            IsChecked = value == "1" || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
                        };
                        stack.Children.Add(checkBox);
                        _toolOptionControls[opt.Name] = checkBox;
                    }
                }

                var page = AddPage(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack });
                var node = new TreeViewItem { Header = group.Key, Tag = page };
                Node.Items.Add(node);
                _packagePages.Add(new PackagePage { Package = group.Key, Node = node, Heading = heading });
            }
        }

        private static string OptionValue(ConfigHandler config, ToolOptionDefinition opt)
        {
            string value = config.GetConfigValue(opt.Name);
            return string.IsNullOrEmpty(value) ? opt.Default : value;
        }

        /// <summary>Shows each package's page while one of its tools is on; a package with options but no tools always shows.</summary>
        private void UpdatePackageNodes()
        {
            foreach (PackagePage page in _packagePages)
            {
                bool hasTools = false;
                bool anyOn = false;
                foreach (ToolModeRow row in _toolModeRows)
                {
                    if (!string.Equals(row.Package, page.Package, StringComparison.OrdinalIgnoreCase))
                        continue;
                    hasTools = true;
                    anyOn |= row.Off.IsChecked != true;
                }
                page.Node.Visibility = !hasTools || anyOn ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private IEnumerable<IGrouping<string, ToolOptionDefinition>> ToolOptionGroups()
        {
            return _toolOptions
                .GroupBy(opt => string.IsNullOrWhiteSpace(opt.Source) ? "Tools" : opt.Source, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);
        }

        // --- Saving ---

        /// <summary>
        /// Writes the mode's mode.ini. A mode whose folder is gone (deleted outside Options)
        /// isn't written back.
        /// </summary>
        public void Save()
        {
            if (!System.IO.Directory.Exists(ModeRegistry.DirectoryFor(Name)))
                return;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _settings.AddTo(values);
            values[AppSettings.EnabledTools.Key] = ToolList(r => r.Selected != ToolModeChoice.Off);
            values[AppSettings.ToolsRequiringApproval.Key] = ToolList(r => r.ApprovalToSave == ToolModeChoice.Manual);
            values[AppSettings.AutoApprovalTools.Key] = ToolList(r => r.ApprovalToSave == ToolModeChoice.Auto);

            var extra = new List<KeyValuePair<string, List<string>>>();
            extra.Add(new KeyValuePair<string, List<string>>(AppSettings.SectionTools, TimeoutLines()));
            foreach (var group in ToolOptionGroups())
                extra.Add(new KeyValuePair<string, List<string>>(group.Key, OptionLines(group)));
            extra.Add(new KeyValuePair<string, List<string>>("Other", KeptLines()));

            SettingsIniWriter.Write(ModeRegistry.IniPathFor(Name), SettingScope.Mode, values, extra);
        }

        private string ToolList(Func<ToolModeRow, bool> include)
        {
            return string.Join(",", _toolModeRows.Where(include).Select(r => r.ToolName));
        }

        // tooltimeout.<tool>=<seconds>, for timeouts that are set.
        private List<string> TimeoutLines()
        {
            var lines = new List<string>();
            foreach (var kvp in _toolTimeoutControls)
            {
                int seconds;
                if (int.TryParse(kvp.Value.Text.Trim(), out seconds) && seconds > 0)
                    lines.Add("tooltimeout." + kvp.Key.ToLowerInvariant() + "=" + seconds);
            }
            return lines;
        }

        private List<string> OptionLines(IEnumerable<ToolOptionDefinition> options)
        {
            var lines = new List<string>();
            foreach (var opt in options)
            {
                string value = opt.Default;
                FrameworkElement control;
                if (_toolOptionControls.TryGetValue(opt.Name, out control))
                {
                    if (control is CheckBox check)
                        value = check.IsChecked == true ? "1" : "0";
                    else if (control is TextBox text)
                        value = text.Text;
                }
                lines.Add(opt.Name.ToLowerInvariant() + "=" + value);
            }
            return lines;
        }

        // Everything else read from the file stays.
        private List<string> KeptLines()
        {
            var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Setting setting in AppSettings.All)
                shown.Add(setting.Key);
            foreach (ToolOptionDefinition opt in _toolOptions)
                shown.Add(opt.Name);
            foreach (string tool in _toolTimeoutControls.Keys)
                shown.Add("tooltimeout." + tool);
            return _stored.Where(kvp => !shown.Contains(kvp.Key)).Select(kvp => kvp.Key + "=" + kvp.Value).ToList();
        }

        // --- Tool modes ---

        private static string BareToolName(string displayName)
        {
            int slash = displayName.LastIndexOf('/');
            return slash >= 0 ? displayName.Substring(slash + 1) : displayName;
        }

        /// <summary>The package of a "Package/tool" display name (ToolOptionsRegistry.LoadToolDisplayNames).</summary>
        private static string PackageOf(string displayName)
        {
            int slash = displayName.LastIndexOf('/');
            return slash >= 0 ? displayName.Substring(0, slash) : string.Empty;
        }

        /// <summary>Per-tool setting: whether the tool is enabled and, if so, how calls are approved.</summary>
        private enum ToolModeChoice
        {
            AlwaysRun,
            Auto,
            Manual,
            Off
        }

        /// <summary>One tool's Always Run / Auto / Manual / Off choice on the Tools page.</summary>
        private sealed class ToolModeRow
        {
            public string ToolName;
            public string Package;
            public RadioButton AlwaysRun;
            public RadioButton Auto;
            public RadioButton Manual;
            public RadioButton Off;

            // Approval mode from config, kept for tools set to Off so re-enabling
            // a tool later does not silently drop its approval requirement.
            public ToolModeChoice StoredApproval;

            public ToolModeChoice Selected
            {
                get
                {
                    if (Off.IsChecked == true) return ToolModeChoice.Off;
                    if (Auto.IsChecked == true) return ToolModeChoice.Auto;
                    if (Manual.IsChecked == true) return ToolModeChoice.Manual;
                    return ToolModeChoice.AlwaysRun;
                }
            }

            /// <summary>Approval mode to save: the selected one, or the stored one when Off.</summary>
            public ToolModeChoice ApprovalToSave
            {
                get
                {
                    ToolModeChoice mode = Selected;
                    return mode == ToolModeChoice.Off ? StoredApproval : mode;
                }
            }

            public void Select(ToolModeChoice choice)
            {
                AlwaysRun.IsChecked = choice == ToolModeChoice.AlwaysRun;
                Auto.IsChecked = choice == ToolModeChoice.Auto;
                Manual.IsChecked = choice == ToolModeChoice.Manual;
                Off.IsChecked = choice == ToolModeChoice.Off;
            }
        }
    }
}

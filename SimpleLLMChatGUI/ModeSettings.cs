using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// One mode's own settings as Options shows them: what its pages (ModePage, ModeRagPage,
    /// ModeToolsPage) bind to. Its tools and tool options are built from the manifests, so
    /// <see cref="ModeEditor"/> keeps those.
    /// </summary>
    public sealed class ModeSettings : INotifyPropertyChanged
    {
        private string _name;
        private string _assistantName;
        private string _model;
        private string _reasoningEffort;
        private string _sysPrompt;
        private int _contextWindowSize;
        private bool _ragEnabled;
        private bool _ragChatHistory;
        private string _ragAllowedExtensions;
        private string _ragKnowledgePath;
        private int _ragMaxResults;
        private int _ragRetrieveModeIndex;
        private int _maxConsecutiveFailedToolCalls;
        private int _maxBackgroundJobs;

        public event PropertyChangedEventHandler PropertyChanged;

        /// <summary>The mode's name: its folder's name.</summary>
        public string Name
        {
            get { return _name; }
            set
            {
                Set(ref _name, value, nameof(Name));
                OnPropertyChanged(nameof(ModeHeading));
                OnPropertyChanged(nameof(RagHeading));
                OnPropertyChanged(nameof(ToolsHeading));
            }
        }

        public bool IsDefault { get { return ModeRegistry.IsDefault(Name); } }

        // Page headings: "<mode> Mode", "<mode> Mode: RAG", ...
        public string ModeHeading { get { return Name + " Mode"; } }
        public string RagHeading { get { return HeadingFor("RAG"); } }
        public string ToolsHeading { get { return HeadingFor("Tools"); } }

        public string HeadingFor(string page)
        {
            return ModeHeading + ": " + page;
        }

        public string AssistantName { get => _assistantName; set => Set(ref _assistantName, value, nameof(AssistantName)); }
        public string Provider { get; set; }
        public string Model { get => _model; set => Set(ref _model, value, nameof(Model)); }
        public string ReasoningEffort { get => _reasoningEffort; set => Set(ref _reasoningEffort, value ?? string.Empty, nameof(ReasoningEffort)); }
        public string SysPrompt { get => _sysPrompt; set => Set(ref _sysPrompt, value, nameof(SysPrompt)); }
        public int ContextWindowSize { get => _contextWindowSize; set => Set(ref _contextWindowSize, value, nameof(ContextWindowSize)); }
        public bool RagEnabled { get => _ragEnabled; set => Set(ref _ragEnabled, value, nameof(RagEnabled)); }
        public bool RagChatHistory { get => _ragChatHistory; set => Set(ref _ragChatHistory, value, nameof(RagChatHistory)); }
        public string RagAllowedExtensions { get => _ragAllowedExtensions; set => Set(ref _ragAllowedExtensions, value, nameof(RagAllowedExtensions)); }
        public string RagKnowledgePath { get => _ragKnowledgePath; set => Set(ref _ragKnowledgePath, value, nameof(RagKnowledgePath)); }
        public int RagMaxResults { get => _ragMaxResults; set => Set(ref _ragMaxResults, value, nameof(RagMaxResults)); }

        /// <summary>Retrieve For: 0 = New Chat, 1 = Every Turn.</summary>
        public int RagRetrieveModeIndex { get => _ragRetrieveModeIndex; set => Set(ref _ragRetrieveModeIndex, value, nameof(RagRetrieveModeIndex)); }

        public int MaxConsecutiveFailedToolCalls
        {
            get => _maxConsecutiveFailedToolCalls;
            set => Set(ref _maxConsecutiveFailedToolCalls, value < 0 ? 0 : value, nameof(MaxConsecutiveFailedToolCalls));
        }

        public int MaxBackgroundJobs
        {
            get => _maxBackgroundJobs;
            set => Set(ref _maxBackgroundJobs, value < 0 ? 0 : value, nameof(MaxBackgroundJobs));
        }

        public ModeSettings(string name, ConfigHandler config)
        {
            Name = name;

            string assistantName = config.Get(AppSettings.AssistantName);
            AssistantName = string.IsNullOrWhiteSpace(assistantName) ? AppConstants.DefaultAssistantName : assistantName;
            Provider = config.Get(AppSettings.Provider);
            Model = config.Get(AppSettings.Model);
            ReasoningEffort = ReasoningEfforts.FromConfig(config);
            SysPrompt = ConfigHandler.DecodeStoredPrompt(config.Get(AppSettings.SysPrompt));
            ContextWindowSize = config.Get(AppSettings.ContextWindowSize);

            RagEnabled = config.Get(AppSettings.RagEnabled);
            RagChatHistory = config.Get(AppSettings.RagChatHistory);
            string extensions = config.Get(AppSettings.RagAllowedExtensions);
            RagAllowedExtensions = string.IsNullOrEmpty(extensions) ? AppConstants.DefaultRagAllowedExtensions : extensions;
            RagKnowledgePath = config.Get(AppSettings.RagKnowledgePath);
            RagMaxResults = config.Get(AppSettings.RagMaxResults);
            RagRetrieveModeIndex = string.Equals(config.Get(AppSettings.RagRetrieveMode), "everyturn", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            MaxConsecutiveFailedToolCalls = config.Get(AppSettings.MaxConsecutiveFailedToolCalls);
            MaxBackgroundJobs = config.Get(AppSettings.MaxBackgroundJobs);
        }

        /// <summary>These settings as mode.ini values, by key.</summary>
        public void AddTo(IDictionary<string, string> values)
        {
            string assistantName = (AssistantName ?? string.Empty).Trim();
            values[AppSettings.AssistantName.Key] = assistantName.Length == 0 ? AppConstants.DefaultAssistantName : assistantName;
            values[AppSettings.Provider.Key] = Provider;
            values[AppSettings.Model.Key] = (Model ?? string.Empty).Trim();
            values[AppSettings.ReasoningEffort.Key] = ReasoningEfforts.Parse(ReasoningEffort) ?? string.Empty;
            values[AppSettings.SysPrompt.Key] = ConfigHandler.EncodeStoredPrompt(SysPrompt);
            values[AppSettings.ContextWindowSize.Key] = Number(ContextWindowSize);

            values[AppSettings.RagEnabled.Key] = Flag(RagEnabled);
            values[AppSettings.RagChatHistory.Key] = Flag(RagChatHistory);
            values[AppSettings.RagAllowedExtensions.Key] = RagExtensionList.FormatForStorage(RagAllowedExtensions);
            values[AppSettings.RagKnowledgePath.Key] = (RagKnowledgePath ?? string.Empty).Trim();
            values[AppSettings.RagMaxResults.Key] = Number(RagMaxResults);
            values[AppSettings.RagRetrieveMode.Key] = RagRetrieveModeIndex == 1 ? "everyturn" : "newchat";

            values[AppSettings.MaxConsecutiveFailedToolCalls.Key] = Number(MaxConsecutiveFailedToolCalls);
            values[AppSettings.MaxBackgroundJobs.Key] = Number(MaxBackgroundJobs);
        }

        private static string Flag(bool value)
        {
            return value ? "1" : "0";
        }

        private static string Number(int value)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        private void Set<T>(ref T field, T value, string propertyName)
        {
            field = value;
            OnPropertyChanged(propertyName);
        }

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}

using System;
using System.Collections.Generic;

namespace SimpleLLMChatGUI
{
    /// <summary>The Application pages' settings: globalsettings.ini. Each mode's are in its <see cref="ModeEditor"/>.</summary>
    public partial class Options
    {
        private string _serverUrl;
        private string _apiKey;
        private int _chatHistoryLimit;
        private int _maxContextImages;
        private int _maxSessions;
        private bool _chatTitlesByModel;
        private string _thinkingDisplayModeText;
        private string _toolCallDisplayModeText;
        private string _toolOutputDisplayModeText;
        private bool _markdownParsing;
        private bool _mermaidDiagrams;
        private bool _showDocStatus;
        private bool _alwaysOnTop;
        private bool _showChatStatus;
        private string _codeFontFamily;
        private string _customFontFamily;
        private int _chatFontSize;

        private int _indexChunkLines;
        private int _indexChunkOverlap;
        private int _ragMaxSnippetLength;
        private string _embeddingsEndpoint;
        private string _embeddingsModel;
        private string _embeddingsApiKey;
        private string _jevBaseUrl;
        private string _jevApiKey;
        private string _jevModel;
        private bool _showJevConfidence;

        private static readonly List<string> DisplayModeOptionList =
            new List<string> { "Shown", "Collapsed", "Hidden" };

        public List<string> SystemFonts { get { return _systemFonts; } }
        public List<string> DisplayModeOptions { get { return DisplayModeOptionList; } }

        public string ServerURL { get => _serverUrl; set => Set(ref _serverUrl, value, nameof(ServerURL)); }
        public string ApiKey { get => _apiKey; set => Set(ref _apiKey, value, nameof(ApiKey)); }
        public int ChatHistoryLimit { get => _chatHistoryLimit; set => Set(ref _chatHistoryLimit, value < 0 ? 0 : value, nameof(ChatHistoryLimit)); }
        public int MaxContextImages { get => _maxContextImages; set => Set(ref _maxContextImages, value < 0 ? 0 : value, nameof(MaxContextImages)); }
        public int MaxSessions { get => _maxSessions; set => Set(ref _maxSessions, value < 1 ? 1 : value, nameof(MaxSessions)); }
        public bool ChatTitlesByModel { get => _chatTitlesByModel; set => Set(ref _chatTitlesByModel, value, nameof(ChatTitlesByModel)); }
        public string ThinkingDisplayModeText { get => _thinkingDisplayModeText; set => Set(ref _thinkingDisplayModeText, value, nameof(ThinkingDisplayModeText)); }
        public string ToolCallDisplayModeText { get => _toolCallDisplayModeText; set => Set(ref _toolCallDisplayModeText, value, nameof(ToolCallDisplayModeText)); }
        public string ToolOutputDisplayModeText { get => _toolOutputDisplayModeText; set => Set(ref _toolOutputDisplayModeText, value, nameof(ToolOutputDisplayModeText)); }
        public bool MarkdownParsing { get => _markdownParsing; set => Set(ref _markdownParsing, value, nameof(MarkdownParsing)); }
        public bool MermaidDiagrams { get => _mermaidDiagrams; set => Set(ref _mermaidDiagrams, value, nameof(MermaidDiagrams)); }
        public bool ShowDocStatus { get => _showDocStatus; set => Set(ref _showDocStatus, value, nameof(ShowDocStatus)); }
        public bool AlwaysOnTop { get => _alwaysOnTop; set => Set(ref _alwaysOnTop, value, nameof(AlwaysOnTop)); }
        public bool ShowChatStatus { get => _showChatStatus; set => Set(ref _showChatStatus, value, nameof(ShowChatStatus)); }
        public string CodeFontFamily { get => _codeFontFamily; set => Set(ref _codeFontFamily, value, nameof(CodeFontFamily)); }
        public string CustomFontFamily { get => _customFontFamily; set => Set(ref _customFontFamily, value, nameof(CustomFontFamily)); }
        public int ChatFontSize { get => _chatFontSize; set => Set(ref _chatFontSize, FontHandler.ClampFontSize(value), nameof(ChatFontSize)); }

        public int IndexChunkLines { get => _indexChunkLines; set => Set(ref _indexChunkLines, value, nameof(IndexChunkLines)); }
        public int IndexChunkOverlap { get => _indexChunkOverlap; set => Set(ref _indexChunkOverlap, value, nameof(IndexChunkOverlap)); }
        public int RagMaxSnippetLength { get => _ragMaxSnippetLength; set => Set(ref _ragMaxSnippetLength, value, nameof(RagMaxSnippetLength)); }
        public string EmbeddingsEndpoint { get => _embeddingsEndpoint; set => Set(ref _embeddingsEndpoint, value, nameof(EmbeddingsEndpoint)); }
        public string EmbeddingsModel { get => _embeddingsModel; set => Set(ref _embeddingsModel, value, nameof(EmbeddingsModel)); }
        public string EmbeddingsApiKey { get => _embeddingsApiKey; set => Set(ref _embeddingsApiKey, value, nameof(EmbeddingsApiKey)); }
        public string JevBaseUrl { get => _jevBaseUrl; set => Set(ref _jevBaseUrl, value, nameof(JevBaseUrl)); }
        public string JevApiKey { get => _jevApiKey; set => Set(ref _jevApiKey, value, nameof(JevApiKey)); }
        public string JevModel { get => _jevModel; set => Set(ref _jevModel, value, nameof(JevModel)); }
        public bool ShowJevConfidence { get => _showJevConfidence; set => Set(ref _showJevConfidence, value, nameof(ShowJevConfidence)); }

        private void Set<T>(ref T field, T value, string propertyName)
        {
            field = value;
            OnPropertyChanged(propertyName);
        }

        private void InitializeDefaults()
        {
            ServerURL = AppSettings.LlmServer.Default;
            ApiKey = AppSettings.ApiKey.Default;
            ChatHistoryLimit = AppSettings.ChatHistoryLimit.Default;
            MaxContextImages = AppSettings.MaxContextImages.Default;
            MaxSessions = AppSettings.MaxSessions.Default;
            ChatTitlesByModel = AppSettings.ChatTitlesByModel.Default;
            ThinkingDisplayModeText = AppSettings.ThinkingDisplay.Default.ToString();
            ToolCallDisplayModeText = AppSettings.ToolCallDisplay.Default.ToString();
            ToolOutputDisplayModeText = AppSettings.ToolOutputDisplay.Default.ToString();
            MarkdownParsing = AppSettings.MarkdownParsing.Default;
            MermaidDiagrams = AppSettings.MermaidDiagrams.Default;
            ShowDocStatus = AppSettings.ShowDocStatus.Default;
            AlwaysOnTop = AppSettings.AlwaysOnTop.Default;
            ShowChatStatus = AppSettings.ShowChatStatus.Default;
            CodeFontFamily = AppSettings.CodeBlockFontFamily.Default;
            CustomFontFamily = AppSettings.CustomFontFamily.Default;
            ChatFontSize = AppSettings.FontSize.Default;
            IndexChunkLines = AppSettings.IndexChunkLines.Default;
            IndexChunkOverlap = AppSettings.IndexChunkOverlap.Default;
            RagMaxSnippetLength = AppSettings.RagMaxSnippetLength.Default;
            EmbeddingsEndpoint = AppSettings.EmbeddingsEndpoint.Default;
            EmbeddingsModel = AppSettings.EmbeddingsModel.Default;
            EmbeddingsApiKey = AppSettings.EmbeddingsApiKey.Default;
            JevBaseUrl = AppSettings.JevBaseUrl.Default;
            JevApiKey = AppSettings.JevApiKey.Default;
            JevModel = AppSettings.JevModel.Default;
            ShowJevConfidence = AppSettings.ShowJevConfidence.Default;
        }

        private void LoadSettings(ConfigHandler config)
        {
            ServerURL = config.Get(AppSettings.LlmServer);
            ApiKey = config.Get(AppSettings.ApiKey);
            ChatHistoryLimit = config.Get(AppSettings.ChatHistoryLimit);
            MaxContextImages = config.Get(AppSettings.MaxContextImages);
            MaxSessions = config.Get(AppSettings.MaxSessions);
            ChatTitlesByModel = config.Get(AppSettings.ChatTitlesByModel);
            ThinkingDisplayModeText = config.Get(AppSettings.ThinkingDisplay).ToString();
            ToolCallDisplayModeText = config.Get(AppSettings.ToolCallDisplay).ToString();
            ToolOutputDisplayModeText = config.Get(AppSettings.ToolOutputDisplay).ToString();
            MarkdownParsing = config.Get(AppSettings.MarkdownParsing);
            MermaidDiagrams = config.Get(AppSettings.MermaidDiagrams);
            ShowDocStatus = config.Get(AppSettings.ShowDocStatus);
            AlwaysOnTop = config.Get(AppSettings.AlwaysOnTop);
            ShowChatStatus = config.Get(AppSettings.ShowChatStatus);
            CodeFontFamily = config.Get(AppSettings.CodeBlockFontFamily);
            CustomFontFamily = config.Get(AppSettings.CustomFontFamily);
            ChatFontSize = config.Get(AppSettings.FontSize);
            IndexChunkLines = config.Get(AppSettings.IndexChunkLines);
            IndexChunkOverlap = config.Get(AppSettings.IndexChunkOverlap);
            RagMaxSnippetLength = config.Get(AppSettings.RagMaxSnippetLength);
            EmbeddingsEndpoint = config.Get(AppSettings.EmbeddingsEndpoint);
            EmbeddingsModel = config.Get(AppSettings.EmbeddingsModel);
            EmbeddingsApiKey = config.Get(AppSettings.EmbeddingsApiKey);
            JevBaseUrl = config.Get(AppSettings.JevBaseUrl);
            JevApiKey = config.Get(AppSettings.JevApiKey);
            JevModel = config.Get(AppSettings.JevModel);
            ShowJevConfidence = config.Get(AppSettings.ShowJevConfidence);

            ApiKeyPasswordBox.Password = ApiKey;
            EmbeddingsApiKeyPasswordBox.Password = EmbeddingsApiKey;
            JevApiKeyPasswordBox.Password = JevApiKey;
            LoadMcp();
        }

        /// <summary>Writes globalsettings.ini from the Application pages.</summary>
        private void SaveGlobalSettings()
        {
            ApiKey = ApiKeyPasswordBox.Password;
            EmbeddingsApiKey = EmbeddingsApiKeyPasswordBox.Password;
            JevApiKey = JevApiKeyPasswordBox.Password;

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            values[AppSettings.CodeBlockFontFamily.Key] = CodeFontFamily;
            values[AppSettings.CustomFontFamily.Key] = CustomFontFamily;
            values[AppSettings.FontSize.Key] = Number(ChatFontSize);
            values[AppSettings.MarkdownParsing.Key] = Flag(MarkdownParsing);
            values[AppSettings.MermaidDiagrams.Key] = Flag(MermaidDiagrams);
            values[AppSettings.ShowDocStatus.Key] = Flag(ShowDocStatus);
            values[AppSettings.AlwaysOnTop.Key] = Flag(AlwaysOnTop);
            values[AppSettings.ShowChatStatus.Key] = Flag(ShowChatStatus);
            values[AppSettings.ThinkingDisplay.Key] = (ThinkingDisplayModeText ?? AppSettings.ThinkingDisplay.DefaultText).ToLowerInvariant();
            values[AppSettings.ToolCallDisplay.Key] = (ToolCallDisplayModeText ?? AppSettings.ToolCallDisplay.DefaultText).ToLowerInvariant();
            values[AppSettings.ToolOutputDisplay.Key] = (ToolOutputDisplayModeText ?? AppSettings.ToolOutputDisplay.DefaultText).ToLowerInvariant();

            values[AppSettings.IndexChunkOverlap.Key] = Number(IndexChunkOverlap);
            values[AppSettings.IndexChunkLines.Key] = Number(IndexChunkLines);
            values[AppSettings.EmbeddingsApiKey.Key] = EmbeddingsApiKey;
            values[AppSettings.EmbeddingsEndpoint.Key] = EmbeddingsEndpoint;
            values[AppSettings.EmbeddingsModel.Key] = EmbeddingsModel;
            values[AppSettings.RagMaxSnippetLength.Key] = Number(RagMaxSnippetLength);

            values[AppSettings.ApiKey.Key] = ApiKey;
            values[AppSettings.ChatHistoryLimit.Key] = Number(ChatHistoryLimit);
            values[AppSettings.MaxContextImages.Key] = Number(MaxContextImages);
            values[AppSettings.MaxSessions.Key] = Number(MaxSessions);
            values[AppSettings.ChatTitlesByModel.Key] = Flag(ChatTitlesByModel);
            values[AppSettings.LlmServer.Key] = ServerURL;

            values[AppSettings.JevBaseUrl.Key] = JevBaseUrl;
            values[AppSettings.JevApiKey.Key] = JevApiKey;
            values[AppSettings.JevModel.Key] = JevModel;
            values[AppSettings.ShowJevConfidence.Key] = Flag(ShowJevConfidence);

            SaveMcp();
            SettingsIniWriter.Write(App.ConfigFilePath, SettingScope.Global, values);
        }

        private static string Flag(bool value)
        {
            return value ? "1" : "0";
        }

        private static string Number(int value)
        {
            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}

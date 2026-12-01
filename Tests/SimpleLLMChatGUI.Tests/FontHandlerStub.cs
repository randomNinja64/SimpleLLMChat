namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The two FontHandler members MarkdownHandler uses, so MarkdownHandler.cs can be
    /// compiled into the tests without the GUI's App and settings.
    /// </summary>
    public static class FontHandler
    {
        public const string CodeBlockFontFamilyKey = "CodeBlockFontFamily";

        public static int GetFontSize()
        {
            return 12;
        }
    }
}

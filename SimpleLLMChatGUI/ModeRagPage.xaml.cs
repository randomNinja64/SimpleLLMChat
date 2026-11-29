using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>A mode's RAG page in Options.</summary>
    public partial class ModeRagPage : UserControl
    {
        public ModeRagPage()
        {
            InitializeComponent();
            Options.RestrictToDigits(RagMaxResultsTextBox);
        }
    }
}

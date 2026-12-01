using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>A mode's Tools page in Options; <see cref="ModeEditor"/> fills its rows and wires its buttons.</summary>
    public partial class ModeToolsPage : UserControl
    {
        public ModeToolsPage()
        {
            InitializeComponent();
            Options.RestrictToDigits(MaxConsecutiveFailedToolCallsTextBox);
            Options.RestrictToDigits(MaxBackgroundJobsTextBox);
        }
    }
}

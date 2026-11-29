using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>A mode's own page in Options; <see cref="ModeEditor"/> wires its buttons.</summary>
    public partial class ModePage : UserControl
    {
        public ModePage()
        {
            InitializeComponent();
            ReasoningEffortComboBox.ItemsSource = ReasoningEfforts.Options;
            Options.RestrictToDigits(ContextWindowSizeTextBox);
        }
    }
}

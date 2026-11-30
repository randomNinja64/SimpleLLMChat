using System.ComponentModel;

namespace SimpleLLMChatGUI
{
    /// <summary>One row in the history sidebar: a saved chat, a running one, or both.</summary>
    public sealed class SidebarChat : INotifyPropertyChanged
    {
        private bool _isCurrent;

        public SidebarChat(string title, string path, ChatSession session)
        {
            Title = title;
            Path = path;
            Session = session;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public string Title { get; private set; }

        /// <summary>The saved file, or null for a running chat not saved yet.</summary>
        public string Path { get; private set; }

        /// <summary>The chat's running CLI, or null when it is only saved.</summary>
        public ChatSession Session { get; private set; }

        /// <summary>The chat the window shows; highlighted whatever is selected or focused.</summary>
        public bool IsCurrent
        {
            get { return _isCurrent; }
            set
            {
                if (_isCurrent == value)
                    return;
                _isCurrent = value;
                PropertyChangedEventHandler handler = PropertyChanged;
                if (handler != null)
                    handler(this, new PropertyChangedEventArgs("IsCurrent"));
            }
        }

        // What UI Automation (screen readers, tests) reads for a list item.
        public override string ToString()
        {
            return Title;
        }
    }
}

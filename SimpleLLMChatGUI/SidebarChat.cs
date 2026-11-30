using System.ComponentModel;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// One row in the history sidebar: a saved chat, a running one, or both. A running chat's
    /// row shows its state: a pulsing dot while it replies, [!] and bold while a tool call
    /// waits for approval, and bold when a reply came in unseen.
    /// </summary>
    public sealed class SidebarChat : INotifyPropertyChanged
    {
        private bool _isCurrent;
        private readonly bool _unseenSaved;

        /// <param name="unseenSaved">
        /// Not running, but a reply came in unseen before the chat was closed (to stay under
        /// the concurrent sessions limit).
        /// </param>
        public SidebarChat(string title, string path, ChatSession session, bool unseenSaved = false)
        {
            Title = title;
            Path = path;
            Session = session;
            _unseenSaved = unseenSaved;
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
                Changed("IsCurrent");
            }
        }

        /// <summary>A tool call waits for approval: [!] before the title.</summary>
        public bool NeedsApproval
        {
            get { return Session != null && Session.PendingApproval != null; }
        }

        /// <summary>Replying (and not waiting for approval): a pulsing dot before the title.</summary>
        public bool IsReplying
        {
            get { return Session != null && Session.Generating && !NeedsApproval; }
        }

        /// <summary>A reply came in while another chat was shown.</summary>
        private bool HasUnseenReply
        {
            get { return Session != null ? Session.HasUnseenReply : _unseenSaved; }
        }

        /// <summary>Waiting for approval, or a reply came in unseen.</summary>
        public bool IsBold
        {
            get { return NeedsApproval || HasUnseenReply; }
        }

        /// <summary>The row's state in words, for screen readers (and tests): "" when idle.</summary>
        public string Status
        {
            get
            {
                if (NeedsApproval)
                    return "Waiting for approval";
                if (IsReplying)
                    return "Replying";
                return HasUnseenReply ? "New reply" : "";
            }
        }

        /// <summary>The running chat's state changed: the row reads it again.</summary>
        public void Refresh()
        {
            Changed("NeedsApproval");
            Changed("IsReplying");
            Changed("IsBold");
            Changed("Status");
        }

        // What UI Automation (screen readers, tests) reads for a list item.
        public override string ToString()
        {
            return Title;
        }

        private void Changed(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(name));
        }
    }
}

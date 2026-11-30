using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// The window's running chats: each has a CLI (or one starting), whether it is shown
    /// or not. Found by their saved file, or as the blank new chat New Chat reuses.
    /// </summary>
    internal sealed class SessionManager
    {
        private readonly List<ChatSession> _sessions = new List<ChatSession>();

        /// <summary>Oldest first.</summary>
        public ReadOnlyCollection<ChatSession> All
        {
            get { return _sessions.AsReadOnly(); }
        }

        public void Add(ChatSession session)
        {
            _sessions.Add(session);
        }

        public void Remove(ChatSession session)
        {
            _sessions.Remove(session);
        }

        public bool Contains(ChatSession session)
        {
            return _sessions.Contains(session);
        }

        /// <summary>The running chat saved at <paramref name="path"/>, or null.</summary>
        public ChatSession FindByPath(string path)
        {
            if (path == null)
                return null;
            foreach (ChatSession session in _sessions)
            {
                if (string.Equals(session.ChatPath, path, StringComparison.OrdinalIgnoreCase))
                    return session;
            }
            return null;
        }

        /// <summary>A new chat nothing has been sent to yet, or null.</summary>
        public ChatSession FindBlank()
        {
            foreach (ChatSession session in _sessions)
            {
                if (session.IsBlank)
                    return session;
            }
            return null;
        }

        /// <summary>True if a chat in <paramref name="mode"/> is replying.</summary>
        public bool IsReplyingIn(string mode)
        {
            foreach (ChatSession session in _sessions)
            {
                if (session.Generating && string.Equals(session.Mode, mode, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}

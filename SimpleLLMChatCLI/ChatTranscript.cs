using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SimpleLLMChatCLI
{
    /// <summary>
    /// The saved-chat file format: { "title": ..., "workingDirectory": ..., "mode": ..., "messages": [...] }. The
    /// messages record the conversation exactly as it is sent to the model
    /// (roles, tool calls, tool results, images), so a later loader can rebuild
    /// the ChatMessage list and continue the session.
    /// </summary>
    internal static class ChatTranscript
    {
        private const int TitleMaxLength = 60;

        public static void Save(string path, string title, string workingDirectory, string mode, List<LLMClient.ChatMessage> conversation)
        {
            JArray messages = new JArray();
            foreach (LLMClient.ChatMessage message in conversation)
                messages.Add(ToJson(message));

            // Small fields first: the GUI's list reads the title without parsing the rest.
            JObject root = new JObject();
            if (!string.IsNullOrEmpty(title))
                root["title"] = title;
            if (!string.IsNullOrEmpty(workingDirectory))
                root["workingDirectory"] = workingDirectory;
            if (!string.IsNullOrEmpty(mode))
                root["mode"] = mode;
            root["messages"] = messages;

            byte[] json = Encoding.UTF8.GetBytes(root.ToString(Formatting.Indented) + "\n");
            if (File.Exists(path))
            {
                try { if (TryAppend(path, json)) return; }
                catch (IOException) { } // A reader may deny writes. Atomic replacement retries.
            }
            AtomicFile.WriteAllBytes(path, json);
        }

        // Only append when the entire old transcript, except its closing brackets,
        // matches. Compaction, title edits and foreign formats use atomic replacement.
        private static readonly byte[] Footer = Encoding.ASCII.GetBytes(ChatWorkspace.ChatFooter);

        private static bool TryAppend(string path, byte[] json)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                if (file.Length < Footer.Length || file.Length > json.Length)
                    return false;
                int end = (int)file.Length;
                int split = end - Footer.Length;
                byte[] buffer = new byte[8192];
                for (int pos = 0; pos < end;)
                {
                    int n = file.Read(buffer, 0, Math.Min(buffer.Length, end - pos));
                    if (n == 0) return false;
                    for (int i = 0; i < n; i++, pos++)
                        if (buffer[i] != (pos < split ? json[pos] : Footer[pos - split]))
                            return false;
                }
                if (end == json.Length)
                    return true;
                if (json[split] != ',')
                    return false;

                // Stage the tail beyond the old, complete JSON object. Flush before
                // connecting it so a killed CLI leaves the previous object readable.
                file.Write(json, end, json.Length - end);
                file.Flush(true);
                file.Position = split;
                file.Write(json, split, Footer.Length);
                file.Flush(true);
                return true;
            }
        }

        /// <summary>Reads a saved chat. <paramref name="mode"/> is null when the file names none.</summary>
        public static List<LLMClient.ChatMessage> Load(string path, out string title, out string workingDirectory, out string mode)
        {
            JObject root = JObject.Parse(ChatWorkspace.ReadTranscript(path));
            title = (string)root["title"];
            workingDirectory = (string)root["workingDirectory"];
            mode = (string)root["mode"];
            JArray messages = root["messages"] as JArray ?? new JArray();

            List<LLMClient.ChatMessage> conversation = new List<LLMClient.ChatMessage>();
            foreach (JObject obj in messages)
            {
                LLMClient.ChatMessage message = new LLMClient.ChatMessage(
                    (string)obj["role"] ?? string.Empty, (string)obj["content"] ?? string.Empty);
                message.ToolCallId = (string)obj["tool_call_id"] ?? string.Empty;
                message.Context = (string)obj["context"];
                message.ImageMime = (string)obj["image_mime"];
                message.Image = ImageEncoder.Prepare((string)obj["image"], ref message.ImageMime, ref message.Content);

                JArray calls = obj["tool_calls"] as JArray;
                if (calls != null)
                {
                    foreach (JObject call in calls)
                    {
                        message.ToolCalls.Add(new ToolRegistry.ToolCall
                        {
                            Id = (string)call["id"] ?? string.Empty,
                            Name = (string)call["name"] ?? string.Empty,
                            Arguments = (string)call["arguments"] ?? string.Empty
                        });
                    }
                }
                conversation.Add(message);
            }
            return conversation;
        }

        /// <summary>
        /// A one-line title from the prompt the user typed: whitespace collapsed,
        /// cut at a word boundary. Null when there is no text (an image-only message).
        /// </summary>
        public static string MakeTitle(string prompt)
        {
            string text = Regex.Replace(prompt ?? string.Empty, @"\s+", " ").Trim();
            if (text.Length == 0)
                return null;
            if (text.Length <= TitleMaxLength)
                return text;

            int cut = text.LastIndexOf(' ', TitleMaxLength);
            if (cut < TitleMaxLength / 2)
                cut = TitleMaxLength;
            return text.Substring(0, cut).TrimEnd() + "...";
        }

        /// <summary>
        /// The model's title answer as a title: thinking removed, first line only,
        /// without quotes, a "Title:" label or end punctuation. Null when nothing is left.
        /// </summary>
        public static string CleanModelTitle(string answer)
        {
            string text = Regex.Replace(answer ?? string.Empty, @"<think>.*?</think>", " ",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);
            foreach (string line in text.Split('\n'))
            {
                string title = line.Trim().Trim('"', '\'', '*', '`', '#').Trim();
                title = Regex.Replace(title, @"^title\s*:\s*", "", RegexOptions.IgnoreCase);
                title = title.Trim('"', '\'', '*', '`').TrimEnd('.', '!', '?', ':', ';').Trim();
                if (title.Length > 0)
                    return MakeTitle(title);
            }
            return null;
        }

        private static JObject ToJson(LLMClient.ChatMessage message)
        {
            JObject obj = new JObject
            {
                ["role"] = message.Role ?? string.Empty,
                ["content"] = message.Content ?? string.Empty
            };

            if (!string.IsNullOrEmpty(message.Context))
                obj["context"] = message.Context;

            if (!string.IsNullOrEmpty(message.ToolCallId))
                obj["tool_call_id"] = message.ToolCallId;

            if (message.ToolCalls != null && message.ToolCalls.Count > 0)
            {
                JArray calls = new JArray();
                foreach (ToolRegistry.ToolCall call in message.ToolCalls)
                {
                    calls.Add(new JObject
                    {
                        ["id"] = call.Id ?? string.Empty,
                        ["name"] = call.Name ?? string.Empty,
                        ["arguments"] = call.Arguments ?? string.Empty
                    });
                }
                obj["tool_calls"] = calls;
            }

            // Inline so the file is self-contained; the source image may be gone by load time.
            if (message.Image != null)
            {
                obj["image"] = message.Image;
                obj["image_mime"] = string.IsNullOrEmpty(message.ImageMime) ? "image/png" : message.ImageMime;
            }

            return obj;
        }
    }
}

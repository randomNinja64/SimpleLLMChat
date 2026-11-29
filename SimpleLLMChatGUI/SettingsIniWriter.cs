using System;
using System.Collections.Generic;
using System.IO;

namespace SimpleLLMChatGUI
{
    /// <summary>
    /// Writes globalsettings.ini and modes' mode.ini files (Options, including first-run setup).
    /// </summary>
    public static class SettingsIniWriter
    {
        /// <summary>
        /// Escapes a system prompt for INI storage (backslash, newlines, tabs).
        /// </summary>
        public static string EscapePromptForStorage(string prompt)
        {
            if (string.IsNullOrEmpty(prompt))
                return string.Empty;

            return prompt.Replace("\\", "\\\\")
                        .Replace("\r\n", "\\n")
                        .Replace("\n", "\\n")
                        .Replace("\r", "\\r")
                        .Replace("\t", "\\t");
        }

        /// <summary>A system prompt as stored: escaped and quoted (read back with ConfigHandler.DecodeStoredPrompt).</summary>
        public static string StoredPrompt(string prompt)
        {
            return "\"" + EscapePromptForStorage(prompt) + "\"";
        }

        /// <summary>
        /// Writes a settings file: every declared setting of <paramref name="scope"/> under its
        /// section, valued from <paramref name="values"/> (its default when missing), then
        /// <paramref name="extraSections"/>, whose lines join a section of the same name.
        /// </summary>
        public static void Write(
            string path,
            SettingScope scope,
            IDictionary<string, string> values,
            IEnumerable<KeyValuePair<string, List<string>>> extraSections = null)
        {
            var sections = new List<KeyValuePair<string, List<string>>>();
            foreach (Setting setting in AppSettings.All)
            {
                if (setting.Scope != scope)
                    continue;
                string value;
                if (values == null || !values.TryGetValue(setting.Key, out value) || value == null)
                    value = setting.DefaultText;
                LinesOf(sections, setting.Section).Add(setting.Line(value));
            }

            if (extraSections != null)
            {
                foreach (var section in extraSections)
                    LinesOf(sections, section.Key).AddRange(section.Value);
            }

            sections.RemoveAll(section => section.Value.Count == 0);
            WriteSections(path, sections);
        }

        private static List<string> LinesOf(List<KeyValuePair<string, List<string>>> sections, string name)
        {
            foreach (var section in sections)
            {
                if (string.Equals(section.Key, name, StringComparison.OrdinalIgnoreCase))
                    return section.Value;
            }
            var lines = new List<string>();
            sections.Add(new KeyValuePair<string, List<string>>(name, lines));
            return lines;
        }

        private static void AddIniSection(List<string> allLines, string name, List<string> lines)
        {
            lines.Sort(StringComparer.OrdinalIgnoreCase);
            if (allLines.Count > 0)
                allLines.Add(string.Empty);
            allLines.Add("[" + name + "]");
            allLines.AddRange(lines);
        }

        /// <summary>Writes an INI file from an ordered list of (section name, lines) pairs; each section's lines are sorted.</summary>
        public static void WriteSections(string path, IEnumerable<KeyValuePair<string, List<string>>> sections)
        {
            var allLines = new List<string>();
            foreach (var section in sections)
                AddIniSection(allLines, section.Key, section.Value);
            File.WriteAllLines(path, allLines);
        }
    }
}

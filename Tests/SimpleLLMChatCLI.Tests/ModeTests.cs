using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>ModeRegistry (modes\&lt;name&gt;\mode.ini) and ConfigHandler's per-scope lookups.</summary>
    internal static class ModeTests
    {
        public static void Run()
        {
            TestRunner.Run("Modes.default_created", () =>
            {
                InDataDir(ws =>
                {
                    List<string> modes = ModeRegistry.List();
                    TestAssert.Equal(1, modes.Count, "only Default");
                    TestAssert.Equal("Default", modes[0], "Default listed");

                    string ini = File.ReadAllText(ModeRegistry.IniPathFor("Default"));
                    TestAssert.Contains(ini, "model=", "mode setting written");
                    TestAssert.Contains(ini, "tools=", "tools written");
                    TestAssert.True(!ini.Contains("llmserver="), "global setting not written");

                    File.Delete(ModeRegistry.IniPathFor("Default"));
                    TestAssert.True(ModeRegistry.Resolve("default") == "Default", "recreated when deleted");
                });
            });

            TestRunner.Run("Modes.create_copies_default_settings_only", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.EnsureDefault();
                    File.AppendAllText(ModeRegistry.IniPathFor("Default"), "\r\nsysprompt=be brief\r\n");
                    Directory.CreateDirectory(Path.Combine(ModeRegistry.DirectoryFor("Default"), "knowledge"));

                    ModeRegistry.Create("Research");
                    TestAssert.Contains(File.ReadAllText(ModeRegistry.IniPathFor("Research")), "sysprompt=be brief", "settings copied");
                    TestAssert.True(!Directory.Exists(Path.Combine(ModeRegistry.DirectoryFor("Research"), "knowledge")), "data not copied");

                    ModeRegistry.Create("alpha");
                    TestAssert.Equal("Default|alpha|Research", string.Join("|", ModeRegistry.List()), "Default first, rest by name");

                    Directory.CreateDirectory(Path.Combine(ModeRegistry.ModesRoot, "no-ini"));
                    TestAssert.True(ModeRegistry.Resolve("no-ini") == null, "folder without mode.ini ignored");
                });
            });

            TestRunner.Run("Modes.validate_name", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    TestAssert.True(ModeRegistry.ValidateName("Writer") == null, "plain name ok");
                    TestAssert.True(ModeRegistry.ValidateName("") != null, "empty");
                    TestAssert.True(ModeRegistry.ValidateName(" Writer") != null, "leading space");
                    TestAssert.True(ModeRegistry.ValidateName("a/b") != null, "slash");
                    TestAssert.True(ModeRegistry.ValidateName("a?") != null, "question mark");
                    TestAssert.True(ModeRegistry.ValidateName("Writer.") != null, "trailing period");
                    TestAssert.True(ModeRegistry.ValidateName("con") != null, "reserved");
                    TestAssert.True(ModeRegistry.ValidateName("LPT1.txt") != null, "reserved with extension");
                    TestAssert.True(ModeRegistry.ValidateName(new string('a', ModeRegistry.MaxNameLength + 1)) != null, "too long");
                    TestAssert.True(ModeRegistry.ValidateName("research") != null, "duplicate ignoring case");
                    TestAssert.True(ModeRegistry.ValidateName("default") != null, "Default taken");
                    TestAssert.True(ModeRegistry.ValidateName("research", "Research") == null, "own name when renaming");
                });
            });

            TestRunner.Run("Modes.rename", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    File.WriteAllText(Path.Combine(ModeRegistry.DirectoryFor("Research"), "memory.txt"), "kept");

                    ModeRegistry.Rename("Research", "Writer");
                    TestAssert.True(ModeRegistry.Resolve("Research") == null, "old name gone");
                    TestAssert.Equal("kept", File.ReadAllText(Path.Combine(ModeRegistry.DirectoryFor("Writer"), "memory.txt")), "data moved");

                    ModeRegistry.Rename("writer", "WRITER");
                    TestAssert.Equal("WRITER", ModeRegistry.Resolve("writer"), "case-only rename");
                    TestAssert.Equal(2, Directory.GetDirectories(ModeRegistry.ModesRoot).Length, "no temporary folder left");

                    TestAssert.True(Throws(() => ModeRegistry.Rename("Default", "Main")), "Default can't be renamed");
                    TestAssert.True(Throws(() => ModeRegistry.Rename("Missing", "Other")), "missing mode");
                    TestAssert.True(Throws(() => ModeRegistry.Rename("WRITER", "a|b")), "invalid new name");
                });
            });

            TestRunner.Run("Modes.delete", () =>
            {
                InDataDir(ws =>
                {
                    ModeRegistry.Create("Research");
                    ModeRegistry.Delete("research");
                    TestAssert.True(!Directory.Exists(ModeRegistry.DirectoryFor("Research")), "folder removed");
                    TestAssert.True(Throws(() => ModeRegistry.Delete("Default")), "Default can't be deleted");
                });
            });

            TestRunner.Run("Config.scoped_lookups", () =>
            {
                using (TempWorkspace ws = new TempWorkspace("cli-scope"))
                {
                    string global = ws.Combine("LLMSettings.ini");
                    string mode = ws.Combine("mode.ini");
                    File.WriteAllText(global,
                        "[System]\r\nllmserver=http://g\r\nmodel=global-model\r\n[Tools]\r\ntools=a\r\njevmodel=jev\r\nfiletool.limit=1\r\n",
                        Encoding.UTF8);
                    File.WriteAllText(mode,
                        "[System]\r\nllmserver=http://m\r\nmodel=mode-model\r\n[Tools]\r\ntools=b,c\r\njevmodel=wrong\r\nwebtool.key=k\r\n",
                        Encoding.UTF8);

                    // No mode: one file, as before.
                    ConfigHandler single = new ConfigHandler(global);
                    TestAssert.Equal("global-model", single.Get(AppSettings.Model), "single-file model");
                    TestAssert.Equal("a", string.Join(",", single.GetList(AppSettings.EnabledTools)), "single-file tools");

                    ConfigHandler cfg = new ConfigHandler(global, mode);
                    TestAssert.Equal("http://g", cfg.Get(AppSettings.LlmServer), "global setting from LLMSettings.ini");
                    TestAssert.Equal("jev", cfg.Get(AppSettings.JevModel), "Jev stays global");
                    TestAssert.Equal("mode-model", cfg.Get(AppSettings.Model), "model from mode.ini");
                    TestAssert.Equal("b,c", string.Join(",", cfg.GetList(AppSettings.EnabledTools)), "tools from mode.ini");
                    TestAssert.Equal("k", cfg.GetConfigValue("webtool.key"), "dynamic key from mode.ini");
                    TestAssert.Equal("", cfg.GetConfigValue("filetool.limit"), "dynamic key not read from LLMSettings.ini");

                    Dictionary<string, string> all = cfg.GetAllValues();
                    TestAssert.Equal("http://g", all["llmserver"], "all: global wins over a copy in mode.ini");
                    TestAssert.Equal("mode-model", all["model"], "all: mode");
                    TestAssert.Equal("jev", all["jevmodel"], "all: Jev global");
                    TestAssert.True(all.ContainsKey("webtool.key") && !all.ContainsKey("filetool.limit"), "all: dynamic keys from mode");

                    cfg.LoadMode(null);
                    TestAssert.Equal("global-model", cfg.Get(AppSettings.Model), "mode unloaded");
                }
            });
        }

        /// <summary>Runs <paramref name="body"/> with the data folder pointed at a fresh temp folder.</summary>
        private static void InDataDir(Action<TempWorkspace> body)
        {
            string saved = AppPaths.DataDirectoryOverride;
            using (TempWorkspace ws = new TempWorkspace("cli-modes"))
            {
                AppPaths.DataDirectoryOverride = ws.Path;
                try { body(ws); }
                finally { AppPaths.DataDirectoryOverride = saved; }
            }
        }

        private static bool Throws(Action action)
        {
            try { action(); return false; }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
        }
    }
}

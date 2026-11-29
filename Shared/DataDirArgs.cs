using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// The --data-dir command-line flag, shared so the CLI and GUI parse it the same way and
/// the GUI can forward it to the CLI it starts. Sets <see cref="AppPaths.DataDirectoryOverride"/>.
/// </summary>
public static class DataDirArgs
{
    public const string Flag = "--data-dir";

    /// <summary>
    /// Takes --data-dir &lt;path&gt; out of <paramref name="args"/>, sets
    /// <see cref="AppPaths.DataDirectoryOverride"/> (relative to the current directory), and
    /// returns the remaining arguments. Throws ArgumentException when the path is missing.
    /// </summary>
    public static string[] Apply(string[] args)
    {
        List<string> rest = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] != Flag)
            {
                rest.Add(args[i]);
                continue;
            }

            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                throw new ArgumentException(Flag + " requires a folder path.");
            string value = args[++i];
            AppPaths.DataDirectoryOverride = Path.GetFullPath(Environment.ExpandEnvironmentVariables(value.Trim()));
        }
        return rest.ToArray();
    }

    /// <summary>The --data-dir argument for a child process, quoted for its command line; "" without an override.</summary>
    public static string ToArgument()
    {
        string path = AppPaths.DataDirectoryOverride;
        if (string.IsNullOrEmpty(path))
            return "";
        // A trailing backslash would escape the closing quote; doubled, it stays one backslash.
        if (path.EndsWith("\\", StringComparison.Ordinal))
            path += "\\";
        return Flag + " \"" + path + "\"";
    }
}

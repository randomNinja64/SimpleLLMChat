using System;
using System.Collections.Generic;

/// <summary>
/// Reasoning effort values, shared so the CLI (--reasoning-effort, /reasoning, mode.ini)
/// and the GUI (status bar, Options) accept the same ones. "" (Default) is the API default:
/// the request sends no reasoning_effort.
/// </summary>
public static class ReasoningEfforts
{
    public const string ValidValuesText = "none, minimal, low, medium, high, xhigh";

    /// <summary>Display label and stored value, in menu order (Default first, value "").</summary>
    public static readonly KeyValuePair<string, string>[] Options =
    {
        new KeyValuePair<string, string>("Default", ""),
        new KeyValuePair<string, string>("None", "none"),
        new KeyValuePair<string, string>("Minimal", "minimal"),
        new KeyValuePair<string, string>("Low", "low"),
        new KeyValuePair<string, string>("Medium", "medium"),
        new KeyValuePair<string, string>("High", "high"),
        new KeyValuePair<string, string>("Extra High", "xhigh"),
    };

    /// <summary>
    /// The stored value for <paramref name="text"/> (any case): a valid effort in lower case,
    /// "" for blank, or null when it is not a reasoning effort.
    /// </summary>
    public static string Parse(string text)
    {
        string trimmed = (text ?? string.Empty).Trim();
        foreach (KeyValuePair<string, string> option in Options)
        {
            if (string.Equals(option.Value, trimmed, StringComparison.OrdinalIgnoreCase))
                return option.Value;
        }
        return null;
    }

    /// <summary>A mode's reasoningeffort value as stored; an unrecognized one is the API default.</summary>
    public static string FromConfig(ConfigHandler config)
    {
        return Parse(config.Get(AppSettings.ReasoningEffort)) ?? string.Empty;
    }

    /// <summary>The display label for a stored value ("Default" for the API default).</summary>
    public static string LabelFor(string value)
    {
        foreach (KeyValuePair<string, string> option in Options)
        {
            if (string.Equals(option.Value, value ?? string.Empty, StringComparison.OrdinalIgnoreCase))
                return option.Key;
        }
        return Options[0].Key;
    }
}

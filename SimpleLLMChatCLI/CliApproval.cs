using System;
using System.Globalization;

namespace SimpleLLMChatCLI
{
/// <summary>
/// Asks the user to approve a tool call: on the console's input bar, or by a Y/N line
/// on stdin (the GUI answers that way, after its approval event on the chat pipe).
/// </summary>
internal static class CliApproval
{
    /// <summary>
    /// One answer line for a tool approval, or null when there can be none: the turn
    /// was stopped, or stdin closed. Only lines sent since InputQueue.BeginAnswer count:
    /// messages already waiting steer the turn instead. A command sent while the turn
    /// was running (the GUI's /save, /reload, /reasoning) is never an answer: it stays
    /// queued for the main loop.
    /// </summary>
    private static string ReadApprovalAnswer()
    {
        if (ConsoleInput.Active)
        {
            // The bar shows the prompt; the answer is kept in the transcript like a typed one.
            string answer = ConsoleInput.ReadAnswer(ToolApproval.ApprovalPrompt);
            if (answer != null)
                ChatOutput.Write(ToolApproval.ApprovalPrompt + answer + "\n", false);
            return answer;
        }

        ChatOutput.Write(ToolApproval.ApprovalPrompt, false);
        Console.Out.Flush();

        // No stop check: after a Stop the GUI still sends its "N", which must not be
        // left over to start the next turn.
        string input = InputQueue.TakeAnswer(null);
        ChatOutput.EndInputLine();
        if (input == null)
        {
            // Ctrl+C ends ReadLine before its handler has run; give it a moment.
            // Otherwise stdin is closed and no answer can arrive, so deny.
            System.Threading.Thread.Sleep(100);
        }
        return input;
    }

    public static bool Request(string toolName, string arguments, double? confidence)
    {
        // Before the GUI hears of the approval, so its answer can't arrive first.
        InputQueue.BeginAnswer();
        try
        {
            return AskApproval(toolName, arguments, confidence);
        }
        finally
        {
            InputQueue.EndAnswer();
        }
    }

    private static bool AskApproval(string toolName, string arguments, double? confidence)
    {
        if (confidence.HasValue)
        {
            string confidenceText = confidence.Value.ToString("0.00", CultureInfo.InvariantCulture);
            ChatOutput.WriteLine(ToolApproval.FormatApprovalMessage(toolName, arguments, confidenceText));
            if (Program.Pipe != null)
                Program.Pipe.PublishDiscrete(ChatPipe.FormatApproval(toolName, arguments, confidence.Value));
        }
        else
        {
            ChatOutput.WriteLine(ToolApproval.FormatApprovalMessage(toolName, arguments));
            if (Program.Pipe != null)
                Program.Pipe.PublishDiscrete(ChatPipe.FormatApproval(toolName, arguments));
        }
        Console.Out.Flush();

        while (true)
        {
            string input = ReadApprovalAnswer();
            if (input == null)
                return false;

            input = input.Trim();
            if (input.Length == 0)
                continue;

            if (string.Equals(input, "Y", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, "yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(input, "N", StringComparison.OrdinalIgnoreCase)
                || string.Equals(input, "no", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            ChatOutput.WriteLine("Please enter Y or N.");
        }
    }
}
}

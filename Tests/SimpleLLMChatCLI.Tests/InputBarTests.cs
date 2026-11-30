using SimpleLLMChatCLI;
using System;
using System.IO;

namespace SimpleLLMChatCLI.Tests
{
    /// <summary>The console input bar's line editor, and its pass-through when the bar is off.</summary>
    internal static class InputBarTests
    {
        public static void Run()
        {
            TestRunner.Run("InputLine.typing_and_enter", () =>
            {
                InputLine line = new InputLine();
                Type(line, "hello");
                TestAssert.Equal("hello", line.Text, "typed");
                TestAssert.Equal(5, line.Caret, "caret at end");
                TestAssert.Equal("hello", line.Apply(Key(ConsoleKey.Enter, '\r')), "enter submits");
                TestAssert.Equal("", line.Text, "cleared after enter");
                TestAssert.True(line.Apply(Key('x')) == null, "typing returns no line");
            });

            TestRunner.Run("InputLine.editing_keys", () =>
            {
                InputLine line = new InputLine();
                Type(line, "abcd");
                line.Apply(Key(ConsoleKey.LeftArrow, '\0'));
                line.Apply(Key(ConsoleKey.LeftArrow, '\0'));
                Type(line, "X");
                TestAssert.Equal("abXcd", line.Text, "insert mid-line");
                line.Apply(Key(ConsoleKey.Backspace, '\b'));
                TestAssert.Equal("abcd", line.Text, "backspace");
                line.Apply(Key(ConsoleKey.Delete, '\0'));
                TestAssert.Equal("abd", line.Text, "delete");
                line.Apply(Key(ConsoleKey.Home, '\0'));
                Type(line, ">");
                TestAssert.Equal(">abd", line.Text, "home");
                line.Apply(Key(ConsoleKey.End, '\0'));
                Type(line, "<");
                TestAssert.Equal(">abd<", line.Text, "end");
                line.Apply(Key(ConsoleKey.Escape, '\x1b'));
                TestAssert.Equal("", line.Text, "escape clears");
                line.Apply(Key(ConsoleKey.Tab, '\t'));
                TestAssert.Equal(" ", line.Text, "tab types a space");
            });

            TestRunner.Run("InputLine.surrogate_pair_is_one_step", () =>
            {
                InputLine line = new InputLine();
                Type(line, "a\U0001F600b");
                line.Apply(Key(ConsoleKey.LeftArrow, '\0'));
                line.Apply(Key(ConsoleKey.LeftArrow, '\0'));
                TestAssert.Equal(1, line.Caret, "left over the pair");
                line.Apply(Key(ConsoleKey.Delete, '\0'));
                TestAssert.Equal("ab", line.Text, "delete removes the pair");
            });

            TestRunner.Run("InputLine.history", () =>
            {
                InputLine line = new InputLine();
                Type(line, "first");
                line.Submit();
                Type(line, "second");
                line.Submit();
                line.Submit();   // blank lines are not remembered
                Type(line, "draft");
                line.Apply(Key(ConsoleKey.UpArrow, '\0'));
                TestAssert.Equal("second", line.Text, "up once");
                line.Apply(Key(ConsoleKey.UpArrow, '\0'));
                TestAssert.Equal("first", line.Text, "up twice");
                line.Apply(Key(ConsoleKey.UpArrow, '\0'));
                TestAssert.Equal("first", line.Text, "stops at oldest");
                line.Apply(Key(ConsoleKey.DownArrow, '\0'));
                line.Apply(Key(ConsoleKey.DownArrow, '\0'));
                TestAssert.Equal("draft", line.Text, "down returns to the draft");
            });

            TestRunner.Run("InputLine.view_keeps_caret_visible", () =>
            {
                int caretColumn;
                TestAssert.Equal("hello", InputLine.View("hello", 5, 20, out caretColumn), "fits");
                TestAssert.Equal(5, caretColumn, "caret after text");

                string text = "abcdefghijklmnopqrstuvwxyz";
                string view = InputLine.View(text, text.Length, 10, out caretColumn);
                TestAssert.Equal("rstuvwxyz", view, "scrolled to the caret, a cell left for it");
                TestAssert.Equal(9, caretColumn, "caret in last cell");

                view = InputLine.View(text, 0, 10, out caretColumn);
                TestAssert.Equal("abcdefghij", view, "caret at start shows the start");
                TestAssert.Equal(0, caretColumn, "caret at start");

                view = InputLine.View("中文字", 3, 5, out caretColumn);
                TestAssert.Equal("文字", view, "wide characters take two cells");
                TestAssert.Equal(4, caretColumn, "caret after two wide characters");

                TestAssert.Equal("", InputLine.View("abc", 3, 0, out caretColumn), "no room");
            });

            TestRunner.Run("ConsoleInput.passthrough_when_off", () =>
            {
                // The test host never starts the bar: writes go straight to the writer.
                TestAssert.True(!ConsoleInput.Active, "bar off");
                StringWriter writer = new StringWriter();
                ConsoleInput.Write(writer, "a\nb");
                TestAssert.Equal("a\nb", writer.ToString(), "written as is");
            });
        }

        private static void Type(InputLine line, string text)
        {
            foreach (char c in text)
                line.Apply(Key(c));
        }

        private static ConsoleKeyInfo Key(char c)
        {
            return new ConsoleKeyInfo(c, 0, false, false, false);
        }

        private static ConsoleKeyInfo Key(ConsoleKey key, char c)
        {
            return new ConsoleKeyInfo(c, key, false, false, false);
        }
    }
}

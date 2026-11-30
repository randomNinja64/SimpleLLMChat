using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    /// <summary>Asks for a name (Options' Add Mode and Rename), checking it as it is typed.</summary>
    internal static class NamePrompt
    {
        /// <param name="validate">Why a name can't be used, or null when it can.</param>
        /// <returns>The name entered, or null when cancelled.</returns>
        public static string Show(Window owner, string title, string prompt, string initial, Func<string, string> validate)
        {
            var label = new Label { Content = prompt, Padding = new Thickness(0, 0, 0, 5) };
            label.SetResourceReference(Control.ForegroundProperty, "LabelTextColorBrush");

            var box = new TextBox { Text = initial ?? string.Empty, Height = 23 };
            AutomationProperties.SetAutomationId(box, "modeNameBox");

            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
            error.SetResourceReference(TextBlock.ForegroundProperty, "LabelTextColorBrush");

            var ok = new Button { Content = "OK", Width = 75, Height = 23, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetAutomationId(ok, "modeNameOk");
            var cancel = new Button { Content = "Cancel", Width = 75, Height = 23, IsCancel = true };

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(10) };
            panel.Children.Add(label);
            panel.Children.Add(box);
            panel.Children.Add(error);
            panel.Children.Add(buttons);

            var window = new Window
            {
                Title = title,
                Owner = owner,
                Content = panel,
                Width = 360,
                SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
            };
            window.SetResourceReference(Control.BackgroundProperty, "WindowBackgroundColorBrush");

            // Leading and trailing spaces are dropped. Blank says nothing yet: OK is just disabled.
            Action check = () =>
            {
                string problem = validate(box.Text.Trim());
                error.Text = string.IsNullOrWhiteSpace(box.Text) ? string.Empty : problem ?? string.Empty;
                error.Visibility = error.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                ok.IsEnabled = problem == null;
            };
            box.TextChanged += (s, e) => check();
            ok.Click += (s, e) => window.DialogResult = true;
            window.Loaded += (s, e) =>
            {
                FontHandler.ApplyFontToWindow(window);
                check();
                box.Focus();
                box.SelectAll();
            };

            return window.ShowDialog() == true ? box.Text.Trim() : null;
        }
    }
}

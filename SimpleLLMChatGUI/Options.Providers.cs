using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace SimpleLLMChatGUI
{
    public partial class Options
    {
        private ObservableCollection<LlmProvider> _providers;

        private void LoadProviders(ConfigHandler config)
        {
            ProvidersItem.Tag = ProvidersPage;
            _providers = new ObservableCollection<LlmProvider>(config.ReadProviders());
            ProviderList.ItemsSource = _providers;
            RefreshEmbeddingsProviders(FindProvider(config.EmbeddingsProvider?.Name));
            ProviderKind.SourceUpdated += (sender, e) =>
            {
                RefreshProviderPanel();
                RefreshEmbeddingsProviders(SelectedEmbeddingsProvider);
            };
            ProviderList.SelectedItem = _providers.FirstOrDefault();
        }

        private LlmProvider FindProvider(string name)
        {
            return _providers.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private LlmProvider SelectedEmbeddingsProvider => EmbeddingsProviderBox.SelectedItem as LlmProvider;

        private void RefreshEmbeddingsProviders(LlmProvider selected)
        {
            var eligible = _providers.Where(p => !p.IsChatGPT).ToArray();
            EmbeddingsProviderBox.ItemsSource = eligible;
            EmbeddingsProviderBox.SelectedItem = eligible.Contains(selected) ? selected : null;
        }

        private void RefreshProviders(LlmProvider selected)
        {
            ProviderList.SelectedItem = selected;
            foreach (var mode in _modes)
                mode.RefreshProviders(_providers, ProviderFor(mode));
        }

        private string DefaultProvider => _providers.Count == 1 ? _providers[0].Name : DefaultEditor?.Provider;

        private string ProviderFor(ModeEditor mode)
        {
            return string.IsNullOrEmpty(mode.Provider) ? DefaultProvider : mode.Provider;
        }

        private void SelectProvider(object sender, SelectionChangedEventArgs e)
        {
            var provider = ProviderList.SelectedItem as LlmProvider;
            ProviderDelete.IsEnabled = provider != null;
            ProviderForm.Visibility = provider == null ? Visibility.Collapsed : Visibility.Visible;
            ProviderForm.DataContext = provider;
            ApiKeyPasswordBox.Password = provider?.ApiKey ?? "";
            RefreshProviderPanel();
        }

        private CancellationTokenSource _accountAction;

        private void RefreshProviderPanel()
        {
            var provider = ProviderForm.DataContext as LlmProvider;
            bool account = provider?.IsChatGPT == true;
            EndpointPanel.Visibility = account ? Visibility.Collapsed : Visibility.Visible;
            AccountPanel.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
            if (!account || _accountAction != null) return;
            try
            {
                string identity = provider.ChatGPT.Account();
                AccountStatus.Text = identity == null ? "Signed out" : "Signed in as " + identity;
                AccountButton.Content = identity == null ? "Sign In" : "Sign Out";
                AccountButton.IsEnabled = true;
                PlanUsage.Visibility = identity == null ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception ex)
            {
                PlanUsage.Visibility = Visibility.Collapsed;
                AccountStatus.Text = ex.Message;
                AccountButton.IsEnabled = false;
            }
        }

        private void AccountClick(object sender, RoutedEventArgs e)
        {
            if (_accountAction != null) { _accountAction.Cancel(); return; }
            var account = ((LlmProvider)ProviderForm.DataContext).ChatGPT;
            bool login = PlanUsage.Visibility != Visibility.Visible;
            PlanUsage.Visibility = Visibility.Collapsed;
            var action = _accountAction = new CancellationTokenSource();
            AccountButton.Content = login ? "Cancel sign-in" : "Signing out...";
            AccountButton.IsEnabled = login;
            AccountStatus.Text = login ? "Complete sign-in in your browser." : "Signing out...";
            Task.Factory.StartNew(() => {
                if (login) account.SignIn(url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), action.Token);
                else account.SignOut();
            }).ContinueWith(task => {
                var error = task.Exception?.GetBaseException();
                _accountAction = null;
                RefreshProviderPanel();
                if (error != null && !action.IsCancellationRequested && IsVisible) ShowError(error.Message);
                action.Dispose();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        private void ProviderPasswordChanged(object sender, RoutedEventArgs e)
        {
            if (ProviderList.SelectedItem is LlmProvider provider)
                provider.ApiKey = ApiKeyPasswordBox.Password;
        }

        private string ValidateProviderName(string name)
        {
            if (name.Length == 0) return "Enter a provider name.";
            if (name.Contains("=")) return "Provider names cannot contain '='.";
            return !_setupMode && FindProvider(name) != null ? "That provider already exists." : null;
        }

        private void CreateProvider(string name)
        {
            var provider = new LlmProvider { Name = name };
            _providers.Add(provider);
            RefreshEmbeddingsProviders(_providers.Count == 1 ? provider : SelectedEmbeddingsProvider);
            RefreshProviders(provider);
        }

        private void AddProvider(object sender, RoutedEventArgs e)
        {
            string name = NamePrompt.Show(this, "Add Provider", "Name:", "", ValidateProviderName);
            if (name == null) return;
            CreateProvider(name);
            ServerTextBox.Focus();
        }

        private bool FinishProviderSetup()
        {
            var provider = (LlmProvider)ProviderForm.DataContext;
            string name = ProviderNameBox.Text.Trim();
            string error = ValidateProviderName(name);
            if (error == null && string.IsNullOrWhiteSpace(provider.ServerUrl))
                error = "Enter a server URL.";
            if (error != null)
            {
                ShowError(error);
                return false;
            }

            provider.Name = name;
            RefreshEmbeddingsProviders(provider);
            DefaultEditor.RefreshProviders(_providers, name);
            return true;
        }

        private void DeleteProvider(object sender, RoutedEventArgs e)
        {
            var provider = ProviderList.SelectedItem as LlmProvider;
            if (provider == null) return;
            var affected = _modes.Where(m => string.Equals(m.Provider, provider.Name, StringComparison.OrdinalIgnoreCase)).Select(m => m.Name).ToArray();
            string warning = "Delete provider '" + provider.Name + "'?";
            if (SelectedEmbeddingsProvider == provider)
                warning += "\n\nRAG uses this provider. Select another embeddings provider after deletion.";
            if (affected.Length > 0)
                warning += "\n\nThis provider is currently used in the following modes:\n" + string.Join(", ", affected);
            if (MessageBox.Show(this, warning, "Delete Provider", MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            _providers.Remove(provider);
            RefreshEmbeddingsProviders(SelectedEmbeddingsProvider);
            RefreshProviders(_providers.FirstOrDefault());
        }

        private IEnumerable<KeyValuePair<string, List<string>>> ProviderSections()
        {
            var lines = new List<string>();
            foreach (var provider in _providers)
                provider.AddLines(lines);
            yield return new KeyValuePair<string, List<string>>("Providers", lines);
        }
    }
}

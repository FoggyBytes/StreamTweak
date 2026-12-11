using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using StreamTweak.Services;
using StreamTweak.ViewModels;

namespace StreamTweak.Views
{
    public sealed partial class SettingsView : Page
    {
        public SettingsViewModel ViewModel { get; } = new SettingsViewModel();

        private Action? _bridgeClientsHandler;

        public SettingsView()
        {
            this.InitializeComponent();
            SizeChanged += (_, e) =>
            {
                // The same content column as every other page (Controls/PageLayout).
                PageRoot.Padding = StreamTweak.Controls.PageLayout.Padding(e.NewSize.Width);
            };
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            ViewModel.Load();

            // Live-refresh the bridge client list while this page is open.
            var auth = AppStateService.Instance.BridgeAuth;
            if (auth != null)
            {
                _bridgeClientsHandler = () => DispatcherQueue.TryEnqueue(ViewModel.RefreshBridgeClients);
                auth.ClientsChanged += _bridgeClientsHandler;
            }
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            var auth = AppStateService.Instance.BridgeAuth;
            if (auth != null && _bridgeClientsHandler != null)
                auth.ClientsChanged -= _bridgeClientsHandler;
            _bridgeClientsHandler = null;
        }

        private void ApproveClient_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string uid)
                ViewModel.ApproveBridgeClient(uid);
        }

        private void RevokeClient_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is string uid)
                ViewModel.RevokeBridgeClient(uid);
        }

        private void OpenDataFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenDataFolder();

        private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenLogFolder();

        private void OpenCoversFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenCoversFolder();

        private void OpenDebugLogFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.ShowDebugLogInFolder();

        private void OpenServiceLogFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenServiceLogFolder();

        private void OpenSentinelFolder_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenSentinelFolder();

        // Asked first, Cancel by default: nothing it removes can be brought back, only fetched again.
        private async void ClearLogsAndCache_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Delete logs and cache",
                // The covers only while the library syncs by itself (SettingsViewModel.ClearLogsAndCache).
                Content = GameLibraryState.Current.SyncEnabled
                    ? "StreamTweak's logs, the downloaded covers and the pictures looked up for StreamLight go. " +
                      "The covers are downloaded again right away. Settings, approved clients, the library, " +
                      "session history and the covers you picked stay."
                    : "StreamTweak's logs and the pictures looked up for StreamLight go. The covers stay, since " +
                      "automatic sync is off, and so do settings, approved clients, the library and session history.",
                PrimaryButtonText = "Delete",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
            };
            // The app's dialog look, as Sessions and Library (LogsView.ApplyDialogChrome).
            dialog.Resources["ContentDialogBackground"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xF2, 0x1d, 0x1b, 0x1a));
            dialog.Resources["ContentDialogBorderBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x2A, 0x27, 0x24));
            dialog.Resources["ContentControlThemeFontFamily"] = new Microsoft.UI.Xaml.Media.FontFamily("ms-appx:///Resources/DMSans-Regular.ttf#DM Sans");
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                ViewModel.ClearLogsAndCache();
        }

        private async void OpenLicense_Click(object sender, RoutedEventArgs e)
            => await Windows.System.Launcher.LaunchUriAsync(
                new Uri("https://www.gnu.org/licenses/gpl-3.0.html"));

        private async void OpenDonate_Click(object sender, RoutedEventArgs e)
            => await Windows.System.Launcher.LaunchUriAsync(
                new Uri("https://ko-fi.com/foggybytes"));

        private async void OpenStreamTweakReleases_Click(object sender, RoutedEventArgs e)
            => await Windows.System.Launcher.LaunchUriAsync(
                new Uri("https://github.com/FoggyBytes/StreamTweak/releases"));

        private async void OpenStreamLightReleases_Click(object sender, RoutedEventArgs e)
            => await Windows.System.Launcher.LaunchUriAsync(
                new Uri("https://github.com/FoggyBytes/StreamLight/releases"));

        private async void OpenServerRepo_Click(object sender, RoutedEventArgs e)
        {
            string url = ViewModel.ServerRepoUrl;
            if (!string.IsNullOrEmpty(url))
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
        }

        private void OpenDebugLog_Click(object sender, RoutedEventArgs e)
            => ViewModel.OpenDebugLog();

        private void ClearSessions_Click(object sender, RoutedEventArgs e)
            => ViewModel.ClearSessions();

        private async void DebugModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            bool isOn = DebugModeToggle.IsOn;
            if (ViewModel.IsDebugModeActive == isOn) return;
            await ViewModel.ToggleDebugMode(isOn);
        }

        private void StatusInfoBar_Closed(InfoBar sender, InfoBarClosedEventArgs args)
            => ViewModel.HasStatus = false;
    }
}

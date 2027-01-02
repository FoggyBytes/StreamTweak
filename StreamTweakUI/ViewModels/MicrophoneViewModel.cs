using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using StreamTweak.Mic;
using StreamTweak.Services;

namespace StreamTweak.ViewModels
{
    /// <summary>
    /// 10.8.0: Setup › Microphone — the host's side of StreamLight 9.5.0's Share microphone
    /// (docs/mockups/microfono): whether it is accepted, the virtual microphone it is played into,
    /// and whose it is now. The states it shows are MicShare's and VirtualMicrophone's.
    /// </summary>
    public sealed class MicrophoneViewModel : ViewModelBase
    {
        private readonly MicShare? _share = AppStateService.Instance.MicShare;
        private readonly VirtualMicrophone? _device = AppStateService.Instance.VirtualMicrophone;
        private DispatcherQueue? _dq;
        private DispatcherQueueTimer? _timer;
        private bool _steam, _cable, _looked;

        // ── Rules ────────────────────────────────────────────────────────────────

        public bool Accept
        {
            get => MicShare.Enabled;
            set
            {
                if (MicShare.Enabled == value) return;
                MicShare.Enabled = value;       // one in use stops by itself
                ConfigService.Set("ShareMicrophone", value);
                OnPropertyChanged();
            }
        }

        public bool MakeDefault
        {
            get => VirtualMicrophone.MakeDefault;
            set
            {
                if (VirtualMicrophone.MakeDefault == value) return;
                VirtualMicrophone.MakeDefault = value;
                ConfigService.Set("MicMakeDefault", value);
                OnPropertyChanged();
            }
        }

        // ── The virtual microphone ───────────────────────────────────────────────

        /// <summary>0 Steam's, 1 VB-CABLE. Offered only where VB-CABLE is installed.</summary>
        public int DeviceIndex
        {
            get => VirtualMicrophone.PreferVbCable && _cable ? 1 : 0;
            set
            {
                if (value < 0 || value == DeviceIndex) return;
                VirtualMicrophone.PreferVbCable = value == 1;
                ConfigService.Set("MicUseVbCable", value == 1);
                _device?.LookAgain();
                DeviceChanged();
            }
        }

        private bool _installing;
        private bool UsesCable => DeviceIndex == 1;
        public Visibility ChoiceVisibility => _cable ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SetUpVisibility =>
            _looked && !_steam && !UsesCable && SteamMicDriver.Problem() == null ? Visibility.Visible : Visibility.Collapsed;
        public bool CanSetUp => !_installing;
        public bool IsInstalling => _installing;

        public string DeviceText =>
            !_looked                          ? "Checking…"
            : _installing                     ? "Installing…"
            : UsesCable                       ? "VB-CABLE · ready"
            : _steam                          ? "Steam Streaming Microphone · ready"
            : SteamMicDriver.Problem() == null ? "Not installed · Steam's own, already on this PC"
            :                                   "Not installed · it comes with Steam: install Steam on this PC first";

        private void DeviceChanged()
        {
            OnPropertyChanged(nameof(DeviceIndex));
            OnPropertyChanged(nameof(ChoiceVisibility));
            OnPropertyChanged(nameof(SetUpVisibility));
            OnPropertyChanged(nameof(CanSetUp));
            OnPropertyChanged(nameof(IsInstalling));
            OnPropertyChanged(nameof(DeviceText));
        }

        public async Task SetUpAsync()
        {
            if (_installing || _device == null) return;
            _installing = true;
            HasStatus = false;
            DeviceChanged();
            string reply = await Task.Run(() => _device.SetUp(SpeedChanger.SetUpVirtualMicrophone));
            _installing = false;
            await LookAsync();

            StatusIsError = !_steam;
            StatusText = _steam ? "Steam Streaming Microphone is ready."
                : reply == "OK:restart"           ? "Installed. Restart this PC to finish."
                : reply.StartsWith("OK")          ? "Installed, but Windows does not show it yet. Look in Windows' sound settings, or restart this PC."
                : reply == "ERROR:no service"     ? "StreamTweak's service does not answer. Restart this PC, or run the setup again."
                : reply == "ERROR:no driver"      ? "Steam's driver is not on this PC."
                : reply == "ERROR:refused"        ? "The file in Steam's folder is not the one expected. Repair Steam, then try again."
                : $"Windows did not install it ({reply.Replace("ERROR:", "")}).";
            HasStatus = true;
        }

        private async Task LookAsync()
        {
            if (_device == null) return;
            (_steam, _cable) = await Task.Run(_device.Installed);
            _looked = true;
            DeviceChanged();
        }

        // ── Now ──────────────────────────────────────────────────────────────────

        private string _nowTitle = "Not in use";
        public string NowTitle { get => _nowTitle; private set => SetProperty(ref _nowTitle, value); }

        private string _nowHint = "";
        public string NowHint { get => _nowHint; private set { if (SetProperty(ref _nowHint, value)) OnPropertyChanged(nameof(NowHintVisibility)); } }
        public Visibility NowHintVisibility => NowHint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void ShowNow()
        {
            string? who = UserName(_share);
            NowTitle = who == null ? "Not in use" : $"{who} · {(_share!.IsMuted ? "muted" : "on")}";
            NowHint = who != null && _device?.IsDefaultNow == true ? "The default microphone of this PC until the stream ends" : "";
        }

        /// <summary>The name of the device whose microphone is in use, or null. For the tray too.</summary>
        internal static string? UserName(MicShare? share)
        {
            if (share?.ClientId is not { } id) return null;
            string? name = AppStateService.Instance.BridgeAuth?.GetClients()
                .FirstOrDefault(c => string.Equals(c.UniqueId, id, StringComparison.OrdinalIgnoreCase))?.Name;
            return string.IsNullOrWhiteSpace(name) ? "A device" : SettingsViewModel.StripStreamLightPrefix(name);
        }

        // ── Status line ──────────────────────────────────────────────────────────

        private string _statusText = "";
        public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }

        private bool _hasStatus;
        public bool HasStatus { get => _hasStatus; set => SetProperty(ref _hasStatus, value); }

        private bool _statusIsError;
        public bool StatusIsError { get => _statusIsError; private set => SetProperty(ref _statusIsError, value); }

        // ── Lifetime ─────────────────────────────────────────────────────────────

        public void Start(DispatcherQueue dq)
        {
            _dq = dq;
            if (_share != null) _share.Changed += OnShareChanged;
            // A device can be installed or taken away meanwhile; who uses it is told at once.
            _timer = dq.CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(5);
            _timer.Tick += (_, _) =>
            {
                if (!Shown || !AppStateService.Instance.IsMainWindowVisible) return;
                if (!_installing) _ = LookAsync();
                ShowNow();
            };
            _timer.Start();
        }

        /// <summary>Whether this is the panel on screen: Setup keeps them all.</summary>
        public bool Shown
        {
            get => _shown;
            set
            {
                _shown = value;
                if (!value) return;
                _ = LookAsync();
                ShowNow();
            }
        }
        private bool _shown;

        public void Stop()
        {
            if (_share != null) _share.Changed -= OnShareChanged;
            _timer?.Stop();
            _timer = null;
        }

        private void OnShareChanged() => _dq?.TryEnqueue(ShowNow);
    }
}

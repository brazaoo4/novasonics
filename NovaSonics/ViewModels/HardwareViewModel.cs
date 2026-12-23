using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaSonics.Models;
using NovaSonics.Services;

namespace NovaSonics.ViewModels
{
    public partial class HotkeyItemViewModel : ObservableObject
    {
        public string ActionKey { get; }
        public string DisplayName { get; }

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(DisplayBinding))]
        [NotifyPropertyChangedFor(nameof(ButtonText))]
        [NotifyPropertyChangedFor(nameof(CanClear))]
        private HotkeyBinding _binding;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ButtonText))]
        private bool _isCapturing;

        [ObservableProperty]
        private bool _hasConflict;

        [ObservableProperty]
        private string _conflictMessage = string.Empty;

        public string DisplayBinding => Binding.ToDisplayString();
        public string ButtonText => IsCapturing ? "Press keys…" : DisplayBinding;
        public bool CanClear => !Binding.IsEmpty;

        public HotkeyItemViewModel(string actionKey, HotkeyBinding binding)
        {
            ActionKey = actionKey;
            DisplayName = HotkeyActions.GetDisplayName(actionKey);
            _binding = binding.Clone();
        }
    }

    public partial class HardwareViewModel : ObservableObject, IDisposable
    {
        internal static readonly TimeSpan InitialCheckDelay = TimeSpan.FromSeconds(8);
        internal static readonly TimeSpan PeriodicCheckInterval = TimeSpan.FromHours(8);
        internal static readonly TimeSpan OfflineRetryDelay = TimeSpan.FromMinutes(5);
        internal static readonly TimeSpan WakeCheckDelay = TimeSpan.FromSeconds(15);

        private readonly IHeadsetService _headsetService;
        private readonly IConfigService _configService;
        private readonly INotificationService _notificationService;
        private readonly IUpdateService _updateService;
        private readonly IStartupService _startupService;
        private readonly SystemPowerMonitor? _powerMonitor;
        private readonly Func<DateTime> _utcNow;
        private readonly Lock _updateTimerLock = new();
        private System.Threading.Timer? _updateCheckTimer;
        private UpdateInfoModel? _latestUpdateInfo;
        private DateTime _lastSuccessfulCheckUtc = DateTime.MinValue;
        private string? _lastNotifiedVersion;
        private int _isCheckingUpdates;
        private bool _periodicChecksStarted;
        private bool _startupRetryScheduled;
        private bool _disposed;
        private bool _isSyncingFromDevice;
        private bool _isReloadingConfig;

        [ObservableProperty]
        private string _section = "Headset";

        [ObservableProperty]
        private string _backupStatus = string.Empty;

        [ObservableProperty]
        private int _batteryAlertThreshold;

        [ObservableProperty]
        private int _sidetoneLevel;

        [ObservableProperty]
        private int _inactiveTimerMinutes;

        [ObservableProperty]
        private int _micMuteBrightness;

        [ObservableProperty]
        private int _hardwareMicVolume;

        [ObservableProperty]
        private bool _volumeLimiterEnabled;

        [ObservableProperty]
        private bool _startMinimizedToTray;

        [ObservableProperty]
        private bool _launchAtStartup;

        [ObservableProperty]
        private bool _rememberVolumePerDevice;

        [ObservableProperty]
        private bool _globalHotkeysEnabled;

        [ObservableProperty]
        private bool _showHotkeyNotifications;

        [ObservableProperty]
        private string _hotkeyStatusText = "Global shortcuts active";

        [ObservableProperty]
        private bool _hasHotkeyConflict;

        [ObservableProperty]
        private string _hotkeyEditError = string.Empty;

        public ObservableCollection<HotkeyItemViewModel> HotkeyItems { get; } = new();

        public string PreviousDeviceHotkeyText =>
            HotkeyItems.FirstOrDefault(h => h.ActionKey == HotkeyActions.PreviousDevice)?.DisplayBinding ?? "Ctrl+Alt+Up";

        public string NextDeviceHotkeyText =>
            HotkeyItems.FirstOrDefault(h => h.ActionKey == HotkeyActions.NextDevice)?.DisplayBinding ?? "Ctrl+Alt+Down";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
        private string _updateStatusText = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowUpdateBanner))]
        private bool _isUpdateAvailable;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowUpdateBanner))]
        [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
        [NotifyPropertyChangedFor(nameof(UpdateBannerSubtitle))]
        private bool _isBusyUpdating;

        [ObservableProperty]
        private double _downloadProgress;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
        private string _availableVersion = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(HasReleaseNotes))]
        private string _releaseNotes = string.Empty;

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(CanOpenReleasePage))]
        private string _releaseUrl = string.Empty;

        [ObservableProperty]
        private string _lastCheckedText = "Not checked yet";

        [ObservableProperty]
        [NotifyPropertyChangedFor(nameof(ShowUpdateBanner))]
        private bool _isUpdateBannerDismissed;

        public bool ShowUpdateBanner => IsUpdateAvailable && (!IsUpdateBannerDismissed || IsBusyUpdating);
        public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes);
        public bool CanOpenReleasePage => UpdateService.IsAllowedReleasePageUrl(ReleaseUrl);
        public string UpdateBannerText => IsBusyUpdating
            ? UpdateStatusText
            : $"NovaSonics v{AvailableVersion} is available";
        public string UpdateBannerSubtitle => IsBusyUpdating
            ? "NovaSonics will restart automatically when ready."
            : "Verified release ready to install.";

        public string CurrentVersionDisplay => _updateService.CurrentVersionDisplay;
        public string InstallationMode => _updateService.IsInstalledVersion ? "Installed version" : "Portable version";

        public class SleepTimerOption
        {
            public string Display { get; set; } = string.Empty;
            public int Minutes { get; set; }
        }

        public ObservableCollection<SleepTimerOption> SleepTimerOptions { get; } = new()
        {
            new() { Display = "Never", Minutes = 0 },
            new() { Display = "5 Minutes", Minutes = 5 },
            new() { Display = "15 Minutes", Minutes = 15 },
            new() { Display = "30 Minutes", Minutes = 30 },
            new() { Display = "60 Minutes", Minutes = 60 },
        };

        public HardwareViewModel(
            IHeadsetService headsetService,
            IConfigService configService,
            INotificationService notificationService,
            IUpdateService updateService,
            IStartupService? startupService = null,
            SystemPowerMonitor? powerMonitor = null,
            Func<DateTime>? utcNow = null)
        {
            _headsetService = headsetService;
            _configService = configService;
            _notificationService = notificationService;
            _updateService = updateService;
            _startupService = startupService ?? WindowsStartupService.Instance;
            _powerMonitor = powerMonitor;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);

            if (_powerMonitor != null)
            {
                _powerMonitor.Resumed += OnSystemResumed;
            }

            bool? configuredStartup;
            Dictionary<string, HotkeyBinding> initialHotkeys;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                cfg.ValidateAndSanitize();
                _batteryAlertThreshold = cfg.BatteryAlertThreshold;
                _sidetoneLevel = cfg.SidetoneLevel;
                EnsureSleepTimerOptionExists(cfg.InactiveTimerMinutes);
                _inactiveTimerMinutes = cfg.InactiveTimerMinutes;
                _micMuteBrightness = cfg.MicMuteBrightness;
                _hardwareMicVolume = cfg.HardwareMicVolume;
                _volumeLimiterEnabled = cfg.VolumeLimiterEnabled;
                _startMinimizedToTray = cfg.StartMinimizedToTray;
                _rememberVolumePerDevice = cfg.RememberVolumePerDevice;
                configuredStartup = cfg.LaunchAtStartup;
                _globalHotkeysEnabled = cfg.GlobalHotkeysEnabled;
                _showHotkeyNotifications = cfg.ShowHotkeyNotifications;
                initialHotkeys = CloneHotkeys(cfg.HotkeyBindings);
            }
            _launchAtStartup = configuredStartup ?? _startupService.IsEnabled();

            LoadHotkeyItems(initialHotkeys);
            if (!_globalHotkeysEnabled)
            {
                _hotkeyStatusText = "Global hotkeys disabled";
            }
            else
            {
                int active = HotkeyItems.Count(h => !h.Binding.IsEmpty);
                _hotkeyStatusText = $"All {active} global hotkeys active";
            }

            _headsetService.SettingsSyncedFromDevice += (s, e) =>
            {
                var disp = Application.Current?.Dispatcher;
                if (disp != null && !disp.CheckAccess())
                {
                    disp.BeginInvoke(SyncSettingsFromHeadsetStatus);
                }
                else
                {
                    SyncSettingsFromHeadsetStatus();
                }
            };
        }

        private static Dictionary<string, HotkeyBinding> CloneHotkeys(Dictionary<string, HotkeyBinding>? source)
        {
            var defaults = HotkeyActions.CreateDefaults();
            var result = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase);
            foreach (var action in HotkeyActions.OrderedKeys)
            {
                if (source != null && source.TryGetValue(action, out var b) && b != null)
                {
                    result[action] = b.Clone();
                }
                else
                {
                    result[action] = defaults[action].Clone();
                }
            }
            return result;
        }

        private void LoadHotkeyItems(Dictionary<string, HotkeyBinding> bindings)
        {
            if (HotkeyItems.Count == 0)
            {
                foreach (var action in HotkeyActions.OrderedKeys)
                {
                    var binding = bindings.TryGetValue(action, out var b) ? b : new HotkeyBinding();
                    HotkeyItems.Add(new HotkeyItemViewModel(action, binding));
                }
            }
            else
            {
                foreach (var item in HotkeyItems)
                {
                    if (bindings.TryGetValue(item.ActionKey, out var b))
                    {
                        item.Binding = b.Clone();
                    }
                    item.IsCapturing = false;
                }
            }

            OnPropertyChanged(nameof(PreviousDeviceHotkeyText));
            OnPropertyChanged(nameof(NextDeviceHotkeyText));
        }

        public void BeginCaptureHotkey(HotkeyItemViewModel item)
        {
            if (item == null) return;
            HotkeyEditError = string.Empty;
            foreach (var other in HotkeyItems)
            {
                other.IsCapturing = ReferenceEquals(other, item);
            }
        }

        public void CancelCaptureHotkey()
        {
            foreach (var item in HotkeyItems)
            {
                item.IsCapturing = false;
            }
        }

        public bool TryAssignHotkey(HotkeyItemViewModel item, uint modifiers, uint virtualKey)
        {
            if (item == null) return false;
            uint cleanMods = modifiers & HotkeyBinding.ModMask;

            if (virtualKey == 0 || HotkeyBinding.IsModifierVirtualKey(virtualKey))
            {
                return false;
            }

            if (cleanMods == 0)
            {
                HotkeyEditError = "Include at least one modifier key (Ctrl, Alt, Shift, or Win).";
                return false;
            }

            var candidate = new HotkeyBinding { Modifiers = cleanMods, VirtualKey = virtualKey };
            var duplicate = HotkeyItems.FirstOrDefault(other => !ReferenceEquals(other, item) && other.Binding.Matches(candidate));
            if (duplicate != null)
            {
                HotkeyEditError = $"{candidate.ToDisplayString()} is already assigned to {duplicate.DisplayName}.";
                return false;
            }

            HotkeyEditError = string.Empty;
            item.Binding = candidate;
            item.IsCapturing = false;
            item.HasConflict = false;
            item.ConflictMessage = string.Empty;

            PersistAndNotifyHotkeys();
            return true;
        }

        [RelayCommand]
        public void ClearHotkey(HotkeyItemViewModel? item)
        {
            if (item == null) return;
            HotkeyEditError = string.Empty;
            item.IsCapturing = false;
            item.Binding = new HotkeyBinding();
            item.HasConflict = false;
            item.ConflictMessage = string.Empty;

            PersistAndNotifyHotkeys();
        }

        [RelayCommand]
        public void ResetDefaultHotkeys()
        {
            HotkeyEditError = string.Empty;
            var defaults = HotkeyActions.CreateDefaults();
            LoadHotkeyItems(defaults);
            foreach (var item in HotkeyItems)
            {
                item.HasConflict = false;
                item.ConflictMessage = string.Empty;
            }

            PersistAndNotifyHotkeys();
        }

        private void PersistAndNotifyHotkeys()
        {
            lock (_configService.SyncRoot)
            {
                var map = new Dictionary<string, HotkeyBinding>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in HotkeyItems)
                {
                    map[item.ActionKey] = item.Binding.Clone();
                }
                _configService.Config.HotkeyBindings = map;
            }
            _configService.Save();
            OnPropertyChanged(nameof(PreviousDeviceHotkeyText));
            OnPropertyChanged(nameof(NextDeviceHotkeyText));
            _configService.NotifyHotkeyBindingsChanged();
        }

        public void ReloadFromConfig()
        {
            int batt, sidetone, inactive, led, micVol;
            bool limiter, tray, hotkeys, rememberVol, showNotif;
            bool? startup;
            Dictionary<string, HotkeyBinding> bindings;

            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                batt = cfg.BatteryAlertThreshold;
                sidetone = cfg.SidetoneLevel;
                inactive = cfg.InactiveTimerMinutes;
                led = cfg.MicMuteBrightness;
                micVol = cfg.HardwareMicVolume;
                limiter = cfg.VolumeLimiterEnabled;
                tray = cfg.StartMinimizedToTray;
                rememberVol = cfg.RememberVolumePerDevice;
                startup = cfg.LaunchAtStartup;
                hotkeys = cfg.GlobalHotkeysEnabled;
                showNotif = cfg.ShowHotkeyNotifications;
                bindings = CloneHotkeys(cfg.HotkeyBindings);
            }

            _isReloadingConfig = true;
            try
            {
                EnsureSleepTimerOptionExists(inactive);
                BatteryAlertThreshold = batt;
                SidetoneLevel = sidetone;
                InactiveTimerMinutes = inactive;
                MicMuteBrightness = led;
                HardwareMicVolume = micVol;
                VolumeLimiterEnabled = limiter;
                StartMinimizedToTray = tray;
                RememberVolumePerDevice = rememberVol;
                if (startup.HasValue) LaunchAtStartup = startup.Value;
                GlobalHotkeysEnabled = hotkeys;
                ShowHotkeyNotifications = showNotif;
                LoadHotkeyItems(bindings);
            }
            finally
            {
                _isReloadingConfig = false;
            }

            _configService.NotifyGlobalHotkeysEnabledChanged(hotkeys);
            _configService.NotifyHotkeyBindingsChanged();
        }

        private void SyncSettingsFromHeadsetStatus()
        {
            var st = _headsetService.Status;
            int cfgMicVol;
            lock (_configService.SyncRoot) { cfgMicVol = _configService.Config.HardwareMicVolume; }

            bool needsMicHeal = st.IsHeadsetOnline && st.MicVolumeLevel == 0 && cfgMicVol > 0;
            int resolvedMicVol = Math.Clamp(needsMicHeal ? cfgMicVol : st.MicVolumeLevel, 1, 7);

            _isSyncingFromDevice = true;
            try
            {
                EnsureSleepTimerOptionExists(st.InactiveTimerMinutes);
                SidetoneLevel = st.SidetoneLevel;
                InactiveTimerMinutes = st.InactiveTimerMinutes;
                MicMuteBrightness = st.MicMuteBrightness;
                HardwareMicVolume = resolvedMicVol;
                VolumeLimiterEnabled = st.VolumeLimiterEnabled;
            }
            finally
            {
                _isSyncingFromDevice = false;
            }

            if (needsMicHeal)
            {
                _ = _headsetService.SetMicVolumeLevelAsync(cfgMicVol);
            }
        }

        public void SyncHardwareMicVolumeFromReset(int level)
        {
            _isSyncingFromDevice = true;
            try
            {
                HardwareMicVolume = Math.Clamp(level, 1, 7);
            }
            finally
            {
                _isSyncingFromDevice = false;
            }
        }

        public void SetHotkeyRegistrationStatus(
            bool enabled,
            IReadOnlyList<string> failedHotkeys,
            IReadOnlyDictionary<string, string>? actionConflicts = null)
        {
            foreach (var item in HotkeyItems)
            {
                if (enabled && actionConflicts != null && actionConflicts.TryGetValue(item.ActionKey, out var msg))
                {
                    item.HasConflict = true;
                    item.ConflictMessage = msg;
                }
                else
                {
                    item.HasConflict = false;
                    item.ConflictMessage = string.Empty;
                }
            }

            if (!enabled)
            {
                HasHotkeyConflict = false;
                HotkeyStatusText = "Global hotkeys disabled";
            }
            else if (failedHotkeys.Count > 0)
            {
                HasHotkeyConflict = true;
                HotkeyStatusText = $"Hotkey conflict (in use by another app): {string.Join(", ", failedHotkeys)}";
            }
            else
            {
                HasHotkeyConflict = false;
                int activeCount = HotkeyItems.Count(h => !h.Binding.IsEmpty);
                HotkeyStatusText = activeCount == 0
                    ? "No global hotkeys assigned"
                    : $"All {activeCount} global hotkeys active";
            }
        }

        private void EnsureSleepTimerOptionExists(int minutes)
        {
            int clamped = Math.Clamp(minutes, 0, 255);
            if (SleepTimerOptions.Any(o => o.Minutes == clamped)) return;

            var newOpt = new SleepTimerOption
            {
                Minutes = clamped,
                Display = clamped == 0 ? "Never" : $"{clamped} Minutes"
            };

            int insertIdx = 0;
            while (insertIdx < SleepTimerOptions.Count && SleepTimerOptions[insertIdx].Minutes < clamped)
            {
                insertIdx++;
            }
            SleepTimerOptions.Insert(insertIdx, newOpt);
        }

        partial void OnBatteryAlertThresholdChanged(int value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.BatteryAlertThreshold = value; }
            _configService.Save();
        }

        partial void OnSidetoneLevelChanged(int value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.SidetoneLevel = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetSidetoneAsync(value);
        }

        partial void OnInactiveTimerMinutesChanged(int value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.InactiveTimerMinutes = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetInactiveTimerAsync(value);
        }

        partial void OnMicMuteBrightnessChanged(int value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.MicMuteBrightness = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetMicMuteBrightnessAsync(value);
        }

        partial void OnHardwareMicVolumeChanged(int value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.HardwareMicVolume = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetMicVolumeLevelAsync(value);
        }

        partial void OnVolumeLimiterEnabledChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.VolumeLimiterEnabled = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetVolumeLimiterAsync(value);
        }

        partial void OnStartMinimizedToTrayChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.StartMinimizedToTray = value; }
            _configService.Save();
        }

        partial void OnRememberVolumePerDeviceChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.RememberVolumePerDevice = value; }
            _configService.Save();
        }

        partial void OnLaunchAtStartupChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.LaunchAtStartup = value; }
            _configService.Save();
            _startupService.SetEnabled(value);
        }

        partial void OnGlobalHotkeysEnabledChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.GlobalHotkeysEnabled = value; }
            _configService.Save();
            _configService.NotifyGlobalHotkeysEnabledChanged(value);
        }

        partial void OnShowHotkeyNotificationsChanged(bool value)
        {
            if (_isReloadingConfig) return;
            lock (_configService.SyncRoot) { _configService.Config.ShowHotkeyNotifications = value; }
            _configService.Save();
        }

        [RelayCommand]
        public void TestNotification()
        {
            _notificationService.ShowLowBatteryToast(BatteryAlertThreshold);
        }

        [RelayCommand]
        public void ExportSettings()
        {
            var sfd = new SaveFileDialog
            {
                Filter = "JSON files (*.json)|*.json",
                FileName = "NovaSonics_Backup.json"
            };

            if (sfd.ShowDialog() == true) ExportTo(sfd.FileName);
        }

        internal void ExportTo(string path)
        {
            if (_configService.ExportConfig(path))
            {
                BackupStatus = "Settings exported.";
                _notificationService.ShowCustomToast("NovaSonics", "Settings successfully exported!");
            }
            else
            {
                BackupStatus = "Could not save settings to the selected file location.";
                _notificationService.ShowCustomToast("Export Failed", BackupStatus);
            }
        }

        [RelayCommand]
        public void ImportSettings()
        {
            var ofd = new OpenFileDialog
            {
                Filter = "JSON files (*.json)|*.json"
            };

            if (ofd.ShowDialog() == true) ImportFrom(ofd.FileName);
        }

        internal void ImportFrom(string path)
        {
            if (!_configService.ImportConfig(path))
            {
                BackupStatus = "The selected file is not a valid NovaSonics configuration backup.";
                _notificationService.ShowCustomToast("Import Failed", BackupStatus);
                return;
            }

            int batt, sidetone, inactive, led, micVol;
            bool limiter, tray, hotkeys, rememberVol, showNotif;
            bool? startup;
            Dictionary<string, HotkeyBinding> bindings;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                batt = cfg.BatteryAlertThreshold;
                sidetone = cfg.SidetoneLevel;
                inactive = cfg.InactiveTimerMinutes;
                led = cfg.MicMuteBrightness;
                micVol = cfg.HardwareMicVolume;
                limiter = cfg.VolumeLimiterEnabled;
                tray = cfg.StartMinimizedToTray;
                rememberVol = cfg.RememberVolumePerDevice;
                startup = cfg.LaunchAtStartup;
                hotkeys = cfg.GlobalHotkeysEnabled;
                showNotif = cfg.ShowHotkeyNotifications;
                bindings = CloneHotkeys(cfg.HotkeyBindings);
            }

            EnsureSleepTimerOptionExists(inactive);
            BatteryAlertThreshold = batt;
            SidetoneLevel = sidetone;
            InactiveTimerMinutes = inactive;
            MicMuteBrightness = led;
            HardwareMicVolume = micVol;
            VolumeLimiterEnabled = limiter;
            StartMinimizedToTray = tray;
            RememberVolumePerDevice = rememberVol;
            if (startup.HasValue) LaunchAtStartup = startup.Value;
            GlobalHotkeysEnabled = hotkeys;
            ShowHotkeyNotifications = showNotif;
            LoadHotkeyItems(bindings);
            _configService.NotifyHotkeyBindingsChanged();

            BackupStatus = "Settings imported.";
            _notificationService.ShowCustomToast("NovaSonics", "Settings successfully imported!");
        }

        public void StartPeriodicUpdateChecks()
        {
            lock (_updateTimerLock)
            {
                if (_disposed) return;
                _periodicChecksStarted = true;
                _updateCheckTimer ??= new System.Threading.Timer(_ => _ = RunScheduledUpdateCheckAsync(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                ArmUpdateTimerLocked(InitialCheckDelay);
            }
        }

        internal void OnSystemResumed(object? sender, EventArgs e)
        {
            lock (_updateTimerLock)
            {
                if (_disposed || !_periodicChecksStarted) return;
                bool isDue = _lastSuccessfulCheckUtc == DateTime.MinValue || (_utcNow() - _lastSuccessfulCheckUtc) >= PeriodicCheckInterval;
                if (isDue)
                {
                    _startupRetryScheduled = false;
                    ArmUpdateTimerLocked(WakeCheckDelay);
                }
            }
        }

        private void ReschedulePeriodicUpdateCheck()
        {
            lock (_updateTimerLock)
            {
                if (_disposed || !_periodicChecksStarted) return;
                ArmUpdateTimerLocked(PeriodicCheckInterval);
            }
        }

        private void ArmUpdateTimerLocked(TimeSpan dueTime)
        {
            if (_disposed || _updateCheckTimer == null) return;
            try
            {
                _updateCheckTimer.Change(dueTime, Timeout.InfiniteTimeSpan);
            }
            catch { }
        }

        internal async Task<bool> RunScheduledUpdateCheckAsync()
        {
            if (_disposed)
            {
                return false;
            }

            bool succeeded = await CheckForUpdatesInternalAsync(isManual: false, showResultToast: false);

            lock (_updateTimerLock)
            {
                if (_disposed || !_periodicChecksStarted) return succeeded;
                if (succeeded)
                {
                    _startupRetryScheduled = false;
                    ArmUpdateTimerLocked(PeriodicCheckInterval);
                }
                else if (!_startupRetryScheduled)
                {
                    _startupRetryScheduled = true;
                    ArmUpdateTimerLocked(OfflineRetryDelay);
                }
                else
                {
                    ArmUpdateTimerLocked(PeriodicCheckInterval);
                }
            }

            return succeeded;
        }

        [RelayCommand]
        public async Task CheckForUpdatesAsync()
        {
            bool succeeded = await CheckForUpdatesInternalAsync(isManual: true, showResultToast: false);
            if (succeeded)
            {
                ReschedulePeriodicUpdateCheck();
            }
        }

        public async Task CheckForUpdatesFromTrayAsync()
        {
            bool succeeded = await CheckForUpdatesInternalAsync(isManual: true, showResultToast: true);
            if (succeeded)
            {
                ReschedulePeriodicUpdateCheck();
            }
        }

        private async Task<bool> CheckForUpdatesInternalAsync(bool isManual, bool showResultToast)
        {
            if (IsBusyUpdating) return false;
            if (Interlocked.CompareExchange(ref _isCheckingUpdates, 1, 0) != 0)
            {
                return false;
            }

            try
            {
                if (isManual)
                {
                    RunOnUiThread(() => UpdateStatusText = "Checking for updates...");
                }

                var info = await _updateService.CheckForUpdateAsync();
                if (info == null)
                {
                    RunOnUiThread(() =>
                    {
                        if (isManual && !IsBusyUpdating)
                        {
                            UpdateStatusText = "Could not check for updates.";
                        }
                    });
                    if (showResultToast)
                    {
                        _notificationService.ShowCustomToast("NovaSonics", "Could not check for updates. Check your internet connection.");
                    }
                    return false;
                }

                var checkedUtc = _utcNow();
                _lastSuccessfulCheckUtc = checkedUtc;
                string checkedDisplay = FormatLastChecked(checkedUtc.ToLocalTime());

                bool shouldNotifyUpdate = false;
                string notifyVersion = string.Empty;

                RunOnUiThread(() =>
                {
                    LastCheckedText = checkedDisplay;
                    if (IsBusyUpdating) return;

                    _latestUpdateInfo = info;
                    if (info.IsUpdateAvailable)
                    {
                        string cleanVersion = info.LatestVersion.Trim().TrimStart('v', 'V');
                        AvailableVersion = cleanVersion;
                        ReleaseNotes = info.ReleaseNotes?.Trim() ?? string.Empty;
                        ReleaseUrl = info.ReleaseUrl ?? string.Empty;
                        IsUpdateAvailable = true;
                        UpdateStatusText = $"Update available: v{cleanVersion}";

                        string? dismissedVersion;
                        lock (_configService.SyncRoot)
                        {
                            dismissedVersion = _configService.Config.DismissedUpdateVersion;
                            if (isManual && string.Equals(dismissedVersion, cleanVersion, StringComparison.OrdinalIgnoreCase))
                            {
                                _configService.Config.DismissedUpdateVersion = null;
                                dismissedVersion = null;
                            }
                        }
                        if (isManual)
                        {
                            _configService.Save();
                        }

                        bool isDismissed = !isManual && string.Equals(dismissedVersion, cleanVersion, StringComparison.OrdinalIgnoreCase);
                        IsUpdateBannerDismissed = isDismissed;

                        if (showResultToast || (!isManual && !isDismissed && !string.Equals(_lastNotifiedVersion, cleanVersion, StringComparison.OrdinalIgnoreCase)))
                        {
                            _lastNotifiedVersion = cleanVersion;
                            shouldNotifyUpdate = true;
                            notifyVersion = cleanVersion;
                        }
                    }
                    else
                    {
                        IsUpdateAvailable = false;
                        AvailableVersion = string.Empty;
                        ReleaseNotes = string.Empty;
                        ReleaseUrl = string.Empty;
                        IsUpdateBannerDismissed = false;
                        if (isManual)
                        {
                            UpdateStatusText = "NovaSonics is up to date.";
                        }
                    }
                });

                if (shouldNotifyUpdate)
                {
                    _notificationService.ShowUpdateAvailableToast(notifyVersion);
                }
                else if (showResultToast && !info.IsUpdateAvailable)
                {
                    _notificationService.ShowCustomToast("NovaSonics", $"NovaSonics is up to date (v{_updateService.CurrentVersion.ToString(3)}).");
                }

                return true;
            }
            catch (Exception ex)
            {
                RunOnUiThread(() =>
                {
                    if (isManual && !IsBusyUpdating)
                    {
                        UpdateStatusText = "Failed to check for updates.";
                    }
                });
                if (showResultToast)
                {
                    _notificationService.ShowCustomToast("NovaSonics", "Failed to check for updates.");
                }
                App.LogCrash("CheckForUpdates", ex);
                return false;
            }
            finally
            {
                Interlocked.Exchange(ref _isCheckingUpdates, 0);
            }
        }

        private static string FormatLastChecked(DateTime localTime) =>
            string.Create(CultureInfo.CurrentCulture, $"Last checked at {localTime:t}");

        private static void RunOnUiThread(Action action)
        {
            var disp = Application.Current?.Dispatcher;
            if (disp != null && !disp.HasShutdownStarted && !disp.CheckAccess())
            {
                disp.Invoke(action);
            }
            else
            {
                action();
            }
        }

        [RelayCommand]
        public void DismissUpdateBanner()
        {
            if (!IsUpdateAvailable) return;
            IsUpdateBannerDismissed = true;
            string? versionToDismiss = string.IsNullOrWhiteSpace(AvailableVersion) ? null : AvailableVersion;
            if (versionToDismiss != null)
            {
                _lastNotifiedVersion = versionToDismiss;
                lock (_configService.SyncRoot)
                {
                    _configService.Config.DismissedUpdateVersion = versionToDismiss;
                }
                _configService.Save();
            }
        }

        [RelayCommand]
        public void OpenReleasePage()
        {
            if (!UpdateService.IsAllowedReleasePageUrl(ReleaseUrl)) return;
            try
            {
                Process.Start(new ProcessStartInfo(ReleaseUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                App.LogCrash("OpenReleasePage", ex);
            }
        }

        public void Dispose()
        {
            lock (_updateTimerLock)
            {
                if (_disposed) return;
                _disposed = true;
                try { _updateCheckTimer?.Dispose(); } catch { }
                _updateCheckTimer = null;
            }

            if (_powerMonitor != null)
            {
                _powerMonitor.Resumed -= OnSystemResumed;
            }
            GC.SuppressFinalize(this);
        }

        [RelayCommand]
        public async Task DownloadAndInstallUpdateAsync()
        {
            if (_latestUpdateInfo == null || !_latestUpdateInfo.IsUpdateAvailable || IsBusyUpdating)
                return;

            IsBusyUpdating = true;
            DownloadProgress = 0;
            UpdateStatusText = "Downloading update... 0%";

            try
            {
                var progress = new Progress<double>(pct =>
                {
                    DownloadProgress = pct;
                    UpdateStatusText = $"Downloading update... {pct:F0}%";
                });

                await _updateService.DownloadAndApplyUpdateAsync(_latestUpdateInfo, progress);
                UpdateStatusText = "Applying update & restarting...";
            }
            catch (Exception ex)
            {
                IsBusyUpdating = false;
                UpdateStatusText = "Update failed: " + ex.Message;
                App.LogCrash("DownloadAndInstallUpdate", ex);
            }
        }
    }
}

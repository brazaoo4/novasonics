using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NovaSonics.Models;
using NovaSonics.Services;

namespace NovaSonics.ViewModels
{
    public partial class HardwareViewModel : ObservableObject
    {
        private readonly IHeadsetService _headsetService;
        private readonly IConfigService _configService;
        private readonly INotificationService _notificationService;
        private readonly IUpdateService _updateService;
        private readonly IStartupService _startupService;
        private UpdateInfoModel? _latestUpdateInfo;
        private bool _isSyncingFromDevice;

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
        private bool _globalHotkeysEnabled;

        [ObservableProperty]
        private string _hotkeyStatusText = "Global hotkeys active (Ctrl+Alt+Up/Down/+/-/M)";

        [ObservableProperty]
        private bool _hasHotkeyConflict;

        [ObservableProperty]
        private string _updateStatusText = string.Empty;

        [ObservableProperty]
        private bool _isUpdateAvailable;

        [ObservableProperty]
        private bool _isBusyUpdating;

        [ObservableProperty]
        private double _downloadProgress;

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
            IStartupService? startupService = null)
        {
            _headsetService = headsetService;
            _configService = configService;
            _notificationService = notificationService;
            _updateService = updateService;
            _startupService = startupService ?? WindowsStartupService.Instance;

            _ = DelayedSilentUpdateCheckAsync();

            bool? configuredStartup;
            lock (_configService.SyncRoot)
            {
                var cfg = _configService.Config;
                _batteryAlertThreshold = cfg.BatteryAlertThreshold;
                _sidetoneLevel = cfg.SidetoneLevel;
                EnsureSleepTimerOptionExists(cfg.InactiveTimerMinutes);
                _inactiveTimerMinutes = cfg.InactiveTimerMinutes;
                _micMuteBrightness = cfg.MicMuteBrightness;
                _hardwareMicVolume = cfg.HardwareMicVolume;
                _volumeLimiterEnabled = cfg.VolumeLimiterEnabled;
                _startMinimizedToTray = cfg.StartMinimizedToTray;
                configuredStartup = cfg.LaunchAtStartup;
                _globalHotkeysEnabled = cfg.GlobalHotkeysEnabled;
                if (!_globalHotkeysEnabled)
                {
                    _hotkeyStatusText = "Global hotkeys disabled";
                }
            }
            _launchAtStartup = configuredStartup ?? _startupService.IsEnabled();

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

        public void SetHotkeyRegistrationStatus(bool enabled, IReadOnlyList<string> failedHotkeys)
        {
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
                HotkeyStatusText = "All 5 global hotkeys active (Ctrl+Alt+Up/Down/+/-/M)";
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
            lock (_configService.SyncRoot) { _configService.Config.BatteryAlertThreshold = value; }
            _configService.Save();
        }

        partial void OnSidetoneLevelChanged(int value)
        {
            lock (_configService.SyncRoot) { _configService.Config.SidetoneLevel = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetSidetoneAsync(value);
        }

        partial void OnInactiveTimerMinutesChanged(int value)
        {
            lock (_configService.SyncRoot) { _configService.Config.InactiveTimerMinutes = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetInactiveTimerAsync(value);
        }

        partial void OnMicMuteBrightnessChanged(int value)
        {
            lock (_configService.SyncRoot) { _configService.Config.MicMuteBrightness = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetMicMuteBrightnessAsync(value);
        }

        partial void OnHardwareMicVolumeChanged(int value)
        {
            lock (_configService.SyncRoot) { _configService.Config.HardwareMicVolume = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetMicVolumeLevelAsync(value);
        }

        partial void OnVolumeLimiterEnabledChanged(bool value)
        {
            lock (_configService.SyncRoot) { _configService.Config.VolumeLimiterEnabled = value; }
            _configService.Save();
            if (!_isSyncingFromDevice) _ = _headsetService.SetVolumeLimiterAsync(value);
        }

        partial void OnStartMinimizedToTrayChanged(bool value)
        {
            lock (_configService.SyncRoot) { _configService.Config.StartMinimizedToTray = value; }
            _configService.Save();
        }

        partial void OnLaunchAtStartupChanged(bool value)
        {
            lock (_configService.SyncRoot) { _configService.Config.LaunchAtStartup = value; }
            _configService.Save();
            _startupService.SetEnabled(value);
        }

        partial void OnGlobalHotkeysEnabledChanged(bool value)
        {
            lock (_configService.SyncRoot) { _configService.Config.GlobalHotkeysEnabled = value; }
            _configService.Save();
            _configService.NotifyGlobalHotkeysEnabledChanged(value);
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
            bool limiter, tray, hotkeys;
            bool? startup;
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
                startup = cfg.LaunchAtStartup;
                hotkeys = cfg.GlobalHotkeysEnabled;
            }

            EnsureSleepTimerOptionExists(inactive);
            BatteryAlertThreshold = batt;
            SidetoneLevel = sidetone;
            InactiveTimerMinutes = inactive;
            MicMuteBrightness = led;
            HardwareMicVolume = micVol;
            VolumeLimiterEnabled = limiter;
            StartMinimizedToTray = tray;
            if (startup.HasValue) LaunchAtStartup = startup.Value;
            GlobalHotkeysEnabled = hotkeys;

            BackupStatus = "Settings imported.";
            _notificationService.ShowCustomToast("NovaSonics", "Settings successfully imported!");
        }

        private async Task DelayedSilentUpdateCheckAsync()
        {
            try
            {
                await Task.Delay(8000);
                var info = await _updateService.CheckForUpdateAsync();
                if (info != null && info.IsUpdateAvailable)
                {
                    Application.Current?.Dispatcher?.BeginInvoke(() =>
                    {
                        if (IsBusyUpdating) return;
                        _latestUpdateInfo = info;
                        IsUpdateAvailable = true;
                        UpdateStatusText = $"Update available: v{info.LatestVersion}";
                    });
                    if (!IsBusyUpdating)
                    {
                        _notificationService.ShowCustomToast(
                            "NovaSonics Update Available",
                            $"Version v{info.LatestVersion} is ready to install in Settings.");
                    }
                }
            }
            catch { }
        }

        [RelayCommand]
        public async Task CheckForUpdatesAsync()
        {
            if (IsBusyUpdating) return;

            UpdateStatusText = "Checking for updates...";
            try
            {
                var info = await _updateService.CheckForUpdateAsync();
                if (info == null)
                {
                    UpdateStatusText = "Could not check for updates.";
                    return;
                }

                _latestUpdateInfo = info;
                IsUpdateAvailable = info.IsUpdateAvailable;
                UpdateStatusText = info.IsUpdateAvailable
                    ? $"Update available: v{info.LatestVersion}"
                    : "NovaSonics is up to date.";
            }
            catch (Exception ex)
            {
                UpdateStatusText = "Failed to check for updates.";
                App.LogCrash("CheckForUpdates", ex);
            }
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

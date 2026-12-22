using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.ViewModels;
using Xunit;

namespace NovaSonics.Tests;

public sealed class ViewModelTests
{
    private sealed class FakeConfigService : IConfigService
    {
        public Lock SyncRoot { get; } = new();
        public NovaSonicsConfig Config { get; } = new();
        public int SaveCount { get; private set; }
        public bool? LastNotifiedUseSameDevice { get; private set; }
        public bool? LastNotifiedHotkeysEnabled { get; private set; }

        public event EventHandler? ConfigImported;
        public event EventHandler<bool>? UseSameDeviceOnAllChannelsChanged;
        public event EventHandler<bool>? GlobalHotkeysEnabledChanged;

        public void NotifyUseSameDeviceChanged(bool value)
        {
            LastNotifiedUseSameDevice = value;
            UseSameDeviceOnAllChannelsChanged?.Invoke(this, value);
        }

        public void NotifyGlobalHotkeysEnabledChanged(bool value)
        {
            LastNotifiedHotkeysEnabled = value;
            GlobalHotkeysEnabledChanged?.Invoke(this, value);
        }

        public void RaiseConfigImported() => ConfigImported?.Invoke(this, EventArgs.Empty);
        public void Load() { }
        public void Save() => SaveCount++;
        public void SaveImmediate() => SaveCount++;
        public bool ExportConfig(string filePath) => true;
        public bool ImportConfig(string filePath) => true;
        public void Dispose() { }
    }

    private sealed class FakeHeadsetService : IHeadsetService
    {
        public HeadsetStatusModel Status { get; } = new();
        public float[]? LastEqBands { get; private set; }
        public int? LastMicVolumeLevel { get; private set; }
        public int CommitCalls { get; private set; }
        public int MicResetCalls { get; private set; }
        public bool CommitResult { get; set; } = true;

        public event EventHandler<HeadsetStatusModel>? StatusUpdated { add { } remove { } }
        public event EventHandler<float>? ChatMixChanged { add { } remove { } }
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public event EventHandler? SettingsSyncedFromDevice;

        public void RaiseSettingsSynced() => SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);

        public void Start() { }
        public void Stop() { }
        public void NotifyDeviceTopologyChanged() { }
        public Task SetSidetoneAsync(int level) => Task.CompletedTask;
        public Task SetInactiveTimerAsync(int minutes) => Task.CompletedTask;
        public Task SetMicMuteBrightnessAsync(int level) => Task.CompletedTask;
        public Task SetMicVolumeLevelAsync(int level)
        {
            LastMicVolumeLevel = level;
            return Task.CompletedTask;
        }
        public Task SetVolumeLimiterAsync(bool enabled) => Task.CompletedTask;

        public Task SetEqualizerBandsAsync(float[] bands)
        {
            LastEqBands = bands.ToArray();
            return Task.CompletedTask;
        }

        public Task<bool> CommitToFlashAsync()
        {
            CommitCalls++;
            return Task.FromResult(CommitResult);
        }

        public Task ResetMicrophoneDspAndGainAsync()
        {
            MicResetCalls++;
            return Task.CompletedTask;
        }

        public void Dispose() { }
    }

    private sealed class FakeNotificationService : INotificationService
    {
        public List<(string Title, string Message)> CustomToasts { get; } = new();
        public void AttachNotifyIcon(NotifyIcon? notifyIcon) { }
        public void ShowLowBatteryToast(int batteryPercent) { }
        public void ShowCustomToast(string title, string message) => CustomToasts.Add((title, message));
    }

    private sealed class FakeRoutingService : IAudioRoutingService
    {
        public int ClearAllCount { get; private set; }
        public int FlushCount { get; private set; }

        public void RouteAppToDevice(string processName, string? targetDeviceIdOrName) { }
        public void RouteAppsToDevice(IEnumerable<string> processNames, string? targetDeviceIdOrName) { }
        public void ResetAppToDefault(string processName) { }
        public void ClearAllPersistedEndpoints() => ClearAllCount++;
        public Task FlushAsync()
        {
            FlushCount++;
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }

    private sealed class FakeDeviceSwitchService : IDeviceSwitchService
    {
        public ObservableCollection<AudioDeviceModel> PlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> ActivePlaybackDevices { get; } = new();
        public ObservableCollection<AudioDeviceModel> CaptureDevices { get; } = new();
        public AudioDeviceModel? CurrentDefaultDevice { get; set; }
        public AudioDeviceModel? CurrentDefaultCaptureDevice { get; set; }
        public List<string> SwitchedDeviceIds { get; } = new();

        public event EventHandler<AudioDeviceModel>? DefaultDeviceChanged { add { } remove { } }
        public event EventHandler? DevicesRefreshed { add { } remove { } }

        public List<AudioDeviceModel> RefreshDevices() => PlaybackDevices.ToList();
        public bool SwitchToDevice(string deviceId)
        {
            SwitchedDeviceIds.Add(deviceId);
            return true;
        }
        public bool SwitchCaptureDevice(string deviceId) => true;
        public bool SwitchNextDevice() => true;
        public bool SwitchPreviousDevice() => true;
        public void HandleHeadsetPowerStateChanged(bool isOnline) { }
        public void EnforcePriorityDevice(bool isHeadsetOnline = false) { }
        public void TriggerTopologyCheck(bool forceEvaluatePriority = false) { }
        public int PurgeStalePropertyStoreKeys() => 2;
        public void Dispose() { }
    }

    private sealed class FakeStartupService : IStartupService
    {
        public bool Enabled { get; set; }
        public int SetCalls { get; private set; }

        public bool IsEnabled() => Enabled;
        public void SetEnabled(bool enabled)
        {
            Enabled = enabled;
            SetCalls++;
        }
    }

    private sealed class FakeAudioMixerService : IAudioMixerService
    {
        public ObservableCollection<AppSessionModel> ActiveSessions { get; } = new();
        public List<bool> SetActiveCalls { get; } = new();

        public float MasterVolume { get; set; }
        public float GameVolume { get; set; }
        public float MediaVolume { get; set; }
        public float ChatVolume { get; set; }
        public float MicVolume { get; set; }
        public bool MasterMuted { get; set; }
        public bool GameMuted { get; set; }
        public bool MediaMuted { get; set; }
        public bool ChatMuted { get; set; }
        public bool MicMuted { get; set; }
        public float ChatMixBalance { get; set; }
        public float MasterPeak => 0f;
        public float GamePeak => 0f;
        public float MediaPeak => 0f;
        public float ChatPeak => 0f;
        public float MicPeak => 0f;

        public event EventHandler<(float volume, bool isMuted)>? MasterVolumeExternalChanged { add { } remove { } }
        public event EventHandler? SessionsRefreshed { add { } remove { } }

        public void Initialize() { }
        public void RefreshSessions() { }
        public void SetAppChannel(AppSessionModel app, AppChannel channel) { }
        public void RebindEndpoint(string? targetDeviceId = null, bool force = false) { }
        public void SetActive(bool isActive) => SetActiveCalls.Add(isActive);
        public void Dispose() { }
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public Version CurrentVersion { get; } = new(1, 2, 3);
        public bool IsInstalledVersion => true;
        public string CurrentVersionDisplay => "v1.2.3 (Installed)";
        public Task<UpdateInfoModel?> CheckForUpdateAsync(CancellationToken cancellationToken = default) => Task.FromResult<UpdateInfoModel?>(null);
        public Task DownloadAndApplyUpdateAsync(UpdateInfoModel updateInfo, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task EqualizerViewModel_ApplyOfflineVsOnline_And_ResetFlat()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();

        var vm = new EqualizerViewModel(headset, cfg, notif);

        // Tweaking a band switches preset to Custom
        vm.Bands[0].GainDb = 3.5f;
        Assert.Equal("Custom", vm.SelectedPreset);
        Assert.NotNull(headset.LastEqBands);
        Assert.Equal(3.5f, headset.LastEqBands![0]);

        // Offline apply saves locally without committing flash
        headset.Status.IsHeadsetOnline = false;
        await vm.ApplyToHeadsetAsync();
        Assert.Equal(0, headset.CommitCalls);
        Assert.Contains("offline", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // Online apply commits to flash
        headset.Status.IsHeadsetOnline = true;
        await vm.ApplyToHeadsetAsync();
        Assert.Equal(1, headset.CommitCalls);
        Assert.Contains("Committed", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // ResetFlat zeroes bands, restores HardwareMicVolume to 7, and fires MicGainReset
        bool micResetFired = false;
        vm.MicGainReset += () => micResetFired = true;
        vm.ResetFlat();

        Assert.True(micResetFired);
        Assert.Equal(1, headset.MicResetCalls);
        Assert.Equal(7, cfg.Config.HardwareMicVolume);
        Assert.All(vm.Bands, b => Assert.Equal(0f, b.GainDb));
    }

    [Fact]
    public void DeviceManagerViewModel_ReloadDoesNotClobberPriority_And_UsesRoutingService()
    {
        using var cfg = new FakeConfigService();
        using var deviceSvc = new FakeDeviceSwitchService();
        var notif = new FakeNotificationService();
        using var routing = new FakeRoutingService();

        var devA = new AudioDeviceModel { Id = "a", Name = "Headset", IsOnline = true, IsDefault = true, PriorityOrder = 0 };
        var devB = new AudioDeviceModel { Id = "b", Name = "Speakers", IsOnline = true, IsDefault = false, PriorityOrder = 1 };
        deviceSvc.PlaybackDevices.Add(devA);
        deviceSvc.PlaybackDevices.Add(devB);
        deviceSvc.CurrentDefaultDevice = devA;

        cfg.Config.AutoSwitchEnabled = false;
        cfg.Config.UseSameDeviceOnAllChannels = false;
        cfg.Config.PriorityDevices = new List<string> { "Speakers", "Headset" };

        var vm = new DeviceManagerViewModel(deviceSvc, cfg, notif, routing);

        // Reloading config must not trigger SavePriorityList and overwrite imported PriorityDevices
        cfg.Config.AutoSwitchEnabled = true;
        vm.ReloadFromConfig();
        Assert.Equal(new[] { "Speakers", "Headset" }, cfg.Config.PriorityDevices);

        // Toggling UseSameDeviceOnAllChannels routes through IAudioRoutingService and notifies MixerViewModel
        vm.UseSameDeviceOnAllChannels = true;
        Assert.Equal(1, routing.ClearAllCount);
        Assert.Equal(true, cfg.LastNotifiedUseSameDevice);
    }

    [Fact]
    public async Task DeviceManagerViewModel_CleanVolumeMixer_FlushesRoutingAndPurgesStaleEntries()
    {
        using var cfg = new FakeConfigService();
        using var deviceSvc = new FakeDeviceSwitchService();
        var notif = new FakeNotificationService();
        using var routing = new FakeRoutingService();

        var vm = new DeviceManagerViewModel(deviceSvc, cfg, notif, routing);
        await vm.CleanVolumeMixerAsync();

        Assert.Equal(1, routing.ClearAllCount);
        Assert.Equal(1, routing.FlushCount);
        Assert.Single(notif.CustomToasts);
        Assert.Contains("2", notif.CustomToasts[0].Message);
    }

    [Fact]
    public async Task DeviceManagerViewModel_SetDefault_PromotesPriorityAndSwitchesDevice()
    {
        using var cfg = new FakeConfigService();
        using var deviceSvc = new FakeDeviceSwitchService();
        var notif = new FakeNotificationService();
        using var routing = new FakeRoutingService();

        var devA = new AudioDeviceModel { Id = "a", Name = "Headset", IsOnline = true, IsDefault = true, PriorityOrder = 0 };
        var devB = new AudioDeviceModel { Id = "b", Name = "Speakers", IsOnline = true, IsDefault = false, PriorityOrder = 1 };
        deviceSvc.PlaybackDevices.Add(devA);
        deviceSvc.PlaybackDevices.Add(devB);
        deviceSvc.CurrentDefaultDevice = devA;

        var vm = new DeviceManagerViewModel(deviceSvc, cfg, notif, routing);
        vm.SetDefault(devB);

        Assert.Equal("Speakers", vm.PriorityDevices[0].Name);
        Assert.Equal("Speakers", cfg.Config.PriorityDevices[0]);

        // SetDefault dispatches SwitchToDevice on a background task; wait briefly for completion
        for (int i = 0; i < 40 && deviceSvc.SwitchedDeviceIds.Count == 0; i++)
        {
            await Task.Delay(25);
        }
        Assert.Contains("b", deviceSvc.SwitchedDeviceIds);
    }

    [Fact]
    public void DeviceManagerViewModel_RemoveOfflineDevice_ForgetsAliasesAndGuardsOnlineOrUnplugged()
    {
        using var cfg = new FakeConfigService();
        using var deviceSvc = new FakeDeviceSwitchService();
        var notif = new FakeNotificationService();
        using var routing = new FakeRoutingService();

        var onlineDev = new AudioDeviceModel { Id = "a", Name = "Speakers (Realtek)", IsOnline = true, CanRemove = false, PriorityOrder = 0 };
        var unpluggedJack = new AudioDeviceModel { Id = "b", Name = "Headphones (Realtek)", IsOnline = false, CanRemove = false, PriorityOrder = 1 };
        var staleBt = new AudioDeviceModel
        {
            Id = "c",
            Name = "Speakers (JBL Flip 6 de Daniel)",
            IsOnline = false,
            CanRemove = true,
            PriorityOrder = 2,
            AliasNames = new[] { "Speakers (JBL Flip 6 de Daniel)", "Speakers (Bruno's JBL Flip 6)" }
        };

        deviceSvc.PlaybackDevices.Add(onlineDev);
        deviceSvc.PlaybackDevices.Add(unpluggedJack);
        deviceSvc.PlaybackDevices.Add(staleBt);

        cfg.Config.PriorityDevices = new List<string>
        {
            "Speakers (Realtek)",
            "Headphones (Realtek)",
            "Speakers (Bruno's JBL Flip 6)"
        };
        cfg.Config.ExcludedDevices = new List<string> { "Speakers (2- JBL Flip 6 de Daniel)" };

        var vm = new DeviceManagerViewModel(deviceSvc, cfg, notif, routing);

        // Must ignore online or non-removable unplugged devices
        vm.RemoveOfflineDevice(onlineDev);
        vm.RemoveOfflineDevice(unpluggedJack);
        Assert.Equal(3, vm.PriorityDevices.Count);

        // Must forget stale offline device and purge both its aliases and USB-numbered variants from config
        vm.RemoveOfflineDevice(staleBt);
        Assert.Equal(2, vm.PriorityDevices.Count);
        Assert.DoesNotContain(vm.PriorityDevices, d => d.Id == "c");
        Assert.Equal(new[] { "Speakers (Realtek)", "Headphones (Realtek)" }, cfg.Config.PriorityDevices);
        Assert.Empty(cfg.Config.ExcludedDevices);
    }

    [Fact]
    public void HardwareViewModel_DecouplesTrayFromStartup_And_ReportsHotkeyConflicts()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();
        var updater = new FakeUpdateService();
        var startup = new FakeStartupService { Enabled = false };

        cfg.Config.LaunchAtStartup = false;
        cfg.Config.StartMinimizedToTray = true;
        cfg.Config.GlobalHotkeysEnabled = true;

        var vm = new HardwareViewModel(headset, cfg, notif, updater, startup);

        // Toggling minimize-to-tray must not change LaunchAtStartup or touch startup registry service
        vm.StartMinimizedToTray = false;
        Assert.False(vm.LaunchAtStartup);
        Assert.False(cfg.Config.LaunchAtStartup);
        Assert.Equal(0, startup.SetCalls);

        // Toggling LaunchAtStartup independently updates startup service and config
        vm.LaunchAtStartup = true;
        Assert.True(startup.Enabled);
        Assert.Equal(1, startup.SetCalls);
        Assert.True(cfg.Config.LaunchAtStartup);
        Assert.False(vm.StartMinimizedToTray);

        // Toggling global hotkeys notifies MainWindow via IConfigService
        vm.GlobalHotkeysEnabled = false;
        Assert.Equal(false, cfg.LastNotifiedHotkeysEnabled);

        // Hotkey conflict tracking
        vm.SetHotkeyRegistrationStatus(true, new[] { "Ctrl+Alt+M" });
        Assert.True(vm.HasHotkeyConflict);
        Assert.Contains("Ctrl+Alt+M", vm.HotkeyStatusText);

        vm.SetHotkeyRegistrationStatus(true, Array.Empty<string>());
        Assert.False(vm.HasHotkeyConflict);

        // SyncHardwareMicVolumeFromReset clamps 0 -> 1
        vm.SyncHardwareMicVolumeFromReset(0);
        Assert.Equal(1, vm.HardwareMicVolume);
    }

    [Fact]
    public void HardwareViewModel_SettingsSyncedFromDevice_ClampsOfflineZeroAndHealsOnlineZero()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();
        var updater = new FakeUpdateService();
        var startup = new FakeStartupService();

        cfg.Config.HardwareMicVolume = 6;
        var vm = new HardwareViewModel(headset, cfg, notif, updater, startup);

        // Offline headset reporting 0 must clamp to 1 (matching Slider Minimum="1") without issuing HID writes
        headset.Status.IsHeadsetOnline = false;
        headset.Status.MicVolumeLevel = 0;
        headset.RaiseSettingsSynced();
        Assert.Equal(1, vm.HardwareMicVolume);
        Assert.Null(headset.LastMicVolumeLevel);

        // Online headset reporting 0 heals back to saved config value and writes it to HID
        cfg.Config.HardwareMicVolume = 6;
        headset.Status.IsHeadsetOnline = true;
        headset.Status.MicVolumeLevel = 0;
        headset.RaiseSettingsSynced();
        Assert.Equal(6, vm.HardwareMicVolume);
        Assert.Equal(6, headset.LastMicVolumeLevel);
    }

    [Fact]
    public void MainViewModel_DeduplicatesMixerActiveTransitionsAcrossTrayAndTabs()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        using var mixer = new FakeAudioMixerService();
        using var deviceSvc = new FakeDeviceSwitchService();
        var notif = new FakeNotificationService();
        using var routing = new FakeRoutingService();
        var updater = new FakeUpdateService();

        var vm = new MainViewModel(headset, mixer, deviceSvc, cfg, notif, routing, updater);

        // Hiding to tray transitions mixer inactive once; duplicate calls are no-ops
        vm.SetUiActive(false);
        vm.SetUiActive(false);
        Assert.Equal(new[] { false }, mixer.SetActiveCalls);

        // Restoring window fires IsVisibleChanged + StateChanged + ShowWindow + OnWindowShown:
        // must transition mixer active exactly ONCE
        vm.SetUiActive(true);
        vm.SetUiActive(true);
        vm.OnWindowShown();
        Assert.Equal(new[] { false, true }, mixer.SetActiveCalls);

        // Switching to Devices tab (index 1) deactivates mixer; switching back to Mixer (index 0) reactivates once
        vm.SelectedTabIndex = 1;
        Assert.Equal(new[] { false, true, false }, mixer.SetActiveCalls);

        // Hiding and restoring while on Devices tab keeps mixer inactive
        vm.SetUiActive(false);
        vm.SetUiActive(true);
        vm.OnWindowShown();
        Assert.Equal(new[] { false, true, false }, mixer.SetActiveCalls);

        vm.SelectedTabIndex = 0;
        Assert.Equal(new[] { false, true, false, true }, mixer.SetActiveCalls);
    }
}

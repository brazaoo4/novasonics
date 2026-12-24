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

[Collection("WPF")]
public sealed partial class ViewModelTests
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
        public event EventHandler? HotkeyBindingsChanged;
        public int HotkeyBindingsChangedCount { get; private set; }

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

        public void NotifyHotkeyBindingsChanged()
        {
            HotkeyBindingsChangedCount++;
            HotkeyBindingsChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RaiseConfigImported() => ConfigImported?.Invoke(this, EventArgs.Empty);
        public void Load() { }
        public void Save(bool mixerChange = false) => SaveCount++;
        public void SaveImmediate() => SaveCount++;
        public bool ExportConfig(string filePath) => true;
        public bool ImportConfig(string filePath) => true;
        public void Dispose() { }
    }

    private sealed class FakeHeadsetService : IHeadsetService
    {
        public HeadsetStatusModel Status { get; } = new();
        public float[]? LastEqBands { get; private set; }
        public EqualizerTarget LastEqTarget { get; private set; } = EqualizerTarget.Wireless24G;
        public List<(EqualizerTarget Target, float[] Bands)> EqWrites { get; } = new();
        public int? LastMicVolumeLevel { get; private set; }
        public int CommitCalls { get; private set; }
        public int MicResetCalls { get; private set; }
        public bool CommitResult { get; set; } = true;
        public bool EqWriteResult { get; set; } = true;
        public TaskCompletionSource<bool>? PendingCommit { get; set; }
        public List<(string Setting, int Value)> Writes { get; } = new();

        public event EventHandler<HeadsetStatusModel>? StatusUpdated;
        public event EventHandler<float>? ChatMixChanged;
        public void RaiseStatus() => StatusUpdated?.Invoke(this, Status);
        public void Wheel(float balance) => ChatMixChanged?.Invoke(this, balance);
        public event EventHandler<bool>? PowerStateChanged { add { } remove { } }
        public event EventHandler? SettingsSyncedFromDevice;

        public void RaiseSettingsSynced() => SettingsSyncedFromDevice?.Invoke(this, EventArgs.Empty);

        public Action? OnStart { get; set; }
        public void Start() => OnStart?.Invoke();
        public void Stop() { }
        public int TopologyChanges { get; private set; }
        public void NotifyDeviceTopologyChanged() => TopologyChanges++;
        private Task Record(string setting, int value)
        {
            Writes.Add((setting, value));
            return Task.CompletedTask;
        }

        public Task SetSidetoneAsync(int level) => Record("sidetone", level);
        public Task SetInactiveTimerAsync(int minutes) => Record("sleep", minutes);
        public Task SetMicMuteBrightnessAsync(int level) => Record("light", level);
        public Task SetMicVolumeLevelAsync(int level)
        {
            LastMicVolumeLevel = level;
            return Record("gain", level);
        }
        public Task SetVolumeLimiterAsync(bool enabled) => Record("limiter", enabled ? 1 : 0);

        public Task<bool> SetEqualizerBandsAsync(float[] bands, EqualizerTarget target = EqualizerTarget.Wireless24G)
        {
            LastEqBands = bands.ToArray();
            LastEqTarget = target;
            EqWrites.Add((target, bands.ToArray()));
            return Task.FromResult(EqWriteResult);
        }

        public Task<bool> CommitToFlashAsync()
        {
            CommitCalls++;
            return PendingCommit?.Task ?? Task.FromResult(CommitResult);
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
        private ToastAction _lastAction = ToastAction.ShowWindow;
        public List<(string Title, string Message)> CustomToasts { get; } = new();
        public List<int> BatteryAlerts { get; } = new();
        public List<string> UpdateToasts { get; } = new();
        public void AttachNotifyIcon(NotifyIcon? notifyIcon) { }
        public void ShowLowBatteryToast(int batteryPercent)
        {
            _lastAction = ToastAction.ShowWindow;
            BatteryAlerts.Add(batteryPercent);
        }
        public void ShowCustomToast(string title, string message)
        {
            _lastAction = ToastAction.ShowWindow;
            CustomToasts.Add((title, message));
        }
        public void ShowUpdateAvailableToast(string version)
        {
            _lastAction = ToastAction.OpenUpdates;
            UpdateToasts.Add(version);
        }
        public ToastAction ConsumeLastToastAction()
        {
            var action = _lastAction;
            _lastAction = ToastAction.ShowWindow;
            return action;
        }
    }

    private sealed class FakeRoutingService : IAudioRoutingService
    {
        public int ClearAllCount { get; private set; }
        public int ResetVersion => ClearAllCount;
        public int FlushCount { get; private set; }

        public List<(string Process, string? Device)> Routes { get; } = new();
        public Action? BeforeRoute { get; set; }
        public void RouteAppToDevice(string processName, string? targetDeviceIdOrName)
        {
            BeforeRoute?.Invoke();
            Routes.Add((processName, targetDeviceIdOrName));
        }
        public void RouteAppsToDevice(IEnumerable<string> processNames, string? targetDeviceIdOrName)
        {
            foreach (var name in processNames) RouteAppToDevice(name, targetDeviceIdOrName);
        }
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
        public TaskCompletionSource<string> Capture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Next { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Previous { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Purged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Refreshed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SwitchResult { get; set; } = true;
        public bool CaptureSwitchResult { get; set; } = true;
        public NovaSonicsConfig? CapturePreferences { get; set; }
        public int Purges { get; private set; }
        public Action<string>? OnSwitch { get; set; }

        public event EventHandler<AudioDeviceModel>? DefaultDeviceChanged;
        public event EventHandler? DevicesRefreshed;

        public void PublishDefault(AudioDeviceModel target)
        {
            foreach (var d in PlaybackDevices) d.IsDefault = d.Equals(target);
            CoreAudioHelper.UpdateNextDeviceBadge(PlaybackDevices.Where(d => d.IsOnline && !d.IsExcluded)
                .OrderBy(d => d.PriorityOrder).ToList());
            CurrentDefaultDevice = target;
            DefaultDeviceChanged?.Invoke(this, target);
        }

        public void PublishDevices() => DevicesRefreshed?.Invoke(this, EventArgs.Empty);

        public List<AudioDeviceModel> RefreshDevices()
        {
            Refreshed.TrySetResult(true);
            return PlaybackDevices.ToList();
        }
        public bool SwitchToDevice(string deviceId)
        {
            SwitchedDeviceIds.Add(deviceId);
            if (SwitchResult) OnSwitch?.Invoke(deviceId);
            return SwitchResult;
        }
        public bool SwitchCaptureDevice(string deviceId)
        {
            if (CaptureSwitchResult && CapturePreferences != null)
                DeviceSwitchService.RememberCaptureDevice(CapturePreferences, deviceId, CaptureDevices.Single(d => d.Id == deviceId).Name);
            Capture.TrySetResult(deviceId);
            return CaptureSwitchResult;
        }
        public bool SwitchNextDevice() => Next.TrySetResult(true);
        public bool SwitchPreviousDevice() => Previous.TrySetResult(true);
        public void HandleHeadsetPowerStateChanged(bool isOnline) { }
        public void EnforcePriorityDevice(bool isHeadsetOnline = false) { }
        public int TopologyChecks { get; private set; }
        public void TriggerTopologyCheck(bool forceEvaluatePriority = false) => TopologyChecks++;
        public int PurgeStalePropertyStoreKeys() { Purges++; Purged.TrySetResult(true); return 2; }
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
        public float MasterPeak { get; set; }
        public float GamePeak { get; set; }
        public float MediaPeak { get; set; }
        public float ChatPeak { get; set; }
        public float MicPeak { get; set; }

        public event EventHandler<(float volume, bool isMuted)>? MasterVolumeExternalChanged;
        public event EventHandler? SessionsRefreshed;
        public void External(float volume, bool muted) => MasterVolumeExternalChanged?.Invoke(this, (volume, muted));

        public void Initialize() { }
        public void RefreshSessions() => SessionsRefreshed?.Invoke(this, EventArgs.Empty);
        public void SetAppChannel(AppSessionModel app, AppChannel channel) => app.Channel = channel;
        public void RestoreMasterVolume(string deviceId, float volume) => MasterVolume = volume;
        public void SetActive(bool isActive) => SetActiveCalls.Add(isActive);
        public void Dispose() { }
    }

    private sealed class FakeUpdateService : IUpdateService
    {
        public Version CurrentVersion { get; } = new(1, 2, 3);
        public bool IsInstalledVersion => true;
        public string CurrentVersionDisplay => "v1.2.3 (Installed)";
        public UpdateInfoModel? Release { get; set; }
        public TaskCompletionSource<bool> Download { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CheckCalls { get; private set; }
        public int Requests { get; private set; }
        public Task<UpdateInfoModel?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
        {
            CheckCalls++;
            return Task.FromResult(Release);
        }
        public Task DownloadAndApplyUpdateAsync(UpdateInfoModel updateInfo, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        {
            Requests++;
            progress?.Report(42);
            return Download.Task;
        }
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
    public async Task TrayStartup_DiscoversWindowsOutputsBeforeWaitingForHid()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        using var mixer = new FakeAudioMixerService();
        using var devices = Outputs();
        using var routing = new FakeRoutingService();
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        headset.OnStart = () => started.TrySetResult(devices.Refreshed.Task.IsCompleted);
        var vm = new MainViewModel(headset, mixer, devices, cfg, new FakeNotificationService(), routing, new FakeUpdateService());
        using var hardware = vm.HardwareVM;
        vm.SetUiActive(false);
        vm.StartServices();
        Assert.True(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(headset.Writes);
        Assert.Empty(headset.EqWrites);
        Assert.Equal(0, headset.CommitCalls);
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

    [Fact]
    public void EqualizerViewModel_PersistsSelectedProfile_CustomPresetCrud_AutoEqAndGen2Targets()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();

        // Pre-select Media profile before construction -> must restore WITHOUT writing HID at startup
        cfg.Config.SelectedEqualizerProfile = "Media";
        var vm = new EqualizerViewModel(headset, cfg, notif);
        Assert.Equal("Media", vm.SelectedProfile);
        Assert.Empty(headset.EqWrites);

        // Switching profile persists SelectedEqualizerProfile
        vm.SelectProfile("Voice");
        Assert.Equal("Voice", cfg.Config.SelectedEqualizerProfile);
        Assert.Single(headset.EqWrites);
        Assert.Equal(EqualizerTarget.Wireless24G, headset.LastEqTarget);

        // Save named custom preset & guard built-in/blank names
        Assert.False(vm.SaveCustomPreset("Flat", out string builtInErr));
        Assert.NotEmpty(builtInErr);
        Assert.False(vm.SaveCustomPreset("   ", out _));

        vm.Bands[0].GainDb = 4.5f;
        vm.Bands[5].GainDb = -2.0f;
        Assert.True(vm.SaveCustomPreset("Competitive Footsteps", out string saveErr));
        Assert.Equal(string.Empty, saveErr);
        Assert.Contains("Competitive Footsteps", vm.AvailablePresets);
        Assert.Equal("Competitive Footsteps", vm.SelectedPreset);
        Assert.True(vm.CanDeleteSelectedPreset);
        Assert.True(cfg.Config.CustomEqualizerPresets.ContainsKey("Competitive Footsteps"));

        // Built-in preset cannot be deleted
        vm.SelectedPreset = "Flat";
        Assert.False(vm.CanDeleteSelectedPreset);
        Assert.False(vm.DeleteSelectedPresetCommand.CanExecute(null));

        // Recall custom preset restores saved bands and enables Delete
        vm.SelectedPreset = "Competitive Footsteps";
        Assert.Equal(4.5f, vm.Bands[0].GainDb);
        Assert.Equal(-2.0f, vm.Bands[5].GainDb);
        Assert.True(vm.CanDeleteSelectedPreset);

        vm.DeleteSelectedPresetCommand.Execute(null);
        Assert.DoesNotContain("Competitive Footsteps", vm.AvailablePresets);
        Assert.False(cfg.Config.CustomEqualizerPresets.ContainsKey("Competitive Footsteps"));
        Assert.Equal("Custom", vm.SelectedPreset);

        // AutoEQ import captures Undo and applies parsed curve
        string autoEqPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NovaSonics_AutoEq_" + System.IO.Path.GetRandomFileName() + ".txt");
        try
        {
            System.IO.File.WriteAllText(autoEqPath, "GraphicEQ: 31 3.0; 1000 -2.5; 16000 1.5");
            Assert.True(vm.ImportAutoEqFromFile(autoEqPath));
            Assert.Equal(3.0f, vm.Bands[0].GainDb);
            Assert.Equal(-2.5f, vm.Bands[5].GainDb);
            Assert.Equal(1.5f, vm.Bands[9].GainDb);
            Assert.True(vm.CanUndo);

            vm.UndoCommand.Execute(null);
            Assert.Equal(4.5f, vm.Bands[0].GainDb);

            System.IO.File.WriteAllText(autoEqPath, "garbage");
            Assert.False(vm.ImportAutoEqFromFile(autoEqPath));
            Assert.Contains("Unsupported", vm.StatusMessage);
            Assert.Equal(4.5f, vm.Bands[0].GainDb);
        }
        finally
        {
            try { System.IO.File.Delete(autoEqPath); } catch { }
        }

        // Gen 2 BT & Mic targets are gated on IsGen2PeqSupported
        vm.SelectTarget("Bluetooth");
        Assert.Equal(EqualizerTarget.Wireless24G, vm.SelectedTarget);

        headset.Status.IsGen2PeqSupported = true;
        vm.SelectTarget("Bluetooth");
        Assert.Equal(EqualizerTarget.Bluetooth, vm.SelectedTarget);
        vm.Bands[1].GainDb = 5.0f;
        Assert.Equal(EqualizerTarget.Bluetooth, headset.LastEqTarget);
        Assert.Equal(5.0f, cfg.Config.TargetEqualizerBands["Bluetooth"][1]);

        vm.SelectTarget("Mic");
        Assert.Equal(EqualizerTarget.Microphone, vm.SelectedTarget);
        vm.Bands[4].GainDb = 2.5f;
        Assert.Equal(EqualizerTarget.Microphone, headset.LastEqTarget);
        Assert.Equal(2.5f, cfg.Config.TargetEqualizerBands["Mic"][4]);

        // Losing Gen 2 support cleanly falls back to 2.4 GHz
        headset.Status.IsGen2PeqSupported = false;
        Assert.Equal(EqualizerTarget.Wireless24G, vm.SelectedTarget);
    }

    [Fact]
    public void HardwareViewModel_CustomHotkeys_ValidateDuplicatesClearResetAndPerActionConflicts()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();
        var updater = new FakeUpdateService();
        var startup = new FakeStartupService();

        var vm = new HardwareViewModel(headset, cfg, notif, updater, startup);

        Assert.Equal(6, vm.HotkeyItems.Count);
        var micItem = vm.HotkeyItems.Single(h => h.ActionKey == HotkeyActions.ToggleMicMute);
        var masterItem = vm.HotkeyItems.Single(h => h.ActionKey == HotkeyActions.ToggleMasterMute);
        Assert.Equal("Ctrl+Alt+Shift+M", micItem.DisplayBinding);

        // Must require at least one modifier
        Assert.False(vm.TryAssignHotkey(micItem, 0, 0x4B));
        Assert.NotEmpty(vm.HotkeyEditError);

        // Must prevent duplicate assignment inside NovaSonics
        Assert.False(vm.TryAssignHotkey(micItem, masterItem.Binding.Modifiers, masterItem.Binding.VirtualKey));
        Assert.Contains("already assigned", vm.HotkeyEditError);

        // Valid unique chord persists & notifies MainWindow
        Assert.True(vm.TryAssignHotkey(micItem, HotkeyBinding.ModControl | HotkeyBinding.ModShift, 0x4B)); // Ctrl+Shift+K
        Assert.Equal("Ctrl+Shift+K", micItem.DisplayBinding);
        Assert.Equal("Ctrl+Shift+K", cfg.Config.HotkeyBindings![HotkeyActions.ToggleMicMute].ToDisplayString());
        Assert.Equal(1, cfg.HotkeyBindingsChangedCount);

        // Clear single action
        vm.ClearHotkeyCommand.Execute(micItem);
        Assert.True(micItem.Binding.IsEmpty);
        Assert.Equal("Not set", micItem.DisplayBinding);
        Assert.Equal(2, cfg.HotkeyBindingsChangedCount);

        // Per-action OS registration conflict reporting
        vm.SetHotkeyRegistrationStatus(true, new[] { "Ctrl+Alt+M" }, new Dictionary<string, string>
        {
            [HotkeyActions.ToggleMasterMute] = "Ctrl+Alt+M is in use by another app"
        });
        Assert.True(masterItem.HasConflict);
        Assert.False(micItem.HasConflict);

        // Reset defaults restores all 6 defaults and clears conflicts
        vm.ResetDefaultHotkeysCommand.Execute(null);
        Assert.Equal("Ctrl+Alt+Shift+M", micItem.DisplayBinding);
        Assert.False(masterItem.HasConflict);
        Assert.Equal(3, cfg.HotkeyBindingsChangedCount);

        // RememberVolumePerDevice & ShowHotkeyNotifications toggles persist
        vm.RememberVolumePerDevice = false;
        vm.ShowHotkeyNotifications = false;
        Assert.False(cfg.Config.RememberVolumePerDevice);
        Assert.False(cfg.Config.ShowHotkeyNotifications);
    }

    [Fact]
    public async Task HardwareViewModel_PeriodicUpdates_DeduplicatesToastsPersistsDismissalAndSupportsTrayChecks()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var notif = new FakeNotificationService();
        var updater = new FakeUpdateService
        {
            Release = new UpdateInfoModel
            {
                IsUpdateAvailable = true,
                LatestVersion = "2.3.0",
                ReleaseUrl = "https://github.com/brazaoo4/novasonics/releases/tag/v2.3.0",
                ReleaseNotes = "Added periodic update checks and tray badge."
            }
        };
        var startup = new FakeStartupService();
        var now = new DateTime(2026, 12, 23, 14, 30, 0, DateTimeKind.Utc);

        using var vm = new HardwareViewModel(headset, cfg, notif, updater, startup, utcNow: () => now);

        Assert.Equal(TimeSpan.FromHours(8), HardwareViewModel.PeriodicCheckInterval);
        Assert.False(vm.ShowUpdateBanner);

        // First scheduled background check finds v2.3.0, shows banner, and toasts once
        Assert.True(await vm.RunScheduledUpdateCheckAsync());
        Assert.True(vm.IsUpdateAvailable);
        Assert.Equal("2.3.0", vm.AvailableVersion);
        Assert.True(vm.ShowUpdateBanner);
        Assert.True(vm.HasReleaseNotes);
        Assert.True(vm.CanOpenReleasePage);
        Assert.StartsWith("Last checked at ", vm.LastCheckedText);
        Assert.Equal(["2.3.0"], notif.UpdateToasts);

        // Repeat scheduled check for the same version must NOT spam another toast
        Assert.True(await vm.RunScheduledUpdateCheckAsync());
        Assert.Equal(["2.3.0"], notif.UpdateToasts);

        // Dismissing the banner hides it and persists DismissedUpdateVersion, while keeping IsUpdateAvailable true
        vm.DismissUpdateBannerCommand.Execute(null);
        Assert.True(vm.IsUpdateAvailable);
        Assert.False(vm.ShowUpdateBanner);
        Assert.Equal("2.3.0", cfg.Config.DismissedUpdateVersion);

        // Simulating app restart: fresh ViewModel respects DismissedUpdateVersion (no banner, no toast)
        using var vmRestarted = new HardwareViewModel(headset, cfg, notif, updater, startup, utcNow: () => now.AddHours(12));
        Assert.True(await vmRestarted.RunScheduledUpdateCheckAsync());
        Assert.True(vmRestarted.IsUpdateAvailable);
        Assert.False(vmRestarted.ShowUpdateBanner);
        Assert.Equal(["2.3.0"], notif.UpdateToasts);

        // A newer release (2.3.1) overrides dismissal, re-shows banner, and emits a fresh toast
        updater.Release = new UpdateInfoModel
        {
            IsUpdateAvailable = true,
            LatestVersion = "2.3.1",
            ReleaseUrl = "https://github.com/brazaoo4/novasonics/releases/tag/v2.3.1"
        };
        Assert.True(await vmRestarted.RunScheduledUpdateCheckAsync());
        Assert.True(vmRestarted.ShowUpdateBanner);
        Assert.Equal("2.3.1", vmRestarted.AvailableVersion);
        Assert.Equal(["2.3.0", "2.3.1"], notif.UpdateToasts);

        // Manual check re-shows banner even if the version was previously dismissed
        vmRestarted.DismissUpdateBannerCommand.Execute(null);
        Assert.False(vmRestarted.ShowUpdateBanner);
        await vmRestarted.CheckForUpdatesAsync();
        Assert.True(vmRestarted.ShowUpdateBanner);
        Assert.Null(cfg.Config.DismissedUpdateVersion);

        // Tray manual check reports up-to-date and offline errors cleanly via toast
        updater.Release = new UpdateInfoModel { IsUpdateAvailable = false, LatestVersion = "1.2.3" };
        await vmRestarted.CheckForUpdatesFromTrayAsync();
        Assert.False(vmRestarted.IsUpdateAvailable);
        Assert.Contains(notif.CustomToasts, t => t.Message.Contains("up to date", StringComparison.OrdinalIgnoreCase));

        updater.Release = null;
        await vmRestarted.CheckForUpdatesFromTrayAsync();
        Assert.Contains(notif.CustomToasts, t => t.Message.Contains("Could not check", StringComparison.OrdinalIgnoreCase));
        Assert.True(updater.CheckCalls >= 6);
    }
}

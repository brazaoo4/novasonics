using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NovaSonics.Converters;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.ViewModels;
using Xunit;

namespace NovaSonics.Tests;

[CollectionDefinition("WPF", DisableParallelization = true)]
public sealed class WpfCollection;

public sealed partial class ViewModelTests
{
    private static FakeDeviceSwitchService Outputs()
    {
        var devices = new FakeDeviceSwitchService();
        foreach (var name in new[] { "Arctis Nova 7", "Speakers", "L29w-30" })
        {
            var d = new AudioDeviceModel
            {
                Id = name, Name = name, IsDefault = devices.PlaybackDevices.Count == 0,
                PriorityOrder = devices.PlaybackDevices.Count
            };
            devices.PlaybackDevices.Add(d);
            devices.ActivePlaybackDevices.Add(d);
        }
        devices.CurrentDefaultDevice = devices.PlaybackDevices[0];
        devices.CaptureDevices.Add(new AudioDeviceModel { Id = "capture1", Name = "Nova 7 Mic", IsDefault = true });
        devices.CaptureDevices.Add(new AudioDeviceModel { Id = "capture2", Name = "Mic array" });
        return devices;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MasterCommit_SwitchesOnceAndReconcilesWithoutPromoting(bool success)
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routes = new FakeRoutingService();
        var order = devices.PlaybackDevices.Select(d => d.Name).ToList();
        config.Config.PriorityDevices = order.ToList();
        var vm = new MixerViewModel(audio, devices, config, routes);
        var choice = devices.PlaybackDevices[1];
        var online = devices.ActivePlaybackDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        devices.SwitchResult = success;
        devices.OnSwitch = id =>
        {
            lock (config.SyncRoot)
                DeviceSwitchService.ApplyPlaybackSwitch(config.Config, id, online);
            devices.PublishDefault(choice);
        };
        await vm.SwitchMasterDeviceAsync(null);
        await vm.SwitchMasterDeviceAsync(vm.SelectedMasterDevice);
        vm.RebindSelectedDevices();
        Assert.Empty(devices.SwitchedDeviceIds);
        await vm.SwitchMasterDeviceAsync(choice);
        vm.RebindSelectedDevices();
        await vm.SwitchMasterDeviceAsync(vm.SelectedMasterDevice);
        Assert.Equal([choice.Id], devices.SwitchedDeviceIds);
        Assert.Same(success ? choice : devices.PlaybackDevices[0], vm.SelectedMasterDevice);
        Assert.Equal(vm.SelectedMasterDevice!.Id, config.Config.MasterDeviceId);
        Assert.Same(vm.SelectedMasterDevice, vm.SelectedMediaDevice);
        Assert.Equal(order, config.Config.PriorityDevices);
        Assert.Equal(success, string.IsNullOrEmpty(vm.SwitchError));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("unavailable")]
    public async Task MasterCommit_SplitMigratesMissingAndPreviousButPreservesIndependentRoute(string? game)
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routes = new FakeRoutingService();
        var cfg = config.Config;
        cfg.UseSameDeviceOnAllChannels = false;
        cfg.MediaDeviceId = "L29w-30";
        cfg.AppChannelAssignments["music"] = "media";
        cfg.AppChannelAssignments["system"] = "master";
        var vm = new MixerViewModel(audio, devices, config, routes);
        cfg.GameDeviceId = game;
        var online = devices.ActivePlaybackDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choice = devices.PlaybackDevices[1];
        devices.OnSwitch = id =>
        {
            lock (config.SyncRoot)
                DeviceSwitchService.ApplyPlaybackSwitch(cfg, id, online);
            devices.PublishDefault(choice);
        };
        routes.Routes.Clear();
        await vm.SwitchMasterDeviceAsync(choice);
        Assert.False(cfg.UseSameDeviceOnAllChannels);
        Assert.Equal("Speakers", cfg.MasterDeviceId);
        Assert.Equal("Speakers", cfg.ChatDeviceId);
        Assert.Equal("Speakers", cfg.GameDeviceId);
        Assert.Equal("L29w-30", cfg.MediaDeviceId);
        Assert.Contains(("music", "L29w-30"), routes.Routes);
        Assert.Contains(("system", "Speakers"), routes.Routes);
        Assert.Equal(0, routes.ClearAllCount);
    }

    [Fact]
    public async Task ExplicitRoute_SplitsAndRejoins_ManualUnlinkAndCaptureAreIndependent()
    {
        using var cfg = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routing = new FakeRoutingService();
        var vm = new MixerViewModel(audio, devices, cfg, routing);
        var manager = new DeviceManagerViewModel(devices, cfg, routingService: routing);
        cfg.Config.AppChannelAssignments["paused"] = "media";
        vm.SelectedMediaDevice = devices.PlaybackDevices[1];
        Assert.False(cfg.Config.UseSameDeviceOnAllChannels);
        Assert.False(cfg.LastNotifiedUseSameDevice);
        Assert.Contains(("paused", "Speakers"), routing.Routes);
        vm.SelectedChatDevice = devices.PlaybackDevices[2];
        vm.SelectedMediaDevice = vm.SelectedMasterDevice;
        Assert.False(cfg.Config.UseSameDeviceOnAllChannels);
        var clears = routing.ClearAllCount;
        vm.SelectedChatDevice = vm.SelectedMasterDevice;
        Assert.True(cfg.LastNotifiedUseSameDevice);
        Assert.Equal(clears + 1, routing.ClearAllCount);
        manager.UseSameDeviceOnAllChannels = false;
        vm.ReloadFromConfig();
        vm.RebindSelectedDevices();
        Assert.False(cfg.Config.UseSameDeviceOnAllChannels);
        cfg.Config.MicDeviceId = devices.CaptureDevices[1].Id;
        vm.RebindSelectedDevices();
        Assert.Equal("capture1", vm.SelectedMicDevice!.Id);
        vm.SelectedMicDevice = devices.CaptureDevices[1];
        Assert.Equal("capture2", await devices.Capture.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("capture2", cfg.Config.MicDeviceId);
        Assert.False(cfg.Config.UseSameDeviceOnAllChannels);
        Assert.Empty(devices.SwitchedDeviceIds);
    }

    [Fact]
    public void LinkedMixer_ClearsPinsOncePerLiveMasterAndIgnoresUnchangedRefreshes()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var routing = new FakeRoutingService();
        using var audio = new FakeAudioMixerService();
        var vm = new MixerViewModel(audio, devices, config, routing);
        Assert.True(config.Config.UseSameDeviceOnAllChannels);
        Assert.Equal(1, routing.ClearAllCount);
        vm.RebindSelectedDevices();
        vm.ReloadFromConfig();
        Assert.Equal(1, routing.ClearAllCount);
        devices.PublishDefault(devices.PlaybackDevices[1]);
        vm.RebindSelectedDevices();
        Assert.Same(devices.PlaybackDevices[1], vm.SelectedGameDevice);
        Assert.Equal(2, routing.ClearAllCount);
        vm.RebindSelectedDevices();
        Assert.Equal(2, routing.ClearAllCount);
        Assert.Empty(devices.SwitchedDeviceIds);
    }

    [Fact]
    public async Task AssigningAnAppWhileLinkedClearsOnlyItsPinAndIgnoresOldSplitIds()
    {
        using var config = new FakeConfigService();
        var calls = new List<(string Name, string? Device)>();
        int resets = 0;
        using var routing = new AudioRoutingService((name, id) => calls.Add((name, id)), () => resets++);
        using var audio = new WasapiSessionMixer(config, routing); // No live endpoint binding.
        var app = new AppSessionModel { ProcessName = "chat.client" };
        config.Config.ChatDeviceId = "{0.0.0.test}";
        config.Config.UseSameDeviceOnAllChannels = false;
        audio.SetAppChannel(app, AppChannel.Chat);
        config.Config.UseSameDeviceOnAllChannels = true;
        audio.SetAppChannel(app, AppChannel.Chat);
        await routing.FlushAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal([("chat.client", "{0.0.0.test}"), ("chat.client", (string?)null)], calls);
        Assert.Equal(0, resets);
        Assert.Equal("chat", config.Config.AppChannelAssignments[app.ProcessName]);
    }

    [Fact]
    public void LinkedMixer_DoesNotClearForAnUnconfirmedPickerFallback()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var routing = new FakeRoutingService();
        using var audio = new FakeAudioMixerService();
        devices.PlaybackDevices[0].IsDefault = false;
        devices.CurrentDefaultDevice = null;
        var vm = new MixerViewModel(audio, devices, config, routing);
        Assert.Equal(0, routing.ClearAllCount);
        devices.PublishDefault(devices.PlaybackDevices[0]);
        vm.RebindSelectedDevices();
        Assert.Equal(1, routing.ClearAllCount);
    }

    [Fact]
    public void ConfirmedFallback_MigratesOfflineAndPreviousRoutesWithoutRelinking()
    {
        var cfg = new NovaSonicsConfig
        {
            UseSameDeviceOnAllChannels = false,
            MasterDeviceId = "headset", GameDeviceId = "headset",
            MediaDeviceId = "monitor", MediaDeviceName = "Display audio"
        };
        var online = new HashSet<string> { "speakers" };
        DeviceSwitchService.ApplyPlaybackSwitch(cfg, "speakers", online, "Desktop");
        Assert.Equal("speakers", cfg.MasterDeviceId);
        Assert.Equal("speakers", cfg.GameDeviceId);
        Assert.Equal("speakers", cfg.ChatDeviceId);
        Assert.Equal("speakers", cfg.MediaDeviceId);
        Assert.Equal("Desktop", cfg.MediaDeviceName);
        Assert.False(cfg.UseSameDeviceOnAllChannels);
    }

    [Fact]
    public void ImportedRoutes_UseLiveMasterAndOnlyClearWhenRejoining()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var routing = new FakeRoutingService();
        using var audio = new WasapiSessionMixer(config, routing); // Uninitialized: no endpoint access.
        var app = new AppSessionModel { ProcessName = "game", Channel = AppChannel.Game };
        audio.ActiveSessions.Add(app);
        var vm = new MixerViewModel(audio, devices, config, routing);
        var cfg = config.Config;
        var clears = routing.ClearAllCount;
        cfg.MasterDeviceId = "Speakers";
        cfg.UseSameDeviceOnAllChannels = false;
        cfg.MediaDeviceId = "L29w-30";
        cfg.AppChannelAssignments["game"] = "media";
        routing.Routes.Clear();
        vm.ReloadFromConfig();
        Assert.False(cfg.UseSameDeviceOnAllChannels);
        Assert.Equal("Arctis Nova 7", cfg.MasterDeviceId);
        Assert.Equal(("game", "L29w-30"), Assert.Single(routing.Routes));
        vm.MoveAppToChannel(app, AppChannel.Master);
        Assert.Equal(("game", "Arctis Nova 7"), routing.Routes.Last());
        cfg.MediaDeviceId = cfg.MasterDeviceId;
        vm.ReloadFromConfig();
        Assert.False(cfg.UseSameDeviceOnAllChannels);
        Assert.Equal(clears, routing.ClearAllCount);
        cfg.UseSameDeviceOnAllChannels = true;
        cfg.ChatDeviceId = "Speakers";
        vm.ReloadFromConfig();
        Assert.Equal(cfg.MasterDeviceId, cfg.ChatDeviceId);
        Assert.Equal(clears + 1, routing.ClearAllCount);
        vm.ReloadFromConfig();
        vm.RebindSelectedDevices();
        Assert.Equal(clears + 1, routing.ClearAllCount);
        Assert.Empty(devices.SwitchedDeviceIds);
    }

    [Fact]
    public void MasterAssignment_UsesRealSessionMixerAndSurvivesJsonRestart()
    {
        using var directory = new TempConfig();
        using var config = new ConfigService(directory.Path);
        using var routing = new FakeRoutingService();
        using var devices = Outputs();
        config.Config.UseSameDeviceOnAllChannels = false;
        // No Initialize(): the actual assignment path without endpoint access.
        using var audio = new WasapiSessionMixer(config, routing);
        var app = new AppSessionModel { ProcessName = "player", Channel = AppChannel.Game };
        audio.ActiveSessions.Add(app);
        var vm = new MixerViewModel(audio, devices, config, routing);
        vm.MoveAppToChannel(app, AppChannel.Master);
        Assert.Equal("master", config.Config.AppChannelAssignments["player"]);
        Assert.Equal(("player", config.Config.MasterDeviceId), routing.Routes.Last());
        vm.MoveAppToChannel(app, AppChannel.Mic);
        Assert.Equal(AppChannel.Master, app.Channel);
        var file = System.IO.Path.Combine(directory.Path, "export.json");
        config.SaveImmediate();
        Assert.True(config.ExportConfig(file));
        vm.MoveAppToChannel(app, AppChannel.Chat);
        Assert.Equal("chat", config.Config.AppChannelAssignments["player"]);
        audio.ActiveSessions.Clear();
        vm.MoveAppToChannel(app, AppChannel.Media);
        Assert.Equal(AppChannel.Chat, app.Channel);
        Assert.True(config.ImportConfig(file));
        config.SaveImmediate();
        using var restart = new ConfigService(directory.Path);
        Assert.False(restart.Config.UseSameDeviceOnAllChannels);
        Assert.Equal("master", restart.Config.AppChannelAssignments["player"]);
    }

    private sealed class TempConfig : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("NovaSonics-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    [Fact]
    public void SessionLevels_ChannelAndMasterMutePreserveTheUnderlyingFaders()
    {
        using var config = new FakeConfigService();
        using var mixer = new WasapiSessionMixer(config) { GameVolume = .8f, MediaVolume = .6f, ChatVolume = .4f };
        mixer.MediaMuted = true;
        var first = mixer.GetSessionLevels();
        Assert.Equal((0f, true), first.For(AppChannel.Media));
        Assert.Equal((.8f, false), first.For(AppChannel.Game));
        mixer.MediaMuted = false;
        mixer.MasterMuted = true;
        var muted = mixer.GetSessionLevels();
        Assert.Equal((.6f, true), muted.For(AppChannel.Media));
        Assert.Equal((.4f, true), muted.For(AppChannel.Chat));
        Assert.Equal((1f, true), muted.For(AppChannel.Master));
        mixer.MasterMuted = false;
        Assert.Equal((.6f, false), mixer.GetSessionLevels().For(AppChannel.Media));
    }

    [Theory]
    [InlineData(-1f, .8f, .6f, 0f)]
    [InlineData(-.5f, .8f, .6f, .2f)]
    [InlineData(0f, .8f, .6f, .4f)]
    [InlineData(.5f, .4f, .3f, .4f)]
    [InlineData(1f, 0f, 0f, .4f)]
    public void SessionLevels_ChatMixAttenuatesOnlyOneSide(float balance, float game, float media, float chat)
    {
        using var config = new FakeConfigService();
        using var mixer = new WasapiSessionMixer(config)
        {
            MasterVolume = .3f, GameVolume = .8f, MediaVolume = .6f, ChatVolume = .4f, ChatMixBalance = balance
        };
        var levels = mixer.GetSessionLevels();
        Assert.Equal((game, false), levels.For(AppChannel.Game));
        Assert.Equal((media, false), levels.For(AppChannel.Media));
        Assert.Equal((chat, false), levels.For(AppChannel.Chat));
        Assert.Equal((1f, false), levels.For(AppChannel.Master));
        Assert.Equal((.8f, .6f, .4f), (mixer.GameVolume, mixer.MediaVolume, mixer.ChatVolume));
    }

    [Fact]
    public void WheelAndCenter_UpdateServiceAndPersistence_WithoutMovingFaders()
    {
        using var cfg = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routing = new FakeRoutingService();
        var vm = new MixerViewModel(audio, devices, cfg, routing) { GameVolume = .43f, ChatVolume = .61f };
        vm.SetChatMixFromHardware(-2);
        Assert.Equal(-1, audio.ChatMixBalance);
        Assert.Equal(-1, cfg.Config.ChatMixBalance);
        vm.ChatMixBalance = .45f;
        Assert.Equal(.45f, audio.ChatMixBalance);
        vm.CenterBalanceCommand.Execute(null);
        Assert.Equal(0, audio.ChatMixBalance);
        Assert.Equal(0, cfg.Config.ChatMixBalance);
        vm.ToggleGameMuteCommand.Execute(null);
        Assert.True(audio.GameMuted);
        Assert.Equal(.43f, cfg.Config.GameVolume);
        Assert.Equal(.61f, audio.ChatVolume);
    }

    [Fact]
    public void BalanceReset_HoldsThroughPollsAndResumesOnFirstSmallWheelTurn()
    {
        using var cfg = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routing = new FakeRoutingService();
        var vm = new MixerViewModel(audio, devices, cfg, routing);
        // Replay receiver reports without starting USB discovery or opening a stream.
        using var headset = new ArctisNova7Device();
        headset.ChatMixChanged += (_, balance) => vm.SetChatMixFromHardware(balance);

        headset.UpdateChatMixAttenuation(51, 100, fromWheel: true);
        Assert.Equal(.49f, vm.ChatMixBalance);
        vm.CenterBalanceCommand.Execute(null);
        Assert.False(headset.UpdateChatMixAttenuation(51, 100, fromWheel: false));
        Assert.False(headset.UpdateChatMixAttenuation(51, 100, fromWheel: true));
        Assert.False(headset.UpdateChatMixAttenuation(50, 100, fromWheel: false));
        Assert.Equal(0f, audio.ChatMixBalance);

        headset.UpdateChatMixAttenuation(49, 100, fromWheel: true);
        Assert.Equal(.51f, vm.ChatMixBalance);
        Assert.Equal(.51f, audio.ChatMixBalance);
        Assert.Equal(.51f, cfg.Config.ChatMixBalance);
        headset.UpdateChatMixAttenuation(50, 100, fromWheel: true);
        Assert.Equal(.50f, vm.ChatMixBalance);
        headset.UpdateChatMixAttenuation(100, 54, fromWheel: true);
        vm.CenterBalanceCommand.Execute(null);
        headset.UpdateChatMixAttenuation(100, 55, fromWheel: true);
        Assert.Equal(-.45f, vm.ChatMixBalance);
        Assert.Equal(-.45f, audio.ChatMixBalance);
    }

    [Fact]
    public async Task Equalizer_UndoIsOneGesture_AndNeverRestoresHardware()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var vm = new EqualizerViewModel(headset, cfg, new FakeNotificationService());
        vm.SelectedPreset = "Focus / Footsteps";
        vm.BeginEdit();
        vm.Bands[0].GainDb = -1;
        vm.Bands[0].GainDb = 0;
        vm.Bands[0].GainDb = 1;
        vm.EndEdit();
        vm.UndoCommand.Execute(null);
        Assert.False(vm.UndoCommand.CanExecute(null));
        Assert.Equal("Focus / Footsteps", vm.SelectedPreset);
        Assert.Equal(-2, headset.LastEqBands![0]);
        Assert.Equal(-2, cfg.Config.ChannelEqualizerBands["Game"][0]);
        vm.SelectedPreset = "Flat";
        Assert.Equal(0, headset.MicResetCalls);
        vm.UndoCommand.Execute(null);
        cfg.Config.HardwareMicVolume = 3;
        vm.ResetFlatCommand.Execute(null);
        vm.UndoCommand.Execute(null);
        Assert.Equal(1, headset.MicResetCalls);
        Assert.Equal(7, cfg.Config.HardwareMicVolume);
        Assert.Equal("Focus / Footsteps", cfg.Config.ChannelEqualizerPresets["Game"]);
        vm.Bands[1].GainDb = 3.5f;
        vm.SelectProfile("Media");
        Assert.False(vm.CanUndo);
        vm.SelectProfile("Game");
        Assert.Equal(3.5f, vm.Bands[1].GainDb);
        vm.Bands[1].GainDb = 0;
        vm.ReloadFromConfig();
        Assert.False(vm.CanUndo);
        headset.Status.IsHeadsetOnline = true;
        headset.CommitResult = false;
        await vm.ApplyToHeadsetAsync();
        Assert.Contains("failed", vm.StatusMessage);
        Assert.False(vm.IsSaving);
    }

    [Fact]
    public void Equalizer_RenamingPresetCasingKeepsOtherTargetsAndProfilesLinked()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        headset.Status.IsGen2PeqSupported = true;
        var eq = new EqualizerViewModel(headset, config, new FakeNotificationService());
        eq.Bands[0].GainDb = -4;
        Assert.True(eq.SaveCustomPreset("Night", out _));
        eq.SelectTarget("Bluetooth");
        eq.SelectedPreset = "Night";
        eq.SelectProfile("Media");
        Assert.True(eq.SaveCustomPreset("NIGHT", out _));
        eq.SelectProfile("Game");
        Assert.Equal("NIGHT", eq.SelectedPreset);
        eq.SelectTarget("Bluetooth");
        Assert.Equal("NIGHT", eq.SelectedPreset);
    }

    [Fact]
    public async Task Equalizer_FailedWriteDoesNotCommitOrReportSuccess()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService { EqWriteResult = false };
        headset.Status.IsHeadsetOnline = true;
        var eq = new EqualizerViewModel(headset, config, new FakeNotificationService());
        await eq.ApplyToHeadsetAsync();

        Assert.False(eq.IsCommitted);
        Assert.Contains("failed", eq.StatusMessage);
        Assert.Equal(0, headset.CommitCalls);
    }

    [Fact]
    public async Task Equalizer_TargetChangeInvalidatesPendingCommitAndLoadsIndependentCustomSlot()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        headset.Status.IsHeadsetOnline = headset.Status.IsGen2PeqSupported = true;
        var eq = new EqualizerViewModel(headset, config, new FakeNotificationService());
        eq.Bands[0].GainDb = -4;
        headset.PendingCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = eq.ApplyToHeadsetAsync();
        eq.SelectTarget("Bluetooth");
        headset.PendingCommit.SetResult(true);
        await save;
        Assert.False(eq.IsCommitted);
        Assert.False(eq.HasStatusMessage);
        eq.Bands[0].GainDb = 7;
        eq.SelectProfile("Custom");
        Assert.All(eq.Bands, b => Assert.Equal(0, b.GainDb));
        eq.SelectProfile("Game");
        Assert.Equal(-4, eq.Bands[0].GainDb);
    }

    [Fact]
    public void Equalizer_ImportOnBluetoothPreservesImportedWirelessProfile()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        headset.Status.IsGen2PeqSupported = true;
        var eq = new EqualizerViewModel(headset, config, new FakeNotificationService());
        eq.SelectTarget("Bluetooth");
        config.Config.SelectedEqualizerProfile = "Voice";
        eq.ReloadFromConfig();
        eq.SelectTarget("2.4 GHz");
        Assert.Equal("Voice", eq.SelectedProfile);
        Assert.Equal("Voice Clarity", eq.SelectedPreset);
    }

    [Fact]
    public async Task Equalizer_LegacyCustomAndSaveDuringDisconnectOrNewEdit()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        config.Config.EqualizerPreset = "Custom";
        config.Config.EqualizerBands[0] = -4.5f;
        var eq = new EqualizerViewModel(headset, config, new FakeNotificationService());
        Assert.Equal(-4.5f, eq.Bands[0].GainDb);
        headset.Status.IsHeadsetOnline = true;
        headset.PendingCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var save = eq.ApplyToHeadsetAsync();
        Assert.True(eq.IsSaving);
        await eq.ApplyToHeadsetAsync();
        Assert.Equal(1, headset.CommitCalls);
        headset.Status.IsHeadsetOnline = false;
        headset.PendingCommit.SetResult(true);
        await save;
        Assert.Contains("offline", eq.StatusMessage);
        Assert.False(eq.IsSaving);
        headset.Status.IsHeadsetOnline = true;
        headset.PendingCommit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        save = eq.ApplyToHeadsetAsync();
        eq.Bands[0].GainDb = -3f;
        headset.PendingCommit.SetResult(true);
        await save;
        Assert.False(eq.HasStatusMessage);
        Assert.Equal(-3f, config.Config.EqualizerBands[0]);
    }

    [Fact]
    public async Task Priority_ReorderSwitchesToFirstAvailable_ManualRulesAndCyclingStayIndependent()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var routes = new FakeRoutingService();
        var manager = new DeviceManagerViewModel(devices, config, routingService: routes);
        var switched = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        devices.OnSwitch = id => switched.SetResult(id);
        var first = devices.PlaybackDevices[0];
        var monitor = devices.PlaybackDevices[2];
        first.IsOnline = false;
        manager.ReorderPriorityDevice(monitor, devices.PlaybackDevices[1]);
        Assert.Equal(monitor.Id, await switched.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal([first.Name, monitor.Name, "Speakers"], config.Config.PriorityDevices);
        manager.AutoSwitchEnabled = manager.AutoSwitchAtBoot = manager.AutoSwitchOnPowerOff = false;
        manager.MoveUpCommand.Execute(monitor);
        Assert.Equal(monitor.Name, config.Config.PriorityDevices[0]);
        manager.MoveDownCommand.Execute(monitor);
        Assert.Equal(1, monitor.PriorityOrder);
        manager.ExcludeDeviceCommand.Execute(monitor);
        Assert.Equal([monitor.Name], config.Config.ExcludedDevices);
        Assert.DoesNotContain(monitor.Name, config.Config.PriorityDevices);
        int savesBeforeDrop = config.SaveCount;
        manager.ReorderPriorityDevice(monitor, first);
        Assert.Equal(savesBeforeDrop + 1, config.SaveCount);
        Assert.Empty(config.Config.ExcludedDevices);
        Assert.Equal(monitor.Name, config.Config.PriorityDevices[0]);
        Assert.False(config.Config.AutoSwitchAtBoot);
        Assert.False(config.Config.AutoSwitchOnPowerOff);
        Assert.False(config.Config.AutoSwitchEnabled);
        Assert.Single(devices.SwitchedDeviceIds);
        config.Config.GlobalHotkeysEnabled = false;
        manager.SwitchPreviousDeviceCommand.Execute(null);
        manager.SwitchNextDeviceCommand.Execute(null);
        await Task.WhenAll(devices.Previous.Task, devices.Next.Task).WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public void SettingsBackup_ImportsThroughNativeViewModelAndSurvivesRestart()
    {
        using var directory = new TempConfig();
        using var config = new ConfigService(directory.Path);
        using var headset = new FakeHeadsetService();
        var startup = new FakeStartupService();
        var toast = new FakeNotificationService();
        var vm = new HardwareViewModel(headset, config, toast, new FakeUpdateService(), startup);
        vm.InactiveTimerMinutes = 44;
        vm.HardwareMicVolume = 3;
        vm.LaunchAtStartup = true;
        vm.GlobalHotkeysEnabled = vm.StartMinimizedToTray = false;
        config.Config.UseSameDeviceOnAllChannels = false;
        config.Config.ChannelEqualizerPresets["Media"] = "Music Bass";
        config.Config.PriorityDevices = ["Speakers", "HDMI"];
        var file = Path.Combine(directory.Path, "test.json");
        vm.ExportTo(file);
        Assert.Equal("Settings exported.", vm.BackupStatus);
        vm.InactiveTimerMinutes = 30;
        vm.HardwareMicVolume = 6;
        vm.LaunchAtStartup = false;
        vm.GlobalHotkeysEnabled = vm.StartMinimizedToTray = true;
        bool? hotkeys = null;
        config.GlobalHotkeysEnabledChanged += (_, value) => hotkeys = value;
        int imports = 0;
        config.ConfigImported += (_, _) => ++imports;
        vm.ImportFrom(file);
        Assert.Equal("Settings imported.", vm.BackupStatus);
        Assert.True(startup.Enabled);
        Assert.False(hotkeys);
        Assert.False(vm.StartMinimizedToTray);
        Assert.Equal(44, vm.InactiveTimerMinutes);
        Assert.Equal(3, headset.LastMicVolumeLevel);
        config.SaveImmediate();
        using var restart = new ConfigService(directory.Path);
        Assert.Equal("Music Bass", restart.Config.ChannelEqualizerPresets["Media"]);
        Assert.Equal(["Speakers", "HDMI"], restart.Config.PriorityDevices);
        Assert.False(restart.Config.UseSameDeviceOnAllChannels);
        Assert.True(restart.Config.LaunchAtStartup);
        Assert.False(restart.Config.GlobalHotkeysEnabled);
        vm.ImportFrom(file + ".missing");
        Assert.Equal(1, imports);
        Assert.Equal("Import Failed", toast.CustomToasts.Last().Title);
        vm.ExportTo(Path.Combine(directory.Path, "missing", "backup.json"));
        Assert.Equal("Export Failed", toast.CustomToasts.Last().Title);
    }

    [Fact]
    public void Headset_SyncDoesNotEchoAndExplicitChangesCallHardwareAndSave()
    {
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var toast = new FakeNotificationService();
        var vm = new HardwareViewModel(headset, config, toast, new FakeUpdateService(), new FakeStartupService());
        var status = headset.Status;
        status.IsHeadsetOnline = true;
        status.SidetoneLevel = 3;
        status.MicMuteBrightness = 0;
        status.MicVolumeLevel = 4;
        status.InactiveTimerMinutes = 44;
        status.VolumeLimiterEnabled = false;
        headset.RaiseSettingsSynced();
        Assert.Contains(vm.SleepTimerOptions, o => o.Minutes == 44);
        Assert.Equal(44, config.Config.InactiveTimerMinutes);
        Assert.Empty(headset.Writes);
        vm.SidetoneLevel = 1;
        vm.InactiveTimerMinutes = 0;
        vm.MicMuteBrightness = 3;
        vm.HardwareMicVolume = 6;
        vm.VolumeLimiterEnabled = true;
        Assert.Equal([("sidetone", 1), ("sleep", 0), ("light", 3), ("gain", 6), ("limiter", 1)], headset.Writes);
        Assert.Equal(6, config.Config.HardwareMicVolume);
        Assert.Equal(3, config.Config.MicMuteBrightness);
        Assert.True(config.Config.VolumeLimiterEnabled);
        vm.BatteryAlertThreshold = 25;
        vm.TestNotificationCommand.Execute(null);
        Assert.Equal([25], toast.BatteryAlerts);
        Assert.Equal(25, config.Config.BatteryAlertThreshold);
    }

    [Fact]
    public void Converters_DeviceIconBalanceAndPercentageEdgeCases()
    {
        var icon = new DeviceIconConverter();
        string IconFor(string name, string description = "") =>
            (string)icon.Convert(new AudioDeviceModel { Name = name, Description = description }, typeof(string), null!, CultureInfo.InvariantCulture);

        Assert.Equal("Mic", IconFor("Nova 7 Mic"));
        Assert.Equal("Mic", IconFor("Mic array"));
        Assert.Equal("Mic", IconFor("Microphone (Realtek Audio)"));
        Assert.Equal("Mic", IconFor("Line Input"));
        Assert.Equal("Devices", IconFor("Speakers", "Microsoft High Definition Audio"));
        Assert.Equal("Devices", IconFor("Dynamic Speakers"));
        Assert.Equal("Monitor", IconFor("MSI G274QPF", "Micro-Star International Display"));
        Assert.Equal("Headphones", IconFor("Arctis Nova 7", "SteelSeries Wireless"));

        var balance = new BalanceTextConverter();
        Assert.Equal("Balanced", balance.Convert(0f, typeof(string), null!, CultureInfo.InvariantCulture));
        Assert.Equal("Balanced", balance.Convert(0.0001f, typeof(string), null!, CultureInfo.InvariantCulture));
        Assert.Equal("Balanced", balance.Convert(-0.004f, typeof(string), null!, CultureInfo.InvariantCulture));
        Assert.Equal("Chat reduced by 50 %", balance.Convert(-0.5f, typeof(string), null!, CultureInfo.InvariantCulture));
        Assert.Equal("Game and Media reduced by 25 %", balance.Convert(0.25f, typeof(string), null!, CultureInfo.InvariantCulture));

        var percent = new FloatToPercentageConverter();
        Assert.Equal("0", percent.Convert(null!, typeof(string), "Number", CultureInfo.InvariantCulture));
        Assert.Equal("0%", percent.Convert(null!, typeof(string), null!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task CaptureSwitchFailure_PreservesSavedDesktopMicWhileHeadsetIsActive()
    {
        using var cfg = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routing = new FakeRoutingService();
        cfg.Config.MicDeviceId = "desktop";
        cfg.Config.MicDeviceName = "Desktop mic";
        devices.CurrentDefaultCaptureDevice = devices.CaptureDevices[0];
        devices.CaptureSwitchResult = false;
        var vm = new MixerViewModel(audio, devices, cfg, routing);

        vm.SelectedMicDevice = devices.CaptureDevices[1];
        await devices.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("desktop", cfg.Config.MicDeviceId);
        Assert.Equal("Desktop mic", cfg.Config.MicDeviceName);
    }

    [Fact]
    public async Task CaptureSwitchFailure_RevertsConfigAndRefreshes()
    {
        using var cfg = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routing = new FakeRoutingService();
        devices.CurrentDefaultCaptureDevice = devices.CaptureDevices[0];
        devices.CaptureSwitchResult = false;
        var vm = new MixerViewModel(audio, devices, cfg, routing);

        vm.SelectedMicDevice = devices.CaptureDevices[1];

        Assert.Equal("capture2", await devices.Capture.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await devices.Refreshed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("capture1", cfg.Config.MicDeviceId);
    }

    [Fact]
    public async Task Equalizer_CanUndoNotifiesAndIsCommittedTracksFlashCommit()
    {
        using var cfg = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        var vm = new EqualizerViewModel(headset, cfg, new FakeNotificationService());
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.Bands[0].GainDb = 2f;
        Assert.True(vm.CanUndo);
        Assert.Contains(nameof(EqualizerViewModel.CanUndo), changed);

        headset.Status.IsHeadsetOnline = false;
        await vm.ApplyToHeadsetAsync();
        Assert.False(vm.IsCommitted);
        Assert.Equal("Headset offline. EQ saved locally.", vm.StatusMessage);

        headset.Status.IsHeadsetOnline = true;
        await vm.ApplyToHeadsetAsync();
        Assert.True(vm.IsCommitted);

        vm.Bands[0].GainDb = 3f;
        Assert.False(vm.IsCommitted);

        changed.Clear();
        vm.UndoCommand.Execute(null);
        Assert.False(vm.CanUndo);
        Assert.Contains(nameof(EqualizerViewModel.CanUndo), changed);
    }

    [Theory]
    [InlineData(435, false, 3)]
    [InlineData(435, true, 5)]
    [InlineData(527, false, 4)]
    [InlineData(527, true, 7)]
    [InlineData(559, false, 4)]
    [InlineData(559, true, 8)]
    [InlineData(707, false, 6)]
    public void Mixer_AppRowCount_AdaptsToHeightAndExpandedState(double channelsHeight, bool expanded, int expectedRows)
    {
        Assert.Equal(expectedRows, NovaSonics.Views.MixerView.CalculateAppRowCount(channelsHeight, expanded));
    }

    [Fact]
    public async Task PerDeviceMasterVolume_RecallsOnSwitchWithoutOverwritingPreviousDevice()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routes = new FakeRoutingService();

        var cfg = config.Config;
        cfg.RememberVolumePerDevice = true;
        cfg.MasterVolume = 0.80f;
        cfg.DeviceMasterVolumes["Arctis Nova 7"] = 0.80f;
        cfg.DeviceMasterVolumes["Speakers"] = 0.35f;

        var vm = new MixerViewModel(audio, devices, config, routes);
        var nova = devices.PlaybackDevices[0];
        var speakers = devices.PlaybackDevices[1];
        var online = devices.ActivePlaybackDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        devices.OnSwitch = id =>
        {
            var next = devices.PlaybackDevices.First(d => d.Id == id);
            lock (config.SyncRoot)
                DeviceSwitchService.ApplyPlaybackSwitch(cfg, id, online, next.Name);
            devices.PublishDefault(next);
        };

        // Adjust Nova volume -> saved under Nova only
        vm.MasterVolume = 0.75f;
        Assert.Equal(0.75f, cfg.DeviceMasterVolumes["Arctis Nova 7"], 3);
        Assert.Equal(0.35f, cfg.DeviceMasterVolumes["Speakers"], 3);

        // Switch to Speakers -> recalls 0.35f and preserves Nova's 0.75f
        await vm.SwitchMasterDeviceAsync(speakers);
        Assert.Equal(0.35f, vm.MasterVolume, 3);
        Assert.Equal(0.35f, audio.MasterVolume, 3);
        Assert.Equal(0.75f, cfg.DeviceMasterVolumes["Arctis Nova 7"], 3);

        // Switch back to Nova -> recalls 0.75f and preserves Speakers's 0.35f
        await vm.SwitchMasterDeviceAsync(nova);
        Assert.Equal(0.75f, vm.MasterVolume, 3);
        Assert.Equal(0.75f, audio.MasterVolume, 3);
        Assert.Equal(0.35f, cfg.DeviceMasterVolumes["Speakers"], 3);

        // Opting out disables recall on subsequent switches
        cfg.RememberVolumePerDevice = false;
        await vm.SwitchMasterDeviceAsync(speakers);
        Assert.Equal(0.75f, vm.MasterVolume, 3);
    }

    [Fact]
    public async Task Mixer_TrayTransitionsAndRecallDoNotWaitForBusySessionWorker()
    {
        using var config = new FakeConfigService();
        using var routing = new FakeRoutingService();
        using var audio = new WasapiSessionMixer(config, routing); // no COM endpoints
        config.Config.UseSameDeviceOnAllChannels = false;
        config.Config.MasterDeviceId = "desktop";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        routing.BeforeRoute = () =>
        {
            entered.TrySetResult();
            release.Task.Wait(TimeSpan.FromSeconds(10));
        };
        var worker = Task.Run(() => audio.SetAppChannel(new AppSessionModel { ProcessName = "game" }, AppChannel.Master));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Run(() =>
            {
                audio.SetActive(false);
                audio.RestoreMasterVolume("desktop", .4f);
                audio.SetActive(true);
            }).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(worker.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await worker;
        }
    }

    [Fact]
    public void Rebind_VolumeRecallLeavesThePreviouslyBoundEndpointUntouched()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new WasapiSessionMixer(config); // No COM device is bound yet.
        using var routes = new FakeRoutingService();
        config.Config.MasterVolume = .8f;
        config.Config.SetRememberedDeviceVolume("Speakers", .25f);
        var vm = new MixerViewModel(audio, devices, config, routes);
        devices.PublishDefault(devices.PlaybackDevices[1]);
        vm.RebindSelectedDevices();
        Assert.Equal(.25f, vm.MasterVolume);
        Assert.Equal(.8f, audio.MasterVolume);
    }

    [Fact]
    public void Rebind_TemporaryFallbackDoesNotRenameOrReplaceUnavailableRoutes()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routes = new FakeRoutingService();
        var cfg = config.Config;
        cfg.UseSameDeviceOnAllChannels = false;
        cfg.GameDeviceId = "disconnected-output";
        cfg.MicDeviceId = "disconnected-mic";
        cfg.MediaDeviceId = "Speakers";
        var vm = new MixerViewModel(audio, devices, config, routes);

        Assert.Same(vm.SelectedMasterDevice, vm.SelectedGameDevice);
        Assert.Same(devices.CaptureDevices[0], vm.SelectedMicDevice);
        Assert.Equal("Speakers", cfg.MediaDeviceName);
        vm.RebindSelectedDevices();
        Assert.Equal("disconnected-output", cfg.GameDeviceId);
        Assert.Null(cfg.GameDeviceName);
        Assert.Equal("disconnected-mic", cfg.MicDeviceId);
        Assert.Null(cfg.MicDeviceName);
    }

    [Fact]
    public void MixerViewModel_RebindHealsStaleChannelGuidsByNormalizedName_PreservingSplitMode()
    {
        using var config = new FakeConfigService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService();
        using var routes = new FakeRoutingService();

        var cfg = config.Config;
        cfg.UseSameDeviceOnAllChannels = false;
        cfg.MediaDeviceId = "{stale-guid-speakers}";
        cfg.MediaDeviceName = "Speakers";
        cfg.MicDeviceId = "{stale-guid-mic2}";
        cfg.MicDeviceName = "Mic array";

        // Make Mic array the only capture device so fallback matches it
        devices.CaptureDevices.RemoveAt(0);
        devices.CaptureDevices[0].IsDefault = false;

        var vm = new MixerViewModel(audio, devices, config, routes);

        Assert.False(cfg.UseSameDeviceOnAllChannels);
        Assert.Equal("Speakers", cfg.MediaDeviceId);
        Assert.Same(devices.PlaybackDevices[1], vm.SelectedMediaDevice);
        Assert.Equal("capture2", cfg.MicDeviceId);
        Assert.Same(devices.CaptureDevices[0], vm.SelectedMicDevice);
    }
}

using System.Collections.Generic;
using System.Collections.ObjectModel;
using NAudio.CoreAudioApi;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.Services.Interop;
using Xunit;
using PriorityAction = NovaSonics.Services.DeviceSwitchService.PriorityAction;

namespace NovaSonics.Tests;

public sealed class DeviceAndAudioHelpersTests
{
    [Theory]
    [InlineData("Headphones (Arctis Nova 7)", "Arctis Nova 7", true, "Arctis Nova 7", "Headphones")]
    [InlineData("Speakers (Realtek(R) Audio)", "Realtek(R) Audio", true, "Realtek(R) Audio", "Speakers")]
    [InlineData("L29w-30 (NVIDIA High Definition Audio)", "NVIDIA High Definition Audio", true, "L29w-30", "NVIDIA High Definition Audio")]
    [InlineData("Speakers (JBL Flip 6)", "Disconnected / Offline", false, "JBL Flip 6", "Speakers")]
    [InlineData("HEADPHONES ( USB DAC ) ", "USB DAC", true, "USB DAC", "HEADPHONES")]
    [InlineData("Desktop (Desktop)", "Desktop", true, "Desktop", "")]
    [InlineData("USB DAC", "Disconnected / Offline ", false, "USB DAC", "")]
    [InlineData("Headphones", "Headset Powered Off / Offline", false, "Headphones", "")]
    [InlineData("Speakers", "Speakers", true, "Speakers", "")]
    [InlineData("Desktop speakers", "USB DAC", true, "Desktop speakers", "USB DAC")]
    public void DeviceLabels_PreserveEndpointNamesAndOmitRepeatedDetails(
        string name, string description, bool online, string title, string detail)
    {
        var device = new AudioDeviceModel { Name = name, Description = description, IsOnline = online };
        Assert.Equal(title, device.DisplayName);
        Assert.Equal(detail, device.DisplayDetail);
        Assert.Equal(name, device.Name);
    }

    [Theory]
    [InlineData("NovaSonics.Tests", "NovaSonics.Tests")]
    [InlineData("Music.Player.Desktop", "Music.Player.Desktop")]
    [InlineData(@"C:\Apps\Music.Player.Desktop.EXE", "Music.Player.Desktop")]
    [InlineData("spotify.exe", "spotify")]
    [InlineData("SystemSounds", null)]
    [InlineData(@"C:\Windows\System32\AUDIODG.EXE", null)]
    [InlineData(".exe", null)]
    [InlineData(" ", null)]
    public void Routing_PreservesDottedProcessNamesAndExcludesSystemSessions(string input, string? expected)
    {
        Assert.Equal(expected, AudioPolicyConfigInterop.GetRoutableProcessName(input));
    }

    [Theory]
    [InlineData("audiodg.exe", "audiodg")]
    [InlineData(@"C:\Apps\Music.Player.Desktop.EXE", "Music.Player.Desktop")]
    [InlineData(" ", null)]
    public void NormalizeProcessName_StripsOnlyExeExtension(string input, string? expected)
    {
        Assert.Equal(expected, AudioPolicyConfigInterop.NormalizeProcessName(input));
    }

    [Fact]
    public void DefaultChanges_KeepCaptureLightweightAndCoalescePlaybackRoles()
    {
        var capture = WasapiSessionMixer.DefaultChangeTargets(DataFlow.Capture, Role.Communications);
        Assert.Equal(WasapiSessionMixer.RefreshTargets.Capture, capture);
        Assert.Equal(capture, WasapiSessionMixer.DefaultChangeTargets(DataFlow.Capture, Role.Console));
        Assert.Equal(capture, WasapiSessionMixer.DefaultChangeTargets(DataFlow.Capture, Role.Multimedia));
        var playback = WasapiSessionMixer.DefaultChangeTargets(DataFlow.Render, Role.Console);
        Assert.Equal(WasapiSessionMixer.RefreshTargets.Render, playback);
        Assert.Equal(playback, WasapiSessionMixer.DefaultChangeTargets(DataFlow.Render, Role.Multimedia));
        Assert.Equal(WasapiSessionMixer.RefreshTargets.None, WasapiSessionMixer.DefaultChangeTargets(DataFlow.Render, Role.Communications));
        Assert.Equal(WasapiSessionMixer.RefreshTargets.All, capture | playback);
    }

    [Fact]
    public void Priority_KnownOutputsDoNotStealTheDefaultAndCyclingGuardsForcedChecks()
    {
        var cfg = new NovaSonicsConfig { AutoSwitchAtBoot = false };
        var priority = new DeviceSwitchService.PlaybackPriority();
        var top = new AudioDeviceModel { Id = "nova", PriorityOrder = 0 };
        var current = new AudioDeviceModel { Id = "speakers", PriorityOrder = 1 };
        PriorityAction Check(bool force = false) => priority.Evaluate(cfg, top, current, true, force);

        priority.ObserveScan([top, current]);
        Assert.Equal(PriorityAction.None, Check());
        Assert.Equal(PriorityAction.Promote, Check(force: true));
        priority.ConfirmManualSelection("SPEAKERS", DeviceSwitchService.Selection.Cycle);
        Assert.Equal(PriorityAction.None, Check(force: true));
        priority.ConfirmManualSelection(current.Id, DeviceSwitchService.Selection.Direct);
        Assert.Equal(PriorityAction.Promote, Check(force: true));
        priority.ConfirmManualSelection(current.Id, DeviceSwitchService.Selection.Cycle);
        current.PriorityOrder = 999; // Windows promoted an unranked endpoint.
        Assert.Equal(PriorityAction.Promote, Check());
        top.PriorityOrder = current.PriorityOrder;
        Assert.Equal(PriorityAction.None, Check(force: true));
    }

    [Fact]
    public void Priority_ExtraScansDoNotConsumeArrivalsOrFailedSwitchRetries()
    {
        var cfg = new NovaSonicsConfig { AutoSwitchAtBoot = false };
        var priority = new DeviceSwitchService.PlaybackPriority();
        var top = new AudioDeviceModel { Id = "usb", PriorityOrder = 0 };
        var current = new AudioDeviceModel { Id = "desktop", PriorityOrder = 1 };
        PriorityAction Check() => priority.Evaluate(cfg, top, current, true, false);

        priority.ObserveScan([]);
        priority.ObserveScan([current]);
        priority.ConfirmManualSelection(current.Id, DeviceSwitchService.Selection.Cycle);
        priority.ObserveScan([top, current]);
        priority.ObserveScan([top, current]);
        Assert.Equal(PriorityAction.Connected, Check());
        Assert.Null(priority.OverrideId);
        priority.CompletePass(failedId: top.Id);
        priority.ObserveScan([top, current]);
        Assert.Equal(PriorityAction.Connected, Check());
        priority.CompletePass(failedId: null);
        Assert.Equal(PriorityAction.None, Check());

        priority.ObserveScan([top]);
        priority.CompletePass(failedId: null);
        priority.ObserveScan([top, current]); // Windows moved to a newly connected lower-ranked output.
        Assert.Equal(PriorityAction.Promote, Check());
    }

    [Fact]
    public void Priority_DisabledSwitchingAndPowerOffRulesApplyEvenOnForcedRefresh()
    {
        var cfg = new NovaSonicsConfig { AutoSwitchEnabled = false };
        var priority = new DeviceSwitchService.PlaybackPriority();
        var top = new AudioDeviceModel { Id = "desktop", PriorityOrder = 0 };
        var nova = new AudioDeviceModel { Id = "nova", Name = "Arctis Nova 7", PriorityOrder = 1 };
        priority.ObserveScan([top, nova]);
        PriorityAction Check(bool online) => priority.Evaluate(cfg, top, nova, online, force: true);
        Assert.Equal(PriorityAction.None, Check(true));
        Assert.Equal(PriorityAction.None, Check(false));
        cfg.AutoSwitchEnabled = true;
        cfg.AutoSwitchAtBoot = cfg.AutoSwitchOnPowerOff = false;
        Assert.Equal(PriorityAction.None, Check(false));
        cfg.AutoSwitchAtBoot = true;
        Assert.Equal(PriorityAction.Fallback, Check(false));
        Assert.Equal(PriorityAction.None, priority.Evaluate(cfg, null, null, false, force: true));
        Assert.Equal(PriorityAction.Promote, priority.Evaluate(cfg, top, top, false, force: false));
        cfg.MasterDeviceId = top.Id;
        Assert.Equal(PriorityAction.None, priority.Evaluate(cfg, top, top, false, force: false));
    }

    [Fact]
    public void PowerOffFallback_RequiresAutoAndEitherRule()
    {
        foreach (bool auto in new[] { false, true })
        foreach (bool boot in new[] { false, true })
        foreach (bool powerOff in new[] { false, true })
        {
            var config = new NovaSonicsConfig
            {
                AutoSwitchEnabled = auto, AutoSwitchAtBoot = boot, AutoSwitchOnPowerOff = powerOff
            };
            Assert.Equal(auto && (boot || powerOff), DeviceSwitchService.ShouldFallbackOnPowerOff(config));
        }
    }

    [Fact]
    public void AudioDeviceModel_Equals_DistinguishesDistinctOfflineDevices()
    {
        var offlineSpeakers = new AudioDeviceModel { Id = "", Name = "Speakers (Realtek)" };
        var offlineMonitor = new AudioDeviceModel { Id = "", Name = "L29w-30 (NVIDIA HDMI)" };
        var offlineSpeakersCopy = new AudioDeviceModel { Id = "", Name = "speakers (realtek)" };
        var onlineA = new AudioDeviceModel { Id = "{0.0.0.00000000}.{aaa}", Name = "A" };
        var onlineACopy = new AudioDeviceModel { Id = "{0.0.0.00000000}.{AAA}", Name = "A Renamed" };

        Assert.NotEqual(offlineSpeakers, offlineMonitor);
        Assert.Equal(offlineSpeakers, offlineSpeakersCopy);
        Assert.Equal(offlineSpeakers.GetHashCode(), offlineSpeakersCopy.GetHashCode());
        Assert.Equal(onlineA, onlineACopy);
        Assert.NotEqual(onlineA, offlineSpeakers);
    }

    [Theory]
    [InlineData("Headphones (Arctis Nova 7)", null, true)]
    [InlineData("Headphones (2- Arctis Nova 7X)", null, true)]
    [InlineData("SteelSeries Sonar - Gaming (SteelSeries Sonar Virtual Audio Device)", null, false)]
    [InlineData("Speakers (Realtek High Definition Audio)", null, false)]
    public void AudioDeviceModel_IsNovaHeadsetName_FiltersSonar(string name, string? devName, bool expected)
    {
        Assert.Equal(expected, AudioDeviceModel.IsNovaHeadsetName(name, devName));
    }

    [Theory]
    [InlineData("Headphones (2- Arctis Nova 7)", "Headphones (Arctis Nova 7)", true)]
    [InlineData("Headphones (12 - Arctis Nova 7)", "Headphones (Arctis Nova 7)", true)]
    [InlineData("Speakers (JBL Flip 6)", "Headphones (Arctis Nova 7)", false)]
    public void DeviceSwitchService_NormalizesWindowsUsbNumericPrefixes(string actual, string saved, bool expected)
    {
        Assert.Equal(expected, DeviceSwitchService.DeviceNameMatches(actual, saved));
    }

    [Fact]
    public void NextDeviceBadge_DefaultOutsidePriority_StartsAtFirstEligibleOutput()
    {
        var first = new AudioDeviceModel { Id = "one" };
        var second = new AudioDeviceModel { Id = "two", IsNextDevice = true };
        CoreAudioHelper.UpdateNextDeviceBadge([first, second]);
        Assert.True(first.IsNextDevice);
        Assert.False(second.IsNextDevice);

        CoreAudioHelper.UpdateNextDeviceBadge([first]);
        Assert.True(first.IsNextDevice);
        first.IsDefault = true;
        CoreAudioHelper.UpdateNextDeviceBadge([first]);
        Assert.False(first.IsNextDevice);
    }

    [Fact]
    public void CoreAudioHelper_SyncDeviceCollection_And_NextDeviceBadge()
    {
        var target = new ObservableCollection<AudioDeviceModel>
        {
            new() { Id = "id1", Name = "One", IsDefault = true, IsOnline = true, PriorityOrder = 0 },
            new() { Id = "id2", Name = "Two", IsDefault = false, IsOnline = true, PriorityOrder = 1 },
            new() { Id = "id3", Name = "Three", IsDefault = false, IsOnline = true, PriorityOrder = 2 }
        };

        CoreAudioHelper.UpdateNextDeviceBadge(target);
        Assert.False(target[0].IsNextDevice);
        Assert.True(target[1].IsNextDevice);
        Assert.False(target[2].IsNextDevice);

        var source = new List<AudioDeviceModel>
        {
            new() { Id = "id2", Name = "Two", IsDefault = false, IsOnline = true, PriorityOrder = 0 },
            new() { Id = "id1", Name = "One", IsDefault = true, IsOnline = true, PriorityOrder = 1 }
        };

        CoreAudioHelper.SyncDeviceCollection(target, source);

        Assert.Equal(2, target.Count);
        Assert.Equal("id2", target[0].Id);
        Assert.Equal("id1", target[1].Id);

        // Wrapping badge: id1 is at index 1, so next wraps around to index 0 (id2)
        CoreAudioHelper.UpdateNextDeviceBadge(target);
        Assert.True(target[0].IsNextDevice);
        Assert.False(target[1].IsNextDevice);
    }

    [Fact]
    public void AudioPolicyConfigInterop_FormatSwdEndpointId_ValidatesAndFormats()
    {
        const string mmId = "{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}";

        Assert.Equal(
            @"\\?\SWD#MMDEVAPI#" + mmId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}",
            AudioPolicyConfigInterop.FormatSwdEndpointId(mmId, DataFlow.Render));

        Assert.Equal(
            @"\\?\SWD#MMDEVAPI#" + mmId + "#{2eef81be-33fa-4800-9670-1cd474972c3f}",
            AudioPolicyConfigInterop.FormatSwdEndpointId(mmId, DataFlow.Capture));

        string existingSwd = @"\\?\SWD#MMDEVAPI#" + mmId + "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";
        Assert.Equal(existingSwd, AudioPolicyConfigInterop.FormatSwdEndpointId(existingSwd, DataFlow.Render));

        Assert.Null(AudioPolicyConfigInterop.FormatSwdEndpointId(null));
        Assert.Null(AudioPolicyConfigInterop.FormatSwdEndpointId("Default"));
        Assert.Null(AudioPolicyConfigInterop.FormatSwdEndpointId("DefaultRenderDevice"));
        Assert.Null(AudioPolicyConfigInterop.FormatSwdEndpointId("Speakers (Realtek)"));
    }

    [Fact]
    public void BuildHardwareGroupKey_MatchesIntelAudioAndBthEnum_AndSeparatesProfiles()
    {
        var jblContainer = new System.Guid("c4f18dd6-ee4f-58b7-a961-3c8c890135a0");
        var baseContainer = new System.Guid("00000000-0000-0000-ffff-ffffffffffff");

        const string intelPnp = @"{1}.INTELAUDIO\CTLR_DEV_51C8\5&4FE470&0&0000";
        const string btA2dpPath = @"{1}.BTHENUM\{0000110B-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&2228991&1&F85C7DE8A107_C00000000";
        const string btHfpPath = @"{1}.BTHENUM\{0000111E-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\7&2228991&1&F85C7DE8A107_C00000000";

        string? intelKey = DeviceSwitchService.BuildHardwareGroupKey(jblContainer, 1, intelPnp, btA2dpPath);
        string? bthEnumKey = DeviceSwitchService.BuildHardwareGroupKey(jblContainer, 3, btA2dpPath, null);
        string? hfpKey = DeviceSwitchService.BuildHardwareGroupKey(jblContainer, 5, btHfpPath, null);
        string? baseKey = DeviceSwitchService.BuildHardwareGroupKey(baseContainer, 1, @"{1}.ROOT\MEDIA\0000", null);

        Assert.Equal("bt:F85C7DE8A107:0000110B-0000-1000-8000-00805F9B34FB", intelKey);
        Assert.Equal(intelKey, bthEnumKey);
        Assert.NotEqual(intelKey, hfpKey);
        Assert.Null(baseKey);
    }

    [Fact]
    public void BuildPlaybackDevices_CollapsesRenamedBluetoothStacks_AndFiltersGhosts()
    {
        var jblContainer = new System.Guid("c4f18dd6-ee4f-58b7-a961-3c8c890135a0");
        const string btKey = "bt:F85C7DE8A107:0000110B-0000-1000-8000-00805F9B34FB";

        var snapshots = new List<DeviceSwitchService.EndpointSnapshot>
        {
            new("{active-jbl}", "Speakers (JBL Flip 6 de Daniel)", "JBL Flip 6 de Daniel", DeviceState.Active, jblContainer, 1, btKey, new System.DateTime(2026, 12, 22, 18, 53, 0, System.DateTimeKind.Utc), true),
            new("{old-jbl}", "Speakers (JBL Flip 6 de Daniel)", "JBL Flip 6 de Daniel", DeviceState.NotPresent, jblContainer, 1, btKey, new System.DateTime(2026, 5, 30, 13, 0, 0, System.DateTimeKind.Utc), true),
            new("{ghost-bruno}", "Speakers (Bruno's JBL Flip 6)", "Bruno's JBL Flip 6", DeviceState.NotPresent, jblContainer, 1, btKey, null, false),
            new("{nvidia-ghost}", "NVIDIA Output (NVIDIA High Definition Audio)", "NVIDIA High Definition Audio", DeviceState.NotPresent),
            new("{nahimic-disabled}", "Speakers (Nahimic Easy Surround device)", "Nahimic Easy Surround device", DeviceState.Disabled),
            new("{jack-unplugged}", "Headphones (Realtek(R) Audio)", "Realtek(R) Audio", DeviceState.Unplugged)
        };

        var result = DeviceSwitchService.BuildPlaybackDevices(
            snapshots,
            defaultId: "{active-jbl}",
            isHeadsetOnline: false,
            priorityList: new[] { "Speakers (Bruno's JBL Flip 6)" },
            excludedList: System.Array.Empty<string>());

        Assert.Equal(2, result.Count);
        Assert.Equal("Speakers (JBL Flip 6 de Daniel)", result[0].Name);
        Assert.Equal(0, result[0].PriorityOrder);
        Assert.True(result[0].IsOnline);
        Assert.True(result[0].IsDefault);
        Assert.False(result[0].CanRemove);
        Assert.Contains("Speakers (Bruno's JBL Flip 6)", result[0].AliasNames);

        Assert.Equal("Headphones (Realtek(R) Audio)", result[1].Name);
        Assert.False(result[1].IsOnline);
        Assert.False(result[1].CanRemove);
    }

    [Fact]
    public void BuildPlaybackDevices_OfflineBluetoothAndExcludedGhostAlias_BehaveSafely()
    {
        var jblContainer = new System.Guid("c4f18dd6-ee4f-58b7-a961-3c8c890135a0");
        const string btKey = "bt:F85C7DE8A107:0000110B-0000-1000-8000-00805F9B34FB";

        // When JBL is powered off (both NotPresent), newer LastActiveUtc wins and stays as 1 removable offline card
        var offlineSnapshots = new List<DeviceSwitchService.EndpointSnapshot>
        {
            new("{recent-jbl}", "Speakers (JBL Flip 6 de Daniel)", "JBL Flip 6 de Daniel", DeviceState.NotPresent, jblContainer, 1, btKey, new System.DateTime(2026, 12, 22, 18, 53, 0, System.DateTimeKind.Utc), true),
            new("{ghost-bruno}", "Speakers (Bruno's JBL Flip 6)", "Bruno's JBL Flip 6", DeviceState.NotPresent, jblContainer, 1, btKey, null, false)
        };

        var offlineResult = DeviceSwitchService.BuildPlaybackDevices(
            offlineSnapshots,
            defaultId: string.Empty,
            isHeadsetOnline: false,
            priorityList: new[] { "Speakers (Bruno's JBL Flip 6)" },
            excludedList: System.Array.Empty<string>());

        Assert.Single(offlineResult);
        Assert.Equal("Speakers (JBL Flip 6 de Daniel)", offlineResult[0].Name);
        Assert.False(offlineResult[0].IsOnline);
        Assert.True(offlineResult[0].CanRemove);
        Assert.Equal(0, offlineResult[0].PriorityOrder);

        // If user previously excluded only the ghost alias, active JBL endpoint must NOT be excluded
        var activeWithExcludedGhost = new List<DeviceSwitchService.EndpointSnapshot>
        {
            new("{active-jbl}", "Speakers (JBL Flip 6 de Daniel)", "JBL Flip 6 de Daniel", DeviceState.Active, jblContainer, 1, btKey, new System.DateTime(2026, 12, 22, 18, 53, 0, System.DateTimeKind.Utc), true),
            new("{ghost-bruno}", "Speakers (Bruno's JBL Flip 6)", "Bruno's JBL Flip 6", DeviceState.NotPresent, jblContainer, 1, btKey, null, false)
        };

        var activeResult = DeviceSwitchService.BuildPlaybackDevices(
            activeWithExcludedGhost,
            defaultId: "{active-jbl}",
            isHeadsetOnline: false,
            priorityList: new[] { "Speakers (JBL Flip 6 de Daniel)" },
            excludedList: new[] { "Speakers (Bruno's JBL Flip 6)" });

        Assert.Single(activeResult);
        Assert.False(activeResult[0].IsExcluded);
    }

    [Fact]
    public void BuildPlaybackDevices_CollapsesUsbRenumberedDuplicates_ButPreservesDualActiveEndpoints()
    {
        var dualContainer = new System.Guid("11111111-2222-3333-4444-555555555555");
        string dualKey = $"cid:{dualContainer:D}:3";

        var snapshots = new List<DeviceSwitchService.EndpointSnapshot>
        {
            // USB port move: old port is NotPresent, new port is Active "(2- ...)" -> must collapse to 1
            new("{usb-old}", "Headphones (Arctis Nova 7)", "Arctis Nova 7", DeviceState.NotPresent),
            new("{usb-new}", "Headphones (2- Arctis Nova 7)", "2- Arctis Nova 7", DeviceState.Active),
            // Dual-endpoint active hardware (same ContainerId + FormFactor, both Active) -> must keep BOTH
            new("{dac-game}", "Headphones (Studio DAC Game)", "Studio DAC", DeviceState.Active, dualContainer, 3, dualKey),
            new("{dac-chat}", "Headphones (Studio DAC Chat)", "Studio DAC", DeviceState.Active, dualContainer, 3, dualKey)
        };

        var result = DeviceSwitchService.BuildPlaybackDevices(
            snapshots,
            defaultId: "{usb-new}",
            isHeadsetOnline: true,
            priorityList: new[] { "Headphones (Arctis Nova 7)" },
            excludedList: System.Array.Empty<string>());

        Assert.Equal(3, result.Count);
        Assert.Single(result, d => d.Name.Contains("Arctis Nova 7", System.StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Headphones (2- Arctis Nova 7)", result[0].Name);
        Assert.Equal(0, result[0].PriorityOrder);
        Assert.Contains(result, d => d.Id == "{dac-game}");
        Assert.Contains(result, d => d.Id == "{dac-chat}");
    }

    [Fact]
    public async Task Routing_DisposalReleasesFlushWaitersAndDropsPendingRoutes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        var calls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var routing = new AudioRoutingService((name, _) =>
        {
            calls.Enqueue(name);
            started.TrySetResult();
            release.Task.Wait(timeout);
            finished.TrySetResult();
        });
        try
        {
            routing.ResetAppToDefault("one.exe");
            await started.Task.WaitAsync(timeout);
            routing.ResetAppToDefault("two.exe");
            Task flush = routing.FlushAsync();
            Assert.False(flush.IsCompleted);
            routing.Dispose();
            await flush.WaitAsync(timeout);
            await routing.FlushAsync().WaitAsync(timeout);
        }
        finally { release.TrySetResult(); }
        await finished.Task.WaitAsync(timeout);
        Assert.Equal(["one"], calls.ToArray());
    }

    [Fact]
    public async Task Routing_FlushPreservesFifoOrderAndSkipsSystemSessions()
    {
        var calls = new List<string>();
        using var routing = new AudioRoutingService((name, id) => calls.Add($"{name}:{id}"));
        routing.RouteAppsToDevice(["one.exe", "ONE", "SystemSounds", "two"], "{0.0.0.test}");
        routing.ResetAppToDefault("one");
        await routing.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["one:{0.0.0.test}", "two:{0.0.0.test}", "one:"], calls);
    }

    [Fact]
    public void PairedDesktopMic_ReplacesTheHeadsetButKeepsAnUnavailableDesktopPreference()
    {
        var cfg = new NovaSonicsConfig { MicDeviceId = "nova", MicDeviceName = "Arctis Nova 7" };
        Assert.True(DeviceSwitchService.RememberCaptureDevice(cfg, "desk", "Microphone (2- Array)", pairedDesktop: true));
        Assert.Equal("desk", cfg.MicDeviceId);
        Assert.Equal("Microphone (Array)", cfg.MicDeviceName);
        Assert.False(DeviceSwitchService.RememberCaptureDevice(cfg, "other", "Webcam", pairedDesktop: true));
        Assert.Equal("desk", cfg.MicDeviceId);
        Assert.True(DeviceSwitchService.RememberCaptureDevice(cfg, "other", "Webcam"));
        Assert.Equal("other", cfg.MicDeviceId);
    }

    [Fact]
    public void PairedMicrophone_PrefersIdThenNormalizedNameAndKeepsNovaSeparate()
    {
        List<AudioDeviceModel> microphones =
        [
            new() { Id = "nova", Name = "Headset (Nova 7)" },
            new() { Id = "first", Name = "Webcam" },
            new() { Id = "second", Name = "Microphone (2- Array)" },
            new() { Id = "third", Name = "Microphone (2- Array)" }
        ];
        Assert.Equal("nova", DeviceSwitchService.ChoosePairedMicrophone(microphones, true, "third", "Webcam")?.Id);
        Assert.Equal("third", DeviceSwitchService.ChoosePairedMicrophone(microphones, false, "THIRD", "Webcam")?.Id);
        Assert.Equal("second", DeviceSwitchService.ChoosePairedMicrophone(microphones, false, "old", "Microphone (Array)")?.Id);
        Assert.Equal("first", DeviceSwitchService.ChoosePairedMicrophone(microphones, false, "nova", null)?.Id);
        Assert.Null(DeviceSwitchService.ChoosePairedMicrophone([microphones[0]], false, null, null));
        Assert.Null(DeviceSwitchService.ChoosePairedMicrophone([microphones[1]], true, null, null));
    }

    [Fact]
    public void MixerCleanup_RequiresEvidenceOfSonarOrAMissingLocalDiscordVersion()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            string discord = root.CreateSubdirectory("Discord").FullName;
            System.IO.Directory.CreateDirectory(discord + @"\app-2.0.0");
            string pathRoot = System.IO.Path.GetPathRoot(discord) ?? string.Empty;
            string relativeDiscord = discord[pathRoot.Length..].TrimStart('\\');
            const string realRootMedia = @"{2}.\\?\root#media#0001#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\wave/00010001";

            Assert.False(DeviceSwitchService.IsStaleAudioEntry(@"ROOT#MEDIA#0000|Other virtual output", discord));
            Assert.True(DeviceSwitchService.IsStaleAudioEntry(@"ROOT#MEDIA#0001|SteelSeries Sonar - Game", discord));
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(realRootMedia, discord, _ => DeviceSwitchService.RootMediaStatus.OtherDevice));
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(realRootMedia, discord, _ => DeviceSwitchService.RootMediaStatus.Unknown));
            Assert.True(DeviceSwitchService.IsStaleAudioEntry(realRootMedia, discord, id => id == "0001" ? DeviceSwitchService.RootMediaStatus.Sonar : DeviceSwitchService.RootMediaStatus.OtherDevice));
            Assert.True(DeviceSwitchService.IsStaleAudioEntry(realRootMedia, discord, _ => DeviceSwitchService.RootMediaStatus.Missing));

            Assert.False(DeviceSwitchService.IsStaleAudioEntry(discord + @"\app-2.0.0\Discord.exe", discord));
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(discord + @"\app-tools\Discord.exe", discord));
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(@"D:\Different\Discord\app-1.0.0\Discord.exe", discord));
            Assert.True(DeviceSwitchService.IsStaleAudioEntry(discord + @"\app-1.0.0\Discord.exe", discord));

            // Real Windows PolicyConfig\PropertyStore entries use NT device paths (\Device\HarddiskVolumeN\...).
            string ntBase = @"{2}.\\?\hdaudio#func_01#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\elineout|\Device\HarddiskVolume3\";
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(ntBase + relativeDiscord + @"\app-2.0.0\Discord.exe%b{0}", discord));
            Assert.True(DeviceSwitchService.IsStaleAudioEntry(ntBase + relativeDiscord + @"\app-1.0.0\Discord.exe%b{0}", discord));
            Assert.False(DeviceSwitchService.IsStaleAudioEntry(ntBase + @"Different\Discord\app-1.0.0\Discord.exe%b{0}", discord));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void BuildPlaybackDevices_RenamedHeadsetRetainsItsIdentityWhenPoweredOff()
    {
        var renamed = new DeviceSwitchService.EndpointSnapshot("nova", "Office audio", "Arctis Nova 7", DeviceState.Active);
        var device = Assert.Single(DeviceSwitchService.BuildPlaybackDevices([renamed], "nova", false, [], []));
        Assert.True(device.IsDefault);
        Assert.False(device.IsOnline);
        Assert.True(device.IsNovaHeadset);
    }

    [Fact]
    public void EndpointFallback_RequiresUniqueIdentityBeforeReplacingAStoredId()
    {
        var a = new AudioDeviceModel { Id = "left", Name = "Speakers (USB)" };
        var b = new AudioDeviceModel { Id = "right", Name = "Speakers (2- USB)" };
        Assert.Null(DeviceSwitchService.ResolveEndpointWithFallback([a, b], "gone", a.Name, out bool healed));
        Assert.False(healed);
        Assert.Same(b, DeviceSwitchService.ResolveEndpointWithFallback([a, b], "right", a.Name, out healed));
        Assert.False(healed);
    }

    [Fact]
    public void SameNameEndpoints_SurviveEnumerationAndCollectionRefreshById()
    {
        const string name = "Speakers (USB Audio)";
        var outputs = DeviceSwitchService.BuildPlaybackDevices(
            [new("one", name, "USB", DeviceState.Active), new("two", name, "USB", DeviceState.Active),
             new("old", name, "USB", DeviceState.NotPresent)], "two", false, [], []);
        Assert.Equal(2, outputs.Count);
        Assert.Equal(["one", "two"], outputs.Select(d => d.Id));
        Assert.Equal("two", Assert.Single(outputs, d => d.IsDefault).Id);

        var target = new ObservableCollection<AudioDeviceModel>();
        CoreAudioHelper.SyncDeviceCollection(target, outputs);
        var first = target.Single(d => d.Id == "one");
        CoreAudioHelper.SyncDeviceCollection(target, [new() { Id = "one", Name = name, IsDefault = true }]);
        Assert.Same(first, Assert.Single(target));
        Assert.True(first.IsDefault);
    }

    [Fact]
    public void SameNameMicrophones_AreSeparateRows()
    {
        var target = new ObservableCollection<AudioDeviceModel>();
        CoreAudioHelper.SyncDeviceCollection(target,
            [new() { Id = "1", Name = "Mic" }, new() { Id = "2", Name = "Mic" }]);
        Assert.Equal(["1", "2"], target.Select(d => d.Id));
    }

    [Fact]
    public void WasapiSessionMixer_BuildSessionKey_UsesInstanceIdAndCleanFallbacks()
    {
        const string devId = "{0.0.0.00000000}.{dev-1}";

        string stableKey = WasapiSessionMixer.BuildSessionKey(devId, @"inst-guid-123", isSystemSounds: false, processId: 4242, occurrenceIndex: 0);
        string sysFallback = WasapiSessionMixer.BuildSessionKey(devId, null, isSystemSounds: true, processId: 0, occurrenceIndex: 1);
        string pidFallback = WasapiSessionMixer.BuildSessionKey(devId, "   ", isSystemSounds: false, processId: 4242, occurrenceIndex: 2);

        Assert.Equal($"{devId}|inst-guid-123", stableKey);
        Assert.Equal($"{devId}|sys|1", sysFallback);
        Assert.Equal($"{devId}|pid:4242|2", pidFallback);

        var seen = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        Assert.Equal(stableKey, WasapiSessionMixer.EnsureUniqueSessionKey(stableKey, seen));
        Assert.Equal($"{stableKey}#2", WasapiSessionMixer.EnsureUniqueSessionKey(stableKey, seen));
        Assert.Equal($"{stableKey}#3", WasapiSessionMixer.EnsureUniqueSessionKey(stableKey, seen));
    }

    private sealed record FakeTracked(string Key, long Epoch, int Pid, bool IsSys);
    private sealed record FakeCandidate(string Key, int Pid, bool IsSys);

    [Fact]
    public async Task Routing_CacheFollowsProcessesAcrossSessionsAndInvalidatesAfterResetOrRebind()
    {
        int clears = 0;
        using var routing = new AudioRoutingService((_, _) => throw new InvalidOperationException(), () => clears++);
        var cache = new WasapiSessionMixer.ProcessRouteCache();
        bool NeedsRoute(int pid = 10, string process = "chat", string device = "usb", long endpoint = 1)
        {
            cache.BeginPass(endpoint, routing.ResetVersion);
            bool result = cache.Update(pid, process, device);
            Assert.False(cache.Update(pid, process, device)); // second session
            cache.EndPass();
            return result;
        }
        Assert.True(NeedsRoute());
        Assert.False(NeedsRoute(process: "CHAT", device: "USB"));
        Assert.True(NeedsRoute(pid: 11)); // restart
        Assert.True(NeedsRoute()); // PID 10 was pruned
        Assert.True(NeedsRoute(process: "music")); // PID reuse
        Assert.True(NeedsRoute(process: "music", device: "desktop"));
        Assert.True(NeedsRoute());
        Assert.False(NeedsRoute());
        routing.ClearAllPersistedEndpoints();
        await routing.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, clears);
        Assert.True(NeedsRoute());
        Assert.False(NeedsRoute());
        Assert.True(NeedsRoute(endpoint: 2));
        cache.BeginPass(2, routing.ResetVersion);
        cache.EndPass(); // linked mode
        Assert.True(NeedsRoute(endpoint: 2));
    }

    [Fact]
    public void SplitRouting_PoweredOffReceiverStaysOutOfTheRenderCacheUntilOnline()
    {
        var receiver = new DeviceSwitchService.EndpointSnapshot("nova", "Office audio", "Arctis Nova 7", DeviceState.Active);
        var routes = new WasapiSessionMixer.ChannelRoutes(false, "desktop", "desktop", "monitor", "nova");
        foreach (bool powered in new[] { false, true, false })
        {
            var outputs = DeviceSwitchService.BuildPlaybackDevices([receiver], "desktop", powered, [], []);
            var online = outputs.Where(d => d.IsOnline).Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            online.Add("monitor");
            var ids = routes.RenderIds("desktop", online);
            Assert.Equal(powered ? "nova" : "desktop", routes.Resolve(AppChannel.Chat, ids, "desktop"));
            Assert.Equal("monitor", routes.Resolve(AppChannel.Media, ids, "desktop"));
            Assert.Equal("nova", routes.Chat);
        }
    }

    [Fact]
    public void SplitRouting_FollowsLiveMasterUntilTheConfiguredDeviceReturns()
    {
        var cfg = new NovaSonicsConfig
        {
            UseSameDeviceOnAllChannels = false, MasterDeviceId = "old", ChatDeviceId = "USB", MediaDeviceId = "monitor"
        };
        var routes = new WasapiSessionMixer.ChannelRoutes(cfg);
        var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "speakers", "monitor" };
        Assert.Equal("speakers", routes.Resolve(AppChannel.Master, online, "speakers"));
        Assert.Equal("speakers", routes.Resolve(AppChannel.Chat, online, "speakers"));
        Assert.Equal("monitor", routes.Resolve(AppChannel.Media, online, "speakers"));
        online.Add("usb");
        Assert.Equal("USB", routes.Resolve(AppChannel.Chat, online, "speakers"));
        cfg.UseSameDeviceOnAllChannels = true;
        Assert.Null(new WasapiSessionMixer.ChannelRoutes(cfg).Resolve(AppChannel.Chat, online, "speakers"));
    }

    [Fact]
    public void WasapiSessionMixer_ReconcileByKey_KeepsUnchangedAddsNewAndRemovesGone()
    {
        var existingChrome = new FakeTracked("dev|chrome-1", Epoch: 1, Pid: 100, IsSys: false);
        var existingDiscord = new FakeTracked("dev|discord-1", Epoch: 1, Pid: 200, IsSys: false);
        var existingSpotify = new FakeTracked("dev|spotify-1", Epoch: 1, Pid: 300, IsSys: false);

        var existing = new List<FakeTracked> { existingChrome, existingDiscord, existingSpotify };
        var index = existing.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
        var candidates = new[]
        {
            new FakeCandidate("DEV|CHROME-1", Pid: 100, IsSys: false),    // unchanged (case-insensitive key) -> kept
            new FakeCandidate("dev|discord-1", Pid: 201, IsSys: false),   // PID changed -> not reusable -> replaced
            new FakeCandidate("dev|vlc-1", Pid: 400, IsSys: false)        // brand new -> added
            // spotify-1 disappeared -> removed
        };

        var next = candidates.Select(c => index.TryGetValue(c.Key, out var e) &&
            WasapiSessionMixer.CanReuseSessionIdentity(e.Epoch, e.Pid, e.IsSys, currentEpoch: 1, c.Pid, c.IsSys)
            ? e : new FakeTracked(c.Key, 1, c.Pid, c.IsSys)).ToList();
        var removed = WasapiSessionMixer.ReconcileByKey(index, existing, next, static t => t.Key);

        Assert.Equal(3, index.Count);
        Assert.Equal(next, existing);
        Assert.Same(existingChrome, index["DEV|CHROME-1"]);
        Assert.Equal(201, index["dev|discord-1"].Pid);
        Assert.Equal(400, index["dev|vlc-1"].Pid);
        Assert.Equal([existingDiscord, existingSpotify], removed);
        Assert.Empty(WasapiSessionMixer.ReconcileByKey(index, existing, next, static t => t.Key));
        Assert.Equal(next, WasapiSessionMixer.ReconcileByKey(index, existing, [], static t => t.Key));
        Assert.Empty(index);
        Assert.Empty(existing);

        // Epoch bump invalidates reuse even if key/PID match
        Assert.False(WasapiSessionMixer.CanReuseSessionIdentity(1, 100, false, 2, 100, false));
    }

    [Fact]
    public void WasapiSessionMixer_SnapshotEqualityAndUiDispatchGating()
    {
        var a1 = new WasapiSessionMixer.SessionUiEntry("chrome", 100, "Google Chrome", AppChannel.Game, null);
        var b1 = new WasapiSessionMixer.SessionUiEntry("discord", 200, "Discord", AppChannel.Chat, null);

        // Order-independent equality
        Assert.True(WasapiSessionMixer.AreSessionSnapshotsEquivalent(new[] { a1, b1 }, new[] { b1, a1 }));

        // Channel change detected
        var a1Media = a1 with { Channel = AppChannel.Media };
        Assert.False(WasapiSessionMixer.AreSessionSnapshotsEquivalent(new[] { a1, b1 }, new[] { a1Media, b1 }));

        // PID change detected
        var b1NewPid = b1 with { ProcessId = 205 };
        Assert.False(WasapiSessionMixer.AreSessionSnapshotsEquivalent(new[] { a1, b1 }, new[] { a1, b1NewPid }));

        // Display name change detected
        var a1Renamed = a1 with { DisplayName = "Chrome Canary" };
        Assert.False(WasapiSessionMixer.AreSessionSnapshotsEquivalent(new[] { a1, b1 }, new[] { a1Renamed, b1 }));

        // Count change detected
        Assert.False(WasapiSessionMixer.AreSessionSnapshotsEquivalent(new[] { a1, b1 }, new[] { a1 }));

        // Hidden-tray UI dispatch gating
        Assert.False(WasapiSessionMixer.ShouldDispatchUiSnapshot(isActive: false, snapshotChanged: true, uiSyncPending: true));
        Assert.False(WasapiSessionMixer.ShouldDispatchUiSnapshot(isActive: true, snapshotChanged: false, uiSyncPending: false));
        Assert.True(WasapiSessionMixer.ShouldDispatchUiSnapshot(isActive: true, snapshotChanged: true, uiSyncPending: false));
        Assert.True(WasapiSessionMixer.ShouldDispatchUiSnapshot(isActive: true, snapshotChanged: false, uiSyncPending: true));
    }

    [Theory]
    [InlineData(true, AppChannel.Game, true)]
    [InlineData(true, AppChannel.Media, true)]
    [InlineData(true, AppChannel.Chat, true)]
    [InlineData(true, AppChannel.Master, false)]
    [InlineData(false, AppChannel.Game, false)]
    [InlineData(false, AppChannel.Media, false)]
    [InlineData(false, AppChannel.Chat, false)]
    public void WasapiSessionMixer_ShouldPollSessionPeak_SkipsInactiveAndMaster(bool isActive, AppChannel channel, bool expected)
    {
        Assert.Equal(expected, WasapiSessionMixer.ShouldPollSessionPeak(isActive, channel));
    }

    [Fact]
    public void BackgroundTimerIntervals_MatchPowerEfficiencyTargets()
    {
        Assert.Equal(33, WasapiSessionMixer.PeakPollIntervalMs);
        Assert.Equal(1000, WasapiSessionMixer.ActiveSessionRefreshIntervalMs);
        Assert.Equal(15000, WasapiSessionMixer.InactiveSessionRefreshIntervalMs);
        Assert.Equal(10000, DeviceSwitchService.WatchdogIntervalMs);
    }

    [Fact]
    public void HealChannelDeviceGuids_MatchesNormalizedNameAndAliases_WithoutOverridingLinkMode()
    {
        var cfg = new NovaSonicsConfig
        {
            UseSameDeviceOnAllChannels = false,
            MasterDeviceId = "{old-nova}",
            MasterDeviceName = "Headphones (Arctis Nova 7)",
            GameDeviceId = "{old-nova}",
            GameDeviceName = "Headphones (Arctis Nova 7)",
            MediaDeviceId = "{old-jbl}",
            MediaDeviceName = "Speakers (Bruno's JBL Flip 6)",
            ChatDeviceId = "{valid-speakers}",
            ChatDeviceName = "Speakers (Realtek)",
            MicDeviceId = "{old-mic}",
            MicDeviceName = "Microphone (Arctis Nova 7)"
        };

        var onlinePlayback = new List<AudioDeviceModel>
        {
            new() { Id = "{new-nova}", Name = "Headphones (2- Arctis Nova 7)", IsOnline = true },
            new()
            {
                Id = "{new-jbl}",
                Name = "Speakers (JBL Flip 6 de Daniel)",
                IsOnline = true,
                AliasNames = new[] { "Speakers (JBL Flip 6 de Daniel)", "Speakers (Bruno's JBL Flip 6)" }
            },
            new() { Id = "{valid-speakers}", Name = "Speakers (Realtek)", IsOnline = true }
        };
        var onlineCapture = new List<AudioDeviceModel>
        {
            new() { Id = "{new-mic}", Name = "Microphone (3- Arctis Nova 7)", IsOnline = true }
        };

        bool healed = DeviceSwitchService.HealChannelDeviceGuids(cfg, onlinePlayback, onlineCapture);

        Assert.True(healed);
        Assert.False(cfg.UseSameDeviceOnAllChannels); // Never auto-override!
        Assert.Equal("{new-nova}", cfg.MasterDeviceId);
        Assert.Equal("{new-nova}", cfg.GameDeviceId);
        Assert.Equal("{new-jbl}", cfg.MediaDeviceId);
        Assert.Equal("{valid-speakers}", cfg.ChatDeviceId);
        Assert.Equal("{new-mic}", cfg.MicDeviceId);
    }

    [Fact]
    public void AutoEqParser_IgnoresDisabledSlotsAndUsesLastDuplicateFrequency()
    {
        const string enabled = "Filter 1: ON PK Fc 1000 Hz Gain 4 dB Q 1";
        Assert.True(AutoEqParser.TryParse(enabled + "\nFilter 2: OFF None", out var apo, out _));
        Assert.Equal(4f, apo[5]);
        Assert.True(AutoEqParser.TryParse("GraphicEQ: 1000 2; 31 1; 1000 -3; 16000 5", out var graphic, out _));
        Assert.Equal(-3f, graphic[5]);
    }

    [Fact]
    public void AutoEqParser_AcceptsFilterSettingsHeadersAlongsideRealFilters()
    {
        const string export = """
            Filter Settings file
            Room EQ Wizard
            Filters: 2
            Filter 1: ON PK Fc 1000 Hz Gain 4 dB Q 1
            Filter 2: OFF None
            """;
        Assert.True(AutoEqParser.TryParse(export, out var bands, out var error), error);
        Assert.Equal(4f, bands[5]);
        Assert.False(AutoEqParser.TryParse(export + "\nFilter 3: ON PK Fc broken", out _, out _));
    }

    [Fact]
    public void AutoEqParser_InvalidEnabledFiltersCannotSilentlyFlattenTheEq()
    {
        const string off = "Filter 1: OFF PK Fc 250 Hz Gain 2 dB Q 1";
        Assert.True(AutoEqParser.TryParse(off, out var flat, out _));
        Assert.All(flat, v => Assert.Equal(0f, v));
        Assert.False(AutoEqParser.TryParse("Filter 1: ON PK Fc 250 Hz Gain 2 dB", out _, out _));
        Assert.False(AutoEqParser.TryParse(off + "\nFilter 2: ON PK Fc 0 Hz Gain 3 dB Q 1", out _, out _));
        Assert.False(AutoEqParser.TryParse(off + "\nFilter 2: ON PK Fc broken", out _, out _));
        Assert.False(AutoEqParser.TryParse("Filter 1: ON LS Fc 250 Hz Gain 3 dB Q bad", out _, out _));
    }

    [Fact]
    public void AutoEqParser_ParsesGraphicEq_WithLogFrequencyInterpolationClampingAndRounding()
    {
        const string graphicEq = "GraphicEQ: 20 12.0; 100 0.0; 1000 -4.2; 10000 3.3; 20000 -15.0";
        Assert.True(AutoEqParser.TryParse(graphicEq, out float[] bands, out string error));
        Assert.Equal(string.Empty, error);
        Assert.Equal(10, bands.Length);

        // At 1000 Hz exact match: -4.2 -> rounded to 0.5 dB step = -4.0 dB
        Assert.Equal(-4.0f, bands[5]);
        // At 31 Hz (between 20 and 100 in log10 space): log10(31/20)/log10(100/20) ~= 0.272 -> 12*(1-0.272)=8.73 -> 8.5 dB
        Assert.Equal(8.5f, bands[0]);
        // All bands strictly clamped to [-10, +10] in 0.5 dB steps
        Assert.All(bands, b =>
        {
            Assert.InRange(b, -10f, 10f);
            Assert.Equal(0f, System.MathF.Abs((b * 2f) - System.MathF.Round(b * 2f)), 4);
        });
    }

    [Fact]
    public void AutoEqParser_ParsesEqualizerApoFilters_BiquadResponseAndGuardsSizeAndErrors()
    {
        const string apo = """
            Preamp: -4.5 dB
            Filter 1: ON PK Fc 1000 Hz Gain 6.0 dB Q 1.41
            Filter 2: ON LS Fc 100 Hz Gain 4.0 dB Q 0.71
            Filter 3: ON HS Fc 8000 Hz Gain -3.0 dB Q 0.71
            Filter 4: OFF PK Fc 500 Hz Gain -10.0 dB Q 1.0
            """;

        Assert.True(AutoEqParser.TryParse(apo, out float[] bands, out string error));
        Assert.Equal(string.Empty, error);
        Assert.Equal(10, bands.Length);
        // 31 Hz deep in low shelf -> ~ +4.0 dB
        Assert.InRange(bands[0], 3.5f, 4.5f);
        // 1000 Hz center of +6 dB peaking filter -> ~ +6.0 dB
        Assert.InRange(bands[5], 5.5f, 6.5f);
        // 16000 Hz above 8 kHz high shelf -> ~ -3.0 dB
        Assert.InRange(bands[9], -3.5f, -2.0f);

        // Malformed / unsupported text fails cleanly
        Assert.False(AutoEqParser.TryParse("Not an EQ file at all", out _, out string badErr));
        Assert.NotEmpty(badErr);

        // Oversized (>256 KB) file rejected
        string tempFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NovaSonics_HugeAutoEq_" + System.IO.Path.GetRandomFileName() + ".txt");
        try
        {
            System.IO.File.WriteAllBytes(tempFile, new byte[AutoEqParser.MaxFileSizeBytes + 64]);
            Assert.False(AutoEqParser.TryParseFile(tempFile, out _, out string sizeErr));
            Assert.Contains("256 KB", sizeErr);
        }
        finally
        {
            try { System.IO.File.Delete(tempFile); } catch { }
        }
    }
}

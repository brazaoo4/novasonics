using System.Collections.Generic;
using System.Collections.ObjectModel;
using NAudio.CoreAudioApi;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.Services.Interop;
using Xunit;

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
    public void WasapiSessionMixer_ReconcileByKey_KeepsUnchangedAddsNewAndRemovesGone()
    {
        var existingChrome = new FakeTracked("dev|chrome-1", Epoch: 1, Pid: 100, IsSys: false);
        var existingDiscord = new FakeTracked("dev|discord-1", Epoch: 1, Pid: 200, IsSys: false);
        var existingSpotify = new FakeTracked("dev|spotify-1", Epoch: 1, Pid: 300, IsSys: false);

        var existing = new[] { existingChrome, existingDiscord, existingSpotify };
        var candidates = new[]
        {
            new FakeCandidate("DEV|CHROME-1", Pid: 100, IsSys: false),    // unchanged (case-insensitive key) -> kept
            new FakeCandidate("dev|discord-1", Pid: 201, IsSys: false),   // PID changed -> not reusable -> replaced
            new FakeCandidate("dev|vlc-1", Pid: 400, IsSys: false)        // brand new -> added
            // spotify-1 disappeared -> removed
        };

        var plan = WasapiSessionMixer.ReconcileByKey(
            existing,
            candidates,
            static e => e.Key,
            static c => c.Key,
            static (e, c) => WasapiSessionMixer.CanReuseSessionIdentity(e.Epoch, e.Pid, e.IsSys, currentEpoch: 1, c.Pid, c.IsSys));

        Assert.Single(plan.Kept);
        Assert.Same(existingChrome, plan.Kept[0].Existing);

        Assert.Equal(2, plan.Added.Count);
        Assert.Contains(plan.Added, c => c.Key == "dev|discord-1" && c.Pid == 201);
        Assert.Contains(plan.Added, c => c.Key == "dev|vlc-1");

        Assert.Equal(2, plan.Removed.Count);
        Assert.Contains(existingDiscord, plan.Removed);
        Assert.Contains(existingSpotify, plan.Removed);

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

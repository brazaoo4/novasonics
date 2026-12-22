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
}

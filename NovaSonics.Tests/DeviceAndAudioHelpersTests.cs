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
}

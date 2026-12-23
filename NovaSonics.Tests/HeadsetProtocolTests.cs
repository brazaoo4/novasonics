using NovaSonics.Services;
using Xunit;

namespace NovaSonics.Tests;

public sealed class HeadsetProtocolTests
{
    [Theory]
    [InlineData(0x2202, 0, 0)]
    [InlineData(0x2202, 2, 50)]
    [InlineData(0x2206, 4, 100)]
    [InlineData(0x227A, 5, 100)] // clamped
    [InlineData(0x22A1, 73, 73)] // Gen2 / Upgrade direct 1..100%
    [InlineData(0x227E, 100, 100)]
    [InlineData(0x229E, 140, 100)] // clamped
    public void DecodeBatteryPercent_HandlesLegacyAndGen2Scales(int pid, byte raw, int expected)
    {
        Assert.Equal(expected, ArctisNova7Device.DecodeBatteryPercent(pid, raw));
    }

    [Theory]
    [InlineData(100, 100, 0.0f)] // exact center
    [InlineData(96, 97, 0.0f)]   // both >= 95 snaps to 0
    [InlineData(50, 53, 0.0f)]   // within 5% deadzone snaps to 0
    [InlineData(100, 0, -1.0f)]  // full game
    [InlineData(0, 100, 1.0f)]   // full chat
    [InlineData(80, 30, -0.5f)]
    [InlineData(30, 80, 0.5f)]
    public void ComputeChatMixBalance_SnapsCenterDetentAndComputesRange(byte rawGame, byte rawChat, float expected)
    {
        Assert.Equal(expected, ArctisNova7Device.ComputeChatMixBalance(rawGame, rawChat), 3);
    }

    [Fact]
    public void BuildGen1EqPacket_Encodes10BandsCorrectly()
    {
        float[] bands = { -10f, 0f, 10f, 2.5f, -5f, float.NaN, 50f, -50f, 0.5f, -0.5f };
        byte[] pkt = ArctisNova7Device.BuildGen1EqPacket(bands);

        Assert.Equal(65, pkt.Length);
        Assert.Equal(0x00, pkt[0]);
        Assert.Equal(0x33, pkt[1]);
        Assert.Equal(0, pkt[2]);   // -10 dB -> 0
        Assert.Equal(20, pkt[3]);  // 0 dB -> 20
        Assert.Equal(40, pkt[4]);  // +10 dB -> 40
        Assert.Equal(25, pkt[5]);  // +2.5 dB -> 25
        Assert.Equal(10, pkt[6]);  // -5 dB -> 10
        Assert.Equal(20, pkt[7]);  // NaN -> 0 dB -> 20
        Assert.Equal(40, pkt[8]);  // clamped +10 dB -> 40
        Assert.Equal(0, pkt[9]);   // clamped -10 dB -> 0
        Assert.Equal(21, pkt[10]); // +0.5 dB -> 21
        Assert.Equal(19, pkt[11]); // -0.5 dB -> 19
    }

    [Fact]
    public void BuildGen2PeqPacket_PreservesConnectionTypeAndLittleEndianBiquads()
    {
        ushort[] freqs = { 32, 64, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
        byte[] types = { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 };
        float[] gains = { 5.0f, -3.5f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 12.0f };

        byte[] pkt = ArctisNova7Device.BuildGen2PeqPacket(0x00, freqs, types, gains);

        Assert.Equal(65, pkt.Length);
        Assert.Equal(0x00, pkt[0]);
        Assert.Equal(0x33, pkt[1]);
        Assert.Equal(0x00, pkt[2]); // 2.4G playback connection_type (never corrupts mic 0x02!)

        // Band 0: freq=32 (0x20, 0x00), type=1, gain=+50 (0x32), Q=1414 (0x86, 0x05)
        Assert.Equal(32, pkt[3] | (pkt[4] << 8));
        Assert.Equal(1, pkt[5]);
        Assert.Equal((sbyte)50, (sbyte)pkt[6]);
        Assert.Equal(1414, pkt[7] | (pkt[8] << 8));

        // Band 1: freq=64, gain=-35
        Assert.Equal(64, pkt[9] | (pkt[10] << 8));
        Assert.Equal((sbyte)-35, (sbyte)pkt[12]);

        // Band 9 (offset 3 + 54 = 57): freq=16000, gain=+120
        Assert.Equal(16000, pkt[57] | (pkt[58] << 8));
        Assert.Equal((sbyte)120, (sbyte)pkt[60]);
    }

    [Fact]
    public void BuildGen2PresetNamePacket_WritesOpcodeSlotAndNullTerminatedName()
    {
        byte[] pkt = ArctisNova7Device.BuildGen2PresetNamePacket(0x02, 0x00, "Flat");

        Assert.Equal(65, pkt.Length);
        Assert.Equal(0x00, pkt[0]);
        Assert.Equal(0xA7, pkt[1]);
        Assert.Equal(0x02, pkt[2]); // Mic PEQ slot
        Assert.Equal(0x00, pkt[3]);
        Assert.Equal((byte)'F', pkt[4]);
        Assert.Equal((byte)'l', pkt[5]);
        Assert.Equal((byte)'a', pkt[6]);
        Assert.Equal((byte)'t', pkt[7]);
        Assert.Equal(0x00, pkt[8]);
    }

    [Fact]
    public void StopAndDispose_AreIdempotentWhenOfflineAndIdle()
    {
        using var powerMonitor = new SystemPowerMonitor();
        using var device = new ArctisNova7Device(powerMonitor);

        device.Stop();
        device.Stop();
        Assert.False(device.Status.IsHeadsetOnline);
    }

    [Fact]
    public void SyncStreamReadTimeout_IsInfinite_ToAvoidTimeoutExceptionChurn()
    {
        Assert.Equal(System.Threading.Timeout.Infinite, ArctisNova7Device.SyncStreamReadTimeoutMs);
    }

    [Theory]
    [InlineData(0x2202, false)]
    [InlineData(0x2206, false)]
    [InlineData(0x220A, false)]
    [InlineData(0x227A, false)]
    [InlineData(0x0000, false)]
    [InlineData(0x22A1, true)]
    [InlineData(0x227E, true)]
    [InlineData(0x2298, true)]
    [InlineData(0x229E, true)]
    [InlineData(0x22A5, true)]
    [InlineData(0x22A7, true)]
    public void IsGen2PeqPid_DistinguishesGen1AndGen2UpgradeHardware(int pid, bool expected)
    {
        Assert.Equal(expected, ArctisNova7Device.IsGen2PeqPid(pid));
    }

    [Fact]
    public void Status0xB0_And_Sync0x52_KeepHardwareMicMuteConsistentAndParseBluetoothTelemetry()
    {
        using var powerMonitor = new SystemPowerMonitor();
        using var device = new ArctisNova7Device(powerMonitor);
        device.Status.IsDeviceConnected = true;

        // 0xB0 response: [0]=0x00, [1]=0xB0, [2]=0x03(online), [3]=82%, [4]=0x03(discharging),
        // [5]=100(game), [6]=100(chat), [7]=0, [8]=1(BT On), [9]=2(Mute game), [10]=1(mic muted)
        byte[] statusMuted = new byte[65];
        statusMuted[1] = 0xB0;
        statusMuted[2] = 0x03;
        statusMuted[3] = 82;
        statusMuted[4] = 0x03;
        statusMuted[5] = 100;
        statusMuted[6] = 100;
        statusMuted[8] = 1;
        statusMuted[9] = 2;
        statusMuted[10] = 1;

        Assert.True(device.ApplyStatusResponse(statusMuted, suppressPowerEvent: true));
        Assert.True(device.Status.IsHardwareMicMuted);
        Assert.True(device.Status.HasBluetoothTelemetry);
        Assert.Equal(1, device.Status.BluetoothPowerDefault);
        Assert.Equal("On", device.Status.BluetoothPowerDefaultText);
        Assert.Equal(2, device.Status.BluetoothCallDefault);
        Assert.Equal("Mute game", device.Status.BluetoothCallDefaultText);

        // 0x52 micStatusEvent: payload[3] = micEnabled (1 = unmuted, 0 = muted)
        int statusUpdates = 0;
        device.StatusUpdated += (_, _) => statusUpdates++;

        byte[] syncUnmuted = new byte[65];
        syncUnmuted[1] = 0x52;
        syncUnmuted[3] = 1; // micEnabled = 1 -> not muted
        device.ProcessSyncEventPacket(syncUnmuted);
        Assert.False(device.Status.IsHardwareMicMuted);
        Assert.Equal(1, statusUpdates);

        byte[] syncMuted = new byte[65];
        syncMuted[1] = 0x52;
        syncMuted[3] = 0; // micEnabled = 0 -> muted
        device.ProcessSyncEventPacket(syncMuted);
        Assert.True(device.Status.IsHardwareMicMuted);
        Assert.Equal(2, statusUpdates);

        // 0xB0 offline clears hardware mic mute while preserving BT telemetry readback (0=Off, 1=-12 dB)
        byte[] statusOffline = new byte[65];
        statusOffline[1] = 0xB0;
        statusOffline[2] = 0x02;
        statusOffline[3] = 53;
        statusOffline[5] = 100;
        statusOffline[6] = 100;
        statusOffline[8] = 0;
        statusOffline[9] = 1;
        statusOffline[10] = 1;

        Assert.False(device.ApplyStatusResponse(statusOffline, suppressPowerEvent: true));
        Assert.False(device.Status.IsHardwareMicMuted);
        Assert.Equal("Off", device.Status.BluetoothPowerDefaultText);
        Assert.Equal("-12 dB", device.Status.BluetoothCallDefaultText);
    }

    [Fact]
    public void BuildGen2PeqPacketForTarget_EncodesBluetoothAndMicrophoneTargetsCorrectly()
    {
        float[] gains = { 4.0f, 2.0f, 0f, -1.5f, 0f, 1.0f, 0f, 0f, -2.0f, 3.5f };

        byte[] btPkt = ArctisNova7Device.BuildGen2PeqPacketForTarget(NovaSonics.Models.EqualizerTarget.Bluetooth, gains);
        Assert.Equal(0x33, btPkt[1]);
        Assert.Equal(0x01, btPkt[2]); // Bluetooth connection_type
        Assert.Equal(32, btPkt[3] | (btPkt[4] << 8));
        Assert.Equal(1, btPkt[5]); // Peaking
        Assert.Equal((sbyte)40, (sbyte)btPkt[6]);
        Assert.Equal(1, btPkt[59]); // Band 9 Peaking

        byte[] micPkt = ArctisNova7Device.BuildGen2PeqPacketForTarget(NovaSonics.Models.EqualizerTarget.Microphone, gains);
        Assert.Equal(0x33, micPkt[1]);
        Assert.Equal(0x02, micPkt[2]); // Microphone connection_type
        Assert.Equal(31, micPkt[3] | (micPkt[4] << 8));
        Assert.Equal(4, micPkt[5]); // Low Shelf (4) on band 0
        Assert.Equal((sbyte)40, (sbyte)micPkt[6]);
        Assert.Equal(62, micPkt[9] | (micPkt[10] << 8));
        Assert.Equal(1, micPkt[11]); // Peaking (1) on middle bands
        Assert.Equal(16000, micPkt[57] | (micPkt[58] << 8));
        Assert.Equal(5, micPkt[59]); // High Shelf (5) on band 9
        Assert.Equal((sbyte)35, (sbyte)micPkt[60]);
    }
}

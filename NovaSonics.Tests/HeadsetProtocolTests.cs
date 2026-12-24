using System.IO;
using NovaSonics.Models;
using NovaSonics.Services;
using Xunit;

namespace NovaSonics.Tests;

public sealed class HeadsetProtocolTests
{
    [Fact]
    public void CommandResponse_RespectsReportLengthAndRejectsMismatchedOpcodes()
    {
        using var incomplete = new MemoryStream([0]);
        Assert.Null(ArctisNova7Device.ReadCommandResponse(incomplete, 0xB0));
        using var shortReport = new MemoryStream([0, 0x20, 7]);
        Assert.Equal(new byte[] { 0, 0x20, 7 }, ArctisNova7Device.ReadCommandResponse(shortReport, 0x20));

        var stale = new byte[65];
        stale[1] = 0xA0;
        using var retry = new MemoryStream([.. stale, 0, 0xB0, 3, 60]);
        Assert.Equal(new byte[] { 0, 0xB0, 3, 60 }, ArctisNova7Device.ReadCommandResponse(retry, 0xB0));
        using var mismatch = new MemoryStream([.. stale, .. stale]);
        Assert.Null(ArctisNova7Device.ReadCommandResponse(mismatch, 0xB0));
    }

    [Fact]
    public async Task Writes_CoalesceByTargetAndExplicitSaveCommitsOnce()
    {
        var calls = new List<string>();
        using var queue = new HeadsetWriteQueue(_ => { calls.Add("flash"); return true; });
        var old = queue.Enqueue(0x33, _ => { calls.Add("old"); return true; });
        var latest = queue.Enqueue(0x33, _ => { calls.Add("wireless"); return true; });
        var mic = queue.Enqueue(0x33, _ => { calls.Add("mic"); return true; }, EqualizerTarget.Microphone);
        var failed = queue.Enqueue(0x37, _ => false);
        Assert.True(queue.FlushAndCommit());
        Assert.False(await old);
        Assert.True(await latest);
        Assert.True(await mic);
        Assert.False(await failed);
        Assert.False(queue.FlushAndCommit());
        Assert.Equal(["wireless", "mic", "flash"], calls);
    }

    [Fact]
    public async Task Writes_DisconnectCancelsQueuedAndInFlightWorkWithoutCommitting()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        int commits = 0;
        using var queue = new HeadsetWriteQueue(_ => ++commits > 0);
        var inFlight = queue.Enqueue(0x33, _ =>
        {
            started.TrySetResult();
            return release.Task.Wait(timeout);
        });
        try
        {
            await started.Task.WaitAsync(timeout);
            var pending = queue.Enqueue(0x39, _ => true);
            queue.Clear();
            Assert.False(await pending.WaitAsync(timeout));
        }
        finally { release.TrySetResult(); }
        Assert.False(await inFlight.WaitAsync(timeout));
        Assert.False(queue.FlushAndCommit());
        queue.Dispose();
        Assert.False(await queue.Enqueue(0x33, _ => true));
        Assert.Equal(0, commits);
    }

    [Fact]
    public async Task Writes_DisconnectCancelsTheCommandDuringFirmwareSpacing()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new HeadsetWriteQueue(_ => throw new InvalidOperationException("Unexpected flash"));
        bool sent = false;
        var queued = queue.Enqueue(0x33, token =>
        {
            entered.TrySetResult();
            if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3))) return false;
            return sent = true;
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        queue.Clear();
        Assert.False(await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(sent);
    }

    [Fact]
    public async Task Writes_FailedFlashCanBeRetriedWithoutResendingTheRegister()
    {
        int attempts = 0, writes = 0;
        using var queue = new HeadsetWriteQueue(_ => ++attempts == 2);
        var queued = queue.Enqueue(0x39, _ => ++writes == 1);
        Assert.False(queue.FlushAndCommit());
        Assert.True(await queued);
        Assert.True(queue.FlushAndCommit());
        Assert.False(queue.FlushAndCommit());
        Assert.Equal(1, writes);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task Writes_DisconnectDuringFlashInvalidatesItsResult()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        using var queue = new HeadsetWriteQueue(_ =>
        {
            entered.TrySetResult();
            return release.Task.Wait(timeout);
        });
        var queued = queue.Enqueue(0x39, _ => true);
        var flush = Task.Run(() => queue.FlushAndCommit());
        try
        {
            await entered.Task.WaitAsync(timeout);
            Assert.True(await queued);
            queue.Clear();
        }
        finally { release.TrySetResult(); }
        Assert.False(await flush.WaitAsync(timeout));
        Assert.False(queue.FlushAndCommit());
    }

    [Fact]
    public async Task Writes_ShutdownRejectsNewEditsAndDisconnectCanStillCancelTheFinalCommit()
    {
        var committing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new HeadsetWriteQueue(token =>
        {
            committing.SetResult();
            return !token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
        });
        var queued = queue.Enqueue(0x33, _ => true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var exit = Task.Run(() => queue.FlushOnExit(timeout.Token));
        await committing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await queued);
        Assert.False(await queue.Enqueue(0x37, _ => true));
        queue.Clear();
        Assert.False(await exit.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(queue.FlushAndCommit());
    }

    [Fact]
    public async Task Writes_LateManualSaveCannotRetryAfterTheFinalExitAttempt()
    {
        int attempts = 0;
        using var queue = new HeadsetWriteQueue(_ => ++attempts > 1);
        var queued = queue.Enqueue(0x39, _ => true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.False(queue.FlushOnExit(timeout.Token));
        Assert.True(await queued);
        // A Save task scheduled before Stop may only get the writer after exit's flush.
        Assert.False(queue.FlushAndCommit());
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task Writes_ConcurrentWriteDuringExplicitSaveIsDrainedAndCommitted()
    {
        var calls = new List<string>();
        HeadsetWriteQueue? queue = null;
        Task<bool>? concurrent = null;
        queue = new HeadsetWriteQueue(_ => { calls.Add("flash"); return true; });
        try
        {
            var first = queue.Enqueue(0x33, _ =>
            {
                calls.Add("eq");
                concurrent = queue.Enqueue(0x39, _ => { calls.Add("sidetone"); return true; });
                return true;
            });
            Assert.True(queue.FlushAndCommit());
            Assert.True(await first);
            Assert.NotNull(concurrent);
            Assert.True(await concurrent!);
            Assert.Equal(["eq", "sidetone", "flash"], calls);
            Assert.False(queue.FlushAndCommit());
        }
        finally { queue.Dispose(); }
    }

    [Fact]
    public async Task Writes_TimerCommitsOnlySuccessfulBatches()
    {
        var flash = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var queue = new HeadsetWriteQueue(_ => flash.TrySetResult());
        var failed = queue.Enqueue(0x33, _ => false);
        Assert.False(queue.FlushAndCommit());
        Assert.False(await failed);
        Assert.False(flash.Task.IsCompleted);
        Assert.True(await queue.Enqueue(0x39, _ => true).WaitAsync(TimeSpan.FromSeconds(5)));
        await flash.Task.WaitAsync(TimeSpan.FromSeconds(7));
        Assert.False(queue.FlushAndCommit());
    }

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
    public void EqProtocol_UpgradeReceiverCannotInterpretAGraphicGainAsTheMicTarget()
    {
        float[] bands = [-9, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var wireless = EqualizerTarget.Wireless24G;
        var gen1 = Assert.Single(ArctisNova7Device.BuildEqualizerPackets(0x2202, wireless, bands));
        Assert.Equal(0x02, gen1[2]); // -9 dB in Gen 1, but microphone bank on Gen 2.
        Assert.Empty(ArctisNova7Device.BuildEqualizerPackets(0x2202, EqualizerTarget.Microphone, bands));
        Assert.Empty(ArctisNova7Device.BuildEqualizerPackets(0, wireless, bands));
        Assert.Empty(ArctisNova7Device.BuildEqualizerPackets(0x22A1, (EqualizerTarget)99, bands));
        var upgrade = ArctisNova7Device.BuildEqualizerPackets(0x22A1, wireless, bands);
        Assert.Equal(new byte[] { 0xA7, 0x33, 0x27 }, upgrade.Select(p => p[1]));
        Assert.Equal(0x00, upgrade[0][2]);
        Assert.Equal(0x00, upgrade[1][2]);
        var reset = ArctisNova7Device.BuildEqualizerPackets(0x22A1, EqualizerTarget.Microphone, new float[10], reset: true);
        Assert.Equal(ArctisNova7Device.BuildGen2PresetNamePacket(0x02, 0, "Flat"), reset[0]);
        Assert.Equal(0x02, reset[1][2]);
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
    public void StartupStatus_FollowedByTheSameInterruptDoesNotSignalANewConnection()
    {
        using var device = new ArctisNova7Device(); // Packet parsing only; no HID discovery.
        var changes = new List<bool>();
        device.PowerStateChanged += (_, online) => changes.Add(online);
        byte[] online = [0, 0xB0, 3, 60, 0, 100, 100, 0];
        Assert.True(device.ApplyStatusResponse(online, suppressPowerEvent: true));
        device.ProcessSyncEventPacket([0, 0xB9, 3]);
        device.ProcessSyncEventPacket([0, 0xB7, 61]);
        Assert.True(device.ApplyStatusResponse(online));
        Assert.Empty(changes);
        device.ProcessSyncEventPacket([0, 0xB9, 2]);
        device.ProcessSyncEventPacket([0, 0xB9, 2]);
        Assert.False(device.Status.IsHeadsetOnline);
        device.ProcessSyncEventPacket([0, 0xB7, 62]);
        device.ProcessSyncEventPacket([0, 0xB9, 3]);
        Assert.True(device.Status.IsHeadsetOnline);
        Assert.Equal([false, true], changes);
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

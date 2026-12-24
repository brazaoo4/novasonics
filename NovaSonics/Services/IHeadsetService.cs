using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public interface IHeadsetService : IDisposable
    {
        HeadsetStatusModel Status { get; }

        event EventHandler<HeadsetStatusModel>? StatusUpdated;
        event EventHandler<float>? ChatMixChanged;
        event EventHandler<bool>? PowerStateChanged; // true = online, false = offline
        event EventHandler? SettingsSyncedFromDevice;

        void Start();
        [SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "C#-only desktop application; no cross-language VB consumers.")]
        void Stop();
        void NotifyDeviceTopologyChanged();

        Task SetSidetoneAsync(int level);
        Task SetInactiveTimerAsync(int minutes);
        Task SetMicMuteBrightnessAsync(int level);
        Task SetMicVolumeLevelAsync(int level);
        Task SetVolumeLimiterAsync(bool enabled);
        Task<bool> SetEqualizerBandsAsync(float[] bands, EqualizerTarget target = EqualizerTarget.Wireless24G);
        Task<bool> CommitToFlashAsync();
        Task ResetMicrophoneDspAndGainAsync();
    }
}

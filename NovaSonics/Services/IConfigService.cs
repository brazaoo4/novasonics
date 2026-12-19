using System;
using System.Threading;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public interface IConfigService : IDisposable
    {
        Lock SyncRoot { get; }
        NovaSonicsConfig Config { get; }
        event EventHandler? ConfigImported;
        event EventHandler<bool>? UseSameDeviceOnAllChannelsChanged;
        event EventHandler<bool>? GlobalHotkeysEnabledChanged;

        void NotifyUseSameDeviceChanged(bool value);
        void NotifyGlobalHotkeysEnabledChanged(bool value);
        void Load();
        void Save();
        void SaveImmediate();
        bool ExportConfig(string filePath);
        bool ImportConfig(string filePath);
    }
}

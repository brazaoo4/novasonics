using System;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    public interface IConfigService : IDisposable
    {
        object SyncRoot { get; }
        NovaSonicsConfig Config { get; }
        event EventHandler? ConfigImported;
        event EventHandler<bool>? UseSameDeviceOnAllChannelsChanged;

        void NotifyUseSameDeviceChanged(bool value);
        void Load();
        void Save();
        void SaveImmediate();
        bool ExportConfig(string filePath);
        bool ImportConfig(string filePath);
    }
}

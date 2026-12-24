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
        event EventHandler? HotkeyBindingsChanged;

        void NotifyUseSameDeviceChanged(bool value);
        void NotifyGlobalHotkeysEnabledChanged(bool value);
        void NotifyHotkeyBindingsChanged();
        void Load();
        void Save(bool mixerChange = false);
        void SaveImmediate();
        bool ExportConfig(string filePath);
        bool ImportConfig(string filePath);
    }
}

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using NovaSonics.Models;

namespace NovaSonics.Services
{
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(NovaSonicsConfig))]
    [JsonSerializable(typeof(HotkeyBinding))]
    internal sealed partial class NovaSonicsJsonContext : JsonSerializerContext
    {
    }

    public class ConfigService : IConfigService
    {
        private readonly Lock _fileLock = new();
        private readonly string _configDirectory;
        private readonly string _configFilePath;
        private readonly string _backupFilePath;
        private readonly System.Threading.Timer _saveDebounceTimer;
        private long? _saveDueAt;
        private bool _pendingMixerSave;
        private bool _canBackUpPrimary;
        private bool _settingsUnavailable;
        private bool _disposed;

        public Lock SyncRoot => _fileLock;
        internal bool SettingsUnavailable => _settingsUnavailable;
        public NovaSonicsConfig Config { get; private set; } = new();
        public event EventHandler? ConfigImported;
        public event EventHandler<bool>? UseSameDeviceOnAllChannelsChanged;
        public event EventHandler<bool>? GlobalHotkeysEnabledChanged;
        public event EventHandler? HotkeyBindingsChanged;

        public void NotifyUseSameDeviceChanged(bool value)
        {
            UseSameDeviceOnAllChannelsChanged?.Invoke(this, value);
        }

        public void NotifyGlobalHotkeysEnabledChanged(bool value)
        {
            GlobalHotkeysEnabledChanged?.Invoke(this, value);
        }

        public void NotifyHotkeyBindingsChanged()
        {
            HotkeyBindingsChanged?.Invoke(this, EventArgs.Empty);
        }

        public ConfigService()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaSonics"))
        {
        }

        internal ConfigService(string configDirectory)
        {
            _configDirectory = configDirectory;
            _configFilePath = Path.Combine(_configDirectory, "config.json");
            _backupFilePath = Path.Combine(_configDirectory, "config.bak.json");
            _saveDebounceTimer = new System.Threading.Timer(_ => SaveIfDue(), null, Timeout.Infinite, Timeout.Infinite);
            Load();
        }

        private static NovaSonicsConfig? ReadConfig(string path, out bool unavailable, long maxBytes = long.MaxValue)
        {
            unavailable = false;
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length == 0 || file.Length > maxBytes) return null;
                using var reader = new StreamReader(file);
                var type = NovaSonicsJsonContext.Default.NovaSonicsConfig;
                using var document = JsonDocument.Parse(reader.ReadToEnd());
                var root = document.RootElement;
                // System.Text.Json otherwise accepts any unrelated object as a factory reset.
                if (root.ValueKind != JsonValueKind.Object || !type.Properties.Any(p => root.TryGetProperty(p.Name, out _)))
                    return null;
                var config = root.Deserialize(type);
                config?.ValidateAndSanitize();
                return config;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unavailable = true;
                return null;
            }
        }

        public void Load()
        {
            lock (_fileLock)
            {
                _saveDueAt = null;
                var primary = ReadConfig(_configFilePath, out _settingsUnavailable);
                _canBackUpPrimary = primary != null;
                // A sharing violation is not evidence of corruption. Leave the file
                // untouched until a successful reload (or the next launch).
                if (_settingsUnavailable)
                {
                    Config.ValidateAndSanitize();
                    return;
                }
                if (primary != null)
                {
                    Config = primary;
                    return;
                }

                if (File.Exists(_configFilePath))
                {
                    try
                    {
                        string corrupt = Path.Combine(_configDirectory, $"config.corrupt.{DateTime.UtcNow:yyyyMMddHHmmssfff}.json");
                        File.Copy(_configFilePath, corrupt);
                    }
                    catch { }
                }

                // A failed swap can leave the newest valid settings in the temporary file.
                string tmpFile = _configFilePath + ".tmp";
                if (ReadConfig(tmpFile, out bool pendingUnavailable) is { } pending)
                {
                    Config = pending;
                    try
                    {
                        File.Move(tmpFile, _configFilePath, overwrite: true);
                        _canBackUpPrimary = true;
                    }
                    catch (Exception ex) { App.LogCrash("ConfigService.Recover", ex); }
                    return;
                }

                var backup = ReadConfig(_backupFilePath, out bool backupUnavailable);
                if (backup == null && (pendingUnavailable || backupUnavailable))
                {
                    // A fresh primary would hide the only recovery copy on the next launch.
                    _settingsUnavailable = true;
                    Config.ValidateAndSanitize();
                    return;
                }
                Config = backup ?? new NovaSonicsConfig();
                if (backup == null) Config.ValidateAndSanitize();
                Save();
            }
        }

        public void Save(bool mixerChange = false)
        {
            lock (_fileLock)
            {
                if (_disposed || _settingsUnavailable) return;
                // Preserve the mixer's one-second quiet period plus the usual 150 ms
                // debounce. A slider drag must not postpone another setting's save.
                long now = Environment.TickCount64;
                if (mixerChange && !_pendingMixerSave && _saveDueAt.HasValue) return;
                _pendingMixerSave = mixerChange;
                int delay = mixerChange ? 1150 : 150;
                _saveDueAt = now + delay;
                _saveDebounceTimer.Change(delay, Timeout.Infinite);
            }
        }

        private void SaveIfDue()
        {
            lock (_fileLock)
            {
                if (_disposed || _saveDueAt is not long due) return;
                long remaining = due - Environment.TickCount64;
                if (remaining > 0) _saveDebounceTimer.Change(remaining, Timeout.Infinite);
                else SaveImmediate();
            }
        }

        public void SaveImmediate()
        {
            lock (_fileLock)
            {
                if (_disposed || _settingsUnavailable) return;
                _saveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
                try
                {
                    Directory.CreateDirectory(_configDirectory);
                    Config.ValidateAndSanitize();
                    string tmpFile = _configFilePath + ".tmp";

                    byte[] data = JsonSerializer.SerializeToUtf8Bytes(Config, NovaSonicsJsonContext.Default.NovaSonicsConfig);
                    var primary = new FileInfo(_configFilePath);
                    // Closing the window after a debounced save should keep the last
                    // distinct backup and avoid another synchronous disk flush.
                    if (_canBackUpPrimary && primary.Exists && primary.Length == data.Length &&
                        data.AsSpan().SequenceEqual(File.ReadAllBytes(_configFilePath)))
                    {
                        if (!File.Exists(_backupFilePath)) File.Copy(_configFilePath, _backupFilePath);
                        _saveDueAt = null;
                        return;
                    }

                    using (var fs = new FileStream(tmpFile, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        fs.Write(data);
                        fs.Flush(true);
                    }

                    if (_canBackUpPrimary && File.Exists(_configFilePath))
                    {
                        try { File.Copy(_configFilePath, _backupFilePath, overwrite: true); } catch { }
                    }

                    File.Move(tmpFile, _configFilePath, overwrite: true);
                    _canBackUpPrimary = true;
                    _saveDueAt = null;
                }
                catch (Exception ex)
                {
                    App.LogCrash("ConfigService.SaveImmediate", ex);
                }
            }
        }

        public void Dispose()
        {
            lock (_fileLock)
            {
                if (_disposed) return;
                if (_saveDueAt.HasValue) SaveImmediate();
                _disposed = true;
                _saveDebounceTimer.Dispose();
            }
            GC.SuppressFinalize(this);
        }

        public bool ExportConfig(string filePath)
        {
            lock (_fileLock)
            {
                try
                {
                    Config.ValidateAndSanitize();
                    string json = JsonSerializer.Serialize(Config, NovaSonicsJsonContext.Default.NovaSonicsConfig);
                    File.WriteAllText(filePath, json);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        public bool ImportConfig(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || filePath.Contains('\0')) return false;
            var imported = ReadConfig(filePath, out _, 2 * 1024 * 1024);
            if (imported == null) return false;
            lock (_fileLock)
            {
                if (_disposed || _settingsUnavailable) return false;
                Config = imported;
                Save();
            }

            try { ConfigImported?.Invoke(this, EventArgs.Empty); }
            catch (Exception ex) { App.LogCrash("ConfigService.ConfigImported", ex); }
            return true;
        }
    }
}

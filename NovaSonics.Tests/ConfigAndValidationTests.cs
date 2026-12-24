using System;
using System.IO;
using System.Linq;
using NovaSonics.Models;
using NovaSonics.Services;
using Xunit;

namespace NovaSonics.Tests;

public sealed class ConfigAndValidationTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"SomeOtherApp":"settings"}""")]
    public void Import_RejectsUnrelatedJsonWithoutReplacingExistingSettings(string json)
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            string path = Path.Combine(dir.FullName, "other.json");
            File.WriteAllText(path, json);
            using var config = new ConfigService(dir.FullName);
            config.Config.GameVolume = .34f;
            Assert.False(config.ImportConfig(path));
            Assert.Equal(.34f, config.Config.GameVolume);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SaveImmediate_UnchangedExitKeepsLastDistinctBackup()
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            using var config = new ConfigService(dir.FullName);
            config.Config.GameVolume = .34f;
            config.SaveImmediate();
            config.Config.GameVolume = .52f;
            config.SaveImmediate();
            config.SaveImmediate();
            Assert.Contains("0.34", File.ReadAllText(Path.Combine(dir.FullName, "config.bak.json")));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Load_LockedPrimaryIsNotOverwrittenWithDefaultsOnExit()
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            string primary = Path.Combine(dir.FullName, "config.json");
            const string original = """{"GameVolume":0.31}""";
            File.WriteAllText(primary, original);
            using var exclusive = File.Open(primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var config = new ConfigService(dir.FullName);
            exclusive.Dispose();
            config.SaveImmediate();
            Assert.Equal(original, File.ReadAllText(primary));
            config.Load();
            Assert.Equal(.31f, config.Config.GameVolume);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Recovery_UnavailableBackupDoesNotGetHiddenByNewDefaults()
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            string backup = Path.Combine(dir.FullName, "config.bak.json");
            File.WriteAllText(backup, """{"GameVolume":0.41}""");
            using (var locked = File.Open(backup, FileMode.Open, FileAccess.Read, FileShare.None))
            using (var config = new ConfigService(dir.FullName))
            {
                config.SaveImmediate();
                Assert.False(File.Exists(Path.Combine(dir.FullName, "config.json")));
            }
            using var recovered = new ConfigService(dir.FullName);
            Assert.Equal(.41f, recovered.Config.GameVolume);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Dispose_FlushesPendingSettingsWithoutRotatingTheSameDataTwice(bool mixerChange)
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            using (var config = new ConfigService(dir.FullName))
            {
                config.Config.GameVolume = .23f;
                config.SaveImmediate();
                config.Config.GameVolume = .82f;
                config.Save(mixerChange);
            }
            using var reload = new ConfigService(dir.FullName);
            Assert.Equal(.82f, reload.Config.GameVolume);
            Assert.Contains("0.23", File.ReadAllText(Path.Combine(dir.FullName, "config.bak.json")));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true, 0.8f)]
    [InlineData(false, 0.3f)]
    public void Recovery_TriesEachCopyAndNeverRotatesCorruptionIntoBackup(bool validTemp, float expected)
    {
        var dir = Directory.CreateTempSubdirectory("NovaSonics_");
        try
        {
            string primary = Path.Combine(dir.FullName, "config.json");
            string backup = Path.Combine(dir.FullName, "config.bak.json");
            const string goodBackup = """{"GameVolume":0.3}""";
            File.WriteAllText(primary, "{bad");
            File.WriteAllText(primary + ".tmp", validTemp ? """{"GameVolume":0.8}""" : "{bad");
            File.WriteAllText(backup, goodBackup);

            using var config = new ConfigService(dir.FullName);
            Assert.Equal(expected, config.Config.GameVolume);
            config.SaveImmediate();
            using var reload = new ConfigService(dir.FullName);
            Assert.Equal(expected, reload.Config.GameVolume);
            if (!validTemp) Assert.Equal(goodBackup, File.ReadAllText(backup));
            Assert.Single(dir.GetFiles("config.corrupt.*.json"));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Assignments_DeduplicateProcessCasingBeforeMixerSnapshot()
    {
        var config = new NovaSonicsConfig
        {
            AppChannelAssignments = new() { ["Game"] = "game", ["GAME"] = "media", ["AudioDG.exe"] = "chat" }
        };
        config.ValidateAndSanitize();
        Assert.Single(config.AppChannelAssignments);
        Assert.Equal("media", config.AppChannelAssignments["game"]);
        config.AppChannelAssignments["GaMe"] = "master";
        Assert.Single(config.AppChannelAssignments);
    }

    [Fact]
    public void ValidateAndSanitize_ClampsBoundsAndHealsCorruptValues()
    {
        var cfg = new NovaSonicsConfig
        {
            MasterVolume = 99f,
            GameVolume = -5f,
            MediaVolume = float.NaN,
            ChatVolume = float.PositiveInfinity,
            MicVolume = float.NegativeInfinity,
            ChatMixBalance = -42f,
            BatteryAlertThreshold = 2,
            DismissedUpdateVersion = "  v2.3.0  ",
            SidetoneLevel = 99,
            InactiveTimerMinutes = 999,
            MicMuteBrightness = -3,
            HardwareMicVolume = 0,
            EqualizerBands = new float[] { 1f, 2f }, // invalid length != 10
            EqualizerPreset = "   ",
            PriorityDevices = null!,
            ExcludedDevices = null!,
            ChannelEqualizerBands = new()
            {
                ["Game"] = new float[] { 15f, -20f, float.NaN, 0f, 0f, 0f, 0f, 0f, 0f, 0f },
                ["Broken"] = new float[] { 1f, 2f },
                [""] = new float[10]
            },
            ChannelEqualizerPresets = null!,
            AppChannelAssignments = new()
            {
                ["audiodg"] = "game",
                ["audiodg.exe"] = "game",
                ["discord"] = "chat"
            }
        };

        cfg.ValidateAndSanitize();

        Assert.Equal(1.0f, cfg.MasterVolume);
        Assert.Equal(0.0f, cfg.GameVolume);
        Assert.Equal(1.0f, cfg.MediaVolume);
        Assert.Equal(1.0f, cfg.ChatVolume);
        Assert.Equal(1.0f, cfg.MicVolume);
        Assert.Equal(-1.0f, cfg.ChatMixBalance);

        Assert.Equal(5, cfg.BatteryAlertThreshold);
        Assert.Equal("2.3.0", cfg.DismissedUpdateVersion);
        Assert.Equal(3, cfg.SidetoneLevel);
        Assert.Equal(255, cfg.InactiveTimerMinutes);
        Assert.Equal(0, cfg.MicMuteBrightness);
        Assert.Equal(7, cfg.HardwareMicVolume);

        Assert.Equal(10, cfg.EqualizerBands.Length);
        Assert.Equal("Flat", cfg.EqualizerPreset);
        Assert.NotNull(cfg.PriorityDevices);
        Assert.NotNull(cfg.ExcludedDevices);
        Assert.NotNull(cfg.ChannelEqualizerPresets);

        Assert.Single(cfg.ChannelEqualizerBands);
        Assert.Equal(10.0f, cfg.ChannelEqualizerBands["Game"][0]);
        Assert.Equal(-10.0f, cfg.ChannelEqualizerBands["Game"][1]);
        Assert.Equal(0.0f, cfg.ChannelEqualizerBands["Game"][2]);

        Assert.False(cfg.AppChannelAssignments.ContainsKey("audiodg"));
        Assert.False(cfg.AppChannelAssignments.ContainsKey("audiodg.exe"));
        Assert.Equal("chat", cfg.AppChannelAssignments["discord"]);
        Assert.True(cfg.GlobalHotkeysEnabled);
        Assert.Null(cfg.LaunchAtStartup);
    }

    [Fact]
    public void ValidateAndSanitize_DeduplicatesNormalizedPriorityAndExcludedDevices()
    {
        var cfg = new NovaSonicsConfig
        {
            PriorityDevices = new()
            {
                "Headphones (Arctis Nova 7)",
                "Speakers (Realtek(R) Audio)",
                "Headphones (2- Arctis Nova 7)",
                "speakers (realtek(r) audio)"
            },
            ExcludedDevices = new()
            {
                "Monitor (NVIDIA High Definition Audio)",
                "Monitor (3 - NVIDIA High Definition Audio)"
            }
        };

        cfg.ValidateAndSanitize();

        Assert.Equal(new[] { "Headphones (Arctis Nova 7)", "Speakers (Realtek(R) Audio)" }, cfg.PriorityDevices);
        Assert.Equal(new[] { "Monitor (NVIDIA High Definition Audio)" }, cfg.ExcludedDevices);
    }

    [Fact]
    public void ConfigService_AtomicSave_CorruptRecovery_And_ImportGuards()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "NovaSonics_Test_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            using (var svc = new ConfigService(tempDir))
            {
                lock (svc.SyncRoot)
                {
                    svc.Config.MasterVolume = 0.65f;
                    svc.Config.BatteryAlertThreshold = 25;
                    svc.Config.LaunchAtStartup = false;
                    svc.Config.GlobalHotkeysEnabled = false;
                }
                svc.SaveImmediate();
            }

            // Reload from persisted config.json
            using (var svc2 = new ConfigService(tempDir))
            {
                Assert.Equal(0.65f, svc2.Config.MasterVolume, 3);
                Assert.Equal(25, svc2.Config.BatteryAlertThreshold);
                Assert.False(svc2.Config.LaunchAtStartup);
                Assert.False(svc2.Config.GlobalHotkeysEnabled);

                // Export and import round-trip
                string exportFile = Path.Combine(tempDir, "backup.json");
                Assert.True(svc2.ExportConfig(exportFile));

                bool importedEventFired = false;
                svc2.ConfigImported += (_, _) => importedEventFired = true;

                lock (svc2.SyncRoot) { svc2.Config.MasterVolume = 0.1f; }
                Assert.True(svc2.ImportConfig(exportFile));
                Assert.True(importedEventFired);
                Assert.Equal(0.65f, svc2.Config.MasterVolume, 3);

                // Reject >2 MB import
                string oversized = Path.Combine(tempDir, "huge.json");
                File.WriteAllBytes(oversized, new byte[(2 * 1024 * 1024) + 16]);
                Assert.False(svc2.ImportConfig(oversized));

                // Second SaveImmediate creates config.bak.json
                svc2.SaveImmediate();
            }

            // Corrupt primary config.json -> must preserve corrupt file and recover from config.bak.json
            string configPath = Path.Combine(tempDir, "config.json");
            File.WriteAllText(configPath, "{ invalid json !!!");

            using (var svc3 = new ConfigService(tempDir))
            {
                Assert.Equal(0.65f, svc3.Config.MasterVolume, 3);
                Assert.True(Directory.GetFiles(tempDir, "config.corrupt.*.json").Length >= 1);
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ValidateAndSanitize_SanitizesPresetsPerDeviceVolumesAndHotkeys_AndMigratesLegacyJson()
    {
        var cfg = new NovaSonicsConfig
        {
            SelectedEqualizerProfile = "media",
            CustomEqualizerPresets = new()
            {
                ["My FPS"] = new float[] { 12f, -15f, float.NaN, 0f, 0f, 0f, 0f, 0f, 0f, 2.5f },
                ["Flat"] = new float[10], // built-in name must be rejected
                ["Broken"] = new float[] { 1f, 2f }
            },
            TargetEqualizerBands = new()
            {
                ["Bluetooth"] = new float[] { 15f, -15f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f },
                ["Bad"] = new float[] { 1f }
            },
            DeviceMasterVolumes = new()
            {
                ["Headphones (2- Arctis Nova 7)"] = 1.4f,
                ["Speakers (Realtek)"] = -0.3f,
                ["   "] = 0.5f
            },
            GameDeviceName = "  Headphones (3- Arctis Nova 7) ",
            HotkeyBindings = new()
            {
                [HotkeyActions.PreviousDevice] = new HotkeyBinding { Modifiers = 0, VirtualKey = 0x26 }, // no modifier -> cleared
                [HotkeyActions.NextDevice] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl, VirtualKey = 0x4E }, // valid Ctrl+N
                [HotkeyActions.VolumeUp] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl, VirtualKey = 0x4E }, // duplicate -> cleared
                [HotkeyActions.ToggleMasterMute] = new HotkeyBinding { Modifiers = 0, VirtualKey = 0 } // explicitly cleared
                // VolumeDown & ToggleMicMute missing -> migrated to defaults!
            }
        };

        cfg.ValidateAndSanitize();

        Assert.Equal("Media", cfg.SelectedEqualizerProfile);
        Assert.Single(cfg.CustomEqualizerPresets);
        Assert.True(cfg.CustomEqualizerPresets.ContainsKey("My FPS"));
        Assert.Equal(10f, cfg.CustomEqualizerPresets["My FPS"][0]);
        Assert.Equal(-10f, cfg.CustomEqualizerPresets["My FPS"][1]);
        Assert.Equal(0f, cfg.CustomEqualizerPresets["My FPS"][2]);

        Assert.Single(cfg.TargetEqualizerBands);
        Assert.Equal(10f, cfg.TargetEqualizerBands["Bluetooth"][0]);
        Assert.Equal(-10f, cfg.TargetEqualizerBands["Bluetooth"][1]);

        Assert.True(cfg.TryGetRememberedDeviceVolume("Headphones (Arctis Nova 7)", out float novaVol));
        Assert.Equal(1.0f, novaVol);
        Assert.True(cfg.TryGetRememberedDeviceVolume("Speakers (Realtek)", out float spkVol));
        Assert.Equal(0.0f, spkVol);
        Assert.Equal("Headphones (Arctis Nova 7)", cfg.GameDeviceName);

        Assert.NotNull(cfg.HotkeyBindings);
        Assert.Equal(6, cfg.HotkeyBindings!.Count);
        Assert.True(cfg.HotkeyBindings[HotkeyActions.PreviousDevice].IsEmpty);
        Assert.Equal("Ctrl+N", cfg.HotkeyBindings[HotkeyActions.NextDevice].ToDisplayString());
        Assert.True(cfg.HotkeyBindings[HotkeyActions.VolumeUp].IsEmpty);
        Assert.Equal("Ctrl+Alt+Minus", cfg.HotkeyBindings[HotkeyActions.VolumeDown].ToDisplayString());
        Assert.True(cfg.HotkeyBindings[HotkeyActions.ToggleMasterMute].IsEmpty);
        Assert.Equal("Ctrl+Alt+Shift+M", cfg.HotkeyBindings[HotkeyActions.ToggleMicMute].ToDisplayString());

        // Legacy JSON backup without any new properties deserializes cleanly with defaults
        string tempDir = Path.Combine(Path.GetTempPath(), "NovaSonics_Legacy_" + Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);
        try
        {
            File.WriteAllText(Path.Combine(tempDir, "config.json"), """{"MasterVolume":0.55,"EqualizerPreset":"Flat","UseSameDeviceOnAllChannels":false}""");
            using var svc = new ConfigService(tempDir);
            Assert.Equal(0.55f, svc.Config.MasterVolume, 3);
            Assert.False(svc.Config.UseSameDeviceOnAllChannels);
            Assert.Equal("Game", svc.Config.SelectedEqualizerProfile);
            Assert.True(svc.Config.RememberVolumePerDevice);
            Assert.True(svc.Config.ShowHotkeyNotifications);
            Assert.Null(svc.Config.DismissedUpdateVersion);
            Assert.Equal("Ctrl+Alt+Shift+M", svc.Config.HotkeyBindings![HotkeyActions.ToggleMicMute].ToDisplayString());
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}

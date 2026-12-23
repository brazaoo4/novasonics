using System.Collections.Generic;

namespace NovaSonics.Models
{
    public class NovaSonicsConfig
    {
        public float MasterVolume { get; set; } = 1.0f;
        public float GameVolume { get; set; } = 1.0f;
        public float MediaVolume { get; set; } = 1.0f;
        public float ChatVolume { get; set; } = 1.0f;
        public float MicVolume { get; set; } = 1.0f;

        public bool MasterMuted { get; set; }
        public bool GameMuted { get; set; }
        public bool MediaMuted { get; set; }
        public bool ChatMuted { get; set; }
        public bool MicMuted { get; set; }

        public float ChatMixBalance { get; set; }

        public int BatteryAlertThreshold { get; set; } = 30; // 30% default

        public int SidetoneLevel { get; set; } = 1; // 0=Off, 1=Low, 2=Med, 3=High
        public int InactiveTimerMinutes { get; set; } = 30; // 0, 5, 15, 30, 60
        public int MicMuteBrightness { get; set; } = 2; // 0=Off, 1=Low, 2=Med, 3=High
        public int HardwareMicVolume { get; set; } = 7; // 1..7 hardware mic level
        public bool VolumeLimiterEnabled { get; set; } = true; // 0=105dB max, 1=99dB max

        public float[] EqualizerBands { get; set; } = new float[10] { 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f }; // 10 bands (-10 to +10 dB)
        public string EqualizerPreset { get; set; } = "Flat";
        public string SelectedEqualizerProfile { get; set; } = "Game";
        public Dictionary<string, float[]> CustomEqualizerPresets { get; set; } = new();
        public Dictionary<string, float[]> TargetEqualizerBands { get; set; } = new();
        public Dictionary<string, string> TargetEqualizerPresets { get; set; } = new();

        public bool AutoSwitchEnabled { get; set; } = true;
        public bool AutoSwitchAtBoot { get; set; } = true;
        public bool AutoSwitchOnPowerOff { get; set; } = true;
        public bool UseSameDeviceOnAllChannels { get; set; } = true;
        public bool RememberVolumePerDevice { get; set; } = true;
        public bool StartMinimizedToTray { get; set; } = true;
        public bool? LaunchAtStartup { get; set; }
        public bool GlobalHotkeysEnabled { get; set; } = true;
        public bool ShowHotkeyNotifications { get; set; } = true;
        public string? DismissedUpdateVersion { get; set; }
        public Dictionary<string, HotkeyBinding>? HotkeyBindings { get; set; }

        public Dictionary<string, float> DeviceMasterVolumes { get; set; } = new();


        public List<string> PriorityDevices { get; set; } = new()
        {
            "Headphones (Arctis Nova 7)"
        };

        public List<string> ExcludedDevices { get; set; } = new();

        public string? MasterDeviceId { get; set; }
        public string? GameDeviceId { get; set; }
        public string? MediaDeviceId { get; set; }
        public string? ChatDeviceId { get; set; }
        public string? MicDeviceId { get; set; }

        public string? MasterDeviceName { get; set; }
        public string? GameDeviceName { get; set; }
        public string? MediaDeviceName { get; set; }
        public string? ChatDeviceName { get; set; }
        public string? MicDeviceName { get; set; }

        public Dictionary<string, float[]> ChannelEqualizerBands { get; set; } = new();
        public Dictionary<string, string> ChannelEqualizerPresets { get; set; } = new();

        public Dictionary<string, string> AppChannelAssignments { get; set; } = new(); // processName -> channel ("game", "media", "chat", "master")

        public void ValidateAndSanitize()
        {
            MasterVolume = System.Math.Clamp(float.IsFinite(MasterVolume) ? MasterVolume : 1.0f, 0.0f, 1.0f);
            GameVolume = System.Math.Clamp(float.IsFinite(GameVolume) ? GameVolume : 1.0f, 0.0f, 1.0f);
            MediaVolume = System.Math.Clamp(float.IsFinite(MediaVolume) ? MediaVolume : 1.0f, 0.0f, 1.0f);
            ChatVolume = System.Math.Clamp(float.IsFinite(ChatVolume) ? ChatVolume : 1.0f, 0.0f, 1.0f);
            MicVolume = System.Math.Clamp(float.IsFinite(MicVolume) ? MicVolume : 1.0f, 0.0f, 1.0f);
            ChatMixBalance = System.Math.Clamp(float.IsFinite(ChatMixBalance) ? ChatMixBalance : 0.0f, -1.0f, 1.0f);

            BatteryAlertThreshold = System.Math.Clamp(BatteryAlertThreshold, 5, 90);
            DismissedUpdateVersion = string.IsNullOrWhiteSpace(DismissedUpdateVersion)
                ? null
                : DismissedUpdateVersion.Trim().TrimStart('v', 'V');
            SidetoneLevel = System.Math.Clamp(SidetoneLevel, 0, 3);
            InactiveTimerMinutes = System.Math.Clamp(InactiveTimerMinutes, 0, 255);
            MicMuteBrightness = System.Math.Clamp(MicMuteBrightness, 0, 3);
            if (HardwareMicVolume <= 0 || HardwareMicVolume > 7)
            {
                HardwareMicVolume = 7;
            }

            if (EqualizerBands == null || EqualizerBands.Length != 10)
            {
                EqualizerBands = new float[10];
            }
            else
            {
                for (int i = 0; i < 10; i++)
                {
                    EqualizerBands[i] = System.Math.Clamp(float.IsFinite(EqualizerBands[i]) ? EqualizerBands[i] : 0f, -10.0f, 10.0f);
                }
            }

            if (string.IsNullOrWhiteSpace(EqualizerPreset))
            {
                EqualizerPreset = "Flat";
            }

            SelectedEqualizerProfile = NormalizeEqualizerProfile(SelectedEqualizerProfile);

            PriorityDevices ??= new List<string>();
            PriorityDevices.RemoveAll(string.IsNullOrWhiteSpace);
            DeduplicateDeviceNames(PriorityDevices);

            ExcludedDevices ??= new List<string>();
            ExcludedDevices.RemoveAll(string.IsNullOrWhiteSpace);
            DeduplicateDeviceNames(ExcludedDevices);

            ChannelEqualizerBands = SanitizeBandDictionary(ChannelEqualizerBands, rejectBuiltInNames: false);
            ChannelEqualizerPresets ??= new Dictionary<string, string>();
            CustomEqualizerPresets = SanitizeBandDictionary(CustomEqualizerPresets, rejectBuiltInNames: true);
            TargetEqualizerBands = SanitizeBandDictionary(TargetEqualizerBands, rejectBuiltInNames: false);
            TargetEqualizerPresets ??= new Dictionary<string, string>();

            SanitizeDeviceMasterVolumes();
            MasterDeviceName = NormalizeOptionalDeviceName(MasterDeviceName);
            GameDeviceName = NormalizeOptionalDeviceName(GameDeviceName);
            MediaDeviceName = NormalizeOptionalDeviceName(MediaDeviceName);
            ChatDeviceName = NormalizeOptionalDeviceName(ChatDeviceName);
            MicDeviceName = NormalizeOptionalDeviceName(MicDeviceName);

            SanitizeHotkeyBindings();

            AppChannelAssignments ??= new Dictionary<string, string>();
            AppChannelAssignments.Remove("audiodg");
            AppChannelAssignments.Remove("audiodg.exe");
        }

        private static readonly HashSet<string> BuiltInPresetNames = new(System.StringComparer.OrdinalIgnoreCase)
        {
            "Flat",
            "Custom",
            "Smiley (FPS)",
            "Deep Bass",
            "Music Bass",
            "Focus / Footsteps",
            "Movie Immersion",
            "Vocal Clarity",
            "Voice Clarity",
            "Warm Voice",
            "Deep Voice",
            "Podcast / Broadcast",
            "Broadcast"
        };

        public static bool IsBuiltInEqualizerPreset(string? name) =>
            !string.IsNullOrWhiteSpace(name) && BuiltInPresetNames.Contains(name.Trim());

        private static string NormalizeEqualizerProfile(string? profile)
        {
            if (string.IsNullOrWhiteSpace(profile)) return "Game";
            return profile.Trim() switch
            {
                var p when p.Equals("Game", System.StringComparison.OrdinalIgnoreCase) => "Game",
                var p when p.Equals("Media", System.StringComparison.OrdinalIgnoreCase) => "Media",
                var p when p.Equals("Voice", System.StringComparison.OrdinalIgnoreCase) => "Voice",
                var p when p.Equals("Chat", System.StringComparison.OrdinalIgnoreCase) => "Voice",
                var p when p.Equals("Custom", System.StringComparison.OrdinalIgnoreCase) => "Custom",
                _ => "Game"
            };
        }

        private static Dictionary<string, float[]> SanitizeBandDictionary(Dictionary<string, float[]>? source, bool rejectBuiltInNames)
        {
            var result = new Dictionary<string, float[]>(System.StringComparer.OrdinalIgnoreCase);
            if (source == null) return result;

            foreach (var kvp in source)
            {
                string key = kvp.Key?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key) || kvp.Value == null || kvp.Value.Length != 10)
                {
                    continue;
                }
                if (rejectBuiltInNames && IsBuiltInEqualizerPreset(key))
                {
                    continue;
                }

                float[] clamped = new float[10];
                for (int i = 0; i < 10; i++)
                {
                    float raw = float.IsFinite(kvp.Value[i]) ? kvp.Value[i] : 0f;
                    clamped[i] = System.Math.Clamp(raw, -10.0f, 10.0f);
                }
                result[key] = clamped;
            }
            return result;
        }

        private static string? NormalizeOptionalDeviceName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(name);
            return string.IsNullOrEmpty(normalized) ? null : normalized;
        }

        private void SanitizeDeviceMasterVolumes()
        {
            var sanitized = new Dictionary<string, float>(System.StringComparer.OrdinalIgnoreCase);
            if (DeviceMasterVolumes != null)
            {
                foreach (var kvp in DeviceMasterVolumes)
                {
                    string normalized = Services.DeviceSwitchService.NormalizeDeviceName(kvp.Key);
                    if (string.IsNullOrEmpty(normalized)) continue;
                    float vol = float.IsFinite(kvp.Value) ? System.Math.Clamp(kvp.Value, 0.0f, 1.0f) : 1.0f;
                    sanitized[normalized] = vol;
                }
            }
            DeviceMasterVolumes = sanitized;
        }

        public bool TryGetRememberedDeviceVolume(string? deviceName, out float volume)
        {
            volume = 0f;
            if (!RememberVolumePerDevice || string.IsNullOrWhiteSpace(deviceName) || DeviceMasterVolumes == null)
            {
                return false;
            }

            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(deviceName);
            if (string.IsNullOrEmpty(normalized)) return false;

            if (DeviceMasterVolumes.TryGetValue(normalized, out float exact))
            {
                volume = System.Math.Clamp(float.IsFinite(exact) ? exact : 1.0f, 0.0f, 1.0f);
                return true;
            }

            foreach (var kvp in DeviceMasterVolumes)
            {
                if (Services.DeviceSwitchService.NormalizedDeviceNameEquals(kvp.Key, normalized))
                {
                    volume = System.Math.Clamp(float.IsFinite(kvp.Value) ? kvp.Value : 1.0f, 0.0f, 1.0f);
                    return true;
                }
            }

            return false;
        }

        public bool SetRememberedDeviceVolume(string? deviceName, float volume)
        {
            if (!RememberVolumePerDevice || string.IsNullOrWhiteSpace(deviceName)) return false;
            string normalized = Services.DeviceSwitchService.NormalizeDeviceName(deviceName);
            if (string.IsNullOrEmpty(normalized)) return false;

            float clamped = System.Math.Clamp(float.IsFinite(volume) ? volume : 1.0f, 0.0f, 1.0f);
            DeviceMasterVolumes ??= new Dictionary<string, float>(System.StringComparer.OrdinalIgnoreCase);

            string? existingKey = null;
            foreach (var key in DeviceMasterVolumes.Keys)
            {
                if (Services.DeviceSwitchService.NormalizedDeviceNameEquals(key, normalized))
                {
                    existingKey = key;
                    break;
                }
            }

            if (existingKey != null && !string.Equals(existingKey, normalized, System.StringComparison.Ordinal))
            {
                DeviceMasterVolumes.Remove(existingKey);
            }

            if (DeviceMasterVolumes.TryGetValue(normalized, out float prev) && System.MathF.Abs(prev - clamped) < 0.001f)
            {
                return false;
            }

            DeviceMasterVolumes[normalized] = clamped;
            return true;
        }

        private void SanitizeHotkeyBindings()
        {
            var defaults = HotkeyActions.CreateDefaults();
            var sanitized = new Dictionary<string, HotkeyBinding>(System.StringComparer.OrdinalIgnoreCase);
            var used = new List<HotkeyBinding>();

            foreach (var action in HotkeyActions.OrderedKeys)
            {
                HotkeyBinding? raw = null;
                bool hasEntry = false;
                if (HotkeyBindings != null)
                {
                    foreach (var kvp in HotkeyBindings)
                    {
                        if (string.Equals(kvp.Key, action, System.StringComparison.OrdinalIgnoreCase))
                        {
                            raw = kvp.Value;
                            hasEntry = true;
                            break;
                        }
                    }
                }

                HotkeyBinding candidate = hasEntry
                    ? (raw?.Clone() ?? new HotkeyBinding())
                    : defaults[action].Clone();

                if (!candidate.IsEmpty)
                {
                    candidate.Modifiers &= HotkeyBinding.ModMask;
                    if (!candidate.IsValid)
                    {
                        candidate = new HotkeyBinding();
                    }
                    else if (used.Exists(u => u.Matches(candidate)))
                    {
                        candidate = new HotkeyBinding();
                    }
                    else
                    {
                        used.Add(candidate);
                    }
                }

                sanitized[action] = candidate;
            }

            HotkeyBindings = sanitized;
        }

        private static void DeduplicateDeviceNames(List<string> names)
        {
            if (names.Count <= 1) return;

            var seenNormalized = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            int writeIdx = 0;
            for (int i = 0; i < names.Count; i++)
            {
                string trimmed = names[i].Trim();
                string normalized = Services.DeviceSwitchService.NormalizeDeviceName(trimmed);
                if (string.IsNullOrEmpty(normalized)) continue;
                if (seenNormalized.Add(normalized))
                {
                    names[writeIdx++] = trimmed;
                }
            }

            if (writeIdx < names.Count)
            {
                names.RemoveRange(writeIdx, names.Count - writeIdx);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace NovaSonics.Models
{
    public static class HotkeyActions
    {
        public const string PreviousDevice = "PreviousDevice";
        public const string NextDevice = "NextDevice";
        public const string VolumeUp = "VolumeUp";
        public const string VolumeDown = "VolumeDown";
        public const string ToggleMasterMute = "ToggleMasterMute";
        public const string ToggleMicMute = "ToggleMicMute";

        public static readonly string[] OrderedKeys =
        {
            PreviousDevice,
            NextDevice,
            VolumeUp,
            VolumeDown,
            ToggleMasterMute,
            ToggleMicMute
        };

        public static string GetDisplayName(string actionKey) => actionKey switch
        {
            PreviousDevice => "Previous output",
            NextDevice => "Next output",
            VolumeUp => "Volume up 5%",
            VolumeDown => "Volume down 5%",
            ToggleMasterMute => "Toggle master mute",
            ToggleMicMute => "Toggle mic mute",
            _ => actionKey
        };

        public static Dictionary<string, HotkeyBinding> CreateDefaults() => new(StringComparer.OrdinalIgnoreCase)
        {
            [PreviousDevice] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0x26 }, // Up
            [NextDevice] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0x28 }, // Down
            [VolumeUp] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0xBB }, // OemPlus
            [VolumeDown] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0xBD }, // OemMinus
            [ToggleMasterMute] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt, VirtualKey = 0x4D }, // M
            [ToggleMicMute] = new HotkeyBinding { Modifiers = HotkeyBinding.ModControl | HotkeyBinding.ModAlt | HotkeyBinding.ModShift, VirtualKey = 0x4D } // Ctrl+Alt+Shift+M
        };
    }

    public sealed class HotkeyBinding
    {
        public const uint ModAlt = 0x0001;
        public const uint ModControl = 0x0002;
        public const uint ModShift = 0x0004;
        public const uint ModWin = 0x0008;
        public const uint ModMask = ModAlt | ModControl | ModShift | ModWin;

        public uint Modifiers { get; set; }
        public uint VirtualKey { get; set; }

        public bool IsEmpty => VirtualKey == 0;

        public bool IsValid =>
            VirtualKey != 0 &&
            (Modifiers & ModMask) != 0 &&
            !IsModifierVirtualKey(VirtualKey);

        public HotkeyBinding Clone() => new() { Modifiers = Modifiers & ModMask, VirtualKey = VirtualKey };

        public bool Matches(HotkeyBinding? other) =>
            other != null &&
            !IsEmpty &&
            !other.IsEmpty &&
            (Modifiers & ModMask) == (other.Modifiers & ModMask) &&
            VirtualKey == other.VirtualKey;

        public static bool IsModifierVirtualKey(uint vk) => vk is
            0x10 or 0x11 or 0x12 or // VK_SHIFT, VK_CONTROL, VK_MENU
            0x5B or 0x5C or         // VK_LWIN, VK_RWIN
            0xA0 or 0xA1 or         // VK_LSHIFT, VK_RSHIFT
            0xA2 or 0xA3 or         // VK_LCONTROL, VK_RCONTROL
            0xA4 or 0xA5;           // VK_LMENU, VK_RMENU

        public static bool IsModifierKey(Key key) => key is
            Key.LeftCtrl or Key.RightCtrl or
            Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or
            Key.LWin or Key.RWin or
            Key.System;

        public static uint ToWin32Modifiers(ModifierKeys modifiers)
        {
            uint mod = 0;
            if ((modifiers & ModifierKeys.Control) != 0) mod |= ModControl;
            if ((modifiers & ModifierKeys.Alt) != 0) mod |= ModAlt;
            if ((modifiers & ModifierKeys.Shift) != 0) mod |= ModShift;
            if ((modifiers & ModifierKeys.Windows) != 0) mod |= ModWin;
            return mod;
        }

        public static string FormatKeyName(uint vk) => vk switch
        {
            0x26 => "Up",
            0x28 => "Down",
            0x25 => "Left",
            0x27 => "Right",
            0xBB => "Plus",
            0xBD => "Minus",
            0x20 => "Space",
            0x09 => "Tab",
            0x0D => "Enter",
            0x08 => "Backspace",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0xBC => "Comma",
            0xBE => "Period",
            0xBF => "Slash",
            0xBA => "Semicolon",
            0xDE => "Quote",
            0xDB => "OpenBracket",
            0xDD => "CloseBracket",
            0xDC => "Backslash",
            0xC0 => "Tilde",
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
            >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",
            0x6A => "Num*",
            0x6B => "Num+",
            0x6D => "Num-",
            0x6E => "Num.",
            0x6F => "Num/",
            _ => KeyInterop.KeyFromVirtualKey((int)vk) is Key k and not Key.None ? k.ToString() : $"0x{vk:X2}"
        };

        public static string FormatDisplayKeySymbol(uint vk) => vk switch
        {
            0x26 => "↑",
            0x28 => "↓",
            0x25 => "←",
            0x27 => "→",
            0xBB => "+",
            0xBD => "−",
            _ => FormatKeyName(vk)
        };

        public string ToDisplayString()
        {
            if (IsEmpty) return "Not set";
            var parts = new List<string>(5);
            if ((Modifiers & ModControl) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
            if ((Modifiers & ModShift) != 0) parts.Add("Shift");
            if ((Modifiers & ModWin) != 0) parts.Add("Win");
            parts.Add(FormatKeyName(VirtualKey));
            return string.Join("+", parts);
        }

        public IReadOnlyList<string> ToKeycaps()
        {
            if (IsEmpty) return Array.Empty<string>();
            var parts = new List<string>(5);
            if ((Modifiers & ModControl) != 0) parts.Add("Ctrl");
            if ((Modifiers & ModAlt) != 0) parts.Add("Alt");
            if ((Modifiers & ModShift) != 0) parts.Add("Shift");
            if ((Modifiers & ModWin) != 0) parts.Add("Win");
            parts.Add(FormatDisplayKeySymbol(VirtualKey));
            return parts;
        }
    }
}

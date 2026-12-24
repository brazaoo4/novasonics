# NovaSonics 🎧

[![GitHub Release](https://img.shields.io/github/v/release/brazaoo4/novasonics?color=00E5FF&logo=github)](https://github.com/brazaoo4/novasonics/releases)
[![Build & Release](https://img.shields.io/github/actions/workflow/status/brazaoo4/novasonics/release.yml?logo=github&label=build)](https://github.com/brazaoo4/novasonics/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6.svg)](https://microsoft.com)
[![Framework](https://img.shields.io/badge/.NET-10.0%20WPF-512BD4.svg)](https://dotnet.microsoft.com/)
[![Interop](https://img.shields.io/badge/Audio%20Routing-100%25%20Native%20WinRT%20COM-00E5FF.svg)](docs/ARCHITECTURE.md)

**NovaSonics** is a Windows audio mixer and hardware controller for the **SteelSeries Arctis Nova 7** wireless headset family. It runs in the system tray and works independently of SteelSeries GG and Sonar.

---

## ⚡ Why NovaSonics?

- **Direct audio control.** NovaSonics uses Windows Core Audio (WASAPI and WinRT) and communicates with the headset transceiver over USB HID. It installs no virtual audio drivers.
- **Lower background activity.** Hiding the mixer pauses the 33 ms peak meters and slows periodic session checks from 1 second to 15 seconds. Headset events, audio notifications, device checks and scheduled updates continue in the tray.
- **Local settings.** Audio controls work offline. Settings live in `%APPDATA%\NovaSonics`; the updater contacts GitHub for releases.

See the [application audit](docs/AUDIT_2026-12-24.md) for measured costs of common operations, test results and checks that still need hardware.

---

## 📸 Application Showcase

| 🎚️ Multi-Channel Volume Mixer | 🎛️ 10-Band Hardware DAC Parametric EQ |
| :---: | :---: |
| ![Volume Mixer](docs/screenshots/01_mixer.png) | ![Hardware Equalizer](docs/screenshots/03_equalizer.png) |
| *Per-channel playback, microphone controls, peak meters & ChatMix* | *Direct DSP programming across 4 profiles with gaming presets* |

| 🔄 Device Priority & Auto-Switching | ⚙️ Hardware Settings & Telemetry |
| :---: | :---: |
| ![Device Manager](docs/screenshots/02_devices.png) | ![Settings & Hardware](docs/screenshots/04_settings.png) |
| *Switch outputs, set fallback priority or [restore excluded devices](docs/screenshots/02_devices_expanded.png)* | *Live battery %, sidetone monitoring, pre-beep alert & backup* |

---

## ✨ Features

- **🎛️ Physical ChatMix Wheel Synchronization**:
  Turning the physical dial attenuates Game and Media together or Chat independently. The stored fader levels stay the same.
- **⚡ Windows audio routing**:
  Assign playback apps to Master, Game, Media or Chat. The Mic strip controls the Windows capture device. **Link channels resets Windows per-app output choices**, including choices made outside NovaSonics. This happens when you link channels, when NovaSonics first detects the default output while linked and when that output changes.
  In split mode, a temporarily unavailable output falls back to Master without losing its saved route. When NovaSonics actually switches Master, including during automatic fallback, empty routes, unavailable routes and channels following the previous Master move to the new output. Other active routes stay put.
- **🎚️ 10-Band Hardware DAC Parametric EQ, Named Presets & AutoEQ Import**:
  Directly programmes the headset DSP's onboard digital-to-analog converter with persisted 2.4 GHz profile slots (`Game`, `Media`, `Voice`, `Custom`), Gen 2 hardware **Bluetooth** (`0x01`) and **Mic** (`0x02`) EQ banks, user-saved named custom presets, one-step EQ Undo, and direct **AutoEQ `.txt`** import (`GraphicEQ:` & EqualizerAPO `PK`/`LS`/`HS` filters). Settings persist in headset hardware even when plugged into a PlayStation, Nintendo Switch, or phone.
- **🎙️ Live Physical Mic Mute Sync & Read-Only Bluetooth Telemetry**:
  Tracks the physical headset mic mute button in real time via `0xB0` / `0x52` interrupts with distinct hardware-muted indicators on the Mic strip, Headset panel, and tray tooltip, alongside read-only Bluetooth startup and call-attenuation telemetry in Settings.
- **🛡️ EEPROM Flash Wear Protection**:
  Slider adjustments coalesce per target (60ms latest-value-wins) and execute in volatile RAM with firmware-compliant `35ms` command spacing. An intelligent 2.5-second debounce timer commits to EEPROM (`0x09`) only when adjustments settle, protecting headset flash memory from premature wear.
- **🔄 Intelligent Endpoint Auto-Switching, Per-Device Volume Memory & Durable Routing**:
  In **Devices**, use **Switch** to change outputs while keeping your priority order. Drag an output to change its rank, or use **… → Make default and move to top**. Set headset fallback under **Switching rules** and per-device volume memory in **Settings → Windows**. If Windows changes a device ID, NovaSonics restores the route when a single available device matches the saved name or alias.
  Turning off **Auto-switch** disables automatic output priority changes. Changing the output in Windows still pairs the headset or desktop microphone.
- **📋 Rich System Tray Quick Menu**:
  The tray menu uses cached headset and output status. Choose **Output Device**, **Input Mic**, **EQ Profile** (including named presets), **Mute Master** or **Mute Mic**.
- **🧹 Volume Mixer Cache Purge**:
  **Clean Windows mixer…** resets Windows per-app routing and removes matching legacy Sonar entries and entries for missing Discord versions. Use it only when you want to reset those routes.
- **🔋 Live Dynamic Battery Tray Icon**:
  Pixel-perfect GDI battery gauge rendered live in the system tray with distinct charging colors and configurable Windows toast notifications (default `30%`, range `10%–50%`).
- **🔄 Periodic & One-Click Verified In-App Updates**:
  NovaSonics checks GitHub at startup and every 8 hours. Review release notes and update from **Settings → Backup & updates**. Both editions check the downloaded package against the release's `SHA256SUMS.txt`. Portable updates stage files before exit, attempt rollback on a replacement failure and only prune known retired libraries listed in the previous installation's dependency manifest. Cleanup of the old `update.ps1` requires an exact match to the original script.
- **⌨️ Customizable Global Hotkeys & Switch Feedback** *(rebindable in Settings with duplicate prevention, live per-action conflict detection & optional toast feedback)*:
  - `Ctrl + Alt + Up`: Switch to Previous Playback Device
  - `Ctrl + Alt + Down`: Switch to Next Playback Device
  - `Ctrl + Alt + Plus (+)`: Master Volume +5%
  - `Ctrl + Alt + Minus (-)`: Master Volume -5%
  - `Ctrl + Alt + M`: Toggle Master Mute
  - `Ctrl + Alt + Shift + M`: Toggle Mic Mute

---

## 🎧 Supported Hardware

NovaSonics supports all variants of the SteelSeries Arctis Nova 7 wireless headset family (Vendor ID `0x1038`):

| Product ID (PID) | Model Description | Firmware Architecture |
| :--- | :--- | :--- |
| `0x2202` | SteelSeries Arctis Nova 7 (Gen 1 PC) | Legacy Battery Scale (`0..4`) |
| `0x2206` | SteelSeries Arctis Nova 7X (Gen 1 Xbox/PC) | Legacy Battery Scale (`0..4`) |
| `0x220A` | SteelSeries Arctis Nova 7P (Gen 1 PlayStation/PC) | Legacy Battery Scale (`0..4`) |
| `0x223A` | SteelSeries Arctis Nova 7 Diablo IV Edition | Legacy Battery Scale (`0..4`) |
| `0x2258` | SteelSeries Arctis Nova 7 White | Legacy Battery Scale (`0..4`) |
| `0x227A` | SteelSeries Arctis Nova 7 Dota 2 Edition | Legacy Battery Scale (`0..4`) |
| `0x227E` | SteelSeries Arctis Nova 7 (Gen 2 PC) | Direct Battery Scale (`1..100%`) |
| `0x2298` | SteelSeries Arctis Nova 7P (Gen 2 PlayStation) | Direct Battery Scale (`1..100%`) |
| `0x229E` | SteelSeries Arctis Nova 7X (Gen 2 Xbox) | Direct Battery Scale (`1..100%`) |
| `0x22A1` | SteelSeries Arctis Nova 7 (Upgrade Edition Transceiver) | Direct Battery Scale (`1..100%`) |
| `0x22A5` | SteelSeries Arctis Nova 7X (Upgrade Edition) | Direct Battery Scale (`1..100%`) |
| `0x22A7` | SteelSeries Arctis Nova 7P (Upgrade Edition) | Direct Battery Scale (`1..100%`) |

*Fallback discovery automatically detects devices by product string if a new revision PID is introduced.*

---

## 🚀 Installation

Both editions require the [.NET 10 Desktop Runtime for Windows x64](https://dotnet.microsoft.com/download/dotnet/10.0). Both use `%APPDATA%\NovaSonics\config.json`. If the file is damaged, NovaSonics checks for a pending save and then `config.bak.json`. If settings are locked, close the program holding them and restart NovaSonics.

### Option 1: Inno Setup Installer (Recommended)
1. Download the latest installer `NovaSonics-Setup-v2.3.0.exe` from the [Releases](https://github.com/brazaoo4/novasonics/releases) page.
2. Run the setup wizard.
   - Choose whether to create a desktop shortcut.
   - Choose whether to launch automatically with Windows (minimized to system tray).
3. NovaSonics will launch and immediately link with your Nova 7 transceiver.

> [!NOTE]
> Windows SmartScreen may flag an unsigned download. Use the project's GitHub Releases page and compare `Get-FileHash` output for the downloaded file with that release's `SHA256SUMS.txt`.

### Option 2: Portable Archive (.zip)
1. Download `NovaSonics-v2.3.0-Portable-win-x64.zip` from [Releases](https://github.com/brazaoo4/novasonics/releases).
2. Extract the archive into any folder (e.g. `C:\Tools\NovaSonics`).
3. Run `NovaSonics.exe`. Use the in-app updater or exit NovaSonics from the tray and run `.\update-portable.ps1` from the extracted directory.

---

## 🛠️ Building from Source

### Prerequisites
- Windows 10 (Version 20H1+) or Windows 11 (64-bit)
- [.NET 10.0 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (LTS)
- [Inno Setup 6](https://jrsoftware.org/isinfo.php) (optional, required only for building the installer)

### Quick Build
Clone the repository and compile using standard .NET CLI commands:

```powershell
# Clone the repository
git clone https://github.com/brazaoo4/novasonics.git
cd novasonics

# Build Debug configuration & run unit tests
dotnet build
dotnet test

# Run application
dotnet run --project NovaSonics/NovaSonics.csproj
```

### Automated Release Packaging
To build both the standalone portable ZIP and Inno Setup installer executable:

```powershell
# Test the updater without contacting GitHub or changing the installed app
./NovaSonics.Tests/PortableUpdate.Tests.ps1

# Build and verify both artifacts without updating the local installation
./build-release.ps1 -SkipLocalUpdate
./NovaSonics.Tests/Release.Tests.ps1
```

The script will:
1. Read `<Version>` from `NovaSonics.csproj`.
2. Publish optimized win-x64 binaries into `publish/win-x64`.
3. Package `dist/NovaSonics-v{Version}-Portable-win-x64.zip`.
4. Locate or install Inno Setup 6 (via `winget`) and generate `dist/NovaSonics-Setup-v{Version}.exe`.
5. Write `dist/SHA256SUMS.txt` for both artifacts. The verification script checks the assembly version, checksums and every portable file against the publish directory.

> [!IMPORTANT]
> The build recreates `publish/win-x64`. Omitting `-SkipLocalUpdate` also attempts to stop and update local copies in the standard installation folders or launch Setup.

---

## 📖 Technical Documentation

Detailed deep-dive architectural specifications, reverse-engineered USB HID protocol layouts, and security audits are available in the [`docs/`](docs/) directory:

- [**Technical Architecture & Data Flow**](docs/ARCHITECTURE.md): Complete component breakdown, WinRT COM vtable layouts, and threading model.
- [**Production Hardening Plan**](docs/HARDENING_PLAN.md): Fault-tolerance, single-instance mutexes, atomic file persistence, and sleep/wake recovery.
- [**Application audit, December 2026**](docs/AUDIT_2026-12-24.md): Findings, measurements, automated checks and remaining integration risks.
- [**Earlier bug audit**](docs/BUG_AUDIT.md): Historical findings and fixes.

---

## 📄 License

This project is licensed under the **MIT License** — see the [LICENSE](LICENSE) file for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NovaSonics.Models;
using NovaSonics.ViewModels;
using NovaSonics.Views;
using Xunit;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ProgressBar = System.Windows.Controls.ProgressBar;

namespace NovaSonics.Tests;

public sealed partial class ViewModelTests
{
    [Fact]
    public void Console_NativeWindow_BindingsLayoutAndActions()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                ExerciseWindow();
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static IEnumerable<T> Children<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var nested in Children<T>(child)) yield return nested;
        }
    }

    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    private static void WaitForBalance(Thumb thumb)
    {
        if (thumb.RenderTransform.Value.OffsetX == 0) return;
        var frame = new DispatcherFrame();
        var timeout = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        timer.Tick += (_, _) =>
        {
            if (thumb.RenderTransform.Value.OffsetX == 0 || timeout.Elapsed > TimeSpan.FromSeconds(2))
                frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.Equal(0, thumb.RenderTransform.Value.OffsetX);
    }

    private static void CheckSwitch(CheckBox control)
    {
        var track = Assert.IsType<Border>(control.Template.FindName("Switch", control));
        var thumb = Assert.IsType<System.Windows.Shapes.Ellipse>(track.Child);
        Assert.Equal(new CornerRadius(control.Height / 2), track.CornerRadius);
        Assert.Equal(control.Height - 6, thumb.ActualHeight, 2);
        Assert.Equal(thumb.ActualHeight, thumb.ActualWidth, 2);

        var offset = thumb.TranslatePoint(new System.Windows.Point(), track);
        var inset = control.IsChecked == true ? track.ActualWidth - offset.X - thumb.ActualWidth : offset.X;
        // The layout can round the track to a whole screen pixel at fractional DPI.
        Assert.InRange(inset, 2.5, 3.5);
        Assert.InRange(offset.Y, 2.5, 3.5);
        Assert.InRange(track.ActualHeight - offset.Y - thumb.ActualHeight, 2.5, 3.5);
    }

    private static void CheckNavigation(MainWindow window)
    {
        var header = window.HeaderBar;
        var tabs = Children<Button>(header).Where(b => b.CommandParameter != null).ToArray();
        Assert.Equal(["Mixer", "Devices", "Equalizer", "Settings"], tabs.Select(b => b.Content));
        double Left(FrameworkElement element) => element.TranslatePoint(default, header).X;
        double Right(FrameworkElement element) => Left(element) + element.ActualWidth;
        var center = (Left(tabs[0]) + Right(tabs[^1])) / 2;
        Assert.InRange(Math.Abs(center - header.ActualWidth / 2), 0, 1);
        Assert.True(Right(window.Brand) <= Left(tabs[0]));
        Assert.True(Right(tabs[^1]) < Left(window.HeadsetButton));
        foreach (var tab in tabs)
        {
            var icon = Children<Glyph>(tab).Single();
            var y = icon.TranslatePoint(default, header).Y + icon.ActualHeight / 2;
            Assert.InRange(Math.Abs(y - (header.ActualHeight - header.BorderThickness.Bottom) / 2), 0, 1);
        }
    }

    private static void CheckDeviceLayout(DeviceManagerView page, bool expanded)
    {
        Assert.Equal(expanded, page.ExcludedList.IsVisible);
        Assert.Equal(expanded ? "Expanded" : "Collapsed", AutomationProperties.GetItemStatus(page.ShowExcluded));
        Assert.Empty(Children<ScrollViewer>(page.DeviceList));
        Assert.All(Children<ScrollViewer>(page), viewer => Assert.Equal(0, viewer.ScrollableHeight));
        var rows = Children<Border>(page.DeviceList).Where(b => b.Name == "Row" && b.IsVisible).ToArray();
        Assert.Equal(expanded ? 7 : 4, rows.Length);
        Assert.All(rows, row =>
        {
            double y = row.TranslatePoint(default, page.DeviceList).Y;
            Assert.InRange(y, 0, page.DeviceList.ViewportHeight - row.ActualHeight + 1);
            var device = Assert.IsType<AudioDeviceModel>(row.DataContext);
            var texts = Children<TextBlock>(row).Where(t => t.IsVisible).ToArray();
            Assert.Equal(!device.IsExcluded, texts.Any(t => t.Name == "Rank"));
            Assert.Contains(texts, t => t.Name == "Title" && t.Text == device.DisplayName);
            Assert.Contains(texts, t => t.Name == "Detail" && t.Text == device.DisplayDetail);
            var buttons = Children<Button>(row).Where(b => b.IsVisible).ToArray();
            Assert.Equal(device.IsExcluded, buttons.Any(b => b.Content is "Restore"));
            Assert.Equal(!device.IsExcluded && device.IsOnline && !device.IsDefault, buttons.Any(b => b.Content is "Switch"));
            Assert.Contains(buttons, b => b.Tag is "More" && b.Focusable);
        });
        var cycle = Children<Button>(page).Where(b => b.Tag is "Up" or "Down").ToArray();
        Assert.Equal(2, cycle.Length);
        Assert.InRange(Math.Abs(cycle[0].ActualWidth - cycle[1].ActualWidth), 0, 1);
    }

    private static void CheckBattery(ProgressBar battery, int percent)
    {
        Assert.Equal(percent > 0, battery.IsVisible);
        if (!battery.IsVisible) return;
        Assert.Equal(percent, battery.Value);
        var track = Assert.IsType<Grid>(battery.Template.FindName("PART_Track", battery));
        var fill = Assert.IsType<Border>(battery.Template.FindName("PART_Indicator", battery));
        var shell = Assert.IsType<Border>(track.Parent);
        var inset = fill.TranslatePoint(default, shell);
        Assert.Equal(3, inset.X, 2);
        Assert.Equal(3, inset.Y, 2);
        Assert.Equal(inset.Y, shell.ActualHeight - inset.Y - fill.ActualHeight, 2);
        Assert.Equal(inset.X, shell.ActualWidth - inset.X - track.ActualWidth, 2);
        Assert.Equal(Math.Max(1, track.ActualWidth * percent / 100), fill.ActualWidth, 2);
    }

    private static void Click(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer).Invoke();
        Pump();
    }

    private static void KeyPress(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target)!;
        foreach (var routed in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent, Keyboard.PreviewKeyUpEvent, Keyboard.KeyUpEvent })
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = routed });
        Pump();
    }

    private static void Wheel(UIElement target, int delta, RoutedEvent routed)
    {
        target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = routed });
        Pump();
    }

    private static void DoubleClick(Slider slider)
    {
        slider.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = System.Windows.Controls.Control.PreviewMouseDoubleClickEvent
        });
        Pump();
    }

    private static void DragUp(Slider slider)
    {
        var thumb = Children<Thumb>(slider).Single();
        thumb.RaiseEvent(new DragDeltaEventArgs(0, -18) { RoutedEvent = Thumb.DragDeltaEvent });
        Pump();
    }

    private static void CheckTrackDrag(Slider slider)
    {
        var track = (Track)slider.Template.FindName("PART_Track", slider);
        var thumb = track.Thumb;
        var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        {
            RoutedEvent = Mouse.PreviewMouseDownEvent
        };
        try
        {
            track.DecreaseRepeatButton.RaiseEvent(press);
            Assert.True(press.Handled);
            Assert.True(slider.IsKeyboardFocusWithin);
            Assert.True(thumb.IsDragging);
            // Continue toward the opposite end from wherever the initial press landed.
            double start = slider.Value;
            double direction = start < (slider.Minimum + slider.Maximum) / 2 ? 1 : -1;
            thumb.RaiseEvent(new DragDeltaEventArgs(direction * 40, -direction * 40));
            Assert.True((slider.Value - start) * direction > 0);
            Assert.True(BindingOperations.IsDataBound(slider, Slider.ValueProperty));
        }
        finally
        {
            thumb.CancelDrag();
        }
        Assert.False(thumb.IsDragging);
        Assert.False(thumb.IsMouseCaptured);
        Pump();
    }

    private static void WaitForSwitch(MixerViewModel vm)
    {
        if (!vm.IsSwitchingMaster) return;
        var frame = new DispatcherFrame();
        void Completed(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (!vm.IsSwitchingMaster) frame.Continue = false;
        }
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timeout.Tick += (_, _) => frame.Continue = false;
        vm.PropertyChanged += Completed;
        timeout.Start();
        Dispatcher.PushFrame(frame);
        timeout.Stop();
        vm.PropertyChanged -= Completed;
        Assert.False(vm.IsSwitchingMaster);
        Pump();
    }

    private static void CheckHiddenMessages(MainWindow window, FakeDeviceSwitchService devices, FakeHeadsetService headset, FakeAudioMixerService audio, FakeNotificationService toast, FakeConfigService config)
    {
        // Drive the normal message handler directly. No system shortcuts are
        // registered and no messages are posted to another window.
        Assert.False(window.IsVisible);
        void Hotkey(int id)
        {
            bool handled = false;
            window.HwndHook(0, 0x0312, id, 0, ref handled);
            Assert.True(handled);
        }
        Hotkey(9001);
        Hotkey(9002);
        Assert.True(System.Threading.Tasks.Task.WaitAll([devices.Previous.Task, devices.Next.Task], TimeSpan.FromSeconds(3)));
        float volume = audio.MasterVolume;
        Hotkey(9003);
        Assert.Equal(volume + .05f, audio.MasterVolume, 4);
        Hotkey(9004);
        Assert.Equal(volume, audio.MasterVolume, 4);
        Hotkey(9005);
        Assert.True(audio.MasterMuted);

        // Toggle Mic Mute via global hotkey (9006) + ShowHotkeyNotifications toast check
        int toastsBefore = toast.CustomToasts.Count;
        config.Config.ShowHotkeyNotifications = true;
        Hotkey(9006);
        Assert.True(audio.MicMuted);
        Assert.Equal(toastsBefore + 1, toast.CustomToasts.Count);
        Assert.Equal("Microphone", toast.CustomToasts[^1].Title);

        config.Config.ShowHotkeyNotifications = false;
        Hotkey(9006);
        Assert.False(audio.MicMuted);
        Assert.Equal(toastsBefore + 1, toast.CustomToasts.Count);

        // Verify customizable hotkey registration core skips cleared items and reports per-action conflicts
        var registered = new List<(int Id, uint Mods, uint Vk)>();
        config.Config.HotkeyBindings![HotkeyActions.VolumeDown] = new HotkeyBinding(); // cleared
        window.ApplyGlobalHotkeyRegistrationCore(true, (id, mods, vk) =>
        {
            registered.Add((id, mods, vk));
            return id != 9006; // simulate OS conflict on ToggleMicMute
        });
        Assert.Equal(5, registered.Count);
        Assert.DoesNotContain(registered, r => r.Id == 9004);
        Assert.Contains(registered, r => r.Id == 9006 && r.Mods == (HotkeyBinding.ModControl | HotkeyBinding.ModAlt | HotkeyBinding.ModShift) && r.Vk == 0x4D);

        int checks = devices.TopologyChecks;
        foreach (int kind in new[] { 0x8000, 0x8004, 7 })
        {
            bool handled = false;
            window.HwndHook(0, 0x0219, kind, 0, ref handled);
        }
        Assert.Equal(checks + 3, devices.TopologyChecks);
        Assert.Equal(3, headset.TopologyChanges);
        Assert.False(audio.SetActiveCalls.Last());
    }

    private static void CheckTrayMenuAndTooltips(MainWindow window, MainViewModel vm, FakeHeadsetService headset, FakeDeviceSwitchService devices, FakeAudioMixerService audio, FakeNotificationService toast)
    {
        var hs = headset.Status;
        hs.IsDeviceConnected = true;
        hs.IsHeadsetOnline = true;
        hs.BatteryPercent = 82;
        hs.IsCharging = true;
        hs.IsHardwareMicMuted = true;
        Assert.Contains("82%", MainWindow.FormatTrayTooltip(hs));
        Assert.Contains("Mic muted", MainWindow.FormatTrayTooltip(hs));
        Assert.True(MainWindow.FormatTrayTooltip(hs).Length <= 63);

        string updateTip = MainWindow.FormatTrayTooltip(hs, "2.3.0");
        Assert.Contains("Update v2.3.0", updateTip);
        Assert.True(updateTip.Length <= 63);

        // Verify tray icon bitmap renders the top-right amber update badge only when hasUpdate is true
        using (var normalBmp = MainWindow.RenderTrayIconBitmap(true, 82, false, 30, hasUpdate: false))
        using (var updateBmp = MainWindow.RenderTrayIconBitmap(true, 82, false, 30, hasUpdate: true))
        {
            var normalPixel = normalBmp.GetPixel(26, 6);
            var badgePixel = updateBmp.GetPixel(26, 6);
            Assert.NotEqual(normalPixel.ToArgb(), badgePixel.ToArgb());
            Assert.True(badgePixel.R > 220 && badgePixel.G > 150 && badgePixel.B < 140);
        }

        vm.EqualizerVM.SaveCustomPreset("Arena Custom", out _);

        using var menu = new System.Windows.Forms.ContextMenuStrip();
        window.PopulateTrayMenu(menu);

        var items = menu.Items.Cast<System.Windows.Forms.ToolStripItem>().ToList();
        Assert.Contains(items, i => !i.Enabled && i.Text != null && i.Text.Contains("Online · 82% · Charging · Mic muted"));
        Assert.Contains(items, i => !i.Enabled && i.Text != null && i.Text.StartsWith("Output:", StringComparison.Ordinal));
        Assert.Contains(items, i => i.Text == "Check for Updates");
        Assert.DoesNotContain(items, i => i.Text != null && i.Text.StartsWith("Update Available", StringComparison.Ordinal));

        // When an update is available, tray menu exposes bold Update Available submenu with Details & Install actions
        vm.HardwareVM.AvailableVersion = "2.3.0";
        vm.HardwareVM.IsUpdateAvailable = true;
        window.PopulateTrayMenu(menu);
        var updateItems = menu.Items.Cast<System.Windows.Forms.ToolStripItem>().ToList();
        var updateMenu = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(updateItems.Single(i => i.Text == "Update Available (v2.3.0)"));
        Assert.True(updateMenu.Font.Bold);
        var updateChildren = updateMenu.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().ToList();
        Assert.Contains(updateChildren, c => c.Text == "View Update Details…");
        Assert.Contains(updateChildren, c => c.Text == "Install and Restart");
        Assert.DoesNotContain(updateItems, i => i.Text == "Check for Updates");

        // While actively downloading, tray menu shows live download progress item
        vm.HardwareVM.IsBusyUpdating = true;
        vm.HardwareVM.DownloadProgress = 42;
        window.PopulateTrayMenu(menu);
        Assert.Contains(menu.Items.Cast<System.Windows.Forms.ToolStripItem>(),
            i => !i.Enabled && i.Text != null && i.Text.Contains("Updating to v2.3.0 (42%)"));
        vm.HardwareVM.IsBusyUpdating = false;

        // Clicking an update toast opens Settings -> Backup & updates directly
        vm.SelectTab(0);
        vm.HardwareVM.Section = "Headset";
        toast.ShowUpdateAvailableToast("2.3.0");
        window.OnBalloonTipClicked();
        Assert.Equal(3, vm.SelectedTabIndex);
        Assert.Equal("Backup & updates", vm.HardwareVM.Section);

        vm.HardwareVM.IsUpdateAvailable = false;
        vm.HardwareVM.AvailableVersion = string.Empty;
        vm.SelectTab(0);
        window.PopulateTrayMenu(menu);
        items = menu.Items.Cast<System.Windows.Forms.ToolStripItem>().ToList();

        var outputSub = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(items.Single(i => i.Text == "Output Device"));
        var outputChildren = outputSub.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().ToList();
        Assert.Contains(outputChildren, c => c.Text == vm.MixerVM.SelectedMasterDevice!.Name && c.Checked);
        Assert.Contains(outputChildren, c => c.Text == "Next Output Device");

        var micSub = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(items.Single(i => i.Text == "Input Mic"));
        var micChildren = micSub.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().ToList();
        Assert.Contains(micChildren, c => c.Text == vm.MixerVM.SelectedMicDevice!.Name && c.Checked);

        var eqSub = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(items.Single(i => i.Text == "EQ Profile"));
        var eqChildren = eqSub.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().ToList();
        Assert.Contains(eqChildren, c => c.Text == "Game");
        Assert.Contains(eqChildren, c => c.Text == "Media");
        Assert.Contains(eqChildren, c => c.Text == "Voice");
        Assert.Contains(eqChildren, c => c.Text == "Custom");
        Assert.Contains(eqChildren, c => c.Text == "Arena Custom" && c.Checked);

        var muteMaster = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(items.Single(i => i.Text == "Mute Master"));
        var muteMic = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(items.Single(i => i.Text == "Mute Mic"));
        Assert.Equal(vm.MixerVM.MasterMuted, muteMaster.Checked);
        Assert.Equal(vm.MixerVM.MicMuted, muteMic.Checked);
        muteMic.PerformClick();
        Assert.True(audio.MicMuted);
        muteMic.PerformClick();
        Assert.False(audio.MicMuted);

        // Rebuild menu cleanly disposes replaced top-level and submenu items without leaking or throwing
        bool headerDisposed = false;
        bool subItemDisposed = false;
        items[0].Disposed += (_, _) => headerDisposed = true;
        outputChildren[0].Disposed += (_, _) => subItemDisposed = true;
        hs.IsDeviceConnected = false;
        hs.IsHeadsetOnline = false;
        hs.IsHardwareMicMuted = false;
        hs.IsCharging = false;
        window.PopulateTrayMenu(menu);
        Assert.True(headerDisposed);
        Assert.True(subItemDisposed);
        Assert.Contains(menu.Items.Cast<System.Windows.Forms.ToolStripItem>(), i => !i.Enabled && i.Text == "Receiver disconnected");

        // Restore headset state and delete temp preset
        hs.IsDeviceConnected = true;
        hs.IsHeadsetOnline = true;
        hs.BatteryPercent = 78;
        vm.EqualizerVM.DeleteSelectedPresetCommand.Execute(null);
        MainWindow.DisposeToolStripItems(menu.Items);
    }

    private static void ExerciseWindow()
    {
        // Use the real window and BAML, but never start App, WASAPI, registry
        // integration, global shortcuts, tray, HID, updater or Windows routing.
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var file in new[] { "Console", "Sliders" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/NovaSonics;component/Resources/{file}.xaml")
            });
        using var config = new FakeConfigService();
        using var headset = new FakeHeadsetService();
        using var devices = Outputs();
        using var audio = new FakeAudioMixerService { MasterPeak = .58f, GamePeak = .7f, MediaPeak = .36f, ChatPeak = .52f, MicPeak = .35f };
        using var routing = new FakeRoutingService();
        var toast = new FakeNotificationService();
        var cfg = config.Config;
        devices.CapturePreferences = cfg;
        cfg.LaunchAtStartup = true;
        cfg.MasterVolume = .72f;
        cfg.GameVolume = .85f;
        cfg.MediaVolume = .38f;
        cfg.ChatVolume = .64f;
        cfg.MicVolume = .9f;
        cfg.HardwareMicVolume = 5;
        cfg.ChannelEqualizerPresets["Game"] = "Focus / Footsteps";
        var hs = headset.Status;
        hs.IsDeviceConnected = hs.IsHeadsetOnline = true;
        hs.BatteryPercent = 78;
        foreach (var (name, channel) in new[] { ("Apex Legends", AppChannel.Game), ("Steam", AppChannel.Game),
                     ("Spotify", AppChannel.Media), ("Chrome", AppChannel.Media), ("Discord", AppChannel.Chat), ("Slack", AppChannel.Chat) })
            audio.ActiveSessions.Add(new AppSessionModel { ProcessName = name, Channel = channel });
        devices.PlaybackDevices[0].Description = "SteelSeries · Wireless";
        devices.PlaybackDevices[1].Description = "Realtek Audio · 3.5 mm";
        devices.PlaybackDevices[2].Description = "NVIDIA High Definition Audio · HDMI";
        devices.PlaybackDevices.Add(new AudioDeviceModel { Name = "JBL Flip 6", Description = "Bluetooth", PriorityOrder = 3, IsOnline = false, CanRemove = true });
        devices.PlaybackDevices.Add(new AudioDeviceModel { Name = "Headphones", IsExcluded = true, IsOnline = false, CanRemove = true });
        devices.PlaybackDevices.Add(new AudioDeviceModel { Name = "NVIDIA Output", IsExcluded = true, IsOnline = false });
        var update = new FakeUpdateService();
        var vm = new MainViewModel(headset, audio, devices, config, toast, routing, update);
        var output = Environment.GetEnvironmentVariable("NOVASONICS_SCREENSHOTS");

        PresentationTraceSources.Refresh();
        var source = PresentationTraceSources.DataBindingSource;
        var previous = source.Switch.Level;
        source.Switch.Level = SourceLevels.Warning;
        using var errors = new StringWriter();
        using var listener = new TextWriterTraceListener(errors);
        source.Listeners.Add(listener);
        try
        {
            // Prove the trace is live even on a Release runner.
            var probe = new TextBlock();
            probe.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("InvalidProbe") { Source = vm });
            Pump();
            Assert.Contains("InvalidProbe", errors.ToString());
            errors.GetStringBuilder().Clear();
            BindingOperations.ClearAllBindings(probe);
            var window = new MainWindow(vm, config, toast, attachShell: false)
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -6000, Top = -3000,
                ShowInTaskbar = false, ShowActivated = false, Opacity = 0
            };
            window.Show();
            Pump();
            CheckNavigation(window);
            hs.IsCharging = true;
            hs.BatteryPercent = 100;
            foreach (int width in new[] { 980, 1080, 1090, 1293, 1720 })
            {
                window.Width = width;
                Pump();
                CheckNavigation(window);
            }
            hs.IsCharging = false;
            window.Width = 1140;
            var batteryIcon = Children<ProgressBar>(window.HeadsetButton).Single();
            foreach (int percent in new[] { 1, 64, 100, 78 })
            {
                hs.BatteryPercent = percent;
                Pump();
                CheckBattery(batteryIcon, percent);
            }

            void Save(string name, bool variants = false, Action? checkLayout = null)
            {
                Pump();
                if (string.IsNullOrEmpty(output) && checkLayout == null) return;
                if (!string.IsNullOrEmpty(output)) Directory.CreateDirectory(output);
                var root = window.Root;
                var previousDpi = VisualTreeHelper.GetDpi(window);
                foreach (double scale in variants ? new[] { 1, 1.25, 1.5 } : new[] { 1d })
                {
                    // Exercise WPF text metrics and layout rounding on the
                    // actual tree without changing the monitor's settings.
                    VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                    root.UpdateLayout();
                    Assert.Equal(scale, VisualTreeHelper.GetDpi(root).DpiScaleX);
                    CheckNavigation(window);
                    Assert.All(Children<CheckBox>(root).Where(c => c.IsVisible), CheckSwitch);
                    foreach (var gauge in Children<ProgressBar>(root).Where(p => p.IsVisible && AutomationProperties.GetName(p) == "Headset battery"))
                        CheckBattery(gauge, hs.BatteryPercent);
                    checkLayout?.Invoke();
                    if (string.IsNullOrEmpty(output)) continue;
                    var bitmap = new RenderTargetBitmap((int)Math.Round(root.ActualWidth * scale),
                        (int)Math.Round(root.ActualHeight * scale), scale * 96, scale * 96, PixelFormats.Pbgra32);
                    bitmap.Render(root);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    string suffix = scale == 1 ? "" : $"-{scale * 100:0}";
                    using var file = File.Create(Path.Combine(output, name + suffix + ".png"));
                    encoder.Save(file);
                }
                VisualTreeHelper.SetRootDpi(window, previousDpi);
                root.UpdateLayout();
            }

            Button Find(string caption) => Children<Button>(window).First(b => b.IsVisible && b.IsEnabled &&
                (b.Content as string == caption || AutomationProperties.GetName(b) == caption));
            void Go(string tab) => Click(Find(tab));
            void CheckStrips()
            {
                var strips = Children<ChannelStrip>(window).ToArray();
                Assert.Equal(["Master", "Game", "Media", "Chat", "Mic"], strips.Select(s => s.Tag));
                Assert.Equal(5, strips.Length);
                var pickers = strips.Select(s => Children<ComboBox>(s).Single(c => c.Name == "Picker")).ToList();
                Assert.All(pickers, p => Assert.True(p.IsVisible && p.IsEnabled && p.ActualWidth > 130));
                Assert.Single(pickers.Select(p => p.TranslatePoint(new System.Windows.Point(), window.Root).Y).Distinct());
                Assert.All(strips, s =>
                {
                    Assert.True(Children<Slider>(s).Single().ActualHeight > 120);
                    var scale = Assert.IsType<ScaleTransform>(s.Template.FindName("SignalScale", s));
                    Assert.Equal(s.Peak, scale.ScaleY, 4);
                });
                Assert.True(Find("Center Game–Chat balance").IsVisible);
            }

            foreach (var (width, height, suffix) in new[] { (1140, 780, ""), (980, 650, "-minimum") })
            {
                window.Width = width;
                window.Height = height;
                Go("Mixer");
                vm.MixerVM.UpdatePeaks();
                CheckStrips();
                Save("console" + suffix, true);
                Go("Headset menu");
                Save("headset" + suffix, true);
                Go("Close dialog");
                Go("App routing");
                Save("routing" + suffix, true);
                Go("Done");
                Go("Assign apps to Game");
                Save("assign" + suffix, true);
                Go("Done");
                Go("Move Steam");
                Save("move" + suffix, true);
                Go("Close dialog");
                Go("Equalizer");
                Assert.Equal(10, Children<Slider>(window).Count(s => s.IsVisible));
                Save("equalizer" + suffix, true);
                Go("Reset to flat");
                Save("reset" + suffix, true);
                Go("Cancel");
                Assert.Equal(0, headset.MicResetCalls);
                Go("Settings");
                Go("Headset");
                Save("settings" + suffix, true);
                Go("Windows");
                Save("windows" + suffix, true);
                Go("Backup & updates");
                Save("backup" + suffix, true);
                hs.IsHeadsetOnline = false;
                devices.PlaybackDevices[0].IsOnline = false;
                devices.PublishDefault(devices.PlaybackDevices[1]);
                Go("Devices");
                Save("devices" + suffix, true);
                Go("Actions for JBL Flip 6");
                Save("device-actions" + suffix, true);
                Go("Close dialog");
                var clears = routing.ClearAllCount;
                Go("Clean Windows mixer…");
                Save("cleanup" + suffix, true);
                Go("Cancel");
                Assert.Equal(clears, routing.ClearAllCount);
                Assert.Equal(0, devices.Purges);
                Go("Manage shortcuts");
                Assert.Equal("Windows", vm.HardwareVM.Section);
                hs.IsHeadsetOnline = true;
                devices.PlaybackDevices[0].IsOnline = true;
                devices.PublishDefault(devices.PlaybackDevices[0]);
            }
            Go("Mixer");
            Assert.Empty(devices.SwitchedDeviceIds);
            var strips = Children<ChannelStrip>(window).ToArray();
            var extraApps = new[] { "Brave Browser", "OBS Studio", "Game Bar", "Riot Client", "Battle.net", "EA app" }
                .Select(name => new AppSessionModel { ProcessName = name, Channel = AppChannel.Game }).ToArray();
            foreach (var appSession in extraApps) audio.ActiveSessions.Add(appSession);
            audio.RefreshSessions();
            Pump();
            var mixer = Children<MixerView>(window).Single();
            var lists = strips.Select(s => (ItemsControl)s.Template.FindName("Apps", s)).ToArray();
            var gameList = Children<ScrollViewer>(lists[1]).Single();
            var expanders = strips.Select(s => (Button)s.Template.FindName("ExpandApps", s)).Where(b => b.IsVisible).ToArray();
            Assert.Equal(3, expanders.Length);
            int CheckLists(bool expanded)
            {
                Pump();
                int rows = MixerView.CalculateAppRowCount(mixer.Channels.ActualHeight, expanded);
                Assert.All(expanders, b => Assert.Equal(expanded ? "Collapse app lists" : "Expand app lists", AutomationProperties.GetName(b)));
                Assert.All(lists, list => Assert.Equal(rows * MixerView.AppRowHeight, list.ActualHeight, 2));
                Assert.Single(lists.Select(list => list.TranslatePoint(default, window.Root).Y).Distinct());
                Assert.All(strips, strip => Assert.True(Children<Slider>(strip).Single().ActualHeight >= 95));
                Assert.Equal(rows < 8, gameList.ComputedVerticalScrollBarVisibility == Visibility.Visible);
                Assert.Equal(Math.Max(0, 8 - rows), gameList.ScrollableHeight);
                Assert.Equal(.85f, audio.GameVolume);
                return rows;
            }
            Assert.Equal(3, CheckLists(false));
            Click(expanders[1]);
            Assert.Equal(5, CheckLists(true));
            Save("apps-expanded-minimum", true);
            window.Width = 1140;
            window.Height = 780;
            int standardExpanded = CheckLists(true);
            Assert.True(standardExpanded >= 7);
            if (!window.IsTight) Assert.Equal(7, standardExpanded);
            Click(expanders[2]);
            int standardCollapsed = CheckLists(false);
            Assert.True(standardCollapsed < standardExpanded);
            if (!window.IsTight) Assert.Equal(4, standardCollapsed);
            window.Width = 1293;
            window.Height = 812;
            int wideCollapsed = CheckLists(false);
            Assert.True(wideCollapsed < 8);
            if (!window.IsTight && window.ActualHeight >= 800) Assert.Equal(4, wideCollapsed);
            Save("apps", true);
            Wheel(gameList, -120, Mouse.PreviewMouseWheelEvent);
            Wheel(gameList, -120, Mouse.MouseWheelEvent);
            Assert.True(gameList.VerticalOffset > 0);
            Assert.Equal(.85f, audio.GameVolume);
            Click(expanders[0]);
            int wideExpanded = CheckLists(true);
            Assert.True(wideExpanded > wideCollapsed);
            if (wideExpanded >= 8) Assert.Equal(0, gameList.VerticalOffset);
            Save("apps-expanded", true);
            Go("Move EA app");
            Go("Close dialog");
            Go("Devices");
            Go("Mixer");
            Assert.Equal(wideExpanded, CheckLists(true));
            window.Height = 650;
            Assert.Equal(5, CheckLists(true));
            Click(expanders[1]);
            window.Height = 960;
            int tallCollapsed = CheckLists(false);
            if (window.ActualHeight >= 950) Assert.Equal(6, tallCollapsed);
            else Assert.True(tallCollapsed >= 4);
            window.Width = 980;
            window.Height = 650;
            foreach (var appSession in extraApps) audio.ActiveSessions.Remove(appSession);
            audio.RefreshSessions();
            Pump();
            Assert.Equal(2, lists[1].Items.Count);
            Assert.Equal(0, gameList.ScrollableHeight);
            var master = Children<ComboBox>(strips[0]).Single(c => c.Name == "Picker");
            var original = devices.PlaybackDevices[0];
            var speakers = devices.PlaybackDevices[1];
            // A topology refresh must not create a commit or close a live list.
            var masterFrame = Assert.IsType<Border>(master.Template.FindName("Frame", master));
            var aqua = Assert.IsType<SolidColorBrush>(app.Resources["Aqua"]).Color;
            var popup = (Popup)master.Template.FindName("PART_Popup", master);
            popup.Child.Opacity = 0;
            master.Focus();
            master.IsDropDownOpen = true;
            Pump();
            Assert.Equal(aqua, Assert.IsType<SolidColorBrush>(masterFrame.BorderBrush).Color);
            devices.ActivePlaybackDevices.Move(1, 2);
            devices.PublishDevices();
            Pump();
            Assert.True(master.IsDropDownOpen);
            Assert.Same(original, master.SelectedItem);
            devices.ActivePlaybackDevices.Move(2, 1);
            master.IsDropDownOpen = false;
            popup.Child.Opacity = 1;
            Pump();
            // Closing the dropdown clears its active border even while focused; clicking non-focusable space clears focus.
            Assert.NotEqual(aqua, Assert.IsType<SolidColorBrush>(masterFrame.BorderBrush).Color);
            Assert.Same(master, FocusManager.GetFocusedElement(window));
            window.HeaderBar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent
            });
            Pump();
            Assert.False(master.IsKeyboardFocusWithin);
            Assert.Null(FocusManager.GetFocusedElement(window));
            // Clicking outside an open dropdown dismisses both popup and focus.
            popup.Child.Opacity = 0;
            master.Focus();
            master.IsDropDownOpen = true;
            Pump();
            var openFocus = Assert.IsAssignableFrom<DependencyObject>(FocusManager.GetFocusedElement(window));
            Assert.True(ReferenceEquals(openFocus, master) || ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(openFocus), master));
            master.IsDropDownOpen = false;
            master.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            {
                RoutedEvent = Mouse.PreviewMouseDownOutsideCapturedElementEvent
            });
            popup.Child.Opacity = 1;
            Pump();
            Assert.False(master.IsKeyboardFocusWithin);
            Assert.Null(FocusManager.GetFocusedElement(window));
            Assert.Empty(devices.SwitchedDeviceIds);
            var online = devices.ActivePlaybackDevices.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var dispatcher = window.Dispatcher;
            devices.OnSwitch = id =>
            {
                Assert.False(dispatcher.CheckAccess());
                lock (config.SyncRoot)
                    Services.DeviceSwitchService.ApplyPlaybackSwitch(cfg, id, online);
                dispatcher.BeginInvoke(() => devices.PublishDefault(id == speakers.Id ? speakers : original));
            };
            devices.SwitchResult = false;
            KeyPress(master, Key.Down);
            WaitForSwitch(vm.MixerVM);
            Assert.NotEmpty(vm.MixerVM.SwitchError);
            Assert.Single(devices.SwitchedDeviceIds);
            Assert.Same(original, vm.MixerVM.SelectedMasterDevice);
            Assert.Same(original, strips[0].Device);
            Assert.True(BindingOperations.IsDataBound(master, ComboBox.SelectedValueProperty));
            Assert.Same(original, master.SelectedItem);
            devices.SwitchResult = true;
            KeyPress(master, Key.Down);
            WaitForSwitch(vm.MixerVM);
            Assert.Same(speakers, master.SelectedItem);
            Assert.All(strips.Take(4), s => Assert.Same(speakers, s.Device));
            devices.PublishDevices();
            Go("Devices");
            Go("Mixer");
            Assert.Equal(2, devices.SwitchedDeviceIds.Count);
            KeyPress(master, Key.Up);
            WaitForSwitch(vm.MixerVM);
            Assert.Equal(["Speakers", "Speakers", "Arctis Nova 7"], devices.SwitchedDeviceIds);
            devices.SwitchedDeviceIds.Clear();

            // Quick switches use the same Master operation, without promoting a device.
            Go("Devices");
            var devicePage = Children<DeviceManagerView>(window).Single();
            var orderBeforeSwitch = vm.DeviceManagerVM.PriorityDevices.Select(d => d.Name).ToArray();
            var savedOrder = cfg.PriorityDevices.ToArray();
            Assert.DoesNotContain(Children<Button>(devicePage), b => b.IsVisible &&
                AutomationProperties.GetName(b) is "Switch to Arctis Nova 7" or "Switch to JBL Flip 6");
            devices.SwitchResult = false;
            Go("Switch to Speakers");
            WaitForSwitch(vm.MixerVM);
            Assert.NotEmpty(vm.MixerVM.SwitchError);
            Assert.Contains(Children<TextBlock>(devicePage), t => t.IsVisible && t.Text == vm.MixerVM.SwitchError);
            Assert.Same(original, vm.MixerVM.SelectedMasterDevice);
            devices.SwitchResult = true;
            devices.SwitchedDeviceIds.Clear();
            Go("Switch to Speakers");
            WaitForSwitch(vm.MixerVM);
            Assert.Empty(vm.MixerVM.SwitchError);
            Assert.Same(speakers, vm.MixerVM.SelectedMasterDevice);
            Assert.Same(speakers, master.SelectedItem);
            Assert.Same(speakers, Assert.Single(Children<TextBlock>(devicePage), t => t.IsVisible && t.Text == "Current").DataContext);
            Assert.Same(devices.PlaybackDevices[2], Assert.Single(Children<TextBlock>(devicePage), t => t.IsVisible && t.Text == "Next up").DataContext);
            Assert.DoesNotContain(Children<TextBlock>(devicePage), t => t.Text == "Current output");
            Go("Switch to Arctis Nova 7");
            WaitForSwitch(vm.MixerVM);
            Assert.Equal(["Speakers", "Arctis Nova 7"], devices.SwitchedDeviceIds);
            Assert.Equal(orderBeforeSwitch, vm.DeviceManagerVM.PriorityDevices.Select(d => d.Name));
            Assert.Equal(savedOrder, cfg.PriorityDevices);
            devices.SwitchedDeviceIds.Clear();
            Assert.Empty(Children<Slider>(devicePage));
            Assert.DoesNotContain(Children<Button>(devicePage), b => AutomationProperties.GetName(b) is "Mute Master" or "Unmute Master");
            Assert.DoesNotContain(Children<CheckBox>(devicePage), b => AutomationProperties.GetName(b) == "Remember volume per device");
            Go("Mixer");
            original.IsExcluded = true;
            devices.ActivePlaybackDevices.Remove(original);
            devices.PublishDevices();
            Pump();
            Assert.Same(original, strips[0].Device);
            Assert.Null(master.SelectedItem);
            Assert.Contains(Children<TextBlock>(master), t => t.IsVisible && t.Text == original.Name);
            Assert.Empty(devices.SwitchedDeviceIds);
            Save("excluded-default");
            original.IsExcluded = false;
            devices.ActivePlaybackDevices.Insert(0, original);
            devices.PublishDevices();
            Pump();
            Assert.Same(original, master.SelectedItem);
            Assert.Empty(devices.SwitchedDeviceIds);
            var originalLevels = strips.Select(s => s.Volume).ToArray();
            CheckTrackDrag(Children<Slider>(strips[1]).Single());
            vm.MixerVM.GameVolume = originalLevels[1];
            DragUp(Children<Slider>(strips[0]).Single());
            Assert.True(audio.MasterVolume > originalLevels[0]);
            vm.MixerVM.MasterVolume = originalLevels[0];
            foreach (var strip in strips)
            {
                var slider = Children<Slider>(strip).Single();
                float start = strip.Volume;
                Wheel(slider, 120, Mouse.PreviewMouseWheelEvent);
                Assert.Equal(start + .02f, strip.Volume, 4);
                Wheel(slider, -120, Mouse.PreviewMouseWheelEvent);
                KeyPress(slider, Key.Up);
                Assert.Equal(start + .01f, strip.Volume, 4);
                KeyPress(slider, Key.Down);
                Go($"Mute {strip.Tag}");
                Assert.True(strip.Muted);
                Go($"Unmute {strip.Tag}");
                Assert.Equal(start, strip.Volume, 4);
            }
            Assert.Equal(originalLevels, new[] { audio.MasterVolume, audio.GameVolume, audio.MediaVolume, audio.ChatVolume, audio.MicVolume });
            Wheel(master, 120, Mouse.PreviewMouseWheelEvent);
            Wheel(Children<ScrollViewer>(strips[1]).First(), 120, Mouse.PreviewMouseWheelEvent);
            Assert.Equal(.72f, audio.MasterVolume);
            Assert.Equal(.85f, audio.GameVolume);
            var media = Children<ChannelStrip>(window).Single(c => c.Tag is "Media");
            var picker = Children<ComboBox>(media).Single(c => c.Name == "Picker");
            picker.SetCurrentValue(ComboBox.SelectedItemProperty, devices.PlaybackDevices[1]);
            Pump();
            Assert.False(vm.DeviceManagerVM.UseSameDeviceOnAllChannels);
            Assert.Equal("Speakers", cfg.MediaDeviceId);
            Go("Mute Mic");
            headset.Wheel(.2f);
            Pump();
            var balance = Children<Slider>(window).Single(s => s.IsVisible && s.Minimum == -1);
            var balanceTrack = (Track)balance.Template.FindName("PART_Track", balance);
            WaitForBalance(balanceTrack.Thumb);
            vm.MixerVM.UpdatePeaks();
            Save("split-minimum", true);
            window.Width = 1140;
            window.Height = 780;
            Save("split", true);
            Assert.True(audio.MicMuted);
            void CheckBalance(float expected)
            {
                Pump();
                Assert.Equal(expected, vm.MixerVM.ChatMixBalance);
                Assert.Equal(expected, audio.ChatMixBalance);
                Assert.Equal(expected, cfg.ChatMixBalance);
                Assert.Equal(expected, balance.Value, 4);
                Assert.Equal(expected, balanceTrack.Value, 4);
                var thumb = balanceTrack.Thumb;
                WaitForBalance(thumb);
                var left = thumb.TranslatePoint(new System.Windows.Point(), balanceTrack).X;
                var travel = balanceTrack.ActualWidth - thumb.ActualWidth;
                Assert.True(travel > 200);
                Assert.InRange(Math.Abs(left - travel * (expected + 1) / 2), 0, 1);
            }
            CheckBalance(.2f);
            var handle = balanceTrack.Thumb;
            vm.MixerVM.SetChatMixFromHardware(.8f);
            balance.UpdateLayout();
            Assert.Equal(.8f, audio.ChatMixBalance);
            Assert.Equal(.8f, cfg.ChatMixBalance);
            Assert.Equal(.8, balance.Value, 4);
            if (SystemParameters.ClientAreaAnimation)
            {
                // A reversal before the next frame must start where the handle was drawn.
                double drawn = handle.TranslatePoint(default, balanceTrack).X;
                Assert.InRange(Math.Abs(drawn - .6 * (balanceTrack.ActualWidth - handle.ActualWidth)), 0, 1);
                vm.MixerVM.SetChatMixFromHardware(-.4f);
                balance.UpdateLayout();
                Assert.InRange(Math.Abs(handle.TranslatePoint(default, balanceTrack).X - drawn), 0, 1);
                Assert.Equal(-.4f, audio.ChatMixBalance);
            }
            Go("Center Game–Chat balance");
            Assert.Equal(0, handle.RenderTransform.Value.OffsetX);
            CheckBalance(0);
            vm.MixerVM.SetChatMixFromHardware(.7f);
            KeyPress(balance, Key.Left);
            Assert.Equal(0, handle.RenderTransform.Value.OffsetX);
            CheckBalance(.69f);
            vm.MixerVM.SetChatMixFromHardware(0);
            Go("Center Game–Chat balance");
            Assert.Equal(0, handle.RenderTransform.Value.OffsetX);
            CheckBalance(0);
            vm.MixerVM.SetChatMixFromHardware(.2f);
            CheckTrackDrag(balance);
            Assert.Equal(0, handle.RenderTransform.Value.OffsetX);
            Go("Center Game–Chat balance");
            CheckBalance(0);
            foreach (var level in new[] { .21f, .49f, .51f, 0f, -.34f, -1f, 1f })
            {
                System.Threading.Tasks.Task.Run(() =>
                {
                    headset.Status.Balance = level;
                    headset.Wheel(level);
                    headset.RaiseStatus();
                }).GetAwaiter().GetResult();
                CheckBalance(level);
            }
            Go("Center Game–Chat balance");
            CheckBalance(0);
            KeyPress(balance, Key.Left);
            CheckBalance(-.01f);
            DoubleClick(balance);
            CheckBalance(0);
            headset.Wheel(-.06f);
            CheckBalance(-.06f);
            headset.Wheel(0);
            CheckBalance(0);
            Go("Unmute Mic");
            picker.SetCurrentValue(ComboBox.SelectedItemProperty, devices.PlaybackDevices[0]);
            Pump();
            Assert.True(vm.DeviceManagerVM.UseSameDeviceOnAllChannels);
            Assert.Equal(0, audio.ChatMixBalance);
            foreach (var strip in new[] { strips[1], strips[3] })
            {
                var channelPicker = Children<ComboBox>(strip).Single(c => c.Name == "Picker");
                KeyPress(channelPicker, Key.Down);
                Assert.False(cfg.UseSameDeviceOnAllChannels);
                Assert.Equal(speakers.Id, strip.Tag is "Game" ? cfg.GameDeviceId : cfg.ChatDeviceId);
                KeyPress(channelPicker, Key.Up);
                Assert.True(cfg.UseSameDeviceOnAllChannels);
            }
            audio.External(.47f, true);
            Pump();
            Assert.Equal(.47f, cfg.MasterVolume);
            Assert.True(vm.MixerVM.MasterMuted);
            audio.External(.7f, false);
            Go("Move Steam");
            Go("Master");
            Assert.Equal("Steam", Assert.Single(vm.MixerVM.MasterSessions).ProcessName);
            Save("master-app");
            Go("Move Steam");
            Go("Game");
            Assert.Empty(vm.MixerVM.MasterSessions);
            Go("Move Steam");
            Go("Media");
            Assert.Contains(vm.MixerVM.MediaSessions, a => a.ProcessName == "Steam");
            Go("Move Steam");
            Go("Chat");
            Assert.Contains(vm.MixerVM.ChatSessions, a => a.ProcessName == "Steam");
            Go("Assign apps to Game");
            var assign = Children<Button>(window.DialogContent).Single(b => b.IsVisible && b.DataContext is AppSessionModel { ProcessName: "Steam" });
            Click(assign);
            Assert.Contains(vm.MixerVM.GameSessions, a => a.ProcessName == "Steam");
            Go("App routing");
            var destination = Children<ComboBox>(window.DialogContent).Single(c => c.DataContext is AppSessionModel { ProcessName: "Steam" });
            destination.SetCurrentValue(ComboBox.SelectedItemProperty, AppChannel.Master);
            Pump();
            Assert.Equal("Steam", Assert.Single(vm.MixerVM.MasterSessions).ProcessName);
            var link = Children<CheckBox>(window.DialogContent).Single();
            CheckSwitch(link);
            link.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            Pump();
            CheckSwitch(link);
            Go("Done");
            Assert.False(cfg.UseSameDeviceOnAllChannels);
            devices.PublishDevices();
            Go("Devices");
            Go("Mixer");
            Assert.False(vm.DeviceManagerVM.UseSameDeviceOnAllChannels);
            var compactLink = Children<CheckBox>(strips[0]).Single();
            CheckSwitch(compactLink);
            compactLink.SetCurrentValue(CheckBox.IsCheckedProperty, true);
            Pump();
            CheckSwitch(compactLink);
            Assert.True(cfg.UseSameDeviceOnAllChannels);
            Go("Headset menu");
            hs.IsHardwareMicMuted = true;
            Pump();
            Assert.Contains(Children<TextBlock>(window.DialogContent), t => t.IsVisible && t.Text == "Headset mic muted");
            hs.IsHardwareMicMuted = false;
            Pump();
            Children<ComboBox>(window.DialogContent).Single().SetCurrentValue(ComboBox.SelectedIndexProperty, 3);
            Go("Headset settings");
            Assert.Equal("Headset", vm.HardwareVM.Section);
            Assert.Equal(3, cfg.SidetoneLevel);
            Assert.Equal(3, Children<ComboBox>(strips[4]).Single(c => c.Name != "Picker").SelectedIndex);
            Go("Windows");
            var rememberVolume = Children<CheckBox>(window).Single(b => b.IsVisible && AutomationProperties.GetName(b) == "Remember volume per device");
            rememberVolume.SetCurrentValue(CheckBox.IsCheckedProperty, false);
            Assert.False(cfg.RememberVolumePerDevice);
            vm.HardwareVM.RememberVolumePerDevice = true;
            Pump();
            Assert.True(rememberVolume.IsChecked);
            vm.HardwareVM.SetHotkeyRegistrationStatus(true, ["Ctrl+Alt+M"]);
            Save("conflict");
            Go("Backup & updates");
            Go("Check for updates");
            Assert.Contains("Could not", vm.HardwareVM.UpdateStatusText);
            Assert.False(window.UpdateBanner.IsVisible);
            update.Release = new UpdateInfoModel
            {
                IsUpdateAvailable = true,
                LatestVersion = "1.3.0",
                ReleaseUrl = "https://github.com/brazaoo4/novasonics/releases/tag/v1.3.0",
                ReleaseNotes = "- Periodic update checks\n- In-app banner & tray indicator"
            };
            Go("Check for updates");
            Assert.True(window.UpdateBanner.IsVisible);
            Go("Mixer");
            Assert.True(window.UpdateBanner.IsVisible);
            Go("View update details");
            Assert.Equal(3, vm.SelectedTabIndex);
            Assert.Equal("Backup & updates", vm.HardwareVM.Section);
            Go("Dismiss update banner");
            Assert.False(window.UpdateBanner.IsVisible);
            Assert.True(vm.HardwareVM.IsUpdateAvailable);
            Go("Check for updates");
            Assert.True(window.UpdateBanner.IsVisible);
            Go("Install and restart");
            Assert.True(vm.HardwareVM.IsBusyUpdating);
            Assert.Equal(42, vm.HardwareVM.DownloadProgress);
            Assert.Equal(1, update.Requests);
            Save("update");
            update.Download.SetResult(true);
            Pump();
            Go("Devices");
            Go("Excluded devices");
            Save("excluded");
            Go("Actions for Headphones");
            devices.PublishDevices();
            Pump();
            Assert.True(Find("Forget offline device").IsEnabled);
            Go("Close dialog");
            Go("Actions for NVIDIA Output");
            Assert.DoesNotContain(Children<Button>(window.DialogContent), b => b.IsVisible && b.Content is "Forget offline device");
            Go("Close dialog");
            Go("Actions for JBL Flip 6");
            Go("Move up");
            Assert.Equal("JBL Flip 6", cfg.PriorityDevices[2]);
            Go("Actions for JBL Flip 6");
            Go("Move down");
            Go("Actions for JBL Flip 6");
            Go("Exclude from switching");
            Assert.Contains("JBL Flip 6", cfg.ExcludedDevices);
            Go("Actions for JBL Flip 6");
            Go("Restore to priority");
            Assert.DoesNotContain("JBL Flip 6", cfg.ExcludedDevices);
            Assert.Equal("JBL Flip 6", cfg.PriorityDevices.Last());
            var cleanButton = Find("Clean Windows mixer…");
            cleanButton.Focus();
            Click(cleanButton);
            var clearsBefore = routing.ClearAllCount;
            Assert.True(window.DismissButton.IsFocused);
            Assert.True(window.DismissButton.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            KeyPress(Find("Cancel"), Key.Escape);
            Assert.False(window.Overlay.IsVisible);
            Assert.True(cleanButton.IsFocused);
            Assert.Equal(clearsBefore, routing.ClearAllCount);
            Go("Clean Windows mixer…");
            Go("Clean mixer");
            Assert.True(devices.Purged.Task.Wait(TimeSpan.FromSeconds(3)));
            Assert.Equal(clearsBefore + 1, routing.ClearAllCount);
            Go("Equalizer");
            var bands = Children<Slider>(window).Where(s => s.IsVisible).ToArray();
            var band = bands[0];
            CheckTrackDrag(band);
            Go("Undo");
            Assert.Equal(-2, band.Value);
            band.Focus();
            CheckTrackDrag(bands[1]);
            Go("Undo");
            Assert.Equal(-1, bands[1].Value);
            DragUp(band);
            Assert.True(vm.EqualizerVM.Bands[0].GainDb > -2);
            Go("Undo");
            Assert.Equal(-2, band.Value);
            KeyPress(band, Key.Up);
            Assert.Equal(-1.5f, vm.EqualizerVM.Bands[0].GainDb);
            Wheel(band, 120, Mouse.MouseWheelEvent);
            Assert.Equal(-1, vm.EqualizerVM.Bands[0].GainDb);
            Go("Undo");
            Assert.Equal(-1.5f, vm.EqualizerVM.Bands[0].GainDb);
            DoubleClick(band);
            Assert.Equal(0, vm.EqualizerVM.Bands[0].GainDb);
            Go("Undo");
            Assert.Equal(-1.5f, vm.EqualizerVM.Bands[0].GainDb);
            Go("Reset to flat");
            Go("Reset to flat");
            Assert.Equal(1, headset.MicResetCalls);
            Assert.Equal(7, vm.HardwareVM.HardwareMicVolume);
            Go("Undo");
            Assert.Equal(-1.5f, vm.EqualizerVM.Bands[0].GainDb);
            Assert.Equal(7, vm.HardwareVM.HardwareMicVolume);
            Go("Media");
            Go("Voice");
            Go("Custom");
            Go("Game");
            Assert.Equal("Custom", Children<ComboBox>(window).Single(c => c.IsVisible).SelectedItem);
            // Exercise Gen 2 EQ target selector & SavePresetPanel dialog
            hs.IsGen2PeqSupported = true;
            Pump();
            Go("Bluetooth");
            Assert.Equal(EqualizerTarget.Bluetooth, vm.EqualizerVM.SelectedTarget);
            Go("Mic");
            Assert.Equal(EqualizerTarget.Microphone, vm.EqualizerVM.SelectedTarget);
            Go("2.4 GHz");
            Assert.Equal(EqualizerTarget.Wireless24G, vm.EqualizerVM.SelectedTarget);
            hs.IsGen2PeqSupported = false;
            Pump();
            Go("Save preset");
            Assert.True(window.Overlay.IsVisible);
            Go("Cancel");
            Assert.False(window.Overlay.IsVisible);
            Go("Save now");
            Assert.Contains("Committed", vm.EqualizerVM.StatusMessage);
            KeyPress(band, Key.Up);
            cfg.GameVolume = .41f;
            cfg.MediaVolume = .30f;
            cfg.ChatVolume = .50f;
            cfg.MicVolume = 1f;
            cfg.UseSameDeviceOnAllChannels = false;
            cfg.ChannelEqualizerPresets["Game"] = "Flat";
            cfg.AppChannelAssignments["paused"] = "master";
            routing.Routes.Clear();
            config.RaiseConfigImported();
            Pump();
            Assert.False(vm.EqualizerVM.CanUndo);
            Assert.Equal(0, band.Value);
            Assert.False(vm.DeviceManagerVM.UseSameDeviceOnAllChannels);
            Assert.Equal(.41f, audio.GameVolume);
            Assert.Contains(("paused", original.Id), routing.Routes);
            Go("Mixer");
            Assert.False(cfg.UseSameDeviceOnAllChannels);
            vm.DeviceManagerVM.UseSameDeviceOnAllChannels = true;
            Pump();
            foreach (int battery in new[] { 0, 30, 20, 10 })
            {
                hs.BatteryPercent = battery;
                headset.RaiseStatus();
                Pump();
                CheckBattery(batteryIcon, battery);
            }
            Assert.Equal([30], toast.BatteryAlerts);
            hs.IsCharging = true;
            headset.RaiseStatus();
            Save("charging");
            Assert.Single(toast.BatteryAlerts);
            vm.HardwareVM.SidetoneLevel = 0;
            vm.HardwareVM.IsBusyUpdating = false;
            vm.HardwareVM.IsUpdateAvailable = false;
            hs.IsCharging = hs.IsHeadsetOnline = false;
            headset.RaiseStatus();
            devices.PublishDefault(devices.PlaybackDevices[2]);
            Assert.False(devices.Capture.Task.IsCompleted);
            KeyPress(Children<ComboBox>(strips[4]).Single(c => c.Name == "Picker"), Key.Down);
            Assert.True(devices.Capture.Task.Wait(TimeSpan.FromSeconds(3)));
            Assert.Equal("capture2", devices.Capture.Task.Result);
            Assert.Equal("capture2", cfg.MicDeviceId);
            Assert.Equal("Mic array", cfg.MicDeviceName);
            Assert.True(cfg.UseSameDeviceOnAllChannels);
            devices.CaptureDevices.RemoveAt(0);
            devices.PublishDevices();
            audio.ActiveSessions.Clear();
            audio.ActiveSessions.Add(new AppSessionModel { ProcessName = "SystemSounds", DisplayName = "System sounds" });
            audio.MasterPeak = audio.MicPeak = audio.GamePeak = audio.ChatPeak = audio.MediaPeak = 0;
            audio.RefreshSessions();
            vm.MixerVM.UpdatePeaks();
            Save("quiet", true);
            Assert.False(batteryIcon.IsVisible);
            Go("Settings");
            Go("Headset");
            Save("offline-settings");
            Go("Mixer");
            window.Width = 1290;
            window.Height = 800;
            Save("quiet-wide");
            Go("Maximize or restore");
            Save("maximized");
            Go("Maximize or restore");
            window.Width = 980;
            window.Height = 650;
            Save("quiet-minimum", true);
            devices.PlaybackDevices[2].Name = "Long device name for an external monitor connected through a docking station via HDMI";
            for (int i = 0; i < 30; i++) audio.ActiveSessions.Add(new AppSessionModel { ProcessName = $"Long audio process name {i}" });
            audio.RefreshSessions();
            Save("overflow");
            Go("App routing");
            Save("routing-overflow");
            Go("Done");
            CheckTrayMenuAndTooltips(window, vm, headset, devices, audio, toast);

            // Exercise full Windows endpoint labels and both lists in a single viewport.
            window.Width = 1140;
            window.Height = 780;
            hs.IsCharging = hs.IsHardwareMicMuted = false;
            hs.BatteryPercent = 62;
            original.Name = "Headphones (Arctis Nova 7)";
            original.Description = "Arctis Nova 7";
            speakers.Name = "Speakers (Realtek(R) Audio)";
            speakers.PriorityOrder = 3;
            devices.PlaybackDevices[2].Name = "L29w-30 (NVIDIA High Definition Audio)";
            devices.PlaybackDevices[3].Name = "Speakers (JBL Flip 6)";
            devices.PlaybackDevices[3].PriorityOrder = 1;
            devices.PlaybackDevices[3].Description = "Disconnected / Offline";
            devices.PlaybackDevices[4].Name = "Headphones (Realtek(R) Audio)";
            devices.PlaybackDevices[5].Name = "NVIDIA Output (NVIDIA High Definition Audio)";
            devices.PlaybackDevices.Add(new AudioDeviceModel { Name = "Digital Audio (S/PDIF)", IsExcluded = true, IsOnline = false });
            devices.PublishDefault(original);
            devices.PublishDevices();
            Go("Devices");
            Go("Excluded devices");
            Save("devices-current", true, () => CheckDeviceLayout(devicePage, false));
            Go("Excluded devices");
            Save("devices-expanded", true, () => CheckDeviceLayout(devicePage, true));
            Assert.DoesNotContain(Children<TextBlock>(devicePage), t => t.IsVisible && t.Text == "Disconnected / Offline");
            window.Width = 1080;
            window.Height = 740;
            Save("devices-breakpoint");
            Assert.Equal(0, devicePage.DeviceList.ScrollableHeight);
            window.Width = 980;
            window.Height = 650;
            Save("devices-expanded-minimum", true, () => CheckDeviceLayout(devicePage, true));
            var excluded = devices.PlaybackDevices[4];
            excluded.Name = "USB display (HDMI)";
            excluded.IsOnline = true;
            Pump();
            Assert.Contains(Children<TextBlock>(devicePage.ExcludedList), t => t.DataContext == excluded && t.Text == "Available");
            Assert.Contains(Children<Glyph>(devicePage.ExcludedList), g => g.DataContext == excluded && g.Kind == "Monitor");
            excluded.Name = "Headphones (Realtek(R) Audio)";
            excluded.IsOnline = false;
            Go("Excluded devices");
            Save("devices-current-minimum", true, () => CheckDeviceLayout(devicePage, false));
            var previousOutput = Find("Previous output");
            var previousBinding = vm.HardwareVM.HotkeyItems.Single(h => h.ActionKey == HotkeyActions.PreviousDevice);
            Assert.True(vm.HardwareVM.TryAssignHotkey(previousBinding, HotkeyBinding.ModMask, 0x21));
            Save("devices-custom-shortcut");
            Assert.Contains(Children<TextBlock>(previousOutput), t => t.IsVisible && t.Text == "Ctrl+Alt+Shift+Win+PageUp");
            Assert.Equal(vm.HardwareVM.PreviousDeviceHotkeyText, previousOutput.ToolTip);
            Assert.Equal(vm.HardwareVM.PreviousDeviceHotkeyText, AutomationProperties.GetAcceleratorKey(previousOutput));
            vm.HardwareVM.GlobalHotkeysEnabled = false;
            Pump();
            Assert.DoesNotContain(Children<TextBlock>(previousOutput), t => t.IsVisible && t.Text == vm.HardwareVM.PreviousDeviceHotkeyText);
            Assert.Empty(AutomationProperties.GetAcceleratorKey(previousOutput));
            Assert.True(previousOutput.IsEnabled && Find("Next output").IsEnabled);
            vm.HardwareVM.ResetDefaultHotkeys();
            vm.HardwareVM.GlobalHotkeysEnabled = true;
            for (int i = 0; i < 10; i++)
                devices.PlaybackDevices.Add(new AudioDeviceModel { Name = $"Extra output {i}", IsExcluded = true, IsOnline = false });
            devices.PublishDevices();
            Go("Excluded devices");
            Save("devices-overflow");
            Assert.True(devicePage.DeviceList.ScrollableHeight > 0);
            Assert.InRange(devicePage.ShowExcluded.TranslatePoint(default, devicePage.DeviceList).Y, 0, 15);
            Go("Restore Digital Audio (S/PDIF) to priority");
            Assert.Equal("Digital Audio (S/PDIF)", cfg.PriorityDevices.Last());
            audio.ActiveSessions.Clear();
            audio.RefreshSessions();
            devices.ActivePlaybackDevices.Clear();
            devices.CaptureDevices.Clear();
            devices.PlaybackDevices.Clear();
            devices.CurrentDefaultDevice = null;
            devices.PublishDevices();
            hs.IsDeviceConnected = false;
            Save("devices-empty");
            Assert.False(previousOutput.IsEnabled);
            Assert.Contains(Children<TextBlock>(devicePage), t => t.IsVisible && t.Text.StartsWith("No priority outputs", StringComparison.Ordinal));
            Go("Mixer");
            Save("empty");
            Go("App routing");
            Save("routing-empty");
            Go("Done");
            Assert.Empty(devices.SwitchedDeviceIds);
            Go("Minimize");
            Assert.False(audio.SetActiveCalls.Last());
            window.WindowState = WindowState.Normal;
            Go("Close");
            Assert.False(window.IsVisible);
            Assert.False(audio.SetActiveCalls.Last());
            CheckHiddenMessages(window, devices, headset, audio, toast, config);
            window.BringToFront();
            Assert.True(audio.SetActiveCalls.Last());
            vm.HardwareVM.StartMinimizedToTray = false;
            Go("Close");
            Assert.False(window.IsVisible);
            Pump();
            Assert.True(errors.ToString().Length == 0, errors.ToString());
        }
        finally
        {
            source.Listeners.Remove(listener);
            source.Switch.Level = previous;
            app.Shutdown();
            Pump(); // Shutdown is queued. Release Application.Current before non-UI tests run.
        }
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Threading;
using NovaSonics.Models;
using NovaSonics.Services;
using NovaSonics.ViewModels;
using NovaSonics.Views;

namespace NovaSonics
{
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Window lifecycle disposes NotifyIcon in OnClosing and PrepareForExit.")]
    public partial class MainWindow : Window
    {
        private readonly MainViewModel _viewModel;
        private readonly IConfigService _configService;
        private readonly INotificationService _notificationService;
        private System.Windows.Forms.NotifyIcon? _notifyIcon;
        private Font? _trayBoldFont;
        private bool _isExplicitExit;
        private int _lastTrayBattery = -2;
        private bool _lastTrayOnline;
        private bool _lastTrayCharging;
        private int _lastTrayAlertThreshold = -1;
        private bool _lastTrayUpdateAvailable;
        private WindowState _restoreWindowState = WindowState.Normal;
        private IInputElement? _previousFocus;
        public static readonly DependencyProperty IsTightProperty =
            DependencyProperty.Register(nameof(IsTight), typeof(bool), typeof(MainWindow));
        public bool IsTight
        {
            get => (bool)GetValue(IsTightProperty);
            private set => SetValue(IsTightProperty, value);
        }

        private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            IsTight = e.NewSize.Width < 1080 || e.NewSize.Height < 740;
            double inset = IsTight ? 16 : Math.Clamp(e.NewSize.Width * .03, 34, 45);
            Brand.Margin = new Thickness(inset, 0, 0, 0);
            HeaderBar.Height = IsTight ? 57 : 69;
            Model.Visibility = e.NewSize.Width < 1090 ? Visibility.Collapsed : Visibility.Visible;
            UpdateBannerContent.Margin = new Thickness(inset, 9, inset, 9);
            Pages.Margin = new Thickness(inset, 0, inset, IsTight ? 16 : 28);
        }

        internal void ShowPanel(string title, FrameworkElement content)
        {
            if (!Overlay.IsVisible) _previousFocus = Keyboard.FocusedElement;
            DialogTitle.Text = title;
            DialogContent.Content = content;
            Workspace.IsEnabled = false;
            Overlay.Visibility = Visibility.Visible;
            DismissButton.Focus();
        }

        internal void ClosePanel()
        {
            if (!Overlay.IsVisible) return;
            Overlay.Visibility = Visibility.Collapsed;
            DialogContent.Content = null;
            Workspace.IsEnabled = true;
            if (_previousFocus is UIElement { IsVisible: true, IsEnabled: true } element) element.Focus();
            else Workspace.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            _previousFocus = null;
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != Key.Escape || !Overlay.IsVisible) return;
            ClosePanel();
            e.Handled = true;
        }

        private void Dismiss_Click(object sender, RoutedEventArgs e) => ClosePanel();

        protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
        {
            base.OnPreviewMouseDown(e);
            if (Mouse.Captured != null ||
                (Keyboard.FocusedElement == null && FocusManager.GetFocusedElement(this) == null))
            {
                return;
            }
            if (e.OriginalSource is DependencyObject source && !HasFocusableAncestor(source))
            {
                ClearKeyboardFocus();
            }
        }

        private void Window_PreviewMouseDownOutsideCapturedElement(object sender, MouseButtonEventArgs e)
        {
            if ((Mouse.Captured ?? e.OriginalSource) is ComboBox combo)
            {
                // Run after ComboBox's own class handler finishes closing the popup,
                // because ComboBox.OnMouseButtonDown re-focuses itself before calling Close().
                Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    if (!combo.IsDropDownOpen && IsFocusedInside(combo))
                    {
                        ClearKeyboardFocus();
                    }
                });
            }
        }

        private bool IsFocusedInside(ComboBox combo)
        {
            if (combo.IsKeyboardFocusWithin) return true;
            if (FocusManager.GetFocusedElement(this) is not DependencyObject focused) return false;
            return ReferenceEquals(focused, combo) ||
                   combo.IsAncestorOf(focused) ||
                   ReferenceEquals(System.Windows.Controls.ItemsControl.ItemsControlFromItemContainer(focused), combo);
        }

        private bool HasFocusableAncestor(DependencyObject? current)
        {
            while (current != null && !ReferenceEquals(current, this))
            {
                if (current is UIElement { Focusable: true, IsEnabled: true } ||
                    current is ContentElement { Focusable: true, IsEnabled: true })
                {
                    return true;
                }
                current = (current is System.Windows.Media.Visual || current is System.Windows.Media.Media3D.Visual3D)
                    ? System.Windows.Media.VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void ClearKeyboardFocus()
        {
            if (Keyboard.FocusedElement is DependencyObject focused &&
                FocusManager.GetFocusScope(focused) is { } scope)
            {
                FocusManager.SetFocusedElement(scope, null);
            }
            FocusManager.SetFocusedElement(this, null);
            Keyboard.ClearFocus();
        }

        private void Headset_Click(object sender, RoutedEventArgs e) =>
            ShowPanel(_viewModel.HeadsetStatus.DeviceModelName, new HeadsetPanel());

        private void UpdateDetails_Click(object sender, RoutedEventArgs e) =>
            OpenSettings("Backup & updates");

        internal void OpenSettings(string section)
        {
            if (Overlay.IsVisible) ClosePanel();
            _viewModel.HardwareVM.Section = section;
            _viewModel.SelectTab(3);
        }

        internal void Confirm(string title, string message, string action, ICommand command) =>
            ShowPanel(title, new ConfirmationPanel(message, action, command));
        private IntPtr _hwnd;
        private HwndSource? _hwndSource;

        private const int WM_HOTKEY = 0x0312;
        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;
        private const int DBT_DEVICEARRIVAL = 0x8000;
        private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;
        private const int HOTKEY_PREV_DEVICE = 9001;
        private const int HOTKEY_NEXT_DEVICE = 9002;
        private const int HOTKEY_VOL_UP = 9003;
        private const int HOTKEY_VOL_DOWN = 9004;
        private const int HOTKEY_MUTE = 9005;
        private const int HOTKEY_MIC_MUTE = 9006;

        private static readonly (int Id, string ActionKey)[] HotkeyActionIds =
        {
            (HOTKEY_PREV_DEVICE, HotkeyActions.PreviousDevice),
            (HOTKEY_NEXT_DEVICE, HotkeyActions.NextDevice),
            (HOTKEY_VOL_UP, HotkeyActions.VolumeUp),
            (HOTKEY_VOL_DOWN, HotkeyActions.VolumeDown),
            (HOTKEY_MUTE, HotkeyActions.ToggleMasterMute),
            (HOTKEY_MIC_MUTE, HotkeyActions.ToggleMicMute)
        };

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool DestroyIcon(IntPtr hIcon);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

        [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint RegisterWindowMessage(string lpString);

        [LibraryImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetForegroundWindow(IntPtr hWnd);

        public static void TrimMemory()
        {
            try
            {
                GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
            }
            catch { }
        }

        private uint _wmShowApp;

        public MainWindow(MainViewModel viewModel, IConfigService configService, INotificationService notificationService)
            : this(viewModel, configService, notificationService, attachShell: true)
        {
        }

        internal MainWindow(MainViewModel viewModel, IConfigService configService, INotificationService notificationService, bool attachShell)
        {
            InitializeComponent();
            _viewModel = viewModel;
            _configService = configService;
            _notificationService = notificationService;
            DataContext = _viewModel;

            if (attachShell)
            {
                InitializeTrayIcon();
                UpdateTrayIconAndTooltip();
                _viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
                _viewModel.HardwareVM.PropertyChanged += OnHardwareViewModelPropertyChanged;
                SourceInitialized += MainWindow_SourceInitialized;
                _configService.GlobalHotkeysEnabledChanged += OnGlobalHotkeysEnabledChanged;
                _configService.HotkeyBindingsChanged += OnHotkeyBindingsChanged;
            }

            AddHandler(Mouse.PreviewMouseDownOutsideCapturedElementEvent,
                new MouseButtonEventHandler(Window_PreviewMouseDownOutsideCapturedElement),
                handledEventsToo: true);
            IsVisibleChanged += (s, e) => UpdateUiActiveState();
            StateChanged += (s, e) =>
            {
                Root.Margin = WindowState == WindowState.Maximized
                    ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
                if (WindowState != WindowState.Minimized)
                {
                    _restoreWindowState = WindowState;
                }
                UpdateUiActiveState();
            };
        }

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(HwndHook);

            try
            {
                _wmShowApp = RegisterWindowMessage(App.WindowMessageShowApp);
            }
            catch { }

            bool hotkeysEnabled;
            lock (_configService.SyncRoot) { hotkeysEnabled = _configService.Config.GlobalHotkeysEnabled; }
            ApplyGlobalHotkeyRegistration(hotkeysEnabled);
        }

        private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.HeadsetStatus))
            {
                UpdateTrayIconAndTooltip();
            }
        }

        private void OnHardwareViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(HardwareViewModel.IsUpdateAvailable) or nameof(HardwareViewModel.AvailableVersion))
            {
                if (Dispatcher.CheckAccess())
                {
                    UpdateTrayIconAndTooltip();
                }
                else
                {
                    Dispatcher.BeginInvoke(UpdateTrayIconAndTooltip);
                }
            }
        }

        private void OnGlobalHotkeysEnabledChanged(object? sender, bool enabled)
        {
            if (Dispatcher.CheckAccess())
            {
                ApplyGlobalHotkeyRegistration(enabled);
            }
            else
            {
                Dispatcher.BeginInvoke(() => ApplyGlobalHotkeyRegistration(enabled));
            }
        }

        private void OnHotkeyBindingsChanged(object? sender, EventArgs e)
        {
            bool enabled;
            lock (_configService.SyncRoot) { enabled = _configService.Config.GlobalHotkeysEnabled; }
            OnGlobalHotkeysEnabledChanged(sender, enabled);
        }

        private void ApplyGlobalHotkeyRegistration(bool enabled)
        {
            if (_hwnd == IntPtr.Zero) return;

            // Clear existing bindings first so re-applying is always idempotent
            UnregisterHotkeyIdsOnly();
            ApplyGlobalHotkeyRegistrationCore(enabled, (id, mods, vk) => RegisterHotKey(_hwnd, id, mods, vk));
        }

        internal void ApplyGlobalHotkeyRegistrationCore(bool enabled, Func<int, uint, uint, bool> registerFunc)
        {
            if (!enabled)
            {
                _viewModel.HardwareVM.SetHotkeyRegistrationStatus(false, Array.Empty<string>());
                return;
            }

            Dictionary<string, HotkeyBinding> snapshot;
            lock (_configService.SyncRoot)
            {
                _configService.Config.ValidateAndSanitize();
                snapshot = _configService.Config.HotkeyBindings != null
                    ? _configService.Config.HotkeyBindings.ToDictionary(k => k.Key, v => v.Value.Clone(), StringComparer.OrdinalIgnoreCase)
                    : HotkeyActions.CreateDefaults();
            }

            var conflicts = new List<string>();
            var actionConflicts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (id, actionKey) in HotkeyActionIds)
            {
                if (!snapshot.TryGetValue(actionKey, out var binding) || binding.IsEmpty || !binding.IsValid)
                {
                    continue;
                }

                string label = binding.ToDisplayString();
                if (!registerFunc(id, binding.Modifiers, binding.VirtualKey))
                {
                    conflicts.Add(label);
                    actionConflicts[actionKey] = $"{label} is in use by another app";
                    System.Diagnostics.Debug.WriteLine($"Global hotkey conflict: {label} ({actionKey}) is already registered by another application.");
                }
            }

            _viewModel.HardwareVM.SetHotkeyRegistrationStatus(true, conflicts, actionConflicts);
        }

        internal IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_wmShowApp != 0 && (uint)msg == _wmShowApp)
            {
                ShowWindow();
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_DEVICECHANGE)
            {
                int eventType = wParam.ToInt32();
                if (eventType == DBT_DEVNODES_CHANGED || eventType == DBT_DEVICEARRIVAL || eventType == DBT_DEVICEREMOVECOMPLETE)
                {
                    _viewModel.OnSystemDeviceChange();
                }
                return IntPtr.Zero;
            }

            if (msg == WM_HOTKEY)
            {
                bool showNotifications;
                lock (_configService.SyncRoot) { showNotifications = _configService.Config.ShowHotkeyNotifications; }

                int id = wParam.ToInt32();
                switch (id)
                {
                    case HOTKEY_PREV_DEVICE:
                        _viewModel.DeviceManagerVM.SwitchPreviousDeviceFromHotkey(showNotifications);
                        handled = true;
                        break;
                    case HOTKEY_NEXT_DEVICE:
                        _viewModel.DeviceManagerVM.SwitchNextDeviceFromHotkey(showNotifications);
                        handled = true;
                        break;
                    case HOTKEY_VOL_UP:
                        _viewModel.MixerVM.MasterVolume = Math.Clamp(_viewModel.MixerVM.MasterVolume + 0.05f, 0f, 1f);
                        handled = true;
                        break;
                    case HOTKEY_VOL_DOWN:
                        _viewModel.MixerVM.MasterVolume = Math.Clamp(_viewModel.MixerVM.MasterVolume - 0.05f, 0f, 1f);
                        handled = true;
                        break;
                    case HOTKEY_MUTE:
                        _viewModel.MixerVM.ToggleMasterMute();
                        handled = true;
                        break;
                    case HOTKEY_MIC_MUTE:
                        _viewModel.MixerVM.ToggleMicMute();
                        if (showNotifications)
                        {
                            _notificationService.ShowCustomToast(
                                "Microphone",
                                _viewModel.MixerVM.MicMuted ? "Microphone muted." : "Microphone unmuted.");
                        }
                        handled = true;
                        break;
                }
            }
            return IntPtr.Zero;
        }

        private void InitializeTrayIcon()
        {
            try
            {
                _notifyIcon = new System.Windows.Forms.NotifyIcon
                {
                    Text = "NovaSonics",
                    Visible = true
                };

                RenderTrayIcon(false, 0, false, false);

                _notifyIcon.Click += (s, e) =>
                {
                    if (e is System.Windows.Forms.MouseEventArgs me && me.Button == System.Windows.Forms.MouseButtons.Left)
                    {
                        ToggleWindow();
                    }
                };

                _notifyIcon.BalloonTipClicked += (s, e) => OnBalloonTipClicked();

                var contextMenu = new System.Windows.Forms.ContextMenuStrip();
                contextMenu.Opening += (s, e) => PopulateTrayMenu(contextMenu);
                _notifyIcon.ContextMenuStrip = contextMenu;
                _notificationService.AttachNotifyIcon(_notifyIcon);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to init tray icon: {ex.Message}");
            }
        }

        internal void OnBalloonTipClicked()
        {
            ShowWindow();
            if (_notificationService.ConsumeLastToastAction() == ToastAction.OpenUpdates)
            {
                OpenSettings("Backup & updates");
            }
        }

        internal static void DisposeToolStripItems(System.Windows.Forms.ToolStripItemCollection items)
        {
            if (items.Count == 0) return;
            var existing = new System.Windows.Forms.ToolStripItem[items.Count];
            items.CopyTo(existing, 0);
            items.Clear();
            foreach (var item in existing)
            {
                if (item is System.Windows.Forms.ToolStripDropDownItem dropDown)
                {
                    if (dropDown.HasDropDownItems)
                    {
                        DisposeToolStripItems(dropDown.DropDownItems);
                    }
                    if (dropDown.HasDropDown)
                    {
                        try { dropDown.DropDown.Dispose(); } catch { }
                    }
                }
                try { item.Dispose(); } catch { }
            }
        }

        internal void PopulateTrayMenu(System.Windows.Forms.ContextMenuStrip menu)
        {
            menu.SuspendLayout();
            try
            {
                DisposeToolStripItems(menu.Items);

                // Read-only status header from cached in-memory state (never run blocking COM enumeration here)
                var hs = _viewModel.HeadsetStatus;
                string headsetLine;
                if (!hs.IsDeviceConnected)
                {
                    headsetLine = "Receiver disconnected";
                }
                else if (!hs.IsHeadsetOnline)
                {
                    headsetLine = $"{hs.DeviceModelName} · Offline";
                }
                else
                {
                    string batt = hs.BatteryPercent > 0 ? $" · {hs.BatteryPercent}%" : string.Empty;
                    string charging = hs.IsCharging ? " · Charging" : string.Empty;
                    string hwMuted = hs.IsHardwareMicMuted ? " · Mic muted" : string.Empty;
                    headsetLine = $"Online{batt}{charging}{hwMuted}";
                }

                var selectedMaster = _viewModel.MixerVM.SelectedMasterDevice;
                string outputName = selectedMaster?.Name ?? "None";

                menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(headsetLine) { Enabled = false });
                menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem($"Output: {outputName}") { Enabled = false });

                if (_viewModel.HardwareVM.IsUpdateAvailable)
                {
                    menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
                    string ver = _viewModel.HardwareVM.AvailableVersion;
                    if (_viewModel.HardwareVM.IsBusyUpdating)
                    {
                        string busyLabel = string.IsNullOrWhiteSpace(ver)
                            ? $"Updating ({_viewModel.HardwareVM.DownloadProgress:F0}%)…"
                            : $"Updating to v{ver} ({_viewModel.HardwareVM.DownloadProgress:F0}%)…";
                        menu.Items.Add(new System.Windows.Forms.ToolStripMenuItem(busyLabel) { Enabled = false });
                    }
                    else
                    {
                        string updateLabel = string.IsNullOrWhiteSpace(ver)
                            ? "Update Available"
                            : $"Update Available (v{ver})";
                        var updateMenu = new System.Windows.Forms.ToolStripMenuItem(updateLabel);
                        _trayBoldFont ??= new Font(menu.Font, System.Drawing.FontStyle.Bold);
                        updateMenu.Font = _trayBoldFont;

                        var detailsItem = new System.Windows.Forms.ToolStripMenuItem("View Update Details…");
                        detailsItem.Click += (_, _) =>
                        {
                            ShowWindow();
                            OpenSettings("Backup & updates");
                        };
                        updateMenu.DropDownItems.Add(detailsItem);

                        var installItem = new System.Windows.Forms.ToolStripMenuItem("Install and Restart");
                        installItem.Click += (_, _) =>
                        {
                            ShowWindow();
                            OpenSettings("Backup & updates");
                            _ = _viewModel.HardwareVM.DownloadAndInstallUpdateCommand.ExecuteAsync(null);
                        };
                        updateMenu.DropDownItems.Add(installItem);

                        menu.Items.Add(updateMenu);
                    }
                }

                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

                // Output Device submenu
                var outputMenu = new System.Windows.Forms.ToolStripMenuItem("Output Device");
                var activeOutputs = _viewModel.MixerVM.ActivePlaybackDevices.Where(d => d.IsOnline).ToList();
                if (activeOutputs.Count == 0)
                {
                    outputMenu.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("No active output devices") { Enabled = false });
                }
                else
                {
                    foreach (var dev in activeOutputs)
                    {
                        var capturedDev = dev;
                        bool isSelected = selectedMaster != null &&
                            string.Equals(selectedMaster.Id, capturedDev.Id, StringComparison.OrdinalIgnoreCase);
                        var devItem = new System.Windows.Forms.ToolStripMenuItem(capturedDev.Name)
                        {
                            Checked = isSelected
                        };
                        devItem.Click += (_, _) => _ = _viewModel.MixerVM.SwitchMasterDeviceAsync(capturedDev);
                        outputMenu.DropDownItems.Add(devItem);
                    }
                }
                outputMenu.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());
                var nextOutputItem = new System.Windows.Forms.ToolStripMenuItem("Next Output Device");
                nextOutputItem.Click += (_, _) => _viewModel.DeviceManagerVM.SwitchNextDevice();
                outputMenu.DropDownItems.Add(nextOutputItem);
                menu.Items.Add(outputMenu);

                // Input Mic submenu
                var micMenu = new System.Windows.Forms.ToolStripMenuItem("Input Mic");
                var selectedMic = _viewModel.MixerVM.SelectedMicDevice;
                var captureDevices = _viewModel.MixerVM.CaptureDevices.ToList();
                if (captureDevices.Count == 0)
                {
                    micMenu.DropDownItems.Add(new System.Windows.Forms.ToolStripMenuItem("No input microphones") { Enabled = false });
                }
                else
                {
                    foreach (var mic in captureDevices)
                    {
                        var capturedMic = mic;
                        bool isSelected = selectedMic != null &&
                            string.Equals(selectedMic.Id, capturedMic.Id, StringComparison.OrdinalIgnoreCase);
                        var micItem = new System.Windows.Forms.ToolStripMenuItem(capturedMic.Name)
                        {
                            Checked = isSelected
                        };
                        micItem.Click += (_, _) => _viewModel.MixerVM.SelectedMicDevice = capturedMic;
                        micMenu.DropDownItems.Add(micItem);
                    }
                }
                menu.Items.Add(micMenu);

                // EQ Profile submenu (built-in profiles + saved named custom presets)
                var eqMenu = new System.Windows.Forms.ToolStripMenuItem("EQ Profile");
                var eqVm = _viewModel.EqualizerVM;
                bool activeIsCustomNamed = eqVm.IsNamedCustomPreset(eqVm.SelectedPreset);
                foreach (var profile in new[] { "Game", "Media", "Voice", "Custom" })
                {
                    string capturedProfile = profile;
                    var profItem = new System.Windows.Forms.ToolStripMenuItem(capturedProfile)
                    {
                        Checked = !activeIsCustomNamed &&
                                  string.Equals(eqVm.SelectedProfile, capturedProfile, StringComparison.OrdinalIgnoreCase)
                    };
                    profItem.Click += (_, _) => eqVm.SelectProfile(capturedProfile);
                    eqMenu.DropDownItems.Add(profItem);
                }

                var customPresets = eqVm.GetCustomPresetNames();
                if (customPresets.Count > 0)
                {
                    eqMenu.DropDownItems.Add(new System.Windows.Forms.ToolStripSeparator());
                    foreach (var preset in customPresets)
                    {
                        string capturedPreset = preset;
                        var presetItem = new System.Windows.Forms.ToolStripMenuItem(capturedPreset)
                        {
                            Checked = activeIsCustomNamed &&
                                      string.Equals(eqVm.SelectedPreset, capturedPreset, StringComparison.OrdinalIgnoreCase)
                        };
                        presetItem.Click += (_, _) => eqVm.SelectNamedPresetFromTray(capturedPreset);
                        eqMenu.DropDownItems.Add(presetItem);
                    }
                }
                menu.Items.Add(eqMenu);

                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

                // Checkable mute toggles
                var muteMasterItem = new System.Windows.Forms.ToolStripMenuItem("Mute Master")
                {
                    Checked = _viewModel.MixerVM.MasterMuted
                };
                muteMasterItem.Click += (_, _) => _viewModel.MixerVM.ToggleMasterMute();
                menu.Items.Add(muteMasterItem);

                var muteMicItem = new System.Windows.Forms.ToolStripMenuItem("Mute Mic")
                {
                    Checked = _viewModel.MixerVM.MicMuted
                };
                muteMicItem.Click += (_, _) => _viewModel.MixerVM.ToggleMicMute();
                menu.Items.Add(muteMicItem);

                menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());

                if (!_viewModel.HardwareVM.IsUpdateAvailable && !_viewModel.HardwareVM.IsBusyUpdating)
                {
                    var checkUpdatesItem = new System.Windows.Forms.ToolStripMenuItem("Check for Updates");
                    checkUpdatesItem.Click += (_, _) => _ = _viewModel.HardwareVM.CheckForUpdatesFromTrayAsync();
                    menu.Items.Add(checkUpdatesItem);
                }

                var openItem = new System.Windows.Forms.ToolStripMenuItem("Open NovaSonics");
                openItem.Click += (_, _) => ShowWindow();
                menu.Items.Add(openItem);

                var exitItem = new System.Windows.Forms.ToolStripMenuItem("Exit");
                exitItem.Click += (_, _) => ExitApplication();
                menu.Items.Add(exitItem);
            }
            finally
            {
                menu.ResumeLayout();
            }
        }

        private void RenderTrayIcon(bool isOnline, int batteryPercent, bool isCharging, bool hasUpdate)
        {
            if (_notifyIcon == null) return;
            int threshold;
            lock (_configService.SyncRoot) { threshold = _configService.Config.BatteryAlertThreshold; }
            if (_lastTrayOnline == isOnline &&
                _lastTrayBattery == batteryPercent &&
                _lastTrayCharging == isCharging &&
                _lastTrayAlertThreshold == threshold &&
                _lastTrayUpdateAvailable == hasUpdate &&
                _notifyIcon.Icon != null)
            {
                return;
            }

            _lastTrayOnline = isOnline;
            _lastTrayBattery = batteryPercent;
            _lastTrayCharging = isCharging;
            _lastTrayAlertThreshold = threshold;
            _lastTrayUpdateAvailable = hasUpdate;

            try
            {
                using var bmp = RenderTrayIconBitmap(isOnline, batteryPercent, isCharging, threshold, hasUpdate);
                IntPtr hIcon = bmp.GetHicon();
                try
                {
                    var oldIcon = _notifyIcon.Icon;
                    _notifyIcon.Icon = (System.Drawing.Icon)System.Drawing.Icon.FromHandle(hIcon).Clone();
                    oldIcon?.Dispose();
                }
                finally
                {
                    DestroyIcon(hIcon);
                }
            }
            catch { }
        }

        internal static Bitmap RenderTrayIconBitmap(bool isOnline, int batteryPercent, bool isCharging, int threshold, bool hasUpdate)
        {
            var bmp = new Bitmap(32, 32);
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(System.Drawing.Color.Transparent);

            System.Drawing.Color ringColor;
            if (!isOnline)
            {
                ringColor = System.Drawing.Color.FromArgb(0x64, 0x74, 0x8B); // Slate gray when offline
            }
            else if (isCharging)
            {
                ringColor = System.Drawing.Color.FromArgb(0x38, 0xBD, 0xF8); // Sky blue when charging
            }
            else if (batteryPercent > 0 && batteryPercent <= threshold)
            {
                ringColor = System.Drawing.Color.FromArgb(0xF5, 0x9E, 0x0B); // Amber/Orange warning at <= threshold
            }
            else
            {
                ringColor = System.Drawing.Color.FromArgb(0x00, 0xE5, 0xFF); // Neon Cyan when > threshold
            }

            using var bgBrush = new SolidBrush(System.Drawing.Color.FromArgb(0x11, 0x13, 0x17));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var ringPen = new Pen(ringColor, 3f);
            g.DrawEllipse(ringPen, 2, 2, 28, 28);

            string label = !isOnline || batteryPercent <= 0 ? "--" : batteryPercent.ToString(CultureInfo.InvariantCulture);
            using var font = new Font("Segoe UI", label.Length > 2 ? 10f : 11f, System.Drawing.FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(ringColor);
            using var sf = new StringFormat
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            g.DrawString(label, font, textBrush, new RectangleF(0, 1, 32, 31), sf);

            if (hasUpdate)
            {
                using var haloBrush = new SolidBrush(System.Drawing.Color.FromArgb(0x11, 0x13, 0x17));
                using var badgeBrush = new SolidBrush(System.Drawing.Color.FromArgb(0xFF, 0xB2, 0x64));
                g.FillEllipse(haloBrush, 20.5f, 0.5f, 11f, 11f);
                g.FillEllipse(badgeBrush, 22f, 2f, 8f, 8f);
            }

            return bmp;
        }

        internal static string FormatTrayTooltip(HeadsetStatusModel hs, string? availableUpdateVersion = null)
        {
            string tip;
            if (!hs.IsDeviceConnected)
            {
                tip = "NovaSonics: Receiver disconnected";
            }
            else if (!hs.IsHeadsetOnline)
            {
                tip = "NovaSonics: Offline";
            }
            else
            {
                string batt = hs.BatteryPercent > 0 ? $" | {hs.BatteryPercent}%" : string.Empty;
                string charging = hs.IsCharging ? " [⚡]" : string.Empty;
                string micMuted = hs.IsHardwareMicMuted ? " | Mic muted" : string.Empty;
                tip = $"NovaSonics: Online{batt}{charging}{micMuted}";
            }

            if (!string.IsNullOrWhiteSpace(availableUpdateVersion))
            {
                string cleanVer = availableUpdateVersion.Trim().TrimStart('v', 'V');
                string updateSuffix = $" | Update v{cleanVer}";
                if (tip.Length + updateSuffix.Length <= 63)
                {
                    tip += updateSuffix;
                }
                else
                {
                    int maxBase = Math.Max(0, 63 - updateSuffix.Length);
                    tip = string.Concat(tip.AsSpan(0, maxBase).TrimEnd(" |"), updateSuffix);
                }
            }

            return tip.Length > 63 ? tip[..63] : tip;
        }

        private void UpdateTrayIconAndTooltip()
        {
            if (_notifyIcon == null) return;
            try
            {
                var hs = _viewModel.HeadsetStatus;
                bool hasUpdate = _viewModel.HardwareVM.IsUpdateAvailable;
                string? updateVersion = hasUpdate ? _viewModel.HardwareVM.AvailableVersion : null;
                string tip = FormatTrayTooltip(hs, updateVersion);
                if (_notifyIcon.Text != tip)
                {
                    _notifyIcon.Text = tip;
                }
                RenderTrayIcon(hs.IsHeadsetOnline, hs.BatteryPercent, hs.IsCharging, hasUpdate);
            }
            catch { }
        }

        private void ToggleWindow()
        {
            if (WindowState == WindowState.Minimized || Visibility == Visibility.Hidden || Visibility == Visibility.Collapsed)
            {
                ShowWindow();
            }
            else
            {
                Hide();
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = (WindowState == WindowState.Maximized) ? WindowState.Normal : WindowState.Maximized;
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        public void BringToFront()
        {
            ShowWindow();
        }

        private void DisposeTrayIcon()
        {
            _viewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
            _viewModel.HardwareVM.PropertyChanged -= OnHardwareViewModelPropertyChanged;
            _notificationService.AttachNotifyIcon(null);
            if (_notifyIcon != null)
            {
                if (_notifyIcon.ContextMenuStrip is { } menu)
                {
                    DisposeToolStripItems(menu.Items);
                    _notifyIcon.ContextMenuStrip = null;
                    try { menu.Dispose(); } catch { }
                }
                try { _notifyIcon.Icon?.Dispose(); } catch { }
                try { _notifyIcon.Dispose(); } catch { }
                _notifyIcon = null;
            }
            try { _trayBoldFont?.Dispose(); } catch { }
            _trayBoldFont = null;
        }

        public void PrepareForExit()
        {
            _isExplicitExit = true;
            UnregisterHotkeys();
            DisposeTrayIcon();
        }

        private void ShowWindow()
        {
            Show();
            WindowState = _restoreWindowState;
            Activate();
            Focus();
            if (_hwnd != IntPtr.Zero)
            {
                try { SetForegroundWindow(_hwnd); } catch { }
            }
            UpdateUiActiveState();
            _viewModel.OnWindowShown();
        }

        private void UpdateUiActiveState()
        {
            bool isActive = IsVisible && (WindowState != WindowState.Minimized);
            _viewModel.SetUiActive(isActive);
            if (!isActive)
            {
                Task.Run(TrimMemory);
            }
        }

        private void UnregisterHotkeyIdsOnly()
        {
            if (_hwnd != IntPtr.Zero)
            {
                foreach (var (id, _) in HotkeyActionIds)
                {
                    UnregisterHotKey(_hwnd, id);
                }
            }
        }

        private void UnregisterHotkeys()
        {
            _configService.GlobalHotkeysEnabledChanged -= OnGlobalHotkeysEnabledChanged;
            _configService.HotkeyBindingsChanged -= OnHotkeyBindingsChanged;

            if (_hwndSource != null)
            {
                try { _hwndSource.RemoveHook(HwndHook); } catch { }
                _hwndSource = null;
            }

            UnregisterHotkeyIdsOnly();
            _hwnd = IntPtr.Zero;
        }

        private void ExitApplication()
        {
            PrepareForExit();
            Application.Current.Shutdown();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            bool isSessionEnding = (Application.Current is App app) && app.IsSessionEnding;
            bool closeToTray;
            lock (_configService.SyncRoot) { closeToTray = _configService.Config.StartMinimizedToTray; }
            if (!_isExplicitExit && !isSessionEnding && closeToTray)
            {
                e.Cancel = true;
                Hide();
            }
            else
            {
                UnregisterHotkeys();
                DisposeTrayIcon();
                base.OnClosing(e);

                // App uses ShutdownMode=OnExplicitShutdown; ensure closing the window without tray-minimize exits cleanly
                if (!_isExplicitExit && !isSessionEnding)
                {
                    _isExplicitExit = true;
                    Application.Current?.Shutdown();
                }
            }
        }
    }
}

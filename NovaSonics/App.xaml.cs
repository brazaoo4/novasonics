using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Runtime.InteropServices;
using NovaSonics.Services;
using NovaSonics.ViewModels;

namespace NovaSonics
{
    [SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "WPF Application lifecycle disposes all owned services in OnExit.")]
    public partial class App : Application
    {
        public const string WindowMessageShowApp = "NovaSonics_ShowMainWindow";
        public const string SingleInstanceMutexName = @"Local\NovaSonics_SingleInstance_Mutex";
        public const string SingleInstanceEventName = @"Local\NovaSonics_ShowWindow_Event";
        private const int HWND_BROADCAST = 0xFFFF;

        [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        private static partial uint RegisterWindowMessage(string lpString);

        [LibraryImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private static Mutex? _singleInstanceMutex;
        private static EventWaitHandle? _showWindowEvent;
        private CancellationTokenSource? _ipcCts;
        private SystemPowerMonitor? _powerMonitor;
        private ArctisNova7Device? _headsetService;
        private AudioRoutingService? _routingService;
        private WasapiSessionMixer? _mixerService;
        private DeviceSwitchService? _deviceService;
        private ConfigService? _configService;
        private ToastNotificationService? _notificationService;
        private UpdateService? _updateService;
        private MainViewModel? _mainViewModel;
        private MainWindow? _mainWindow;

        public bool IsSessionEnding { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            AppDomain.CurrentDomain.UnhandledException += (s, args) =>
            {
                LogCrash("AppDomain", args.ExceptionObject);
            };
            DispatcherUnhandledException += (s, args) =>
            {
                LogCrash("Dispatcher", args.Exception);
                args.Handled = true;
            };
            TaskScheduler.UnobservedTaskException += (s, args) =>
            {
                LogCrash("TaskScheduler", args.Exception);
                args.SetObserved();
            };

            bool ownsMutex = false;
            try
            {
                _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
                ownsMutex = createdNew;
                if (!createdNew)
                {
                    try
                    {
                        ownsMutex = _singleInstanceMutex.WaitOne(200, false);
                    }
                    catch (AbandonedMutexException)
                    {
                        ownsMutex = true;
                    }
                }
            }
            catch (Exception ex)
            {
                LogCrash("MutexInit", ex);
                ownsMutex = true; // Don't block launch if mutex API fails
            }

            if (!ownsMutex)
            {
                // Another instance is genuinely running: wake it via EventWaitHandle and WindowMessage!
                try
                {
                    using var evt = EventWaitHandle.OpenExisting(SingleInstanceEventName);
                    evt.Set();
                }
                catch { }

                try
                {
                    uint wmShow = RegisterWindowMessage(WindowMessageShowApp);
                    PostMessage((IntPtr)HWND_BROADCAST, wmShow, IntPtr.Zero, IntPtr.Zero);
                }
                catch { }

                Environment.Exit(0);
                return;
            }

            try
            {
                _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SingleInstanceEventName);
                _ipcCts = new CancellationTokenSource();
                var token = _ipcCts.Token;
                Task.Run(() =>
                {
                    while (!token.IsCancellationRequested && _showWindowEvent != null)
                    {
                        try
                        {
                            int idx = WaitHandle.WaitAny(new WaitHandle[] { _showWindowEvent, token.WaitHandle });
                            if (idx == 0)
                            {
                                Current?.Dispatcher?.BeginInvoke(() =>
                                {
                                    _mainWindow?.BringToFront();
                                });
                            }
                        }
                        catch { break; }
                    }
                });
            }
            catch { }

            _configService = new ConfigService();
            if (_configService.SettingsUnavailable)
            {
                System.Windows.MessageBox.Show(
                    "NovaSonics could not read your settings. Check permissions in %APPDATA%\\NovaSonics, close any program locking the configuration files, then try again.",
                    "NovaSonics", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
            _powerMonitor = new SystemPowerMonitor();
            _notificationService = new ToastNotificationService();
            _updateService = new UpdateService();
            _headsetService = new ArctisNova7Device(_powerMonitor);
            _routingService = new AudioRoutingService();
            _deviceService = new DeviceSwitchService(_configService, _headsetService, _notificationService, _powerMonitor);
            _mixerService = new WasapiSessionMixer(_configService, _routingService, () => _deviceService.OnlinePlaybackIds);

            // Respect installer/existing Run key on first launch; only enforce StartupHelper when explicitly configured
            bool? configuredLaunchAtStartup;
            lock (_configService.SyncRoot)
            {
                configuredLaunchAtStartup = _configService.Config.LaunchAtStartup;
            }

            if (!configuredLaunchAtStartup.HasValue)
            {
                bool detected = StartupHelper.IsEnabled();
                lock (_configService.SyncRoot)
                {
                    _configService.Config.LaunchAtStartup = detected;
                }
            }
            else
            {
                StartupHelper.SetEnabled(configuredLaunchAtStartup.Value);
            }

            _mainViewModel = new MainViewModel(
                _headsetService,
                _mixerService,
                _deviceService,
                _configService,
                _notificationService,
                _routingService,
                _updateService,
                _powerMonitor);

            _mainWindow = new MainWindow(_mainViewModel, _configService, _notificationService);

            bool launchedMinimized = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
            if (launchedMinimized)
            {
                _mainWindow.WindowState = WindowState.Minimized;
                _mainWindow.Hide();
                // Ensure the Win32 HWND exists even when launched hidden so global hotkeys,
                // WM_DEVICECHANGE hardware notifications, and single-instance wake messages work in tray.
                try { new System.Windows.Interop.WindowInteropHelper(_mainWindow).EnsureHandle(); } catch { }
                _mainViewModel.SetUiActive(false);
            }
            else
            {
                _mainWindow.Show();
            }

            // Initialize background timers and USB HID polling AFTER MainWindow is rendered
            _mainViewModel.StartServices();
            Task.Run(() =>
            {
                try { _mixerService.Initialize(); } catch { }
            });
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            IsSessionEnding = true;
            _mainWindow?.PrepareForExit();
            base.OnSessionEnding(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { _ipcCts?.Cancel(); } catch { }
            try { _showWindowEvent?.Dispose(); } catch { }
            _showWindowEvent = null;
            try { _configService?.SaveImmediate(); } catch { }
            _mainViewModel?.HardwareVM.Dispose();
            _headsetService?.Dispose();
            try { HidSharp.Utility.HidSharpLibrary.ManualShutdown(); } catch { }
            _mixerService?.Dispose();
            _deviceService?.Dispose();
            _routingService?.Dispose();
            _powerMonitor?.Dispose();
            _configService?.Dispose();
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            base.OnExit(e);
        }

        public static void ExitApplication()
        {
            try
            {
                if (Current?.Dispatcher != null && !Current.Dispatcher.HasShutdownStarted)
                {
                    Current.Dispatcher.Invoke(() =>
                    {
                        if (Current is App app && app._mainWindow != null)
                        {
                            app._mainWindow.PrepareForExit();
                        }
                        Current.Shutdown();
                    });
                }
                else
                {
                    Environment.Exit(0);
                }
            }
            catch
            {
                Environment.Exit(0);
            }
        }

        public static void LogCrash(string source, object? exObj)
        {
            try
            {
                string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NovaSonics");
                if (!System.IO.Directory.Exists(dir))
                {
                    System.IO.Directory.CreateDirectory(dir);
                }
                string logPath = System.IO.Path.Combine(dir, "crash.log");

                if (System.IO.File.Exists(logPath) && new System.IO.FileInfo(logPath).Length > 1024 * 1024)
                {
                    string oldLog = System.IO.Path.Combine(dir, "crash.old.log");
                    System.IO.File.Move(logPath, oldLog, overwrite: true);
                }

                string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {exObj}{Environment.NewLine}{new string('-', 60)}{Environment.NewLine}";
                System.IO.File.AppendAllText(logPath, entry);
            }
            catch { }
        }
    }
}

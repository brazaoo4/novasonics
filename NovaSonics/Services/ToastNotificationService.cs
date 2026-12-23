using System;
using System.Windows.Forms;

namespace NovaSonics.Services
{
    /// <summary>
    /// Displays native Windows 10/11 Action Center toast notifications through the application's
    /// system tray NotifyIcon without deprecated UWP Toolkit or heavy Windows App SDK dependencies.
    /// </summary>
    public class ToastNotificationService : INotificationService
    {
        internal const int MaxBalloonTitleLength = 63;
        internal const int MaxBalloonTextLength = 255;

        private volatile NotifyIcon? _notifyIcon;
        private int _lastToastAction = (int)ToastAction.ShowWindow;

        public void AttachNotifyIcon(NotifyIcon? notifyIcon)
        {
            _notifyIcon = notifyIcon;
        }

        public void ShowLowBatteryToast(int batteryPercent)
        {
            System.Threading.Interlocked.Exchange(ref _lastToastAction, (int)ToastAction.ShowWindow);
            ShowNotification(
                "⚠️ Arctis Nova 7 Low Battery Warning",
                $"Headset is at {batteryPercent}% battery — Plug in for 15 mins to avoid low-battery beeps.",
                ToolTipIcon.Warning);
        }

        public void ShowCustomToast(string title, string message)
        {
            System.Threading.Interlocked.Exchange(ref _lastToastAction, (int)ToastAction.ShowWindow);
            ShowNotification(title, message, ToolTipIcon.Info);
        }

        public void ShowUpdateAvailableToast(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return;
            string cleanVersion = version.Trim().TrimStart('v', 'V');
            System.Threading.Interlocked.Exchange(ref _lastToastAction, (int)ToastAction.OpenUpdates);
            ShowNotification(
                "NovaSonics Update Available",
                $"Version v{cleanVersion} is ready to install. Click to open updates.",
                ToolTipIcon.Info);
        }

        public ToastAction ConsumeLastToastAction()
        {
            return (ToastAction)System.Threading.Interlocked.Exchange(ref _lastToastAction, (int)ToastAction.ShowWindow);
        }

        internal static (string Title, string Message)? SanitizeBalloonContent(string? title, string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return null;
            }

            string cleanTitle = string.IsNullOrWhiteSpace(title) ? "NovaSonics" : title.Trim();
            string cleanMessage = message.Trim();

            if (cleanTitle.Length > MaxBalloonTitleLength)
            {
                cleanTitle = string.Concat(cleanTitle.AsSpan(0, MaxBalloonTitleLength - 1), "…");
            }

            if (cleanMessage.Length > MaxBalloonTextLength)
            {
                cleanMessage = string.Concat(cleanMessage.AsSpan(0, MaxBalloonTextLength - 1), "…");
            }

            return (cleanTitle, cleanMessage);
        }

        private void ShowNotification(string title, string message, ToolTipIcon icon)
        {
            var sanitized = SanitizeBalloonContent(title, message);
            if (!sanitized.HasValue) return;

            var (safeTitle, safeMessage) = sanitized.Value;
            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp == null || disp.HasShutdownStarted) return;

            Action show = () =>
            {
                var tray = _notifyIcon;
                if (tray == null) return;
                try
                {
                    tray.BalloonTipTitle = safeTitle;
                    tray.BalloonTipText = safeMessage;
                    tray.BalloonTipIcon = icon;
                    tray.ShowBalloonTip(5000);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to show notification: {ex.Message}");
                }
            };

            if (disp.CheckAccess()) show();
            else disp.BeginInvoke(show);
        }
    }
}

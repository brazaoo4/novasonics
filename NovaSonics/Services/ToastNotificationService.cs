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
        private volatile NotifyIcon? _notifyIcon;

        public void AttachNotifyIcon(NotifyIcon? notifyIcon)
        {
            _notifyIcon = notifyIcon;
        }

        public void ShowLowBatteryToast(int batteryPercent)
        {
            ShowNotification(
                "⚠️ Arctis Nova 7 Low Battery Warning",
                $"Headset is at {batteryPercent}% battery — Plug in for 15 mins to avoid low-battery beeps.",
                ToolTipIcon.Warning);
        }

        public void ShowCustomToast(string title, string message)
        {
            ShowNotification(title, message, ToolTipIcon.Info);
        }

        private void ShowNotification(string title, string message, ToolTipIcon icon)
        {
            var disp = System.Windows.Application.Current?.Dispatcher;
            if (disp == null || disp.HasShutdownStarted) return;

            Action show = () =>
            {
                var tray = _notifyIcon;
                if (tray == null) return;
                try
                {
                    tray.BalloonTipTitle = title;
                    tray.BalloonTipText = message;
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

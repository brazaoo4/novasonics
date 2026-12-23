using System;
using System.Windows.Forms;

namespace NovaSonics.Services
{
    public enum ToastAction
    {
        ShowWindow,
        OpenUpdates
    }

    public interface INotificationService
    {
        void AttachNotifyIcon(NotifyIcon? notifyIcon);
        void ShowLowBatteryToast(int batteryPercent);
        void ShowCustomToast(string title, string message);
        void ShowUpdateAvailableToast(string version);
        ToastAction ConsumeLastToastAction();
    }
}

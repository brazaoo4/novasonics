using System;
using System.Windows.Forms;

namespace NovaSonics.Services
{
    public interface INotificationService
    {
        void AttachNotifyIcon(NotifyIcon? notifyIcon);
        void ShowLowBatteryToast(int batteryPercent);
        void ShowCustomToast(string title, string message);
    }
}

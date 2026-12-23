using System.Windows;
using System.Windows.Input;
using NovaSonics.Models;
using NovaSonics.ViewModels;

namespace NovaSonics.Views
{
    public partial class HardwareView : UserControl
    {
        public HardwareView()
        {
            InitializeComponent();
        }

        private void Section_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Content: string section } && DataContext is HardwareViewModel vm)
            {
                vm.CancelCaptureHotkey();
                vm.Section = section;
            }
        }

        private void HotkeyCapture_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: HotkeyItemViewModel item } btn && DataContext is HardwareViewModel vm)
            {
                if (item.IsCapturing)
                {
                    vm.CancelCaptureHotkey();
                }
                else
                {
                    vm.BeginCaptureHotkey(item);
                    btn.Focus();
                }
            }
        }

        private void HotkeyCapture_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (sender is not Button { DataContext: HotkeyItemViewModel { IsCapturing: true } item } ||
                DataContext is not HardwareViewModel vm)
            {
                return;
            }

            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            e.Handled = true;

            if (key == Key.Escape)
            {
                vm.CancelCaptureHotkey();
                return;
            }

            if (HotkeyBinding.IsModifierKey(key))
            {
                return;
            }

            uint mods = HotkeyBinding.ToWin32Modifiers(Keyboard.Modifiers);
            int vk = KeyInterop.VirtualKeyFromKey(key);
            if (vk > 0)
            {
                vm.TryAssignHotkey(item, mods, (uint)vk);
            }
        }

        private void HotkeyCapture_LostFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is Button { DataContext: HotkeyItemViewModel { IsCapturing: true } } &&
                DataContext is HardwareViewModel vm)
            {
                vm.CancelCaptureHotkey();
            }
        }
    }
}

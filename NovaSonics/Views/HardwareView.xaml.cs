using System.Windows;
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
                vm.Section = section;
        }
    }
}

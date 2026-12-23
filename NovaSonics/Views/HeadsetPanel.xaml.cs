using System.Windows;

namespace NovaSonics.Views;

public partial class HeadsetPanel : UserControl
{
    public HeadsetPanel() => InitializeComponent();

    private void Settings_Click(object sender, RoutedEventArgs e) => ((MainWindow)Window.GetWindow(this)).OpenSettings("Headset");
}

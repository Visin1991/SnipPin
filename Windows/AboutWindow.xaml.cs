using System.Windows;
using SnipPin.Services;

namespace SnipPin.Windows;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        TxtAppTitle.Text = $"SnipPin {UpdateService.CurrentVersionTag}";
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        _ = App.CurrentApp.CheckForUpdatesAsync(manual: true);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

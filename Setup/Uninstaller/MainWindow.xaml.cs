using System;
using System.Threading.Tasks;
using System.Windows;
using SnipPin.SetupShared;

namespace SnipPin.Uninstaller;

public partial class MainWindow : Window
{
    private readonly string _installDir;
    private bool _finished;

    public MainWindow(string installDir)
    {
        InitializeComponent();
        _installDir = installDir;
        TxtInstallDir.Text = $"安装路径：{_installDir}";
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private async void BtnAction_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            Close();
            return;
        }

        bool removeConfig = ChkRemoveConfig.IsChecked == true;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        BtnCancel.IsEnabled = false;
        BtnAction.IsEnabled = false;

        await Task.Run(() =>
        {
            UninstallerEngine.Run(
                _installDir,
                removeConfig,
                scheduleSelfDelete: true,
                onProgress: (pct, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        Bar.Value = pct;
                        TxtStatus.Text = msg;
                    });
                });
        });

        ProgressPanel.Visibility = Visibility.Collapsed;
        DonePanel.Visibility = Visibility.Visible;
        BtnCancel.Visibility = Visibility.Collapsed;
        BtnAction.Content = "完成";
        BtnAction.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 123, 255));
        BtnAction.IsEnabled = true;
        _finished = true;
    }
}

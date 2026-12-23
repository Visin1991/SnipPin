using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using SnipPin.SetupShared;
using MessageBox = System.Windows.MessageBox;

namespace SnipPin.Installer;

public partial class MainWindow : Window
{
    private bool _finished;
    private bool _isUpgrade;
    private string _installedDir = InstallConstants.DefaultInstallDir;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"SnipPin {InstallConstants.AppVersion} 安装向导";

        var (existingDir, existingVer) = SystemHelper.ReadInstalledInfo();
        if (!string.IsNullOrEmpty(existingDir))
        {
            _isUpgrade = true;
            _installedDir = existingDir;
            TxtInstallDir.Text = existingDir;
            TxtVersionHint.Text = $"检测到已安装 v{existingVer ?? "?"} → 将升级至 v{InstallConstants.AppVersion}";
            BtnPrimary.Content = "升级安装";
            ChkDesktop.IsChecked = File.Exists(InstallConstants.DesktopShortcutPath);
            ChkStartMenu.IsChecked = File.Exists(InstallConstants.StartMenuShortcutPath);
            ChkAutoStart.IsChecked = SystemHelper.IsAutoStartEnabled();
        }
        else
        {
            TxtInstallDir.Text = InstallConstants.DefaultInstallDir;
            TxtVersionHint.Text = $"v{InstallConstants.AppVersion} · 需 .NET 10 Desktop Runtime";
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择 SnipPin 安装目录",
            SelectedPath = TxtInstallDir.Text
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            string selected = dlg.SelectedPath;
            if (!selected.EndsWith("SnipPin", StringComparison.OrdinalIgnoreCase))
                selected = Path.Combine(selected, "SnipPin");
            TxtInstallDir.Text = selected;
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    private async void BtnPrimary_Click(object sender, RoutedEventArgs e)
    {
        if (_finished)
        {
            if (ChkLaunchNow.IsChecked == true)
            {
                string exe = Path.Combine(_installedDir, InstallConstants.MainExeName);
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            }
            Close();
            return;
        }

        var opts = new InstallOptions
        {
            InstallDir = TxtInstallDir.Text.Trim(),
            CreateDesktopShortcut = ChkDesktop.IsChecked == true,
            CreateStartMenuShortcut = ChkStartMenu.IsChecked == true,
            AutoStart = ChkAutoStart.IsChecked == true,
            RegisterUninstallEntry = true
        };
        _installedDir = opts.InstallDir;

        OptionsPanel.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        BtnCancel.IsEnabled = false;
        BtnPrimary.IsEnabled = false;

        try
        {
            await Task.Run(() =>
            {
                InstallerEngine.Install(opts, (pct, msg) =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        Bar.Value = pct;
                        TxtDetail.Text = msg;
                        TxtStatus.Text = pct < 100 ? $"正在安装 ({pct}%)" : "安装完成";
                    });
                });
            });

            ProgressPanel.Visibility = Visibility.Collapsed;
            DonePanel.Visibility = Visibility.Visible;
            TxtDonePath.Text = (_isUpgrade
                ? $"已成功升级至 v{InstallConstants.AppVersion}：{_installedDir}\n个人配置已完整保留。"
                : $"已安装至：{_installedDir}\n也可随时在 Windows「设置 → 应用 → 已安装的应用」中卸载 SnipPin。");
            BtnCancel.Visibility = Visibility.Collapsed;
            BtnPrimary.Content = "完成";
            BtnPrimary.IsEnabled = true;
            _finished = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show($"安装失败：{ex.Message}", "SnipPin 安装程序", MessageBoxButton.OK, MessageBoxImage.Error);
            OptionsPanel.Visibility = Visibility.Visible;
            ProgressPanel.Visibility = Visibility.Collapsed;
            BtnCancel.IsEnabled = true;
            BtnPrimary.IsEnabled = true;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SnipPin.Models;
using SnipPin.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using TextBox = System.Windows.Controls.TextBox;

namespace SnipPin.Windows;

public partial class SettingsWindow : Window
{
    private readonly ConfigService _configService;
    private readonly HotkeyService _hotkeyService;
    private readonly Action _reRegisterHotkeys;

    private HotkeyBinding _hkSnip = new();
    private HotkeyBinding _hkQuickSave = new();
    private HotkeyBinding _hkRecordVideo = new();
    private HotkeyBinding _hkRecordGif = new();
    private HotkeyBinding _hkPin = new();
    private HotkeyBinding _hkBoard = new();
    private HotkeyBinding _hkTogglePins = new();
    private HotkeyBinding _hkClickThrough = new();

    public SettingsWindow(ConfigService configService, HotkeyService hotkeyService, Action reRegisterHotkeys)
    {
        InitializeComponent();
        _configService = configService;
        _hotkeyService = hotkeyService;
        _reRegisterHotkeys = reRegisterHotkeys;

        LoadFromConfig(_configService.Config);
        _hotkeyService.RegistrationFailuresChanged += RefreshHotkeyWarning;
        Closed += (_, _) => _hotkeyService.RegistrationFailuresChanged -= RefreshHotkeyWarning;
    }

    private void LoadFromConfig(AppConfig c)
    {
        ChkStartWithWindows.IsChecked = c.StartWithWindows;
        ChkShowTrayTips.IsChecked = c.ShowTrayNotifications;
        SelectComboByTag(CmbTrayLeftClick, c.TrayLeftClickAction.ToString());
        ChkAutoCheckUpdates.IsChecked = c.AutoCheckUpdates;
        TxtSaveDir.Text = c.SaveDirectory;
        TxtFilePattern.Text = c.FileNamePattern;
        SliderJpegQuality.Value = c.JpegQuality;

        ChkAutoDetectWindows.IsChecked = c.AutoDetectWindows;
        ChkAutoDetectChildren.IsChecked = c.AutoDetectChildControls;
        ChkShowMagnifier.IsChecked = c.ShowMagnifier;
        ChkCopyColorExit.IsChecked = c.CopyColorAndExit;
        ChkAutoSaveOnCopy.IsChecked = c.AutoSaveOnCopy;
        SliderMaskOpacity.Value = c.MaskOpacity;
        TxtBorderColor.Text = c.BorderColorHex;
        SelectComboByTag(CmbColorFormat, c.DefaultColorFormat.ToString());
        SliderHistoryCount.Value = c.MaxHistoryCount;

        ChkPinShadow.IsChecked = c.PinShadowEnabled;
        ChkPinHoverBorder.IsChecked = c.PinShowHoverBorder;
        ChkPinDarkTextCard.IsChecked = c.PinDarkTextCard;
        SelectComboByTag(CmbPinDoubleClick, c.PinDoubleClickAction.ToString());
        SliderPinOpacity.Value = c.DefaultPinOpacity;
        SliderPinFontSize.Value = c.PinTextCardFontSize;
        SliderPinMaxSize.Value = c.PinMaxInitialSize;

        SelectComboByTag(CmbVideoFps, c.VideoFps.ToString());
        SelectComboByTag(CmbVideoBitrate, c.VideoBitrateMbps.ToString());
        SelectComboByTag(CmbGifQuality, c.GifQuality.ToString());
        SelectComboByTag(CmbGifFps, c.GifFps.ToString());
        SelectComboByTag(CmbGifMaxWidth, c.GifMaxWidth.ToString());
        ChkRecordCursor.IsChecked = c.RecordCursor;
        ChkCopyFileAfterRecord.IsChecked = c.CopyFileAfterRecord;
        SelectComboByTag(CmbRecordCountdown, c.RecordCountdownSeconds.ToString());
        TxtRecordPattern.Text = c.RecordFileNamePattern;

        ChkPrioritizeHotkeys.IsChecked = c.PrioritizeHotkeys;
        _hkSnip = c.HotkeySnip.Clone();
        _hkQuickSave = c.HotkeyQuickSave.Clone();
        _hkRecordVideo = c.HotkeyRecordVideo.Clone();
        _hkRecordGif = c.HotkeyRecordGif.Clone();
        _hkPin = c.HotkeyPin.Clone();
        _hkBoard = c.HotkeyBoard.Clone();
        _hkTogglePins = c.HotkeyTogglePins.Clone();
        _hkClickThrough = c.HotkeyToggleClickThrough.Clone();
        RefreshHotkeyText();
    }

    private void RefreshHotkeyText()
    {
        HkSnip.Text = _hkSnip.ToDisplayString();
        HkQuickSave.Text = _hkQuickSave.ToDisplayString();
        HkRecordVideo.Text = _hkRecordVideo.ToDisplayString();
        HkRecordGif.Text = _hkRecordGif.ToDisplayString();
        HkPin.Text = _hkPin.ToDisplayString();
        HkBoard.Text = _hkBoard.ToDisplayString();
        HkTogglePins.Text = _hkTogglePins.ToDisplayString();
        HkClickThrough.Text = _hkClickThrough.ToDisplayString();
        RefreshHotkeyWarning();
    }

    private void RefreshHotkeyWarning()
    {
        TxtHotkeyWarning.Text = string.Join("\n", _hotkeyService.RegistrationFailures);
        var overrides = _hotkeyService.PriorityOverrides;
        TxtHotkeyPriority.Text = overrides.Count == 0 ? string.Empty
            : "正在优先处理被占用的热键：" + string.Join("、", overrides);
    }

    private void HotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        if (sender is not TextBox tb) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;

        HotkeyBinding next;
        if (key == Key.Back || key == Key.Delete)
        {
            next = new HotkeyBinding();
        }
        else
        {
            int vk = KeyInterop.VirtualKeyFromKey(key);
            next = new HotkeyBinding(
                vk,
                ctrl: (Keyboard.Modifiers & ModifierKeys.Control) != 0,
                alt: (Keyboard.Modifiers & ModifierKeys.Alt) != 0,
                shift: (Keyboard.Modifiers & ModifierKeys.Shift) != 0,
                win: (Keyboard.Modifiers & ModifierKeys.Windows) != 0);
        }

        if (tb == HkSnip) _hkSnip = next;
        else if (tb == HkQuickSave) _hkQuickSave = next;
        else if (tb == HkRecordVideo) _hkRecordVideo = next;
        else if (tb == HkRecordGif) _hkRecordGif = next;
        else if (tb == HkPin) _hkPin = next;
        else if (tb == HkBoard) _hkBoard = next;
        else if (tb == HkTogglePins) _hkTogglePins = next;
        else if (tb == HkClickThrough) _hkClickThrough = next;

        RefreshHotkeyText();
    }

    private void BrowseDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择截图默认保存目录",
            SelectedPath = TxtSaveDir.Text
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
            TxtSaveDir.Text = dlg.SelectedPath;
    }

    private void ResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        LoadFromConfig(AppConfig.Default);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var updated = new AppConfig
        {
            StartWithWindows = ChkStartWithWindows.IsChecked == true,
            ShowTrayNotifications = ChkShowTrayTips.IsChecked == true,
            TrayLeftClickAction = Enum.TryParse<TrayLeftClickAction>(GetSelectedTag(CmbTrayLeftClick), out var tlca) ? tlca : TrayLeftClickAction.OpenBoard,
            AutoCheckUpdates = ChkAutoCheckUpdates.IsChecked == true,
            IgnoredUpdateVersion = _configService.Config.IgnoredUpdateVersion,
            UpdateRepoOwner = _configService.Config.UpdateRepoOwner,
            UpdateRepoName = _configService.Config.UpdateRepoName,
            SaveDirectory = string.IsNullOrWhiteSpace(TxtSaveDir.Text) ? AppConfig.Default.SaveDirectory : TxtSaveDir.Text.Trim(),
            FileNamePattern = string.IsNullOrWhiteSpace(TxtFilePattern.Text) ? AppConfig.Default.FileNamePattern : TxtFilePattern.Text.Trim(),
            JpegQuality = (int)SliderJpegQuality.Value,

            AutoDetectWindows = ChkAutoDetectWindows.IsChecked == true,
            AutoDetectChildControls = ChkAutoDetectChildren.IsChecked == true,
            ShowMagnifier = ChkShowMagnifier.IsChecked == true,
            CopyColorAndExit = ChkCopyColorExit.IsChecked == true,
            AutoSaveOnCopy = ChkAutoSaveOnCopy.IsChecked == true,
            MaskOpacity = SliderMaskOpacity.Value,
            BorderColorHex = ColorHelper.TryParseColor(TxtBorderColor.Text, out _) ? TxtBorderColor.Text.Trim() : "#20A0FF",
            DefaultColorFormat = Enum.TryParse<ColorFormatMode>(GetSelectedTag(CmbColorFormat), out var cf) ? cf : ColorFormatMode.Hex,
            MaxHistoryCount = (int)SliderHistoryCount.Value,

            DefaultAnnotationColor = _configService.Config.DefaultAnnotationColor,
            DefaultStrokeWidth = _configService.Config.DefaultStrokeWidth,
            DefaultFontSize = _configService.Config.DefaultFontSize,
            DefaultMosaicBlockSize = _configService.Config.DefaultMosaicBlockSize,

            PinShadowEnabled = ChkPinShadow.IsChecked == true,
            PinShowHoverBorder = ChkPinHoverBorder.IsChecked == true,
            PinDarkTextCard = ChkPinDarkTextCard.IsChecked == true,
            PinDoubleClickAction = Enum.TryParse<PinDoubleClickAction>(GetSelectedTag(CmbPinDoubleClick), out var pdc) ? pdc : PinDoubleClickAction.Close,
            DefaultPinOpacity = SliderPinOpacity.Value,
            PinTextCardFontFamily = _configService.Config.PinTextCardFontFamily,
            PinTextCardFontSize = SliderPinFontSize.Value,
            PinMaxInitialSize = (int)SliderPinMaxSize.Value,
            PinZoomStep = _configService.Config.PinZoomStep,

            VideoFps = int.TryParse(GetSelectedTag(CmbVideoFps), out var vfps) ? vfps : 30,
            VideoBitrateMbps = int.TryParse(GetSelectedTag(CmbVideoBitrate), out var vbr) ? vbr : 5,
            GifQuality = int.TryParse(GetSelectedTag(CmbGifQuality), out var gq) ? gq : 1,
            GifFps = int.TryParse(GetSelectedTag(CmbGifFps), out var gfps) ? gfps : 10,
            GifMaxWidth = int.TryParse(GetSelectedTag(CmbGifMaxWidth), out var gmw) ? gmw : 800,
            RecordCursor = ChkRecordCursor.IsChecked == true,
            CopyFileAfterRecord = ChkCopyFileAfterRecord.IsChecked == true,
            RecordCountdownSeconds = int.TryParse(GetSelectedTag(CmbRecordCountdown), out var rcd) ? rcd : 0,
            RecordFileNamePattern = string.IsNullOrWhiteSpace(TxtRecordPattern.Text) ? AppConfig.Default.RecordFileNamePattern : TxtRecordPattern.Text.Trim(),

            ActiveBoardFolder = _configService.Config.ActiveBoardFolder,
            RecentBoardFolders = new List<string>(_configService.Config.RecentBoardFolders),

            PrioritizeHotkeys = ChkPrioritizeHotkeys.IsChecked == true,
            HotkeySnip = _hkSnip.Clone(),
            HotkeyQuickSave = _hkQuickSave.Clone(),
            HotkeyRecordVideo = _hkRecordVideo.Clone(),
            HotkeyRecordGif = _hkRecordGif.Clone(),
            HotkeyPin = _hkPin.Clone(),
            HotkeyBoard = _hkBoard.Clone(),
            HotkeyTogglePins = _hkTogglePins.Clone(),
            HotkeyToggleClickThrough = _hkClickThrough.Clone()
        };

        _configService.Save(updated);
        _reRegisterHotkeys();
        Close();
    }

    private void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        _ = App.CurrentApp.CheckForUpdatesAsync(manual: true);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private static void SelectComboByTag(System.Windows.Controls.ComboBox cmb, string tag)
    {
        foreach (var item in cmb.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = cbi;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private static string GetSelectedTag(System.Windows.Controls.ComboBox cmb)
        => (cmb.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? string.Empty;
}

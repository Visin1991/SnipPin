using System;
using System.IO;
using System.Text.Json.Serialization;

namespace SnipPin.Models;

public enum PinDoubleClickAction
{
    Close = 0,
    Hide = 1,
    Thumbnail = 2,
    CopyAndClose = 3
}

public enum TrayLeftClickAction
{
    OpenBoard = 0,
    Snip = 1,
    None = 2
}

public enum ColorFormatMode
{
    Hex = 0,
    Rgb = 1,
    Hsl = 2
}

public sealed class HotkeyBinding
{
    public bool Ctrl { get; set; }
    public bool Alt { get; set; }
    public bool Shift { get; set; }
    public bool Win { get; set; }
    public int VirtualKey { get; set; }

    public HotkeyBinding() { }

    public HotkeyBinding(int vk, bool ctrl = false, bool alt = false, bool shift = false, bool win = false)
    {
        VirtualKey = vk;
        Ctrl = ctrl;
        Alt = alt;
        Shift = shift;
        Win = win;
    }

    public bool IsEmpty => VirtualKey == 0;

    public HotkeyBinding Clone() => new(VirtualKey, Ctrl, Alt, Shift, Win);

    public string ToDisplayString()
    {
        if (IsEmpty) return "未设置";
        var parts = new System.Collections.Generic.List<string>(5);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Add("Win");
        parts.Add(FormatVirtualKey(VirtualKey));
        return string.Join(" + ", parts);
    }

    public static string FormatVirtualKey(int vk)
    {
        if (vk >= 0x70 && vk <= 0x87) return $"F{vk - 0x6F}";
        if (vk >= 0x30 && vk <= 0x39) return ((char)vk).ToString();
        if (vk >= 0x41 && vk <= 0x5A) return ((char)vk).ToString();
        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrintScreen",
            0x2D => "Insert",
            0x2E => "Delete",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => $"VK_{vk:X2}"
        };
    }
}

public sealed class AppConfig
{
    // General
    public bool StartWithWindows { get; set; } = false;
    public bool ShowTrayNotifications { get; set; } = true;
    public TrayLeftClickAction TrayLeftClickAction { get; set; } = TrayLeftClickAction.OpenBoard;

    // Updates
    public bool AutoCheckUpdates { get; set; } = true;
    public string IgnoredUpdateVersion { get; set; } = string.Empty;
    public string UpdateRepoOwner { get; set; } = "Visin1991";
    public string UpdateRepoName { get; set; } = "SnipPin";

    // Snip
    public bool ShowMagnifier { get; set; } = true;
    public bool AutoDetectWindows { get; set; } = true;
    public bool AutoDetectChildControls { get; set; } = true;
    public double MaskOpacity { get; set; } = 0.45;
    public string BorderColorHex { get; set; } = "#20A0FF";
    public ColorFormatMode DefaultColorFormat { get; set; } = ColorFormatMode.Hex;
    public bool CopyColorAndExit { get; set; } = true;
    public bool AutoSaveOnCopy { get; set; } = false;
    public string SaveDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "SnipPin");
    public string FileNamePattern { get; set; } = "Snip_{yyyy-MM-dd_HH-mm-ss}";
    public int JpegQuality { get; set; } = 92;
    public int MaxHistoryCount { get; set; } = 15;

    // Annotation Defaults
    public string DefaultAnnotationColor { get; set; } = "#FF3B30";
    public double DefaultStrokeWidth { get; set; } = 3.0;
    public double DefaultFontSize { get; set; } = 20.0;
    public int DefaultMosaicBlockSize { get; set; } = 12;

    // Pin
    public double DefaultPinOpacity { get; set; } = 1.0;
    public bool PinShadowEnabled { get; set; } = true;
    public bool PinShowHoverBorder { get; set; } = true;
    public PinDoubleClickAction PinDoubleClickAction { get; set; } = PinDoubleClickAction.Close;
    public double PinZoomStep { get; set; } = 0.1;
    public bool PinDarkTextCard { get; set; } = false;
    public string PinTextCardFontFamily { get; set; } = "Microsoft YaHei UI";
    public double PinTextCardFontSize { get; set; } = 15.0;
    public int PinMaxInitialSize { get; set; } = 900;

    // Recording
    public int VideoFps { get; set; } = 30;
    public int VideoBitrateMbps { get; set; } = 5;
    public int GifFps { get; set; } = 10;
    public int GifMaxWidth { get; set; } = 800; // 0 = original width
    public int GifQuality { get; set; } = 1; // 0=Compact(64c), 1=Balanced(128c), 2=High(256c)
    public bool RecordCursor { get; set; } = true;
    public int RecordCountdownSeconds { get; set; } = 3; // 0, 3, or 5
    public bool CopyFileAfterRecord { get; set; } = true;
    public string RecordFileNamePattern { get; set; } = "Record_{yyyy-MM-dd_HH-mm-ss}";

    // Reference Board (PureRef-style folder projects)
    public string ActiveBoardFolder { get; set; } = string.Empty;
    public System.Collections.Generic.List<string> RecentBoardFolders { get; set; } = new();

    // Hotkeys
    public bool PrioritizeHotkeys { get; set; } = true;
    public HotkeyBinding HotkeySnip { get; set; } = new(0x70);                                         // F1
    public HotkeyBinding HotkeyPin { get; set; } = new(0x72);                                          // F3
    public HotkeyBinding HotkeyBoard { get; set; } = new(0x73);                                        // F4
    public HotkeyBinding HotkeyTogglePins { get; set; } = new(0x72, shift: true);                      // Shift + F3
    public HotkeyBinding HotkeyToggleClickThrough { get; set; } = new(0x58, ctrl: true, shift: true);  // Ctrl + Shift + X
    public HotkeyBinding HotkeyQuickSave { get; set; } = new(0x53, ctrl: true, shift: true);           // Ctrl + Shift + S
    public HotkeyBinding HotkeyRecordVideo { get; set; } = new(0x52, ctrl: true, shift: true);         // Ctrl + Shift + R
    public HotkeyBinding HotkeyRecordGif { get; set; } = new(0x47, ctrl: true, shift: true);           // Ctrl + Shift + G

    [JsonIgnore]
    public static AppConfig Default => new();
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media.Imaging;
using SnipPin.Models;
using SnipPin.Native;
using SnipPin.Windows;

namespace SnipPin.Services;

public sealed class PinManager
{
    private readonly ConfigService _configService;
    private readonly List<PinWindow> _pins = new();
    private bool _groupHidden;

    public int Count => _pins.Count;
    public bool HasClickThrough => _pins.Any(p => p.IsClickThrough);
    public event Action? PinsChanged;

    public PinManager(ConfigService configService)
    {
        _configService = configService;
    }

    public PinWindow PinImageExact(BitmapSource image, PixelRect screenRect, string title = "截图贴图")
    {
        var pin = new PinWindow(image, _configService.Config, OnPinClosed, exactPhysicalRect: screenRect, title: title);
        _pins.Add(pin);
        _groupHidden = false;
        pin.Show();
        PinsChanged?.Invoke();
        return pin;
    }

    public PinWindow PinImageAtCursor(BitmapSource image, string title = "剪贴板贴图", string? textContent = null, int offsetX = 0, int offsetY = 0)
    {
        Win32.GetCursorPos(out var pt);
        var pin = new PinWindow(image, _configService.Config, OnPinClosed, centerAtPhysical: (pt.X + offsetX, pt.Y + offsetY), title: title, textContent: textContent);
        _pins.Add(pin);
        _groupHidden = false;
        pin.Show();
        PinsChanged?.Invoke();
        return pin;
    }

    public bool PinFromClipboard(out string feedbackMessage)
    {
        try
        {
            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img != null)
                {
                    var wb = new WriteableBitmap(img);
                    wb.Freeze();
                    PinImageAtCursor(wb, "图片贴图");
                    feedbackMessage = "已贴出剪贴板图片";
                    DiagnosticLog.Info("Pin", $"PinFromClipboard image {wb.PixelWidth}x{wb.PixelHeight} seq={Win32.GetClipboardSequenceNumber()}");
                    return true;
                }
            }

            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                foreach (string? f in files)
                {
                    if (string.IsNullOrEmpty(f) || !File.Exists(f)) continue;
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff")
                    {
                        var bi = new BitmapImage();
                        bi.BeginInit();
                        bi.CacheOption = BitmapCacheOption.OnLoad;
                        bi.UriSource = new Uri(f);
                        bi.EndInit();
                        bi.Freeze();
                        PinImageAtCursor(bi, Path.GetFileName(f));
                        feedbackMessage = $"已贴出图片：{Path.GetFileName(f)}";
                        return true;
                    }
                }
            }

            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (ColorHelper.TryParseColor(text, out var col))
                    {
                        string hex = ColorHelper.Format(col, ColorFormatMode.Hex);
                        var card = ImageProcessor.RenderColorCard(col);
                        PinImageAtCursor(card, hex, textContent: hex);
                        feedbackMessage = $"已贴出色卡：{hex}";
                        return true;
                    }

                    var cfg = _configService.Config;
                    var textCard = ImageProcessor.RenderTextCard(
                        text, cfg.PinTextCardFontFamily, cfg.PinTextCardFontSize, cfg.PinDarkTextCard);
                    PinImageAtCursor(textCard, "文本贴图", textContent: text);
                    feedbackMessage = "已贴出文本便签";
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            feedbackMessage = $"读取剪贴板失败：{ex.Message}";
            return false;
        }

        feedbackMessage = "剪贴板为空，或不包含可贴图内容";
        return false;
    }

    public void ToggleAllVisibility()
    {
        if (_pins.Count == 0) return;

        bool anyVisible = _pins.Any(p => p.IsVisible && !p.IsHiddenByGroup);
        if (anyVisible && !_groupHidden)
        {
            _groupHidden = true;
            foreach (var p in _pins.ToList())
                p.HideByGroup();
        }
        else
        {
            _groupHidden = false;
            foreach (var p in _pins.ToList())
                p.RestoreFromGroup();
        }
    }

    public void ToggleClickThroughAll()
    {
        if (_pins.Count == 0) return;
        bool targetDisable = HasClickThrough;
        foreach (var p in _pins.ToList())
            p.SetClickThrough(!targetDisable);
        PinsChanged?.Invoke();
    }

    public void CloseAll()
    {
        foreach (var p in _pins.ToList())
            p.Destroy();
        _pins.Clear();
        PinsChanged?.Invoke();
    }

    private void OnPinClosed(PinWindow pin)
    {
        _pins.Remove(pin);
        PinsChanged?.Invoke();
    }
}

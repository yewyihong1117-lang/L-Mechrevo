using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using L_Mechrevo.WpfP0.Services;
using L_Mechrevo.WpfP0.Resources;

namespace L_Mechrevo.WpfP0;

// OSD 交互参考：OpenRevo (https://github.com/faintonce/open-revo, GPL-3.0)。

/// <summary>
/// 轻量 OSD：性能模式、灯光、屏幕亮度、快捷键锁状态的即时提示。
/// 窗口不激活、不抢焦点，短时自动消失；新提示覆盖旧提示。
/// </summary>
internal static class OsdService
{
    private static readonly TimeSpan AutoHideDuration = TimeSpan.FromSeconds(1.7);
    private static Window? _window;
    private static StackPanel? _row;
    private static TextBlock? _titleText;
    private static TextBlock? _valueText;
    private static UIElement? _iconElement;
    private static DispatcherTimer? _timer;
    // 被总开关挡掉的次数（带上序号是为了不被日志去重，诊断包里能看出“到底挡了几条”）。
    private static int _suppressed;

    internal static void Show(string glyph, string title, string value)
    {
        ShowCoreDispatch(glyph, null, title, value);
    }

    internal static void ShowImage(ImageSource image, string title, string value)
    {
        ShowCoreDispatch(null, image, title, value);
    }

    /// <summary>触摸板 OSD 使用专门的触摸板图标（不再借用通用按键字形）。</summary>
    internal static void ShowTouchpad(string title, string value)
    {
        try
        {
            BitmapImage image = new(new Uri("pack://application:,,,/Assets/Icons/icons8_touchpad_96.png", UriKind.Absolute));
            ShowImage(image, title, value);
        }
        catch
        {
            Show("\uE7C9", title, value);
        }
    }

    private static void ShowCoreDispatch(string? glyph, ImageSource? image, string title, string value)
    {
        if (MechrevoLite.AppConfig.Get("lm_osd_enabled", 1) == 0)
        {
            Logger.WriteError("[osd] disabled by lm_osd_enabled=0（累计 " + (++_suppressed)
                + " 条：" + title + " " + value + "）");
            return;
        }
        Application? app = Application.Current;
        if (app == null)
        {
            return;
        }
        app.Dispatcher.BeginInvoke(new Action(() => ShowCore(glyph, image, title, value)));
    }

    private static void ShowCore(string? glyph, ImageSource? image, string title, string value)
    {
        try
        {
            UIElement? newIcon = BuildIconElement(glyph, image);
            if (_window != null && _window.IsLoaded && _row != null && _titleText != null && _valueText != null)
            {
                if (_iconElement != null)
                {
                    _row.Children.Remove(_iconElement);
                    _iconElement = null;
                }
                if (newIcon != null)
                {
                    _row.Children.Insert(0, newIcon);
                    _iconElement = newIcon;
                }
                _titleText.Text = title;
                _valueText.Text = value;
                _window.BeginAnimation(UIElement.OpacityProperty, null);
                _window.Opacity = 1.0;
                if (!_window.IsVisible)
                {
                    _window.Show();
                }
                _window.UpdateLayout();
                PositionWindow(_window);
                if (_timer == null)
                {
                    _timer = CreateHideTimer(_window);
                }
                _timer.Stop();
                _timer.Interval = AutoHideDuration;
                _timer.Start();
                return;
            }

            _timer?.Stop();
            _window?.Close();

            TextBlock titleText = new()
            {
                Text = title,
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            TextBlock valueText = new()
            {
                Text = value,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            StackPanel row = new() { Orientation = Orientation.Horizontal };
            if (newIcon != null)
            {
                row.Children.Add(newIcon);
            }
            row.Children.Add(titleText);
            row.Children.Add(valueText);

            Border border = new()
            {
                Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x1B, 0x20, 0x29)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(20, 12, 24, 12),
                Child = row
            };

            Window window = new()
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                ResizeMode = ResizeMode.NoResize,
                SizeToContent = SizeToContent.WidthAndHeight,
                Content = border,
                IsHitTestVisible = false
            };
            window.Loaded += (_, _) => PositionWindow(window);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_window, window))
                {
                    _window = null;
                    _row = null;
                    _titleText = null;
                    _valueText = null;
                    _iconElement = null;
                    _timer?.Stop();
                    _timer = null;
                }
            };
            _window = window;
            _row = row;
            _titleText = titleText;
            _valueText = valueText;
            _iconElement = newIcon;
            window.Show();
            _timer = CreateHideTimer(window);
            _timer.Start();
        }
        catch (Exception ex)
        {
            Logger.WriteError("[osd] show failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private static UIElement? BuildIconElement(string? glyph, ImageSource? image)
    {
        if (image != null)
        {
            return new Image
            {
                Source = image,
                Width = 30,
                Height = 30,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 16, 0)
            };
        }
        if (L_Mechrevo.WpfP0.Services.QuickIconFactory.CreateForOsd(glyph, 30) is { } vector)
        {
            vector.Margin = new Thickness(0, 0, 16, 0);
            return vector;
        }
        if (!string.IsNullOrEmpty(glyph))
        {
            return new TextBlock
            {
                Text = glyph,
                // 单字符走图标字体；Num / Fn / Aa 这类文字图标必须用正文字体（否则是方框）。
                FontFamily = L_Mechrevo.WpfP0.Services.QuickGlyphs.Font(glyph),
                FontSize = L_Mechrevo.WpfP0.Services.QuickGlyphs.IsText(glyph) ? 20 : 30,
                FontWeight = L_Mechrevo.WpfP0.Services.QuickGlyphs.Weight(glyph),
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 16, 0)
            };
        }
        return null;
    }

    private static void PositionWindow(Window window)
    {
        Rect area = SystemParameters.WorkArea;
        window.Left = area.Left + (area.Width - window.ActualWidth) / 2;
        window.Top = area.Bottom - window.ActualHeight - 110;
    }

    private static DispatcherTimer CreateHideTimer(Window window)
    {
        DispatcherTimer timer = new() { Interval = AutoHideDuration };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_window, window))
            {
                _window = null;
                _row = null;
                _titleText = null;
                _valueText = null;
                _iconElement = null;
                _timer = null;
            }
            window.Close();
        };
        return timer;
    }

    internal static void ShowQuickSwitch(string key, bool on)
    {
        string label = QuickSwitchService.DisplayLabel(key);
        string value = on ? WpfStrings.StateOn : WpfStrings.StateOff;
        if (string.Equals(key, "touchpad", StringComparison.OrdinalIgnoreCase)
            || string.Equals(key, "touchpadtoggle", StringComparison.OrdinalIgnoreCase))
        {
            ShowTouchpad(label, value);
            return;
        }
        Show(OriginalStyleWindow.QuickGlyph(key), label, value);
    }
}

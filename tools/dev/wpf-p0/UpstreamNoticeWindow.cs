using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

using L_Mechrevo.WpfP0.Resources;

namespace L_Mechrevo.WpfP0;

/// <summary>
/// 上游（原作者仓库）新版本只读提醒。
/// <para>⚠️ 只展示 tag / 发布日期 / 发布说明，并提供打开发布页的入口；
/// 绝不下载、解压或运行上游的任何二进制，合并由用户手动/提示词完成。</para>
/// </summary>
internal sealed class UpstreamNoticeWindow : Window
{
    private readonly MechrevoLite.Update.UpdateChecker.UpstreamReleaseInfo _release;

    internal UpstreamNoticeWindow(MechrevoLite.Update.UpdateChecker.UpstreamReleaseInfo release)
    {
        _release = release;
        Title = WpfStrings.L("上游版本提醒", "Upstream release notice");
        Width = 560;
        Height = 520;
        MinWidth = 460;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        SetResourceReference(BackgroundProperty, "WindowBgBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "AppFontFamily");
        Content = BuildContent();
    }

    private UIElement BuildContent()
    {
        Grid root = new() { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel header = new();
        header.Children.Add(new TextBlock
        {
            Text = WpfStrings.L("上游新版本：" + _release.Tag, "Upstream release: " + _release.Tag),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(_release.Published))
        {
            TextBlock date = new()
            {
                Text = WpfStrings.L("发布日期：", "Published: ") + _release.Published,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            date.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            header.Children.Add(date);
        }
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        TextBox notes = new()
        {
            Text = string.IsNullOrWhiteSpace(_release.Notes)
                ? WpfStrings.L("（该版本没有发布说明）", "(This release has no notes)")
                : _release.Notes,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 12, 0, 12),
            FontSize = 12
        };
        Grid.SetRow(notes, 1);
        root.Children.Add(notes);

        StackPanel footer = new();
        TextBlock hint = new()
        {
            Text = WpfStrings.L(
                "检测到上游更新（基准: beta23.8.7）。请运行你的 Antigravity 上游同步提示词以安全合并。",
                "Upstream update detected (base: beta23.8.7). Run your Antigravity upstream sync prompt to merge safely."),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 10)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(hint);

        StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        if (!string.IsNullOrWhiteSpace(_release.Url))
        {
            Button open = new()
            {
                Content = WpfStrings.L("打开发布页", "Open release page"),
                Margin = new Thickness(0, 0, 8, 0),
                MinWidth = 96,
                Padding = new Thickness(10, 4, 10, 4)
            };
            open.SetResourceReference(StyleProperty, "FlatButton");
            open.Click += OpenReleasePage_Click;
            buttons.Children.Add(open);
        }
        Button close = new()
        {
            Content = WpfStrings.L("关闭", "Close"),
            MinWidth = 80,
            Padding = new Thickness(10, 4, 10, 4)
        };
        close.SetResourceReference(StyleProperty, "FlatButton");
        close.Click += (_, _) => Close();
        buttons.Children.Add(close);
        footer.Children.Add(buttons);

        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        return root;
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_release.Url))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(_release.Url) { UseShellExecute = true });
        }
        catch
        {
        }
    }
}

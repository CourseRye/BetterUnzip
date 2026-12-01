using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace OnlyUnzip.App.Pages;

/// <summary>
/// 设置类页面的统一做法：一项一张卡片，卡片之间留 4，分组之间留 24。
/// 卡片内左右 16，高度至少 56；左边是名称，右边是控件或当前值。
/// </summary>
public static class Cards
{
    private static Style Res(string key) => (Style)Application.Current.Resources[key];

    public static TextBlock GroupTitle(string text, bool first = false)
    {
        var t = new TextBlock { Text = text, Style = Res("GroupTitle") };
        if (first) t.Margin = new Thickness(0, 0, 0, 8);
        return t;
    }

    public static TextBlock Secondary(string text = "") =>
        new() { Text = text, Style = Res("SecondaryText"), VerticalAlignment = VerticalAlignment.Center };

    /// <summary>名称加右侧控件，一行。</summary>
    public static Grid Row(string label, FrameworkElement? control)
    {
        var grid = new Grid { ColumnSpacing = 16, MinHeight = 56, Padding = new Thickness(16, 0, 16, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        if (control is not null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
        }
        return grid;
    }

    /// <summary>一张卡片；有展开内容时，内容放在 0.5 的分隔线下面。</summary>
    public static Border Card(UIElement head, UIElement? body = null)
    {
        var stack = new StackPanel();
        stack.Children.Add(head);
        if (body is not null) stack.Children.Add(body);
        return new Border { Style = Res("Card"), Child = stack, Margin = new Thickness(0, 0, 0, 4) };
    }

    /// <summary>卡片里的展开区：上面一条分隔线，内容和卡片标题左对齐。</summary>
    public static StackPanel Body(params UIElement[] children)
    {
        var panel = new StackPanel
        {
            Spacing = 8,
            Padding = new Thickness(16, 12, 16, 16),
            BorderThickness = new Thickness(0, 0.5, 0, 0),
            BorderBrush = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
        };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    public static ToggleSwitch Toggle(bool value)
    {
        // 去掉“开/关”文字，开关贴着卡片右边距
        return new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0, Margin = new Thickness(0, 0, -12, 0) };
    }

    /// <summary>整张卡片可点，进入下一级页面；右边是当前值和箭头。</summary>
    public static Button Link(string label, TextBlock value, Action click)
    {
        var grid = new Grid { ColumnSpacing = 16 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        var chevron = new FontIcon { Glyph = "", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 2);
        grid.Children.Add(chevron);
        var button = new Button { Style = Res("CardButton"), Content = grid, Margin = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => click();
        return button;
    }
}

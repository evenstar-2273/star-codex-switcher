using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace CodexAccountSwitcher;

/// <summary>Theme-aware confirmation shared by Antigravity account actions.</summary>
public sealed class AgConfirmationWindow : Window
{
    public bool RestartSelected { get; private set; }
    public AgConfirmationWindow(Window owner, string title, string message, string action, string glyph, bool destructive = false, string? restartAction = null)
    {
        Owner = owner;
        Title = title + " · Antigravity";
        Icon = BitmapFrame.Create(App.IconUri);
        Width = Math.Min(560, Math.Min(owner.ActualWidth > 0 ? owner.ActualWidth : owner.Width,
            SystemParameters.WorkArea.Width) - 24);
        MaxHeight = Math.Max(280, SystemParameters.WorkArea.Height - 32);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        AutomationProperties.SetName(this, title);

        TextBlock Text(string value, double size, string color = "Ink", bool bold = false)
        {
            var text = new TextBlock { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
            text.SetResourceReference(TextBlock.ForegroundProperty, color);
            return text;
        }
        Button Button(string label, Action click)
        {
            var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            caption.SetBinding(TextBlock.ForegroundProperty, new Binding("Foreground") {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            var button = new Button { Content = caption, Style = (Style)FindResource("ActionButton"),
                Padding = new Thickness(16, 9, 16, 9), MinWidth = 88 };
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) => click();
            return button;
        }

        var body = new Grid { Margin = new Thickness(24, 18, 24, 24) };
        for (var i = 0; i < 4; i++) body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid { Margin = new Thickness(0, 0, 0, 22) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var brand = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(new Image { Source = Icon, Width = 22, Height = 22, Margin = new Thickness(0, 0, 9, 0) });
        var brandName = Text("Antigravity", 13, "Muted");
        brandName.VerticalAlignment = VerticalAlignment.Center;
        brand.Children.Add(brandName); header.Children.Add(brand);
        brand.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };
        var close = Button("关闭", Close);
        close.Content = new TextBlock { Text = "\uE711", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 };
        close.MinWidth = 32; close.MinHeight = 32; close.Padding = new Thickness(8);
        close.ToolTip = "取消并关闭"; Grid.SetColumn(close, 1); header.Children.Add(close);
        body.Children.Add(header);

        var heading = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        var symbol = Text(glyph, 24, destructive ? "Danger" : "AccentInk");
        symbol.FontFamily = new FontFamily("Segoe MDL2 Assets");
        symbol.HorizontalAlignment = HorizontalAlignment.Center; symbol.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border { Width = 48, Height = 48, CornerRadius = new CornerRadius(14), Child = symbol,
            Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
        badge.SetResourceReference(Border.BackgroundProperty, destructive ? "DangerSurface" : "Selected");
        heading.Children.Add(badge);
        var caption = Text(title, 23, bold: true); caption.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(caption, 1); heading.Children.Add(caption); Grid.SetRow(heading, 1); body.Children.Add(heading);

        var description = Text(message, 15, "Muted");
        description.LineHeight = 25;
        var scroll = new ScrollViewer { Content = description, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(80, MaxHeight - 250) };
        Grid.SetRow(scroll, 2); body.Children.Add(scroll);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        var cancel = Button("取消", () => DialogResult = false);
        cancel.IsDefault = true; cancel.IsCancel = true; cancel.Margin = new Thickness(0, 8, 10, 0);
        var confirm = Button(action, () => DialogResult = true);
        confirm.Margin = new Thickness(0, 8, 0, 0);
        confirm.SetResourceReference(Control.BackgroundProperty, "Accent");
        confirm.SetResourceReference(Control.BorderBrushProperty, "Accent");
        confirm.SetResourceReference(Control.ForegroundProperty, "OnAccent");
        actions.Children.Add(cancel);
        if (restartAction != null) {
            var restart = Button(restartAction, () => { RestartSelected = true; DialogResult = true; });
            restart.Margin = cancel.Margin; actions.Children.Add(restart);
        }
        actions.Children.Add(confirm); Grid.SetRow(actions, 3); body.Children.Add(actions);
        var surface = new Border { Child = body, CornerRadius = new CornerRadius(18), BorderThickness = new Thickness(1),
            Margin = new Thickness(10), Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 3, Opacity = .2 } };
        surface.SetResourceReference(Border.BackgroundProperty, "Surface");
        surface.SetResourceReference(Border.BorderBrushProperty, "Line");
        Content = surface;
        Loaded += (_, _) => cancel.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; DialogResult = false; } };
    }
}

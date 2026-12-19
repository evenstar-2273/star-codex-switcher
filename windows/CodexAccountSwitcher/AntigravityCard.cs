using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private CheckBox AgCheck(string name, bool selected, Action<bool> change)
    {
        var check = new CheckBox { IsChecked = selected, FontSize = 14, VerticalAlignment = VerticalAlignment.Center,
            Content = name.Length == 0 ? null : Text(name, 14), Padding = new Thickness(6, 0, 0, 0) };
        check.SetResourceReference(ForegroundProperty, "Ink");
        check.Click += (_, _) => change(check.IsChecked == true);
        return check;
    }

    private string AgEmail(AgAccount a) => agPrivate ? a.Email[..1] + "•••••@" + a.Email.Split('@').Last() : a.Email;
    private static string AgDate(long time) => time <= 0 || time > DateTimeOffset.MaxValue.ToUnixTimeSeconds()
        ? "暂无" : DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("MM-dd HH:mm");
    private string AgRemaining(long reset)
    {
        var minutes = (long)Math.Ceiling((reset - now().ToUnixTimeSeconds()) / 60.0);
        if (reset <= 0) return "";
        if (minutes <= 0) return "待刷新";
        if (minutes >= 1440) return $"{minutes / 1440} 天 {minutes / 60 % 24} 小时";
        return minutes >= 60 ? $"{minutes / 60} 小时 {minutes % 60} 分" : $"{minutes} 分钟";
    }

    private Border AgBadge(string label, string tone)
    {
        var text = Text(label, 11, bold: true);
        text.SetResourceReference(TextBlock.ForegroundProperty, tone);
        var badge = Box(text, tone == "Warning" ? "WarningSurface" : "SectionHeader", 14);
        badge.Padding = new Thickness(7, 2, 7, 2); badge.Margin = new Thickness(5, 0, 0, 0);
        badge.VerticalAlignment = VerticalAlignment.Center;
        if (label.Equals("FREE", StringComparison.OrdinalIgnoreCase))
            text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        if (label.StartsWith("ULTRA", StringComparison.OrdinalIgnoreCase)) {
            badge.Background = new LinearGradientBrush(Color.FromRgb(255, 189, 69), Color.FromRgb(255, 142, 21), 12);
            badge.BorderThickness = new Thickness(0);
            text.Foreground = new SolidColorBrush(Color.FromRgb(73, 33, 0));
        }
        return badge;
    }

    private FrameworkElement AgModel(IGrouping<string, AgQuota> model)
    {
        var row = new Grid { Margin = new Thickness(0, 10, 0, 10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var brand = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        bool claude = model.Key.StartsWith("Claude", StringComparison.OrdinalIgnoreCase);
        var emblem = Text(claude ? "✳" : "✦", 21, bold: true);
        emblem.FontFamily = new FontFamily("Segoe UI Symbol");
        emblem.HorizontalAlignment = HorizontalAlignment.Center;
        if (claude) emblem.Foreground = Brushes.White;
        else {
            var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(.8, .8) };
            rainbow.GradientStops.Add(new GradientStop(Colors.Orange, 0));
            rainbow.GradientStops.Add(new GradientStop(Color.FromRgb(246, 81, 115), .3));
            rainbow.GradientStops.Add(new GradientStop(Color.FromRgb(71, 92, 246), .6));
            rainbow.GradientStops.Add(new GradientStop(Color.FromRgb(33, 188, 152), 1));
            emblem.Foreground = rainbow;
        }
        brand.Children.Add(new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(7), Child = emblem,
            Background = claude ? new SolidColorBrush(Color.FromRgb(216, 116, 72)) : Brushes.White });
        var name = Text(model.Key, 13, bold: true); name.ToolTip = model.Key;
        name.HorizontalAlignment = HorizontalAlignment.Center; name.Margin = new Thickness(0, 4, 0, 0);
        name.TextWrapping = TextWrapping.Wrap; brand.Children.Add(name);
        row.Children.Add(brand);
        var measures = new UniformGrid { Columns = Math.Min(2, model.Count()), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(measures, 1); row.Children.Add(measures);
        foreach (var quota in model) {
            var panel = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
            var value = Text($"{quota.Percent}%", 15, bold: true);
            var tone = quota.Percent < 20 ? "Danger" : quota.Percent < 50 ? "Warning" : "Success";
            if (quota.Percent < 50) value.SetResourceReference(TextBlock.ForegroundProperty, tone);
            panel.Children.Add(Pair(Text(quota.Window.Length == 0 ? "剩余" : quota.Window, 12, true, true), value));
            var track = new Grid { Height = 5, Margin = new Thickness(0, 6, 0, 5) };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(quota.Percent, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - quota.Percent, GridUnitType.Star) });
            var rail = new Border { CornerRadius = new CornerRadius(4) }; rail.SetResourceReference(Border.BackgroundProperty, "Track");
            Grid.SetColumnSpan(rail, 2); track.Children.Add(rail);
            var fill = new Border { CornerRadius = new CornerRadius(4) }; fill.SetResourceReference(Border.BackgroundProperty, tone);
            track.Children.Add(fill); panel.Children.Add(track);
            if (quota.ResetAt > 0) {
                var countdown = Text(AgRemaining(quota.ResetAt), 12, true); countdown.ToolTip = "恢复时间  " + AgDate(quota.ResetAt);
                panel.Children.Add(countdown);
            }
            measures.Children.Add(panel);
        }
        return row;
    }

    private Expander AgModelDetails(AgQuota[] models)
    {
        var content = new StackPanel { Margin = new Thickness(2, 6, 2, 0) };
        foreach (var quota in models) {
            var model = Text(quota.Model, 14, bold: true);
            model.TextWrapping = TextWrapping.Wrap;
            model.ToolTip = quota.ModelId ?? quota.Model;
            var value = Text($"{quota.Percent}%", 14, bold: true);
            value.Margin = new Thickness(12, 0, 0, 0);
            var tone = quota.Percent < 20 ? "Danger" : quota.Percent < 50 ? "Warning" : "Success";
            value.SetResourceReference(TextBlock.ForegroundProperty, tone);
            var row = new StackPanel { Margin = new Thickness(0, 8, 0, 10) };
            row.Children.Add(Pair(model, value));
            var track = new Grid { Height = 5, Margin = new Thickness(0, 8, 0, 0) };
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(quota.Percent, GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - quota.Percent, GridUnitType.Star) });
            var rail = new Border { CornerRadius = new CornerRadius(3) };
            rail.SetResourceReference(Border.BackgroundProperty, "Track");
            Grid.SetColumnSpan(rail, 2); track.Children.Add(rail);
            var fill = new Border { CornerRadius = new CornerRadius(3) };
            fill.SetResourceReference(Border.BackgroundProperty, tone); track.Children.Add(fill); row.Children.Add(track);
            if (quota.ResetAt > 0) {
                var reset = Text(AgRemaining(quota.ResetAt), 12, true);
                reset.Margin = new Thickness(0, 6, 0, 0); reset.ToolTip = "恢复时间  " + AgDate(quota.ResetAt);
                row.Children.Add(reset);
            }
            content.Children.Add(row);
        }
        var details = new Expander { Header = $"模型额度（{models.Length}）", Content = content, IsExpanded = false,
            Margin = new Thickness(0, 8, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(details, "模型额度");
        details.Template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Expander">
              <StackPanel>
                <ToggleButton x:Name="Header" IsChecked="{Binding IsExpanded, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}"
                    Foreground="{DynamicResource Muted}" Background="Transparent" BorderBrush="{DynamicResource Line}"
                    BorderThickness="1" Padding="10,8" HorizontalContentAlignment="Left">
                  <ToggleButton.Template>
                    <ControlTemplate TargetType="ToggleButton">
                      <Border x:Name="Chrome" CornerRadius="7" Background="{TemplateBinding Background}"
                          BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="{TemplateBinding BorderThickness}" Padding="{TemplateBinding Padding}">
                        <ContentPresenter />
                      </Border>
                      <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Chrome" Property="Background" Value="{DynamicResource Hover}"/></Trigger>
                        <Trigger Property="IsKeyboardFocused" Value="True"><Setter TargetName="Chrome" Property="BorderBrush" Value="{DynamicResource AccentBorder}"/></Trigger>
                      </ControlTemplate.Triggers>
                    </ControlTemplate>
                  </ToggleButton.Template>
                  <StackPanel Orientation="Horizontal">
                    <TextBlock x:Name="Arrow" Text="&#xE76C;" FontFamily="Segoe MDL2 Assets" FontSize="12" Margin="0,0,9,0" VerticalAlignment="Center"/>
                    <ContentPresenter ContentSource="Header" VerticalAlignment="Center"/>
                  </StackPanel>
                </ToggleButton>
                <ContentPresenter x:Name="Details" Visibility="Collapsed" ContentSource="Content"/>
              </StackPanel>
              <ControlTemplate.Triggers>
                <Trigger Property="IsExpanded" Value="True">
                  <Setter TargetName="Details" Property="Visibility" Value="Visible"/>
                  <Setter TargetName="Arrow" Property="Text" Value="&#xE70D;"/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);
        return details;
    }

    private Border AgCard(AgAccount a)
    {
        var panel = new StackPanel();
        var frame = Box(panel, a.Current ? "Selected" : "ListSurface", 15);
        var ids = new[] { a.Id };
        frame.Padding = new Thickness(14, 16, 14, 12); frame.Margin = new Thickness(8);
        if (a.Current || agSelected.Contains(a.Id)) frame.SetResourceReference(Border.BorderBrushProperty, "AccentBorder");
        var left = new DockPanel();
        var check = AgCheck("", agSelected.Contains(a.Id), selected => {
            if (selected) agSelected.Add(a.Id); else agSelected.Remove(a.Id);
            UpdateAgCards();
        });
        AutomationProperties.SetName(check, "选择 " + AgEmail(a));
        left.Children.Add(check);
        var email = Text(AgEmail(a), 15, bold: true); email.Margin = new Thickness(5, 0, 0, 0); email.ToolTip = email.Text;
        left.Children.Add(email);
        var badges = new StackPanel { Orientation = Orientation.Horizontal };
        if (a.Current) badges.Children.Add(AgBadge("当前", "Success"));
        if (a.Plan.Length > 0) badges.Children.Add(AgBadge(a.Plan, "Ink"));
        if (a.RequiresVerification) badges.Children.Add(AgBadge("需网页验证", "Warning"));
        else if (a.NeedsAuth) badges.Children.Add(AgBadge("待授权", "Danger"));
        panel.Children.Add(Pair(left, badges));
        if (agTrash) {
            var deleted = Text($"移入时间  {AgDate(a.DeletedAt)}", 14, true);
            deleted.Margin = new Thickness(0, 12, 0, 14); panel.Children.Add(deleted);
            var controls = new WrapPanel();
            controls.Children.Add(AgButton("还原", "\uE7A7", () => _ = AgRun("restore", ids)));
            controls.Children.Add(AgButton("彻底删除", "\uE74D", () => AgRemove(ids)));
            panel.Children.Add(controls); return frame;
        }
        var hasNote = !string.IsNullOrWhiteSpace(a.Note) || !string.IsNullOrEmpty(a.SealedNotePassword);
        var noteLabel = hasNote ? "账号备注" : "加备注";
        var note = AgButton(noteLabel, "\uE70F", () => AgNoteDialog(a), iconOnly: agMode == 2);
        if (hasNote) note.SetResourceReference(Control.ForegroundProperty, "AccentInk");
        if (agMode != 2) {
            note.Style = (Style)FindResource("AgNoteChip");
            note.Content = noteLabel;
            note.Margin = new Thickness(6, 0, 0, 0);
            if (hasNote) {
                note.SetResourceReference(Control.BackgroundProperty, "Selected");
                note.SetResourceReference(Control.BorderBrushProperty, "AccentBorder");
            }
            var time = new StackPanel { Orientation = Orientation.Horizontal };
            var clock = new System.Windows.Shapes.Path {
                Data = Geometry.Parse("M7,1 A6,6 0 1 1 6.99,1 Z M7,3.5 V7 L10,8.5"),
                StrokeThickness = 1.2, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            clock.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Muted");
            time.Children.Add(clock);
            time.Children.Add(Text("刷新时间  " + AgDate(a.UpdatedAt), 12, true));
            var line = Pair(time, note);
            line.Margin = new Thickness(0, 8, 0, 10); panel.Children.Add(line);
            if (!agPrivate && (a.Tags.Length > 0 || a.Group != "")) {
                var tags = Text(string.Join("   ·   ", new[] { a.Group }.Concat(a.Tags.Select(t => "#" + t)).Where(t => t != "")), 13, true);
                tags.ToolTip = tags.Text; tags.Margin = new Thickness(0, 0, 0, 10); panel.Children.Add(tags);
            }
        }
        if (a.RequiresVerification || a.NeedsAuth || a.Error.Length > 0) {
            var issue = new WrapPanel { Margin = new Thickness(0, 5, 0, 8) };
            if (a.RequiresVerification) {
                issue.Children.Add(AgButton("网页验证", "\uE8A7", () => {
                    if (a.VerificationUrl is { } url) AgOpen(url);
                    else MessageBox.Show(this, "Google 暂未提供验证链接。请在 Antigravity 中登录这个账号并按提示完成验证，再回来刷新额度。",
                        "需网页验证", MessageBoxButton.OK, MessageBoxImage.Information);
                }));
                if (a.VerificationUrl is { } link) {
                    issue.Children.Add(AgButton("复制验证链接", "\uE8C8", () => AgCopy(link)));
                }
                foreach (var button in issue.Children.OfType<Button>()) {
                    button.SetResourceReference(Control.ForegroundProperty, "Warning"); button.SetResourceReference(Control.BorderBrushProperty, "Warning");
                }
            } else if (a.NeedsAuth) {
                issue.Children.Add(AgButton("重新授权", "\uE77B", () => _ = AgRun("authorize", ids)));
            }
            var hint = Text(a.RequiresVerification
                ? a.VerificationUrl != null ? "请用对应的 Google 账号完成验证，再刷新额度。" : "请在 Antigravity 中完成 Google 验证，再刷新额度。"
                : a.Error + (a.Quotas.Length > 0 ? " 显示上次额度。" : ""), 13);
            hint.TextWrapping = TextWrapping.Wrap; hint.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            issue.Children.Add(hint); panel.Children.Add(issue);
        }
        var models = AgQuotaPresentation.Windows(a).GroupBy(q => q.Model).ToArray();
        var modelDetails = agMode == 1 ? AgQuotaPresentation.Models(a) : [];
        if (models.Length > 0 && a.QuotaSummaryStale) {
            var cached = Text("刷新失败，以下为上次成功数据", 13, true);
            cached.TextWrapping = TextWrapping.Wrap;
            cached.Margin = new Thickness(0, 8, 0, 4); panel.Children.Add(cached);
        }
        if (agMode == 0 && models.Length > 0) {
            foreach (var model in models) { panel.Children.Add(Rule()); panel.Children.Add(AgModel(model)); }
        } else if (models.Length > 0) {
            var summary = new WrapPanel { Margin = new Thickness(0, 6, 0, 8) };
            foreach (var model in models) {
                var info = Text($"{model.Key}  " + string.Join("   ", model.Select(q => $"{q.Window} {q.Percent}%")), 14, bold: true);
                info.Margin = new Thickness(0, 0, 22, 5); info.TextWrapping = TextWrapping.Wrap;
                summary.Children.Add(info);
            }
            panel.Children.Add(summary);
        } else if (modelDetails.Length == 0) {
            var empty = Text(agRequests.ContainsKey(a.Id) ? "正在查询额度…" : "暂无配额数据", 14, true);
            empty.Margin = new Thickness(0, 12, 0, 22); empty.HorizontalAlignment = HorizontalAlignment.Center;
            panel.Children.Add(empty);
        }
        if (modelDetails.Length > 0) panel.Children.Add(AgModelDetails(modelDetails));
        var actions = new UniformGrid { Rows = 1, Margin = new Thickness(0, 10, -5, 0) };
        actions.Children.Add(AgButton("账号详情", "\uE946", () => AgDetails(a), true));
        actions.Children.Add(AgButton("编辑标签", "\uE8EC", () => AgEdit(ids, "tags"), true));
        if (agMode == 2) actions.Children.Add(note);
        actions.Children.Add(AgButton("账号分组", "\uE8B7", () => AgEdit(ids, "group"), true));
        var launch = AgButton(a.Current ? "重启 Antigravity" : "切换账号", a.Current ? "\uE777" : "\uE768", () => AgSwitch(a), true);
        launch.IsEnabled &= !a.NeedsAuth && !a.RequiresVerification;
        launch.SetResourceReference(Control.ForegroundProperty, "AccentInk");
        actions.Children.Add(launch);
        var refresh = AgButton("刷新此账号", "\uE72C", () => _ = AgRun("refresh", ids), true);
        if (agRequests.TryGetValue(a.Id, out var rotation)) { AgSpin(refresh, rotation); refresh.IsEnabled = false; }
        actions.Children.Add(refresh);
        actions.Children.Add(AgButton("导出此账号", "\uE898", () => AgConfirmExport(ids), true));
        actions.Children.Add(AgButton("移入回收站", "\uE74D", () => AgRemove(ids), true));
        foreach (Button button in actions.Children) {
            button.MinWidth = 26; button.MinHeight = 32;
            button.Margin = new Thickness(0, 0, 5, 0); button.Padding = new Thickness(3);
            if (button.Content is StackPanel { Children: [TextBlock icon] }) icon.FontSize = 15;
        }
        var content = new DockPanel();
        var footer = new StackPanel();
        footer.Children.Add(Rule()); footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom); content.Children.Add(footer);
        frame.Child = content; content.Children.Add(panel);
        return frame;
    }
}

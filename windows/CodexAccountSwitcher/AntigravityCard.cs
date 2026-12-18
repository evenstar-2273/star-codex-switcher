using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
        var text = Text(label, 12, bold: true);
        text.SetResourceReference(TextBlock.ForegroundProperty, tone);
        var badge = Box(text, tone == "Warning" ? "WarningSurface" : "SectionHeader", 14);
        badge.Padding = new Thickness(8, 3, 8, 3); badge.Margin = new Thickness(5, 0, 0, 0);
        if (label.StartsWith("ULTRA", StringComparison.OrdinalIgnoreCase)) {
            badge.Background = new LinearGradientBrush(Color.FromRgb(255, 189, 69), Color.FromRgb(255, 142, 21), 12);
            badge.BorderThickness = new Thickness(0);
            text.Foreground = new SolidColorBrush(Color.FromRgb(73, 33, 0));
        }
        return badge;
    }

    private FrameworkElement AgModel(IGrouping<string, AgQuota> model)
    {
        var row = new Grid { Margin = new Thickness(0, 12, 0, 12) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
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
            var panel = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
            var value = Text($"{quota.Percent}%", 17, bold: true);
            var tone = quota.Percent < 20 ? "Danger" : quota.Percent < 50 ? "Warning" : "Success";
            if (quota.Percent < 50) value.SetResourceReference(TextBlock.ForegroundProperty, tone);
            panel.Children.Add(Pair(Text(quota.Window.Length == 0 ? "剩余" : quota.Window, 13, true, true), value));
            var track = new Grid { Height = 6, Margin = new Thickness(0, 8, 0, 6) };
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

    private Border AgCard(AgAccount a)
    {
        var panel = new StackPanel();
        var frame = Box(panel, a.Current ? "Selected" : "ListSurface", 15);
        var ids = new[] { a.Id };
        frame.Padding = new Thickness(16, 15, 16, 10); frame.Margin = new Thickness(8);
        if (a.Current || agSelected.Contains(a.Id)) frame.SetResourceReference(Border.BorderBrushProperty, "AccentBorder");
        var left = new DockPanel();
        var check = AgCheck("", agSelected.Contains(a.Id), selected => {
            if (selected) agSelected.Add(a.Id); else agSelected.Remove(a.Id);
            UpdateAgCards();
        });
        AutomationProperties.SetName(check, "选择 " + AgEmail(a));
        left.Children.Add(check);
        var email = Text(AgEmail(a), 16, bold: true); email.Margin = new Thickness(5, 0, 0, 0); email.ToolTip = email.Text;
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
        if (agMode != 2) {
            var note = AgButton(a.Note.Length == 0 || agPrivate ? "加备注" : "编辑备注", "\uE70F", () => AgEdit(ids, "note"));
            note.MinHeight = 28; note.Padding = new Thickness(7, 2, 7, 2); note.Margin = new Thickness(6, 0, 0, 0);
            var line = Pair(Text("刷新时间  " + AgDate(a.UpdatedAt), 13, true), note);
            line.Margin = new Thickness(0, 10, 0, 12); panel.Children.Add(line);
            if (!agPrivate && (a.Note != "" || a.Tags.Length > 0 || a.Group != "")) {
                var tags = Text(string.Join("   ·   ", new[] { a.Group, a.Note }.Concat(a.Tags.Select(t => "#" + t)).Where(t => t != "")), 13, true);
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
            } else if (a.NeedsAuth) issue.Children.Add(AgButton("重新授权", "\uE77B", () => {
                if (agCliAvailable) _ = AgRun("authorize", ids);
                else AgConfigure();
            }));
            var hint = Text(a.RequiresVerification
                ? a.VerificationUrl != null ? "请用对应的 Google 账号完成验证，再刷新额度。" : "请在 Antigravity 中完成 Google 验证，再刷新额度。"
                : a.Error + (a.Quotas.Length > 0 ? " 显示上次额度。" : ""), 13);
            hint.TextWrapping = TextWrapping.Wrap; hint.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            issue.Children.Add(hint); panel.Children.Add(issue);
        }
        var models = a.Quotas.GroupBy(q => q.Model).ToArray();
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
        } else {
            var empty = Text(agRequests.ContainsKey(a.Id) ? "正在查询额度…" : "暂无配额数据", 14, true);
            empty.Margin = new Thickness(0, 20, 0, 24); empty.HorizontalAlignment = HorizontalAlignment.Center;
            panel.Children.Add(empty);
        }
        var actions = new UniformGrid { Rows = 1, Margin = new Thickness(0, 13, -7, 0) };
        actions.Children.Add(AgButton("账号详情", "\uE946", () => AgDetails(a), true));
        actions.Children.Add(AgButton("编辑标签", "\uE8EC", () => AgEdit(ids, "tags"), true));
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
        var content = new DockPanel();
        var footer = new StackPanel();
        footer.Children.Add(Rule()); footer.Children.Add(actions);
        DockPanel.SetDock(footer, Dock.Bottom); content.Children.Add(footer);
        frame.Child = content; content.Children.Add(panel);
        return frame;
    }
}

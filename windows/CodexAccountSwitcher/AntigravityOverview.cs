using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private readonly Border platformRail = new();
    private bool TopRail => LayoutWidth < 920;
    private readonly CancellationTokenSource agLifetime = new();
    private readonly HashSet<TaskCompletionSource> agActive = [];
    internal async Task StopAntigravityAsync()
    {
        agLifetime.Cancel();
        await Task.WhenAll(agActive.Select(c => c.Task).ToArray());
    }
    private AntigravityManager? agManager;
    private AgAccount[] agAccounts = [];
    private readonly HashSet<Guid> agSelected = [];
    private readonly Dictionary<Guid, RefreshRotation> agRequests = [];
    private readonly HashSet<Guid> agAfterLogin = [];
    private CancellationTokenSource? agCancellation;
    private string? agOperation, agStatus, agProgress, agGroup, agTag, agPlan;
    private TextBlock? agProgressText;
    private bool agTrash, agPrivate, agReverse, agCliAvailable, agCliDismissed, agLoaded, agStatusWarning;
    private bool agShowingAdd;
    private int agPage, agMode, agSort, agPageSize = 20;
    private string agQuery = "";
    private StackPanel? agCards;
    private TextBox? agSearch;
    private const string CliDocs = "https://antigravity.google/docs/install/?tab=cli";
    private AntigravityManager AgManager => agManager ??= new AntigravityManager(
        Environment.GetEnvironmentVariable("CODEX_SWITCHER_DATA_HOME") ?? App.DefaultDataDirectory);

    private void RenderPlatforms()
    {
        platformRail.Visibility = page is "accounts" or "antigravity" ? Visibility.Visible : Visibility.Collapsed;
        if (platformRail.Visibility != Visibility.Visible) return;
        var top = TopRail;
        DockPanel.SetDock(platformRail, top ? Dock.Top : Dock.Left);
        platformRail.Margin = top ? new Thickness(24, 14, 0, 0) : new Thickness(14, 26, 0, 0);
        platformRail.HorizontalAlignment = HorizontalAlignment.Left;
        platformRail.VerticalAlignment = VerticalAlignment.Top;
        var choices = new StackPanel { Orientation = top ? Orientation.Horizontal : Orientation.Vertical, Margin = new Thickness(4) };
        foreach (var (key, label, image) in new[] { ("accounts", "Codex", "codex"), ("antigravity", "Antigravity", "antigravity") }) {
            var active = key == page;
            var icon = new Image {
                Width = 25, Height = 25,
                Source = new BitmapImage(App.ResourceUri($"platforms/{image}.png"))
            };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            var button = Button("", () => { if (page != key && !IsBusy) Navigate(key); });
            button.IsEnabled = !IsBusy && !State.IsAddingAccount;
            button.Content = icon; button.ToolTip = label; button.Margin = new Thickness(3);
            button.Padding = new Thickness(7); button.Opacity = active ? 1 : .7;
            AutomationProperties.SetName(button, label);
            button.SetResourceReference(Control.BackgroundProperty, active ? "Selected" : "ListSurface");
            button.SetResourceReference(Control.BorderBrushProperty, active ? "AccentBorder" : "ListSurface");
            choices.Children.Add(button);
        }
        platformRail.Child = Box(choices, "ListSurface", 16);
    }

    private bool observingAg;
    private async Task ObserveAgAsync()
    {
        if (observingAg || !agLoaded || page != "antigravity" || closingForExit || !IsVisible ||
            agOperation != null || agRequests.Count != 0 || agAccounts.Length == 0) return;
        var before = agAccounts;
        observingAg = true;
        try {
            var result = await AgManager.ExecuteAsync("syncActive",ct:agLifetime.Token);
            if (before != agAccounts || agOperation != null || page != "antigravity" ||
                before.FirstOrDefault(a => a.Current)?.Id == result.Accounts.FirstOrDefault(a => a.Current)?.Id) return;
            AgApply(result);
            AgRender();
        } catch (Exception ex) when (ex is OperationCanceledException or AgException) { }
        finally { observingAg = false; }
    }

    private async Task AgReload()
    {
        if (agOperation != null || agRequests.Count != 0) return;
        await AgRun("list");
        await ObserveAgAsync();
        if (page == "antigravity" && agLoaded && agAccounts.Any(a => a.DeletedAt == 0 && !a.NeedsAuth &&
            now().ToUnixTimeSeconds() - a.UpdatedAt >= 300)) {
            await AgRun("refresh", agAccounts.Where(a => a.DeletedAt == 0 && !a.NeedsAuth &&
                now().ToUnixTimeSeconds() - a.UpdatedAt >= 300).Select(a => a.Id).ToArray());
        }
    }

    private void AgRender()
    {
        if (closingForExit || page != "antigravity") return;
        var offset = scroll.VerticalOffset;
        var editing = agSearch?.IsKeyboardFocusWithin == true ? agSearch : null;
        RenderPlatforms();
        scroll.Content = AgOverview();
        if (editing != null && agSearch != null) {
            agSearch.Focus();
            agSearch.Select(Math.Min(editing.SelectionStart, agQuery.Length), Math.Min(editing.SelectionLength, agQuery.Length));
        }
        scroll.ScrollToVerticalOffset(offset);
    }

    private void AgStatus(string? message, bool warning = false)
    {
        agStatus = message;
        agStatusWarning = warning;
    }

    private async Task AgRun(string action, Guid[]? ids = null, string? text = null)
    {
        if (agOperation != null || closingForExit || agLifetime.IsCancellationRequested) return;
        var refresh = action == "refresh";
        Guid[] jobs = refresh ? (ids ?? []).Where(id => !agRequests.ContainsKey(id)).Distinct().ToArray() : [];
        if (refresh && jobs.Length == 0) return;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(agLifetime.Token);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        agActive.Add(completed);
        if (refresh) {
            foreach (var id in jobs) agRequests[id] = new RefreshRotation(id);
        } else {
            agOperation = action; agCancellation = cancel;
        }
        if (!refresh) AgStatus(null);
        AgRender();
        if (action is "authorize" or "import" or "local") scroll.ScrollToTop();
        string? export = null;
        AgAccount? retry = null;
        AntigravityManager? progressSource = null;
        void Report(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            _ = Dispatcher.InvokeAsync(() => {
                if (closingForExit || agCancellation != cancel || cancel.IsCancellationRequested) return;
                agProgress = message;
                if (agProgressText != null) agProgressText.Text = message;
            });
        }
        try {
            if (action is "authorize" or "authorizeSwitch" or "import" or "local" or "installCli") {
                progressSource = AgManager;
                progressSource.ProgressChanged += Report;
            }
            var result = await AgManager.ExecuteAsync(action, refresh ? jobs : ids, text, cancel.Token);
            if (action == "export") export = result.Content;
            if (result.RefreshIds is { Length: > 0 }) agAfterLogin.UnionWith(result.RefreshIds);
            if (action is "delete" or "restore" or "purge" or "edit") agSelected.Clear();
            if (action is "local" or "authorize" or "import") AgResetFilters();
            if (!refresh || result.Message != null) AgStatus(result.Message);
            AgApply(result);
        } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            AgStatus(action switch {
                "authorize" or "authorizeSwitch" => "已取消授权。",
                "installCli" => "已取消安装。",
                _ => "已停止操作，已保存的账号仍会保留。"
            });
            try { AgApply(await AgManager.ExecuteAsync("list")); }
            catch { AgStatus("已停止操作，请重新打开账号总览确认保存结果。", true); }
        } catch (Exception ex) {
            AgStatus(ex is AgException ? ex.Message : "Antigravity 操作未完成，请检查账号和本地存储。", true);
            if (action != "list") {
                try { AgApply(await AgManager.ExecuteAsync("list")); }
                catch { /* Keep the previous snapshot if the store cannot be read. */ }
            } else agLoaded = false;
            if (action == "switch" && ids is [var id] && ex is AgException { RequiresVerification: false })
                retry = agAccounts.FirstOrDefault(a => a.Id == id && a.NeedsAuth && !a.RequiresVerification && a.DeletedAt == 0);
        } finally {
            if (progressSource != null) progressSource.ProgressChanged -= Report;
            agActive.Remove(completed); completed.TrySetResult();
            if (refresh) {
                foreach (var id in jobs) { agRequests[id].Dispose(); agRequests.Remove(id); }
            } else { agOperation = null; agCancellation = null; agProgress = null; agProgressText = null; }
            AgRender();
            if (!refresh && agStatusWarning && page == "antigravity") scroll.ScrollToTop();
            if (page != "antigravity" && !closingForExit) Render();
        }
        if (agAfterLogin.Count > 0 && agOperation == null && !closingForExit && !agLifetime.IsCancellationRequested) {
            var pending = agAfterLogin.Where(id => !agRequests.ContainsKey(id)).ToArray();
            agAfterLogin.ExceptWith(pending);
            if (pending.Length > 0) _ = AgRun("refresh", pending);
        }
        if (!closingForExit && export != null) AgExport(export);
        if (retry != null && !closingForExit && page == "antigravity" && !agLifetime.IsCancellationRequested &&
            AgConfirm("登录已失效", $"请在 Google 授权页选择 {AgEmail(retry)}。授权成功后将按原方式继续切换。", "重新授权并继续", "\uE8AB"))
            await AgRun("authorizeSwitch", [retry.Id], text);
    }

    private void AgApply(AgResult result)
    {
        agAccounts = result.Accounts; agCliAvailable = result.CliAvailable; agLoaded = true;
        agSelected.RemoveWhere(id => !agAccounts.Any(a => a.Id == id && (a.DeletedAt != 0) == agTrash));
    }

    private void AgResetFilters()
    {
        agGroup = agTag = agPlan = null; agQuery = ""; agPage = 0; agSelected.Clear();
    }

    private Button AgButton(string label, string glyph, Action click, bool iconOnly = false, bool primary = false)
    {
        var button = Button(iconOnly ? "" : label, click, glyph.Length == 0 ? null : glyph);
        button.IsEnabled = agOperation == null;
        button.Margin = new Thickness(0, 0, 7, 6);
        button.Padding = new Thickness(iconOnly ? 8 : 11, 6, iconOnly ? 8 : 11, 6);
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
        if (primary) Primary(button);
        return button;
    }

    private ComboBox AgPicker(string name, string[] labels, int index, Action<int> change, int width)
    {
        var box = new ComboBox { ItemsSource = labels, SelectedIndex = Math.Max(0, index), Width = width,
            Margin = new Thickness(0, 0, 7, 6), ToolTip = name };
        AutomationProperties.SetName(box, name);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) change(box.SelectedIndex); };
        return box;
    }

    private FrameworkElement AgOverview()
    {
        var body = new StackPanel { Margin = new Thickness(22, TopRail ? 14 : 25, 22, 24) };
        var accounts = agAccounts.Where(a => (a.DeletedAt != 0) == agTrash).ToArray();
        var title = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        title.Children.Add(Text("Antigravity", 25, bold: true));
        var sub = Text($"   /   {(agTrash ? "回收站" : "账号总览")}  {accounts.Length}", 16, true);
        title.Children.Add(sub);
        body.Children.Add(title);
        if (agOperation != null || (!agShowingAdd && agStatus != null)) {
            var note = Text(agProgress ?? (agOperation switch {
                "authorize" or "authorizeSwitch" => "正在准备 Google 授权…",
                "installCli" => "正在下载并校验官方 Antigravity CLI…",
                "switch" => "正在核对账号并切换 Antigravity 桌面版…",
                "list" => "正在读取账号…", "local" => "正在获取本地账号…", "import" => "正在验证并导入账号…",
                null => agStatus ?? "", _ => "正在处理…"
            }), 14);
            if (agOperation != null) agProgressText = note;
            note.TextWrapping = TextWrapping.Wrap;
            if (agOperation == null && agStatusWarning) note.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
            var command = AgButton(agOperation == null ? "关闭提示" : "取消操作", "\uE711", () => {
                if (agOperation != null) { agProgress = "正在取消…"; agCancellation?.Cancel(); AgRender(); }
                else { AgStatus(null); AgRender(); }
            }, agOperation == null);
            command.IsEnabled = agCancellation?.IsCancellationRequested != true;
            var status = Box(agOperation is "authorize" or "authorizeSwitch" or "import" or "local" or "installCli" or null ? Pair(note, command) : note, "SectionHeader");
            status.Padding = new Thickness(12, 8, 8, 6); status.Margin = new Thickness(0, 0, 0, 12);
            body.Children.Add(status);
        }
        var showQuotaTools = !agShowingAdd && agOperation is not ("authorize" or "import" or "local");
        if (showQuotaTools && !agTrash && agLoaded && !agCliAvailable && !agCliDismissed) {
            var description = new StackPanel { Margin = new Thickness(0, 0, 12, 6) };
            var label = Text("推荐安装 Antigravity CLI (agy) 查询官方额度", 14, bold: true);
            label.TextWrapping = TextWrapping.Wrap; description.Children.Add(label);
            var hint = Text("可以跳过安装，额度仍可正常刷新。", 13, true);
            hint.Margin = new Thickness(0, 4, 0, 0); hint.TextWrapping = TextWrapping.Wrap;
            description.Children.Add(hint);
            var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
            actions.Children.Add(AgButton("一键安装", "\uE896", () => AgInstallCli()));
            actions.Children.Add(AgButton("配置路径", "\uE713", AgConfigure));
            actions.Children.Add(AgButton("关闭安装提示", "\uE711", () => { agCliDismissed = true; AgRender(); }, true));
            var cli = Pair(description, actions);
            cli.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cli.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            cli.SizeChanged += (_, _) => {
                var stack = cli.ActualWidth < 620;
                Grid.SetColumnSpan(description, stack ? 2 : 1);
                Grid.SetColumn(actions, stack ? 0 : 1);
                Grid.SetColumnSpan(actions, stack ? 2 : 1);
                Grid.SetRow(actions, stack ? 1 : 0);
            };
            var callout = Box(cli); callout.Padding = new Thickness(14, 11, 8, 5); callout.Margin = new Thickness(0, 0, 0, 14);
            body.Children.Add(callout);
        }
        var tool = new WrapPanel();
        var find = new TextBox { Text = agQuery, Width = 164, FontSize = 14, Height = 36, VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(7, 0, 5, 0), BorderThickness = new Thickness(0), Background = Brushes.Transparent };
        AutomationProperties.SetName(find, "搜索账号");
        agSearch = find;
        var search = new Grid();
        var placeholder = Text("搜索账号或备注…", 14, true);
        placeholder.Margin = new Thickness(9, 0, 0, 0); placeholder.IsHitTestVisible = false;
        placeholder.Visibility = agQuery.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        search.Children.Add(placeholder); search.Children.Add(find);
        find.TextChanged += (_, _) => {
            agQuery = find.Text; placeholder.Visibility = agQuery.Length == 0 ? Visibility.Visible : Visibility.Hidden;
            AgFilterChanged();
        };
        var searchBox = Box(search, "InputSurface", 7);
        searchBox.Margin = new Thickness(0, 0, 7, 6);
        tool.Children.Add(searchBox);
        foreach (var (index, caption, symbol) in new[] { (0, "卡片", "\uE80A"), (1, "列表", "\uE8FD"), (2, "紧凑", "\uE700") }) {
            var mode = AgButton(caption, symbol, () => { agMode = index; AgRender(); }, true);
            if (agMode == index) { mode.SetResourceReference(Control.BackgroundProperty, "Selected"); mode.SetResourceReference(Control.BorderBrushProperty, "AccentBorder"); }
            tool.Children.Add(mode);
        }
        ComboBox Filter(string label, IEnumerable<string> items, ref string? current, Action<string?> assign) {
            var values = items.Where(v => v.Length > 0).Distinct().Order().ToArray();
            if (!values.Contains(current)) current = null;
            return AgPicker(label, [label, ..values], Array.IndexOf(values, current) + 1, i => {
                assign(i == 0 ? null : values[i - 1]); AgFilterChanged();
            }, current == null ? 106 : 134);
        }
        tool.Children.Add(Filter("全部套餐", accounts.Select(a => a.Plan), ref agPlan, value => agPlan = value));
        tool.Children.Add(Filter("全部标签", accounts.SelectMany(a => a.Tags), ref agTag, value => agTag = value));
        if (agGroup != null && !accounts.Any(a => a.Group == agGroup)) agGroup = null;
        tool.Children.Add(AgPicker("排序方式", ["综合额度", "邮箱", "刷新时间", "切换时间", "Gemini", "Claude"], agSort, index => {
            agSort = index; agPage = 0; UpdateAgCards();
        }, 120));
        tool.Children.Add(AgButton(agReverse ? "升序" : "降序", agReverse ? "\uE74A" : "\uE74B", () => { agReverse = !agReverse; AgRender(); }, true));
        if (!agTrash) {
            tool.Children.Add(AgButton("添加账号", "\uE710", AgAdd, primary: true));
            var refresh = AgButton("刷新额度", "\uE72C", () => _ = AgRun("refresh", AgScope()), true);
            if (agRequests.Count > 0) AgSpin(refresh, agRequests.Values.First());
            tool.Children.Add(refresh);
            tool.Children.Add(AgButton("导出账号", "\uE898", () => AgConfirmExport(AgScope()), true));
            if (showQuotaTools && (agCliAvailable || agCliDismissed))
                tool.Children.Add(AgButton("配置 CLI 路径", "\uE713", AgConfigure, true));
        }
        tool.Children.Add(AgButton(agPrivate ? "显示邮箱" : "隐藏邮箱", agPrivate ? "\uED1A" : "\uE7B3", () => { agPrivate = !agPrivate; AgRender(); }, true));
        var tools = Box(tool); tools.Padding = new Thickness(13, 13, 6, 7);
        body.Children.Add(tools);
        agCards = new StackPanel();
        body.Children.Add(agCards); UpdateAgCards();
        return body;
    }

    private static void AgSpin(Button button, RefreshRotation rotation)
    {
        var icon = (TextBlock)((StackPanel)button.Content).Children[0];
        icon.RenderTransformOrigin = new Point(.5, .5); icon.RenderTransform = rotation.Transform;
    }

    private void AgFilterChanged() { agPage = 0; agSelected.Clear(); UpdateAgCards(); }
    private Guid[] AgScope() => AgRows().Where(a => agSelected.Count == 0 || agSelected.Contains(a.Id)).Select(a => a.Id).ToArray();

    private AgAccount[] AgRows()
    {
        var query = agQuery.Trim();
        var rows = agAccounts.Where(a => (a.DeletedAt > 0) == agTrash && (agPlan == null || a.Plan == agPlan)
            && (agGroup == null || agGroup == a.Group) && (agTag == null || a.Tags.Contains(agTag))
            && (query.Length == 0 || new[] { a.Email, a.Name, a.Note, a.Group }.Concat(a.Tags)
                .Any(v => v.Contains(query, StringComparison.OrdinalIgnoreCase))));
        double Score(AgAccount a) => agSort switch {
            2 => a.UpdatedAt, 3 => a.LastUsed,
            _ => a.Quotas.Where(q => agSort < 4 || q.Model.StartsWith(agSort == 4 ? "Gemini" : "Claude",
                StringComparison.OrdinalIgnoreCase)).Select(q => q.Percent).DefaultIfEmpty(-1).Average()
        };
        var ordered = agSort == 1 ? rows.OrderByDescending(a => a.Email, StringComparer.OrdinalIgnoreCase)
            : rows.OrderByDescending(Score).ThenBy(a => a.Email);
        return (agReverse ? ordered.Reverse() : ordered).OrderByDescending(a => a.Current).ToArray();
    }

    private void UpdateAgCards()
    {
        if (page != "antigravity" || agCards == null) return;
        agCards.Children.Clear();
        var rows = AgRows();
        agSelected.IntersectWith(rows.Select(a => a.Id));
        var batch = new WrapPanel { Margin = new Thickness(1, 14, 0, 6) };
        var check = AgCheck($"全选  {rows.Length}", rows.Length > 0 && agSelected.Count == rows.Length, selected => {
            agSelected.Clear(); if (selected) agSelected.UnionWith(rows.Select(a => a.Id)); UpdateAgCards();
        });
        check.Margin = new Thickness(2, 7, 14, 11);
        batch.Children.Add(check);
        if (agSelected.Count > 0) {
            var ids = agSelected.ToArray();
            var info = Text($"已选 {ids.Length} 项", 14, true); info.Margin = new Thickness(0, 0, 14, 6);
            batch.Children.Add(info);
            if (!agTrash) {
                batch.Children.Add(AgButton("分组", "\uE8B7", () => AgEdit(ids, "group")));
                batch.Children.Add(AgButton("标签", "\uE8EC", () => AgEdit(ids, "tags")));
            } else batch.Children.Add(AgButton("还原", "\uE7A7", () => _ = AgRun("restore", ids)));
            batch.Children.Add(AgButton(agTrash ? "彻底删除" : "移入回收站", "\uE74D", () => AgRemove(ids)));
        }
        if (!agTrash && agSelected.Count == 0) {
            var accounts = agAccounts.Where(a => a.DeletedAt == 0).ToArray();
            Button Group(string? group, string name, int count) {
                var button = AgButton($"{name}  {count}", "", () => { agGroup = group; AgFilterChanged(); });
                button.MaxWidth = 180;
                if (group == agGroup) {
                    button.SetResourceReference(Control.BackgroundProperty, "Selected");
                    button.SetResourceReference(Control.ForegroundProperty, "AccentInk");
                    button.SetResourceReference(Control.BorderBrushProperty, "AccentBorder");
                }
                return button;
            }
            batch.Children.Add(Group(null, "全部", accounts.Length));
            foreach (var g in accounts.GroupBy(a => a.Group).OrderBy(g => g.Key))
                if (g.Key != "" || g.Count() < accounts.Length)
                    batch.Children.Add(Group(g.Key, g.Key.Length == 0 ? "未分组" : g.Key, g.Count()));
            if (accounts.Length > 0) batch.Children.Add(AgButton("新建分组", "\uE710", () => AgNewGroup(accounts), true));
        }
        var trash = AgButton(agTrash ? "返回总览" : $"回收站 {agAccounts.Count(a => a.DeletedAt != 0)}",
            agTrash ? "\uE72B" : "\uE74D", () => { agTrash = !agTrash; AgResetFilters(); AgRender(); });
        trash.Margin = new Thickness(6, 14, 0, 12); trash.VerticalAlignment = VerticalAlignment.Top;
        agCards.Children.Add(Pair(batch, trash));
        if (rows.Length == 0) {
            var empty = Text(agLoaded ? (agTrash ? "回收站为空" : agAccounts.All(a => a.DeletedAt > 0)
                ? "添加 Antigravity 账号，查看模型额度并切换登录。" : "没有匹配的账号，请调整筛选条件。") : "暂时没有账号数据", 15, true);
            empty.TextWrapping = TextWrapping.Wrap; empty.HorizontalAlignment = HorizontalAlignment.Center;
            empty.Margin = new Thickness(18, 44, 18, 44); agCards.Children.Add(Box(empty));
            return;
        }
        var pages = (rows.Length - 1) / agPageSize + 1;
        agPage = Math.Clamp(agPage, 0, pages - 1);
        Panel grid = agMode == 0 ? new AgCardGrid() : new StackPanel();
        grid.Margin = new Thickness(-8, -8, -8, 0);
        foreach (var a in rows.Skip(agPage * agPageSize).Take(agPageSize)) grid.Children.Add(AgCard(a));
        agCards.Children.Add(grid);
        var paging = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        int[] sizes = [10, 20, 50, 100];
        paging.Children.Add(AgPicker("每页数量", sizes.Select(n => $"{n} 条/页").ToArray(), Array.IndexOf(sizes, agPageSize),
            i => { agPageSize = sizes[i]; agPage = 0; UpdateAgCards(); scroll.ScrollToTop(); }, 117));
        var prev = AgButton("上一页", "\uE76B", () => { agPage--; UpdateAgCards(); scroll.ScrollToTop(); }, true);
        prev.IsEnabled &= agPage > 0; paging.Children.Add(prev);
        var indicator = Text($"{agPage + 1}  /  {pages}", 14, true); indicator.Margin = new Thickness(6, 0, 14, 6); paging.Children.Add(indicator);
        var next = AgButton("下一页", "\uE76C", () => { agPage++; UpdateAgCards(); scroll.ScrollToTop(); }, true);
        next.IsEnabled &= agPage + 1 < pages; paging.Children.Add(next); agCards.Children.Add(paging);
    }
}

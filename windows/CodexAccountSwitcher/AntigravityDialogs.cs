using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CodexAccountSwitcher.Core;
using Microsoft.Win32;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private void AgOpen(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { AgStatus("无法打开浏览器，请复制链接后重试。", true); AgRender(); }
    }

    private void AgCopy(string text)
    {
        try { Clipboard.SetText(text); AgStatus("已复制到剪贴板。"); }
        catch { AgStatus("无法访问剪贴板，请稍后再试。", true); }
        AgRender();
    }

    private Window AgDialog(string title, out StackPanel panel, string platform = "Antigravity")
    {
        panel = new StackPanel { Margin = new Thickness(24, 22, 24, 20) };
        var heading = Text(title, 22, bold: true); heading.Margin = new Thickness(0, 0, 0, 18);
        panel.Children.Add(heading);
        var window = new Window {
            Title = title + " · " + platform, Icon = BitmapFrame.Create(App.IconUri),
            Width = Math.Min(560, SystemParameters.WorkArea.Width - 24), SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Min(760, SystemParameters.WorkArea.Height - 32), Owner = this, ShowInTaskbar = false,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel }
        };
        window.SetResourceReference(BackgroundProperty, "Surface");
        window.PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) window.Close(); };
        return window;
    }

    private TextBlock AgHint(StackPanel panel, string message, bool warning = false)
    {
        var line = Text(message, 14, true);
        line.TextWrapping = TextWrapping.Wrap; line.Margin = new Thickness(0, 0, 0, 14);
        if (warning) line.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        panel.Children.Add(line); return line;
    }

    private static TextBox AgInput(string label, string value, int height, int limit)
    {
        var entry = new TextBox { Text = value, Height = height, MaxLength = limit,
            AcceptsReturn = height > 48, IsUndoEnabled = false, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10), FontSize = 14, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
        AutomationProperties.SetName(entry, label); return entry;
    }

    private void AgInstallCli(Window? dialog = null)
    {
        if (!AgConfirm("安装 Antigravity CLI", "将从 Google 下载官方 agy，并按官方清单校验 SHA-512。仅安装到本工具的私有目录，不修改系统 PATH。继续安装吗？",
            "继续安装", "\uE896", owner: dialog)) return;
        dialog?.Close();
        _ = AgRun("installCli");
    }

    private bool AgConfirm(string title, string message, string action, string glyph, bool destructive = false, Window? owner = null) =>
        new AgConfirmationWindow(owner ?? this, title, message, action, glyph, destructive).ShowDialog() == true;

    private void AgConfigure()
    {
        var window = AgDialog("Antigravity CLI", out var panel);
        AgHint(panel, "可选用 Antigravity CLI 查询官方额度。请选择 Google 官方发布的 agy.exe（1.5.22 或更高版本）。");
        var buttons = new WrapPanel();
        buttons.Children.Add(AgButton("一键安装", "\uE896", () => AgInstallCli(window)));
        buttons.Children.Add(AgButton("安装指引", "\uE8A7", () => AgOpen(CliDocs)));
        buttons.Children.Add(AgButton("自动检测", "\uE72C", () => { window.Close(); _ = AgRun("cli", text: ""); }));
        buttons.Children.Add(AgButton("选择 agy.exe", "\uE8B7", () => {
            var file = new OpenFileDialog { Title = "选择官方 Antigravity CLI", Filter = "Antigravity CLI|agy.exe", CheckFileExists = true };
            if (file.ShowDialog(window) == true) { window.Close(); _ = AgRun("cli", text: file.FileName); }
        }, primary: true));
        panel.Children.Add(buttons); window.ShowDialog();
    }

    private void AgAdd()
    {
        var window = AgDialog("添加 Antigravity 账号", out var panel);
        AgHint(panel, "用 Google 账号授权。已有账号会更新登录信息，不会自动切换。");
        var signIn = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var authorize = AgButton("浏览器授权", "\uE774", () => { window.Close(); _ = AgRun("authorize"); }, primary: true);
        authorize.IsDefault = true;
        signIn.Children.Add(authorize);
        signIn.Children.Add(AgButton("获取本地账号", "\uE7F8", () => { window.Close(); _ = AgRun("local"); }));
        panel.Children.Add(signIn);
        panel.Children.Add(Rule());
        var caption = Text("从文件或文本导入", 16, bold: true); caption.Margin = new Thickness(0, 16, 0, 8); panel.Children.Add(caption);
        AgHint(panel, "支持 Cockpit 导出的 JSON、每行一个刷新令牌，或仅填邮箱创建待授权账号。请勿分享登录凭据。");
        var entry = AgInput("Antigravity 账号数据", "", 142, 4194304);
        panel.Children.Add(entry);
        var error = AgHint(panel, "", true); error.Visibility = Visibility.Collapsed;
        var tools = new WrapPanel();
        tools.Children.Add(AgButton("选择文件", "\uE8E5", () => {
            var file = new OpenFileDialog { Filter = "账号数据|*.json;*.txt", CheckFileExists = true };
            if (file.ShowDialog(window) != true) return;
            try {
                if (new FileInfo(file.FileName).Length > 4194304) throw new IOException();
                entry.Text = File.ReadAllText(file.FileName);
                error.Visibility = Visibility.Collapsed;
            } catch { error.Text = "无法读取文件，请选择小于 4 MB 的账号文件。"; error.Visibility = Visibility.Visible; }
        }));
        tools.Children.Add(AgButton("取消", "", window.Close));
        var import = AgButton("导入账号", "\uE896", () => {
            var raw = entry.Text; window.Close(); _ = AgRun("import", text: raw);
        }, primary: true);
        import.IsEnabled = false;
        entry.TextChanged += (_, _) => {
            import.IsEnabled = !string.IsNullOrWhiteSpace(entry.Text);
            authorize.IsDefault = !import.IsEnabled;
            import.IsDefault = import.IsEnabled;
        };
        tools.Children.Add(import); panel.Children.Add(tools);
        window.Closed += (_, _) => entry.Clear();
        agShowingAdd = true;
        try { AgRender(); window.ShowDialog(); }
        finally { agShowingAdd = false; AgRender(); }
    }

    private void AgNewGroup(AgAccount[] accounts)
    {
        var window = AgDialog("新建分组", out var panel);
        AgHint(panel, "输入分组名称，选择要移入这个分组的账号。");
        var name = AgInput("分组名称", "", 44, 64);
        panel.Children.Add(name);
        var selected = new System.Collections.Generic.HashSet<Guid>();
        var save = AgButton("保存分组", "\uE74E", () => {
            window.Close();
            AgResetFilters();
            _ = AgRun("edit", selected.ToArray(), JsonSerializer.Serialize(new { group = name.Text }));
        }, primary: true);
        void Validate() => save.IsEnabled = selected.Count != 0 && !string.IsNullOrWhiteSpace(name.Text);
        name.TextChanged += (_, _) => Validate();
        foreach (var a in accounts) {
            var check = AgCheck(AgEmail(a), false, value => {
                if (value) selected.Add(a.Id); else selected.Remove(a.Id);
                Validate();
            });
            check.Margin = new Thickness(0, 0, 0, 10); panel.Children.Add(check);
        }
        Validate(); panel.Children.Add(save); window.ShowDialog();
    }

    private void AgEdit(Guid[] ids, string key)
    {
        var a = ids.Length == 1 ? agAccounts.FirstOrDefault(item => item.Id == ids[0]) : null;
        var caption = key == "group" ? "账号分组" : "编辑标签";
        var window = AgDialog(caption, out var panel);
        AgHint(panel, (a == null ? $"批量修改 {ids.Length} 个账号，保存将替换原内容。" : AgEmail(a)) + "\n" +
            (key == "tags" ? "用逗号分隔标签，留空可清除。" : "输入已有或新的分组名称，留空可移出分组。"));
        string value = a == null ? "" : key == "group" ? a.Group : string.Join(", ", a.Tags);
        var input = AgInput(caption, value, 44, key == "group" ? 64 : 3200);
        panel.Children.Add(input);
        var values = agAccounts.Where(x => x.DeletedAt == 0).SelectMany(x => key == "group" ? new[] { x.Group } : x.Tags)
            .Where(x => x.Length > 0).Distinct().Order().ToArray();
        if (values.Length > 0) panel.Children.Add(AgPicker(key == "tags" ? "已有标签" : "已有分组",
            [key == "tags" ? "添加已有标签" : "选择已有分组", ..values], 0, i => {
                if (i > 0) input.Text = key == "group" || input.Text.Length == 0 ? values[i - 1] : input.Text + ", " + values[i - 1];
            }, 260));
        var controls = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        controls.Children.Add(AgButton("取消", "", window.Close));
        controls.Children.Add(AgButton("保存", "\uE74E", () => {
            var edit = key == "tags"
                ? JsonSerializer.Serialize(new { tags = input.Text.Split([',', '，'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) })
                : JsonSerializer.Serialize(new { group = input.Text });
            window.Close(); _ = AgRun("edit", ids, edit);
        }, primary: true));
        panel.Children.Add(controls); window.Loaded += (_, _) => input.Focus(); window.ShowDialog();
    }

    private void AgDetails(AgAccount a)
    {
        var window = AgDialog("账号详情", out var panel);
        AgHint(panel, $"{AgEmail(a)}   {a.Plan}\n上次刷新  {AgDate(a.UpdatedAt)}     上次切换  {AgDate(a.LastUsed)}");
        if (!agPrivate) AgHint(panel, $"分组  {a.Group}\n标签  {string.Join("、", a.Tags)}");
        if (a.Error != "") AgHint(panel, a.Error, true);
        var windows = AgQuotaPresentation.Windows(a);
        if (windows.Length > 0 && a.QuotaSummaryStale) AgHint(panel, "刷新失败，以下为上次成功数据");
        foreach (var model in windows.GroupBy(q => q.Model)) {
            panel.Children.Add(Rule()); panel.Children.Add(AgModel(model));
            foreach (var q in model.Where(q => q.ResetAt > 0)) AgHint(panel, $"{q.Window}  预计恢复  {AgDate(q.ResetAt)}");
        }
        if (windows.Length == 0) AgHint(panel, "暂无配额数据");
        var models = AgQuotaPresentation.Models(a);
        if (models.Length > 0) panel.Children.Add(AgModelDetails(models));
        panel.Children.Add(AgButton("账号备注", "\uE70F", () => { window.Close(); AgNoteDialog(a); }));
        window.ShowDialog();
    }

    private void AgSwitch(AgAccount a)
    {
        if (a.RequiresVerification) return;
        var action = a.Current ? "重启 Antigravity" : "切换账号";
        var login = a.NeedsAuth ? "将打开 Google 授权，选择同一邮箱后自动继续。\n\n" : "";
        var message = a.Current ? "将退出并重新打开 Antigravity，请先保存工作。" :
            "保留窗口只重载后台服务。若桌面版未运行，将自动启动。选择重启切换前请先保存工作。";
        var dialog = new AgConfirmationWindow(this, a.NeedsAuth ? "重新授权并继续" : action,
            $"{AgEmail(a)}\n\n{login}{message}", a.Current ? "确认重启" : "保留窗口切换",
            a.Current ? "\uE777" : "\uE8AB", restartAction: a.Current ? null : "重启切换");
        if (dialog.ShowDialog() == true)
            _ = AgRun(a.NeedsAuth ? "authorizeSwitch" : "switch", [a.Id], a.Current || dialog.RestartSelected ? null : "keep");
    }

    private void AgRemove(Guid[] ids)
    {
        var message = agTrash ? $"彻底删除这 {ids.Length} 个账号的本地登录信息和备注？删除后无法还原。"
            : $"将这 {ids.Length} 个账号移入回收站？可随时还原，当前桌面登录不受影响。";
        var action = agTrash ? "彻底删除" : "移入回收站";
        if (AgConfirm(action, message, action, "\uE74D", destructive: agTrash)) _ = AgRun(agTrash ? "purge" : "delete", ids);
    }

    private void AgConfirmExport(Guid[] ids)
    {
        if (ids.Length == 0) { AgStatus("没有可导出的账号。", true); AgRender(); return; }
        if (AgConfirm("导出 Antigravity 账号", $"导出 {ids.Length} 个账号的 JSON？文件包含可用于登录的刷新令牌，请妥善保管。",
            "导出 JSON", "\uE898")) _ = AgRun("export", ids);
    }

    private void AgExport(string json)
    {
        var window = AgDialog("导出账号", out var panel);
        AgHint(panel, "兼容 Cockpit 的 JSON，包含敏感登录信息。仅保存到可信位置，请勿分享。", true);
        var buttons = new WrapPanel();
        buttons.Children.Add(AgButton("复制", "\uE8C8", () => { window.Close(); AgCopy(json); }));
        buttons.Children.Add(AgButton("下载 JSON", "\uE896", () => {
            var file = new SaveFileDialog { Filter = "JSON|*.json", FileName = $"antigravity-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                AddExtension = true, DefaultExt = ".json", OverwritePrompt = true };
            if (file.ShowDialog(window) != true) return;
            try {
                SecureFiles.AtomicWrite(file.FileName, Encoding.UTF8.GetBytes(json));
                window.Close(); AgStatus("已保存账号文件。"); AgRender();
            } catch { MessageBox.Show(window, "无法写入文件，请选择有写入权限的本地目录。"); }
        }, primary: true));
        panel.Children.Add(buttons); window.ShowDialog();
    }
}

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;

internal static partial class Program
{
    private sealed class AgFake : IAgNetwork, IAgDesktop
    {
        public bool Verified;
        public volatile string? AuthorizedEmail;
        public int Authorizations;
        public volatile TaskCompletionSource? Hold;
        public async Task<AgCredential> AuthorizeAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Authorizations);
            if (Hold is { } pending) await pending.Task.WaitAsync(ct);
            if (AuthorizedEmail is { } email)
                return new AgCredential(email, "test-access", "1/test-refresh", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }
        public Task<AgCredential> ReadLocalAsync(CancellationToken ct) =>
            Task.FromResult(new AgCredential("local@example.test", "test-access", "1/test-local"));
        public Task SwitchAsync(AgCredential credential, CancellationToken ct) => Task.CompletedTask;
        public async Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct)
        {
            if (Hold is { } pending) await pending.Task.WaitAsync(ct);
            return credential;
        }
        public Task<AgRefresh> RefreshAsync(AgCredential credential, CancellationToken ct)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!Verified && credential.Email.StartsWith("verify"))
                throw new AgException("请先完成网页验证。", requiresVerification: true, verificationUrl: "https://accounts.google.com/check", plan: "FREE");
            return Task.FromResult(new AgRefresh(credential, "ULTRA 20X", [
                new("Gemini", 100, now + 17890), new("Gemini", 2, now + 19230, "Weekly"),
                new("Claude", 100), new("Claude", 91, now + 30000, "Weekly")
            ]));
        }
    }

    private static void AntigravityUi(string output)
    {
        var app = new App(false); app.InitializeComponent();
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        Directory.CreateDirectory(output);
        var root = Path.Combine(Path.GetTempPath(), "star-ag-ui-" + Guid.NewGuid().ToString("N"));
        var key = @"Software\StarCodexSwitcher.UiChecks\Ag-" + Guid.NewGuid().ToString("N");
        var native = new NativeSettings(key) { ThemePreference = "dark", AccentPreference = "blue" };
        var fake = new AgFake();
        var manager = new AntigravityManager(root, fake, fake);
        var codex = new FixtureClient();
        var window = new MainWindow(codex, native, antigravity: manager) { Width = 1150, Height = 850 };
        void Pump(Func<bool>? until = null) {
            var timer = Stopwatch.StartNew();
            do {
                var frame = new DispatcherFrame();
                window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame); window.UpdateLayout();
                if (until == null || until()) return;
                Thread.Sleep(10);
            } while (timer.ElapsedMilliseconds < 5000);
            throw new Exception("等待界面状态超时。");
        }
        Button Get(string name) => All<Button>(window).First(b => Name(b) == name);
        void Press(string name) {
            var b = Get(name); Assert(b.IsEnabled, "未启用 " + name);
            b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
        }
        bool Has(string label) => All<TextBlock>(window).Any(t => t.Text == label);
        static void NoSetup(DependencyObject surface)
        {
            var labels = All<TextBlock>(surface).Select(t => t.Text).Concat(All<Button>(surface).Select(Name));
            foreach (var caption in labels)
                Assert(!new[] { "安装", "下载", "配置路径", "客户端配置", "登录组件", "agy", "CLI" }
                    .Any(word => caption.Contains(word, StringComparison.OrdinalIgnoreCase)), "授权及导入期间不应出现组件安装或配置提示");
        }
        void DuringLogin(Action start)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Hold = gate;
            try {
                start(); Pump(() => window.IsBusy && All<Button>(window).Any(b => Name(b) == "取消操作"));
                NoSetup(window);
            } finally { fake.Hold = null; gate.TrySetResult(); }
            Pump(() => !window.IsBusy);
        }
        void InspectDialog(string trigger, Action<Window> inspect)
        {
            Exception? error = null;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                var dialog = window.OwnedWindows.Cast<Window>().Single();
                try { inspect(dialog); }
                catch (Exception ex) { error = ex; }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }));
            Press(trigger);
            if (error != null) throw error;
        }
        void AddDialog(Action<Window> inspect) => InspectDialog("添加账号", dialog => {
            var choices = All<Button>(dialog).ToArray();
            var auth = choices.Single(b => Name(b) == "浏览器授权");
            Assert(auth.IsEnabled && auth.IsDefault, "浏览器授权为默认主操作");
            Assert(choices.Any(b => Name(b) == "获取本地账号" && b.IsEnabled), "获取本地账号");
            NoSetup(dialog); NoSetup(window);
            inspect(dialog);
        });
        void Import(string text) => AddDialog(dialog => {
            var input = All<TextBox>(dialog).Single(t => Name(t) == "Antigravity 账号数据");
            var import = All<Button>(dialog).Single(b => Name(b) == "导入账号");
            Assert(!import.IsEnabled, "空输入不应导入");
            input.Text = text;
            Assert(import.IsEnabled && import.IsDefault, "输入账号后允许直接导入");
            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        });
        var originalCli = Environment.GetEnvironmentVariable("STAR_ANTIGRAVITY_CLI");
        try {
            Environment.SetEnvironmentVariable("STAR_ANTIGRAVITY_CLI", Path.Combine(root, "missing", "agy.exe"));
            var accounts = manager.ExecuteAsync("import", text: """
                [{"email":"studio@example.test","refresh_token":"1/test-token-1","tags":["主力"],"notes":"设计项目","group":"工作"},
                 {"email":"verify@example.test","refresh_token":"1/test-token-2"}]
                """).GetAwaiter().GetResult().Accounts;
            manager.ExecuteAsync("switch", [accounts.Single(a => a.Email.StartsWith("studio")).Id]).GetAwaiter().GetResult();
            window.Show(); Pump(); Press("Antigravity");
            Pump(() => !window.IsBusy && Has("需网页验证"));
            Assert(Has("Gemini") && Has("Claude") && Has("5h") && Has("Weekly"), "模型分组和周期");
            Assert(Get("网页验证").IsEnabled && Get("复制验证链接").IsEnabled && !Get("切换账号").IsEnabled, "验证前禁切");
            Assert(Has("FREE"), "需验证不应覆盖已知套餐");
            Assert(Has("可以跳过安装，额度仍可正常刷新。") && Get("一键安装").IsEnabled && Get("配置路径").IsEnabled,
                "缺少 CLI 时总览应提示可选安装");
            Render(window, Path.Combine(output, "dark.png"));
            Press("工作  1");
            Assert(!Has("需网页验证") && Has("Gemini"), "按分组筛选");
            void NoNoteOnCard() {
                Assert(!All<TextBlock>(window).Any(t => t.Text.Contains("设计项目") || t.ToolTip?.ToString()?.Contains("设计项目") == true),
                    "备注正文不应出现在卡片或工具提示中");
                Assert(Get("账号备注").IsEnabled, "已有备注仍可打开弹窗");
            }
            NoNoteOnCard();
            const string secret = " sample-only-9275 ";
            InspectDialog("账号备注", dialog => {
                var note = All<TextBox>(dialog).Single(t => Name(t) == "账号备注");
                var password = All<PasswordBox>(dialog).Single();
                Assert(note.Text == "设计项目" && note.AcceptsReturn && password.Password.Length == 0 &&
                    All<TextBlock>(dialog).Any(t => t.Text == "studio@example.test"), "备注弹窗仅显示对应账号、手填密码与备注");
                password.Password = secret;
                note.Text = "设计项目\r\n测试环境";
                Render(dialog, Path.Combine(output, "note.png"));
                All<Button>(dialog).Single(b => Name(b) == "保存").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            Pump(() => !window.IsBusy);
            NoNoteOnCard();
            var studio = manager.ExecuteAsync("list").GetAwaiter().GetResult().Accounts.Single(a => a.Current);
            var raw = File.ReadAllText(Path.Combine(root, "antigravity", "accounts.json"));
            var json = manager.ExecuteAsync("export", [studio.Id]).GetAwaiter().GetResult().Content!;
            Assert(studio.SealedNotePassword?.StartsWith("win1:") == true && !raw.Contains(secret.Trim()) &&
                !json.Contains(secret.Trim()) && !json.Contains("win1:"), "密码只保存本机密文，不随账号导出");
            foreach (var command in new[] { "取消", "保存" }) {
                InspectDialog("账号备注", dialog => {
                    var password = All<PasswordBox>(dialog).Single();
                    Assert(password.Password == secret && password.IsVisible &&
                        All<TextBox>(dialog).Single(t => Name(t) == "账号备注").Text.Contains("测试环境"), "密码解密及多行备注回读");
                    password.Clear();
                    All<Button>(dialog).Single(b => Name(b) == command).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                });
                Pump(() => !window.IsBusy);
            }
            Assert(manager.ExecuteAsync("list").GetAwaiter().GetResult().Accounts.Single(a => a.Current).SealedNotePassword == null,
                "保存空密码可清除原密文");
            Press("列表"); NoNoteOnCard(); Press("紧凑"); NoNoteOnCard(); Press("卡片");
            Press("全部  2");
            Press("回收站 0"); Assert(Has("回收站为空"), "打开回收站");
            Press("返回总览");
            var search = All<TextBox>(window).Single(t => Name(t) == "搜索账号");
            search.Text = "主力"; Pump();
            Assert(!Has("需网页验证") && Has("Gemini"), "标签搜索");
            search.Text = ""; Pump();
            Press("隐藏邮箱"); Assert(!Has("studio@example.test"), "隐藏邮箱");
            Press("显示邮箱"); Press("列表"); Assert(Has("需网页验证") && !Has("Gemini"), "列表视图");
            Press("紧凑"); Press("卡片");
            native.ThemePreference = "light"; window.Width = 480;
            Pump(); Render(window, Path.Combine(output, "narrow.png"));
            Assert(All<Button>(window).Where(b => b.IsVisible).All(b => b.TranslatePoint(new Point(b.ActualWidth, 0), window).X <= window.ActualWidth + 1), "窄窗口按钮越界");
            var optional = All<TextBlock>(window).Single(t => t.Text == "可以跳过安装，额度仍可正常刷新。");
            Assert(Get("一键安装").TranslatePoint(new Point(), window).Y >=
                optional.TranslatePoint(new Point(0, optional.ActualHeight), window).Y, "窄窗口应将安装按钮折到提示下方");
            fake.Verified = true;
            Press("刷新额度"); Pump(() => !Has("需网页验证") && Get("切换账号").IsEnabled);
            Assert(All<TextBlock>(window).Count(t => t.Text == "Gemini") == 2, "验证后恢复额度");
            Press("Codex"); Assert(Has("账号") && !Has("Gemini") && codex.Commands.Count == 0, "平台隔离");
            native.ThemePreference = "dark"; window.Width = 1100;
            Press("Antigravity"); Pump(() => !window.IsBusy);
            AddDialog(dialog => {
                Render(dialog, Path.Combine(output, "add.png"));
                All<Button>(dialog).Single(b => Name(b) == "浏览器授权").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            });
            Pump(() => Volatile.Read(ref fake.Authorizations) == 1 && Has("正在准备 Google 授权…"));
            NoSetup(window);
            var originalCancel = Get("取消操作");
            var report = typeof(AntigravityManager).GetMethod("ReportProgress",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Task.Run(() => report.Invoke(manager, ["请在浏览器中完成 Google 授权…"])).GetAwaiter().GetResult();
            Pump(() => Has("请在浏览器中完成 Google 授权…"));
            NoSetup(window);
            Assert(ReferenceEquals(originalCancel, Get("取消操作")), "授权进度不应重建整个账号总览");
            Render(window, Path.Combine(output, "authorizing.png"));
            Press("取消操作"); Pump(() => !window.IsBusy && Has("已取消授权。"));
            report.Invoke(manager, ["已过期的进度"]);
            Pump();
            Assert(!Has("已过期的进度") && Has("studio@example.test") && Has("verify@example.test") &&
                codex.Commands.Count == 0, "取消授权保留原账号，不应收到迟到的进度提示");
            fake.AuthorizedEmail = "browser@example.test";
            DuringLogin(() => AddDialog(dialog =>
                All<Button>(dialog).Single(b => Name(b) == "浏览器授权").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            Assert(Has("browser@example.test") && Has("当前"), "无 agy 可通过浏览器添加账号");
            DuringLogin(() => AddDialog(dialog =>
                All<Button>(dialog).Single(b => Name(b) == "获取本地账号").RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            Assert(Has("local@example.test"), "无 agy 可获取本地账号");
            Import("invalid-data");
            Pump(() => !window.IsBusy);
            Assert(All<TextBlock>(window).Any(t => t.Text.Contains("账号数据格式有误")), "错误导入提示应为中文");
            DuringLogin(() => Import("""
                [{"email":"added@example.test","refresh_token":"1/fake-access"},
                 {"email":"pending@example.test","pending_oauth":true}]
                """));
            Pump(() => !window.IsBusy && Has("added@example.test") && Has("待授权"));
            var pending = manager.ExecuteAsync("list").GetAwaiter().GetResult().Accounts.Single(a => a.NeedsAuth);
            fake.AuthorizedEmail = "unrelated@example.test";
            Press("重新授权");
            Pump(() => !window.IsBusy);
            Assert(Has("待授权") && !Has("unrelated@example.test") &&
                All<TextBlock>(window).Any(t => t.Text.Contains("邮箱与目标账号不一致")), "错误邮箱不能覆盖待授权账号");
            fake.AuthorizedEmail = pending.Email;
            DuringLogin(() => Press("重新授权"));
            Assert(!Has("待授权"), "重新授权后应清除失效提示");
            Assert(manager.ExecuteAsync("list").GetAwaiter().GetResult().Accounts.Single(a => a.Id == pending.Id).Email == pending.Email &&
                Volatile.Read(ref fake.Authorizations) == 4, "未安装 CLI 也能直接重新授权原账号");
            Assert(!Directory.Exists(Path.Combine(root, "antigravity", "bin")), "添加及导入账号不应创建下载目录");
            Press("关闭安装提示");
            Assert(Get("配置 CLI 路径").IsEnabled && !Has("可以跳过安装，额度仍可正常刷新。"), "关闭安装提示后仍可配置 CLI");
            Press("Codex");
            var stub = Path.Combine(root, "agy.exe");
            File.WriteAllText(stub, "synthetic path only");
            manager.ExecuteAsync("cli", text: stub).GetAwaiter().GetResult();
            Press("Antigravity"); Pump(() => !window.IsBusy);
            AddDialog(dialog => {
                Render(dialog, Path.Combine(output, "configured.png"));
            });
            AntigravityConfirmations(app, window, native, manager, output, Pump);
            AntigravityQuotaUi(window, native, output);
            Console.WriteLine("Antigravity 账号总览、直接授权、取消、进度、导入及重新授权离线界面检查通过。");
        } finally {
            Environment.SetEnvironmentVariable("STAR_ANTIGRAVITY_CLI", originalCli);
            window.CloseForExit(); SynchronizationContext.SetSynchronizationContext(prior);
            if (Directory.Exists(root)) SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }
    }
}

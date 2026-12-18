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
        public async Task<AgCredential> AuthorizeAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }
        public Task<AgCredential> ReadLocalAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task SwitchAsync(AgCredential credential, CancellationToken ct) => Task.CompletedTask;
        public Task<AgCredential> ValidateAsync(AgCredential credential, CancellationToken ct) => Task.FromResult(credential);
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
        try {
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
            Render(window, Path.Combine(output, "dark.png"));
            Press("工作  1");
            Assert(!Has("需网页验证") && Has("Gemini"), "按分组筛选");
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
            fake.Verified = true;
            Press("刷新额度"); Pump(() => !Has("需网页验证") && Get("切换账号").IsEnabled);
            Assert(All<TextBlock>(window).Count(t => t.Text == "Gemini") == 2, "验证后恢复额度");
            Press("Codex"); Assert(Has("账号") && !Has("Gemini") && codex.Commands.Count == 0, "平台隔离");
            var stub = Path.Combine(root, "agy.exe");
            File.WriteAllText(stub, "synthetic path only");
            manager.ExecuteAsync("cli", text: stub).GetAwaiter().GetResult();
            window.Width = 1100;
            Press("Antigravity"); Pump(() => !window.IsBusy);
            Exception? error = null;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                var dialog = window.OwnedWindows.Cast<Window>().Single();
                try {
                    Render(dialog, Path.Combine(output, "add.png"));
                    Assert(All<Button>(dialog).Any(b => Name(b) == "获取本地账号"), "获取本地账号");
                    var auth = All<Button>(dialog).Single(b => Name(b) == "浏览器授权");
                    auth.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                } catch (Exception ex) { error = ex; dialog.Close(); }
            }));
            Press("添加账号"); if (error != null) throw error;
            Pump(() => Has("请在浏览器中选择 Google 账号并完成授权…"));
            Press("取消操作"); Pump(() => !window.IsBusy);
            Assert(Has("studio@example.test") && Has("verify@example.test") && codex.Commands.Count == 0, "取消授权保留原账号");
            Console.WriteLine("PASS: Antigravity overview navigation, layouts, search, privacy, verification and quota refresh");
        } finally {
            window.CloseForExit(); SynchronizationContext.SetSynchronizationContext(prior);
            if (Directory.Exists(root)) SecureFiles.DeleteOwnedDirectory(Path.GetTempPath(), root);
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, false);
        }
    }
}

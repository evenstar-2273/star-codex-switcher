using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;

internal static partial class Program
{
    private static void AntigravityConfirmations(App app, MainWindow window, NativeSettings native,
        AntigravityManager manager, string output, Action<Func<bool>?> pump)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        void Invoke(string method, params object[] args) => typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, args);
        AgAccount[] Accounts() => manager.ExecuteAsync("list").GetAwaiter().GetResult().Accounts;
        void Dialog(Action open, string action, string? screenshot = null, string dismiss = "取消")
        {
            Exception? failure = null;
            window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => {
                var dialog = app.Windows.OfType<AgConfirmationWindow>().Single();
                try {
                    dialog.UpdateLayout();
                    var buttons = All<Button>(dialog).ToArray();
                    var cancel = buttons.Single(b => Name(b) == "取消");
                    var confirm = buttons.Single(b => Name(b) == action);
                    if (action == "保留窗口切换") Assert(buttons.Any(b => Name(b) == "重启切换"), "应同时提供重启方式");
                    Assert(cancel.IsDefault && cancel.IsCancel && cancel.IsKeyboardFocused && !confirm.IsDefault,
                        "确认弹窗应聚焦取消，回车和 Esc 默认取消，操作按钮不能默认执行");
                    Assert(dialog.Owner != null && dialog.Icon != null && !dialog.ShowInTaskbar, "确认弹窗保留所属窗口和应用图标");
                    Assert(confirm.Background == app.Resources["Accent"] && confirm.Foreground == app.Resources["OnAccent"],
                        "确认按钮应跟随当前主题色");
                    Assert(buttons.All(b => b.TranslatePoint(new Point(b.ActualWidth, b.ActualHeight), dialog).X <= dialog.ActualWidth + 1),
                        "窄窗口确认按钮不越界");
                    Assert(!All<ScrollViewer>(dialog).Any(s => s.ComputedHorizontalScrollBarVisibility == Visibility.Visible),
                        "确认文案换行，不出现横向滚动条");
                    if (screenshot != null) Render(dialog, Path.Combine(output, screenshot + ".png"));
                    if (dismiss == "Esc") {
                        dialog.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(dialog), 0, Key.Escape) {
                            RoutedEvent = Keyboard.PreviewKeyDownEvent
                        });
                    } else buttons.Single(b => Name(b) == dismiss).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                } catch (Exception ex) { failure = ex; }
                finally { if (dialog.IsVisible) dialog.Close(); }
            }));
            open(); pump(() => !window.IsBusy);
            if (failure != null) throw failure;
        }

        var account = Accounts().First(a => !a.Current);
        var ids = new[] { account.Id };
        var before = Accounts();
        foreach (var dark in new[] { false, true }) {
            native.ThemePreference = dark ? "dark" : "light";
            foreach (var accent in new[] { "purple", "blue", "teal", "orange" }) {
                native.AccentPreference = accent;
                foreach (var narrow in new[] { false, true }) {
                    window.Width = narrow ? 480 : 1100; pump(null);
                    Dialog(() => Invoke("AgRemove", (object)ids), "移入回收站",
                        $"confirm-trash-{accent}-{(dark ? "dark" : "light")}-{(narrow ? "narrow" : "wide")}");
                }
            }
            native.AccentPreference = "blue";
            Dialog(() => Invoke("AgSwitch", account), "保留窗口切换", $"confirm-switch-{(dark ? "dark" : "light")}", "Esc");
            Dialog(() => Invoke("AgSwitch", before.Single(a => a.Current)), "确认重启",
                $"confirm-restart-{(dark ? "dark" : "light")}", "关闭");
            Dialog(() => Invoke("AgConfirmExport", (object)ids), "导出 JSON", $"confirm-export-{(dark ? "dark" : "light")}");
            Dialog(() => Invoke("AgInstallCli", new object[] { null! }), "继续安装", $"confirm-install-{(dark ? "dark" : "light")}");
        }
        var after = Accounts();
        Assert(before.Length == after.Length && before.All(a => after.Any(b => a.Id == b.Id && a.Current == b.Current &&
            a.DeletedAt == b.DeletedAt && a.LastUsed == b.LastUsed)), "取消、Esc 和关闭均不能切号或删除账号");
        Assert(!app.Windows.Cast<Window>().Any(w => w.Title.StartsWith("导出账号")), "取消导出不应打开凭据内容页");

        Dialog(() => Invoke("AgRemove", (object)ids), "移入回收站", dismiss: "移入回收站");
        Assert(Accounts().Single(a => a.Id == account.Id).DeletedAt > 0, "明确确认后才移入回收站");
        typeof(MainWindow).GetField("agTrash", flags)!.SetValue(window, true);
        try {
            foreach (var dark in new[] { false, true }) {
                native.ThemePreference = dark ? "dark" : "light";
                Dialog(() => Invoke("AgRemove", (object)ids), "彻底删除", $"confirm-purge-{(dark ? "dark" : "light")}");
                Assert(Accounts().Any(a => a.Id == account.Id), "取消彻底删除保留回收站账号");
            }
            Dialog(() => Invoke("AgRemove", (object)ids), "彻底删除", dismiss: "彻底删除");
            Assert(Accounts().All(a => a.Id != account.Id), "明确确认彻底删除仅移除选中合成账号");
        } finally { typeof(MainWindow).GetField("agTrash", flags)!.SetValue(window, false); }
        Console.WriteLine("PASS: Antigravity themed confirmations, four accents, light/dark, narrow layout, cancel/Esc/close and explicit trash/purge; synthetic accounts only.");
    }
}

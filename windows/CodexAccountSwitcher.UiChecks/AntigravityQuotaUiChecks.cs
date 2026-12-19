using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using CodexAccountSwitcher;
using CodexAccountSwitcher.Core;

internal static partial class Program
{
    private static void AntigravityQuotaUi(MainWindow owner, NativeSettings native, string output)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var mode = typeof(MainWindow).GetField("agMode", flags)!;
        var originalMode = mode.GetValue(owner);
        var reset = DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds();
        var repeatedModels = Enumerable.Range(0, 22).Select(i => new AgQuota(
            i < 12 ? "Gemini 4 Hydrogen (High)" : "Claude Sonnet 4.6", 100, reset, "", $"model-variant-{i}")).ToArray();
        var free = new AgAccount(Guid.NewGuid(), "free@example.test", "", "FREE", [],
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), false, "", [], "", 0, "", false, 0,
            ModelQuotas: repeatedModels, QuotaSummaryStale: true);
        var paid = free with { Email = "paid@example.test", Plan = "ULTRA 20X", QuotaSummaryStale = false,
            Quotas = [new("Gemini", 84, reset, "5h"), new("Gemini", 46, reset, "Weekly"),
                new("Claude", 73, reset, "5h"), new("Claude", 25, reset, "Weekly") ] };
        Assert(AgQuotaPresentation.Models(free).Length == 2, "相同显示名及相同读数的模型别名只显示一次");
        Assert(AgQuotaPresentation.Models(free with { ModelQuotas = [.. repeatedModels, repeatedModels[0] with { Percent = 37 }] }).Length == 3,
            "同名但不同读数不可丢弃");
        var legacy = free with { Quotas = repeatedModels, ModelQuotas = null };
        Assert(AgQuotaPresentation.Windows(legacy).Length == 0 && AgQuotaPresentation.Models(legacy).Length == 2,
            "历史无周期模型只进入详情，不推断 5h 或 Weekly");
        Assert(AgQuotaPresentation.Windows(paid with { Plan = "FREE" }).All(q => q.Window != "5h"),
            "与 Cockpit 一致，FREE 周期区域不展示 5h");
        bool Has(Window window, string text) => All<TextBlock>(window).Any(t => t.IsVisible && t.Text == text);
        void Check(AgAccount account, int view, bool dark, int width)
        {
            mode.SetValue(owner, view);
            native.ThemePreference = dark ? "dark" : "light";
            var card = (Border)typeof(MainWindow).GetMethod("AgCard", flags)!.Invoke(owner, [account])!;
            var window = new Window { Owner = owner, Width = width, SizeToContent = SizeToContent.Height,
                MaxHeight = 650, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new ScrollViewer { Content = new StackPanel { Children = { card } }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
            try {
                var name = $"quota-{(account.Plan == "FREE" ? "free" : "paid")}-{view}-{(dark ? "dark" : "light")}-{width}" +
                    (account.Plan != "FREE" && account.QuotaSummaryStale ? "-cached" : "");
                Render(window, Path.Combine(output, name + ".png"));
                var expanders = All<Expander>(window).ToArray();
                Assert(!Has(window, repeatedModels[0].Model) && !Has(window, repeatedModels[^1].Model),
                    "默认视图不得直接铺开模型级读数");
                if (account.Plan == "FREE") {
                    Assert(!Has(window, "100%"), "FREE 无周期时不得把模型 100% 当周期余额");
                    Assert(view == 1 || Has(window, "暂无配额数据"), "FREE 卡片和紧凑视图无周期时正常显示空占位");
                    Assert(!Has(window, "刷新失败，以下为上次成功数据"), "没有历史周期数据时不显示缓存警告");
                } else {
                    Assert(!Has(window, "暂无配额数据"), "付费周期读数保持可见");
                    Assert(Has(window, "84%") || All<TextBlock>(window).Any(t => t.IsVisible && t.Text.Contains("84%")), "保留真实周期百分比");
                    Assert(Has(window, "刷新失败，以下为上次成功数据") == account.QuotaSummaryStale,
                        "旧周期显示缓存提示，新的模型读数不得冒充新的周期额度");
                }
                Assert(view == 1 ? expanders.Length == 1 && !expanders[0].IsExpanded : expanders.Length == 0,
                    "仅列表提供默认折叠的模型详情");
                if (view == 1) {
                    expanders[0].IsExpanded = true;
                    Render(window, Path.Combine(output, name + "-expanded.png"));
                    Assert(All<TextBlock>(window).Count(t => t.IsVisible && t.Text == "100%") == 2,
                        "展开后相同模型别名不能重复进度条");
                    expanders[0].IsExpanded = false; window.UpdateLayout();
                    Assert(!Has(window, repeatedModels[0].Model), "模型详情可以再次收起");
                }
                Assert(!All<ScrollViewer>(window).Any(s => s.ComputedHorizontalScrollBarVisibility == Visibility.Visible),
                    "窄窗口额度区域不横向滚动");
            } finally { window.Close(); }
        }
        try {
            mode.SetValue(owner, 0);
            var grid = new AgCardGrid();
            foreach (var row in new[] { paid, free, free, free, free, free }) {
                grid.Children.Add((Border)typeof(MainWindow).GetMethod("AgCard", flags)!.Invoke(owner, [row])!);
            }
            foreach (var count in new[] { 1, 2, 3, 4 }) {
                grid.Measure(new Size(count * 336, double.PositiveInfinity));
                grid.Arrange(new Rect(0, 0, count * 336, grid.DesiredSize.Height));
                var cards = grid.Children.Cast<Border>().ToArray();
                Assert(cards.All(c => Math.Abs(c.ActualWidth - 320) < 1), "320 宽卡片应按可用空间自动分列");
                Assert(cards.Take(count).All(c => c.ActualHeight == cards.First().ActualHeight) &&
                    cards[count].ActualHeight < cards[0].ActualHeight, "同排底部对齐，其他行不被最高的卡片撑高");
                Assert(cards[0].TranslatePoint(new Point(), grid).Y < cards[count].TranslatePoint(new Point(), grid).Y,
                    "卡片行应正常换行");
            }
            foreach (var dark in new[] { false, true })
                foreach (var width in new[] { 480, 900 })
                    foreach (var view in new[] { 0, 1, 2 }) {
                        Check(free, view, dark, width);
                        Check(paid, view, dark, width);
                    }
            Check(paid with { QuotaSummaryStale = true }, 0, true, 480);
        } finally { mode.SetValue(owner, originalMode); }
        Console.WriteLine("PASS: Antigravity window/model separation, Free empty cards, list disclosure, exact duplicate removal, legacy readings, light/dark and narrow layouts.");
    }
}

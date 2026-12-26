using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private static ComboBox RuleChoice(string name, string[] values, int index, int width)
    {
        var box = new ComboBox { ItemsSource = values, SelectedIndex = index, Width = width, MinHeight = 36,
            Margin = new Thickness(0,0,8,10), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(box,name);
        return box;
    }
    private void SwitchRulesDialog()
    {
        var policy = State.Settings.SwitchPolicy ?? SwitchPolicy.Default;
        var accounts = State.Accounts;
        var dialog = AgDialog("自动切号规则",out var panel,"Codex");
        AgHint(panel,"当前账号任一项剩余不超过阈值即触发。候选账号的所有额度须高于自己的阈值。");
        void Label(string label) {
            var heading = Text(label, 15, bold:true); heading.Margin = new Thickness(0,6,0,8);
            panel.Children.Add(heading);
        }
        (TextBox Short, TextBox Week, CheckBox? Custom) Pair(string name, int five, int week, bool? custom = null)
        {
            var line = new WrapPanel();
            CheckBox? check = null;
            if (custom != null) {
                check = new CheckBox { Content = Text("独立阈值",13), IsChecked = custom, VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0,0,10,12) };
                line.Children.Add(check);
            }
            TextBox Input(string title,int value) {
                var caption = Text(title,14,true); caption.Margin = new Thickness(0,0,8,12); caption.VerticalAlignment = VerticalAlignment.Center; line.Children.Add(caption);
                var box = AgInput(name + title,value.ToString(),38,3); box.Width = 70; box.Padding = new Thickness(8,6,8,6);
                box.Margin = new Thickness(0,0,14,12); box.IsEnabled = custom != false; line.Children.Add(box);
                return box;
            }
            var a = Input("短周期 %",five); var b = Input("每周 %",week);
            if (check != null) check.Click += (_,_) => a.IsEnabled = b.IsEnabled = check.IsChecked == true;
            panel.Children.Add(line);
            return (a,b,check);
        }
        Label("切换时机");
        var running = new CheckBox { Content = Text("有任务运行时也允许自动切号",14), IsChecked = policy.WhileRunning };
        panel.Children.Add(running);
        AgHint(panel, "默认仅在空闲时切换。开启后倒计时 8 秒，可取消或等待。未开启自动续跑时，任务可能中断。");
        Label("参与账号");
        var limited = new CheckBox { Content = Text("仅限勾选的账号",14), IsChecked = policy.AccountIds != null };
        panel.Children.Add(limited);
        AgHint(panel,"仅在所选账号之间自动切换，至少选择两个。未开启限制时包含所有账号。");
        var included = new Dictionary<Guid,CheckBox>();
        var scope = new StackPanel { Margin = new Thickness(14,0,0,8) };
        foreach (var row in accounts) {
            var item = new CheckBox { Content = Text(row.Profile.Email ?? row.Profile.DisplayName,14),
                IsChecked = policy.AccountIds?.Contains(row.Profile.Id) == true, Margin = new Thickness(0,3,0,3) };
            included.Add(row.Profile.Id,item); scope.Children.Add(item);
        }
        void UpdateScope() => scope.Visibility = limited.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        limited.Click += (_,_) => UpdateScope();
        UpdateScope(); panel.Children.Add(scope);
        Label("全局阈值");
        var global = Pair("全局",policy.Short,policy.Week);
        Label("切号优先级");
        AgHint(panel,"从左到右依次比较。全部留空时优先选择高出阈值最多的账号。");
        string[] keys = ["","plan","expiry","remaining","credit"];
        string[] labels = ["不指定","套餐","最早到期","剩余额度","重置卡"];
        var priority = new WrapPanel();
        var choices = Enumerable.Range(0,4).Select(i => RuleChoice($"第 {i+1} 优先级",labels,
            Array.IndexOf(keys,policy.Rules.ElementAtOrDefault(i) ?? ""),114)).ToArray();
        foreach (var box in choices) priority.Children.Add(box);
        panel.Children.Add(priority);
        var credit = RuleChoice("重置卡偏好",["有可用重置卡优先","无可用重置卡优先"],policy.WithoutCreditFirst ? 1 : 0,210);
        panel.Children.Add(credit);
        Label("套餐顺序");
        var plans = AgInput("套餐顺序",string.Join(", ", policy.Plans),42,160);
        panel.Children.Add(plans);
        AgHint(panel,"用逗号分隔。可选 pro、plus、go、team、business、enterprise、edu、free。未列出的排最后。");
        var individual = new List<(Guid Id,TextBox Short,TextBox Week,CheckBox Custom)>();
        if (accounts.Length > 0) {
            Label("按账号设置");
            AgHint(panel,"未勾选的账号始终跟随全局阈值。");
            foreach (var row in accounts) {
                var id = row.Profile.Id; var limit = policy.Limits(id);
                var name = row.Profile.Email ?? row.Profile.DisplayName;
                panel.Children.Add(Text(name,14,bold:true));
                var pair = Pair(name,limit.Short,limit.Week,policy.Overrides.Any(v => v.Id == id));
                individual.Add((id,pair.Short,pair.Week,pair.Custom!));
                void Sync() {
                    if (pair.Custom.IsChecked != true) { pair.Short.Text = global.Short.Text; pair.Week.Text = global.Week.Text; }
                }
                pair.Custom!.Unchecked += (_,_) => Sync();
                global.Short.TextChanged += (_,_) => Sync(); global.Week.TextChanged += (_,_) => Sync();
            }
        }
        var status = AgHint(panel,"",true);
        static int Value(TextBox field) => int.TryParse(field.Text, out var n) && n is >= 0 and <= 100 ? n : -1;
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Button("取消",dialog.Close));
        actions.Children.Add(Button("保存规则", async () => {
            var selected = choices.Select(x => keys[x.SelectedIndex]).Where(x => x.Length > 0).ToArray();
            var rank = plans.Text.ToLowerInvariant().Split([',','，',' '],StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var rules = new SwitchPolicy(Value(global.Short), Value(global.Week),
                individual.Where(i => i.Custom.IsChecked == true).Select(i => new AccountLimit(i.Id,Value(i.Short),Value(i.Week))).ToArray(),
                selected,rank,credit.SelectedIndex == 1,
                limited.IsChecked == true ? included.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray() : null,
                running.IsChecked == true);
            if (rules.AccountIds is { Length: < 2 }) { status.Text = "请至少勾选两个参与自动切号的账号。"; return; }
            if (selected.Distinct().Count() != selected.Length) { status.Text = "同一优先条件只能选一次。"; return; }
            if (rank.Length == 0 || rank.Any(p => !SwitchPolicy.Default.Plans.Contains(p)) || rank.Distinct().Count() != rank.Length) {
                status.Text = "请检查套餐名称，不能重复或留空。"; return;
            }
            if (rules.Short < 0 || rules.Week < 0 || rules.Overrides.Any(v => v.Short < 0 || v.Week < 0)) {
                status.Text = "阈值须为 0 到 100 的整数。"; return;
            }
            actions.IsEnabled = false;
            try { await client.CommandAsync("switchPolicy",language:JsonSerializer.Serialize(rules)); dialog.Close(); }
            catch { status.Text = "规则未保存，请检查当前账号和存储权限后重试。"; }
            finally { actions.IsEnabled = true; }
        },"\uE74E"));
        foreach (Button action in actions.Children) action.Margin = new Thickness(8,4,0,0);
        panel.Children.Add(actions); dialog.ShowDialog();
    }

    private void QuotaWatchDialog()
    {
        var settings = State.Settings;
        var current = State.Accounts.FirstOrDefault(a => a.Profile.Id == State.ActiveAccountID);
        var dialog = AgDialog("原账号额度恢复后续跑",out var panel,"Codex");
        if (current == null || !State.ActiveIdentityConfirmed) {
            AgHint(panel,"请先确认当前使用的 Codex 账号。"); dialog.ShowDialog(); return;
        }
        AgHint(panel,(current.Profile.Email ?? current.Profile.DisplayName) + "\n每个账号指定一个主会话。仅对开启后观察到、且因额度耗尽而失败的任务发送一次指令。");
        var thread = AgInput("会话 ID 或链接",settings.Recovery?.Thread.ToString() ?? "",42,256);
        var prompt = AgInput("继续指令",settings.Recovery?.Prompt ?? "请继续刚才因额度用尽而暂停的任务，先核对已有进度，避免重复执行已完成的操作。",92,500);
        var live = new StackPanel();
        var status = Text(settings.Recovery?.Status ?? "",14,true);
        status.TextWrapping = TextWrapping.Wrap; status.Margin = new Thickness(0,4,0,14);
        var refresh = Button("读取正在运行的主会话",async () => {
            try {
                live.Children.Clear();
                await client.CommandAsync("liveThreads");
                var ids = State.Settings.LiveThreads ?? [];
                foreach (var id in ids) live.Children.Add(Button(id.ToString(), () => thread.Text = id.ToString()));
                status.Text = ids.Length == 0 ? "暂无正在运行的主会话。可手动填写会话 ID。" : "请选择上方的会话。";
            } catch { status.Text = "未连接 Codex。请通过切换器重启 Codex 后再试。"; }
        },"\uE72C");
        refresh.HorizontalAlignment = HorizontalAlignment.Left; refresh.Margin = new Thickness(0,0,0,14); panel.Children.Add(refresh);
        panel.Children.Add(live); panel.Children.Add(Text("会话 ID 或链接",14)); panel.Children.Add(thread);
        panel.Children.Add(Text("继续指令",14)); panel.Children.Add(prompt); panel.Children.Add(status);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        async void Save(bool enabled) {
            var id = thread.Text.Trim().TrimEnd('/').Split('/').Last();
            if (enabled && (!Guid.TryParse(id,out _) || string.IsNullOrWhiteSpace(prompt.Text))) { status.Text = "请输入有效会话 ID 和继续指令。"; return; }
            actions.IsEnabled = false;
            try {
                var request = enabled ? JsonSerializer.Serialize(new { Thread = Guid.Parse(id), Prompt = prompt.Text }) : null;
                await client.CommandAsync("quotaRecovery",current.Profile.Id,language:request);
                dialog.Close();
            } catch { status.Text = "未能保存，请核对当前账号、主会话 ID 和 Codex 连接。"; }
            finally { actions.IsEnabled = true; }
        }
        if (settings.Recovery != null) actions.Children.Add(Button("关闭续跑",() => Save(false)));
        actions.Children.Add(Button("取消",dialog.Close)); actions.Children.Add(Button("保存并开启",() => Save(true),"\uE74E"));
        foreach (Button action in actions.Children) action.Margin = new Thickness(8,4,0,0);
        panel.Children.Add(actions); dialog.ShowDialog();
    }
}

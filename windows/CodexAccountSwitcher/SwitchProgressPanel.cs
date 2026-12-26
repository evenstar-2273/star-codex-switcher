using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed class SwitchProgressPanel : Grid
{
    private readonly TextBlock title, detail, status;
    private readonly ProgressBar progress;
    private readonly Button close, wait, immediate, authorize, cancelLogin;
    private readonly WrapPanel choices;
    private readonly TextBlock stages;
    private readonly StackPanel sessions = new();
    private readonly Action<string, string?>? decide;
    private bool needsReview;
    private string? choiceId;
    private bool restarting;
    private bool cancelled;
    private bool running;
    private string? notice;
    private readonly DispatcherTimer autoClose = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private readonly Action dismissed;
    public bool Running => running;
    public SwitchProgressPanel(Action dismissed, Action<string, string?>? decide = null)
    {
        this.dismissed = dismissed;
        this.decide = decide;
        autoClose.Tick += (_, _) => Dismiss();
        Unloaded += (_, _) => autoClose.Stop();
        Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        Visibility = Visibility.Collapsed; Focusable = true;
        AutomationProperties.SetName(this, "切号进度弹窗");
        var body = new StackPanel { Margin = new Thickness(26) };
        TextBlock Text(string text, double size, string color) {
            var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
            block.SetResourceReference(TextBlock.ForegroundProperty, color); return block;
        }
        title = Text("正在切换账号", 23, "Ink"); title.FontWeight = FontWeights.SemiBold; body.Children.Add(title);
        detail = Text("正在准备…", 16, "Ink"); body.Children.Add(detail);
        AutomationProperties.SetName(detail, "切号当前阶段");
        progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 8, Margin = new Thickness(0, 2, 0, 18) };
        progress.SetResourceReference(Control.ForegroundProperty, "Accent"); progress.SetResourceReference(Control.BackgroundProperty, "InputSurface");
        AutomationProperties.SetName(progress, "切号阶段进度"); body.Children.Add(progress);
        stages = Text("", 13, "Muted"); body.Children.Add(stages);
        status = Text("只维护本机项目和会话显示，请等待操作完成。", 14, "Muted"); body.Children.Add(status);
        body.Children.Add(sessions);
        choices = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Collapsed };
        Button Choice(string text, string decision) {
            var button = new Button { Content = text, Padding = new Thickness(14, 9, 14, 9), Margin = new Thickness(6, 4, 0, 0) };
            button.SetResourceReference(StyleProperty, "ActionButton");
            button.Click += (_, _) => { choices.IsEnabled = false; decide?.Invoke(decision, choiceId); };
            choices.Children.Add(button);
            return button;
        }
        Choice("取消", "switchCancel");
        immediate = Choice("立即切换", "switchNow");
        wait = Choice("等待任务完成后切换", "switchWait");
        body.Children.Add(choices);
        Button LoginButton(string caption, string command) {
            var button = new Button { Content = caption, Padding = new Thickness(14,9,14,9),
                HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,0,0,8), Visibility = Visibility.Collapsed };
            button.SetResourceReference(StyleProperty,"ActionButton");
            button.Click += (_,_) => decide?.Invoke(command,choiceId);
            body.Children.Add(button);
            return button;
        }
        authorize = LoginButton("重新授权并继续切号","authorizeSwitch");
        cancelLogin = LoginButton("取消授权","cancelAdd");
        close = new Button { Content = "关闭", HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 88, Padding = new Thickness(16, 9, 16, 9), Visibility = Visibility.Collapsed };
        close.SetResourceReference(StyleProperty, "ActionButton"); AutomationProperties.SetName(close, "关闭切号进度");
        close.Click += (_, _) => Dismiss(); body.Children.Add(close);
        var card = new Border { CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, MaxWidth = 570, Margin = new Thickness(20), Child = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } };
        card.SetResourceReference(Border.BackgroundProperty, "ListSurface"); card.SetResourceReference(Border.BorderBrushProperty, "Line");
        SizeChanged += (_, _) => card.MaxHeight = Math.Max(160, ActualHeight - 40);
        Children.Add(card);
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) e.Handled = true; };
    }
    public void Begin(bool restart, bool repair = true)
    {
        authorize.Visibility = cancelLogin.Visibility = Visibility.Collapsed;
        sessions.Children.Clear(); needsReview = false;
        cancelled = false;
        restarting = restart;
        choiceId = null;
        stages.Text = repair ? "检查任务 → 验证账号 → 关闭 Codex → 恢复项目 → 修复会话 → 启动" : "检查任务 → 验证账号 → 关闭 Codex → 启动";
        immediate.Content = restart ? "立即重启" : "立即切换";
        wait.Content = restart ? "等待任务完成后重启" : "等待任务完成后切换";
        choices.Visibility = Visibility.Collapsed;
        autoClose.Stop(); notice = null;
        running = true; title.Text = restart ? "正在重启 Codex" : "正在切换账号"; detail.Text = "正在准备，请稍候…";
        progress.Value = 0; progress.IsIndeterminate = true; close.Visibility = Visibility.Collapsed;
        status.Text = "只维护本机项目和会话显示，请等待操作完成。"; status.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        Visibility = Visibility.Visible; Focus();
    }
    private void ShowSessions(ResumeRow[] rows, bool complete)
    {
        sessions.Children.Clear();
        needsReview = false;
        foreach (var row in rows) {
            var line = new DockPanel { Margin = new Thickness(0,0,0,10), MinHeight = 32 };
            if (row.CanCancel || complete && row.CanRetry) {
                var action = new Button { Content = row.CanCancel ? "取消" : "重试", Padding = new Thickness(10,4,10,4), Margin = new Thickness(10,0,0,0) };
                action.SetResourceReference(StyleProperty,"ActionButton");
                AutomationProperties.SetName(action,action.Content + " " + row.Title);
                action.Click += (_,_) => { action.IsEnabled = false; decide?.Invoke(row.CanCancel ? "resumeCancel" : "resumeRetry",row.Id); };
                DockPanel.SetDock(action,Dock.Right); line.Children.Add(action);
            }
            var label = new TextBlock { Text = row.Status, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,0,0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, row.Status == "已续跑" ? "Success" : "Muted");
            DockPanel.SetDock(label,Dock.Right); line.Children.Add(label);
            var name = new TextBlock { Text = row.Title, ToolTip = row.Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            name.SetResourceReference(TextBlock.ForegroundProperty,"Ink");
            line.Children.Add(name); sessions.Children.Add(line);
            needsReview |= row.CanRetry || row.Status == "结果未确认";
        }
    }

    public void Report(SwitchProgress value)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(() => Report(value))); return; }
        if (!running) return;
        cancelled = value.Activity == "cancelled";
        var asking = value.Activity is "prompt" or "waiting" or "countdown";
        var countdown = value.Activity == "countdown" && value.Seconds is > 0 and <= 8;
        choiceId = value.ChoiceId;
        authorize.Visibility = value.Activity == "reauthorize" ? Visibility.Visible : Visibility.Collapsed;
        cancelLogin.Visibility = value.Activity == "authorizing" ? Visibility.Visible : Visibility.Collapsed;
        title.Text = countdown ? "切号倒计时" : restarting ? "正在重启 Codex" : "正在切换账号";
        choices.Visibility = asking ? Visibility.Visible : Visibility.Collapsed;
        choices.IsEnabled = asking;
        wait.Content = value.Disconnected ? "等待 Codex 退出" : restarting ? "等待任务完成后重启" : "等待任务完成后切换";
        wait.Visibility = value.Activity == "waiting" ? Visibility.Collapsed : Visibility.Visible;
        status.Text = value.Hint ?? (asking ? "立即继续可能中断任务。等待期间可随时取消。" : "请等待操作完成。");
        status.SetResourceReference(TextBlock.ForegroundProperty, asking ? "Warning" : "Muted");
        if (value.Notice != null) notice = value.Notice;
        progress.IsIndeterminate = false;
        progress.Value = countdown ? value.Seconds!.Value * 12.5 : value.Percent;
        if (value.Sessions != null) ShowSessions(value.Sessions,value.Percent == 100);
        detail.Text = value.Message;
    }
    public void Finish(string? error)
    {
        autoClose.Stop();
        cancelLogin.Visibility = Visibility.Collapsed;
        running = false; progress.IsIndeterminate = false; close.Visibility = Visibility.Visible;
        choices.Visibility = Visibility.Collapsed;
        if (cancelled) { Dismiss(); return; }
        if (error == null) { progress.Value = 100; title.Text = "操作完成"; detail.Text = "Codex 已启动"; status.Text = notice ?? "本地项目与会话显示检查已完成。"; status.SetResourceReference(TextBlock.ForegroundProperty, notice == null ? "Success" : "Warning"); if (!needsReview) autoClose.Start(); }
        else { title.Text = "操作未完成"; detail.Text = "请查看下面的处理结果"; status.Text = error; status.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); }
        close.Focus();
    }
    private void Dismiss()
    {
        autoClose.Stop();
        if (running || Visibility != Visibility.Visible) return;
        Visibility = Visibility.Collapsed;
        dismissed();
    }
}

using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher;

public sealed partial class MainWindow
{
    private static byte[] NoteScope(Guid id) => Encoding.UTF8.GetBytes($"StarCodexSwitcher/Antigravity/Note/{id:D}");

    private static string ProtectNotePassword(Guid id, string password)
    {
        if (password.Length == 0) return "";
        var bytes = Encoding.UTF8.GetBytes(password);
        try {
            return "win1:" + Convert.ToBase64String(ProtectedData.Protect(bytes, NoteScope(id), DataProtectionScope.CurrentUser));
        } finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static string ReadNotePassword(AgAccount account)
    {
        if (string.IsNullOrEmpty(account.SealedNotePassword)) return "";
        if (!account.SealedNotePassword.StartsWith("win1:", StringComparison.Ordinal)) throw new FormatException();
        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(account.SealedNotePassword[5..]),
            NoteScope(account.Id), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private void AgNoteDialog(AgAccount account)
    {
        var window = AgDialog("账号备注", out var panel);
        window.Width = Math.Min(450, window.Width);
        var address = Text(AgEmail(account), 14, bold: true);
        address.HorizontalAlignment = HorizontalAlignment.Right;
        address.Margin = new Thickness(14, 0, 0, 0);
        address.TextWrapping = TextWrapping.Wrap;
        var identity = new DockPanel();
        identity.Children.Add(Text("账号", 13, true));
        identity.Children.Add(address);
        identity.Margin = new Thickness(0, 0, 0, 14);
        panel.Children.Add(identity);

        void Field(string label, UIElement element)
        {
            var title = Text(label, 13, true);
            title.Margin = new Thickness(0, 0, 0, 5);
            panel.Children.Add(title);
            var frame = Box(element, "InputSurface", 8);
            frame.Margin = new Thickness(0, 0, 0, 14);
            frame.IsKeyboardFocusWithinChanged += (_, _) =>
                frame.SetResourceReference(Border.BorderBrushProperty, frame.IsKeyboardFocusWithin ? "AccentBorder" : "Line");
            panel.Children.Add(frame);
        }
        var password = new PasswordBox {
            MaxLength = 1024, FontSize = 14, Padding = new Thickness(10, 7, 4, 7),
            BorderThickness = new Thickness(0), VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "选填，仅在本机保存"
        };
        password.Background = Brushes.Transparent;
        password.SetResourceReference(Control.ForegroundProperty, "Ink");
        password.SetResourceReference(PasswordBox.CaretBrushProperty, "Ink");
        AutomationProperties.SetName(password, "密码");
        var preview = AgInput("显示的密码", "", 36, 1024);
        preview.IsReadOnly = true; preview.Margin = new Thickness(0);
        preview.Background = Brushes.Transparent;
        preview.Padding = new Thickness(10, 0, 4, 0);
        preview.BorderThickness = new Thickness(0);
        preview.VerticalContentAlignment = VerticalAlignment.Center;
        preview.TextWrapping = TextWrapping.NoWrap;
        preview.Visibility = Visibility.Collapsed;
        var secret = new Grid { Children = { password, preview } };
        var reveal = AgButton("显示密码", "\uE7B3", () => {
            var show = preview.Visibility != Visibility.Visible;
            preview.Text = show ? password.Password : "";
            preview.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            password.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        }, true);
        void Mask()
        {
            preview.Text = "";
            preview.Visibility = Visibility.Collapsed;
            password.Visibility = Visibility.Visible;
        }
        preview.IsVisibleChanged += (_, _) => {
            var caption = preview.IsVisible ? "隐藏密码" : "显示密码";
            reveal.ToolTip = caption; AutomationProperties.SetName(reveal, caption);
        };
        reveal.Margin = new Thickness(2); reveal.MinHeight = 32; reveal.BorderThickness = new Thickness(0);
        reveal.SetResourceReference(Control.BackgroundProperty, "InputSurface");
        Field("密码", Pair(secret, reveal));
        var note = AgInput("账号备注", account.Note, 100, 1000);
        note.Background = Brushes.Transparent;
        note.Margin = new Thickness(0); note.BorderThickness = new Thickness(0);
        Field("备注", note);
        var error = Text("", 13); error.TextWrapping = TextWrapping.Wrap;
        error.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
        error.Margin = new Thickness(0, 0, 0, 10); error.Visibility = Visibility.Collapsed;
        panel.Children.Add(error);
        try { password.Password = ReadNotePassword(account); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) {
            password.IsEnabled = reveal.IsEnabled = false;
            error.Text = "本机无法解锁原密码。仍可修改备注，原密码会保留。"; error.Visibility = Visibility.Visible;
        }
        var changed = false;
        password.PasswordChanged += (_, _) => changed = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = AgButton("取消", "", window.Close);
        cancel.Margin = new Thickness(0, 0, 10, 0);
        buttons.Children.Add(cancel);
        var save = AgButton("保存", "", () => {
            string edit;
            try {
                edit = changed ? JsonSerializer.Serialize(new { note = note.Text, sealedNotePassword = ProtectNotePassword(account.Id, password.Password) })
                    : JsonSerializer.Serialize(new { note = note.Text });
            } catch (CryptographicException) {
                error.Text = "无法加密密码，请重试。"; error.Visibility = Visibility.Visible;
                return;
            }
            window.Close();
            _ = AgRun("edit", [account.Id], edit);
        }, primary: true);
        save.Margin = new Thickness(0); save.MinWidth = cancel.MinWidth = 80;
        buttons.Children.Add(save); panel.Children.Add(buttons);
        window.Loaded += (_, _) => note.Focus();
        window.Deactivated += (_, _) => Mask();
        window.Closed += (_, _) => { Mask(); password.Clear(); };
        window.ShowDialog();
    }
}

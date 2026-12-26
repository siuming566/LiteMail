using Microsoft.Toolkit.Uwp.Notifications;

internal sealed partial class MailWindow
{
    void RestoreFromTray()
    {
        if (WindowState == FormWindowState.Minimized)
        {
            var target = maximized ? FormWindowState.Maximized : FormWindowState.Normal;
            WindowState = target;
        }
        Show();
        Activate();
    }

    static void ShowArrival(NotifyIcon tray, string sender, string subject)
    {
        try
        {
            new ToastContentBuilder().AddText(sender).AddText(subject).Show();
        }
        catch (Exception)
        {
            // Older or restricted Windows installations may lack toast registration.
            tray.ShowBalloonTip(9000, sender, subject, ToolTipIcon.None);
        }
    }

    void EnableTray(MailService service)
    {
        var menu = new ContextMenuStrip();
        var tray = new NotifyIcon { Icon = Icon, Text = "LiteMail", ContextMenuStrip = menu, Visible = true };
        var stop = new CancellationTokenSource();
        void Toggle(string label, bool initial, Action<bool> change)
        {
            var item = new ToolStripMenuItem(label) { Checked = initial, CheckOnClick = true };
            item.CheckedChanged += (_, _) => change(item.Checked);
            menu.Items.Add(item);
        }
        menu.Items.Add("Open LiteMail", null, (_, _) => RestoreFromTray());
        Toggle("New mail notifications", notifications, value => notifications = value);
        menu.Items.Add("Test notification", null, (_, _) => ShowArrival(tray, "LiteMail", "New mail notifications are available."));
        Toggle("Minimize to tray", minimizeToTray, value =>
        {
            minimizeToTray = value;
            if (!value && !Visible) RestoreFromTray();
        });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { RestoreFromTray(); Close(); });
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) RestoreFromTray(); };
        tray.BalloonTipClicked += (_, _) => RestoreFromTray();
        void HideMinimized()
        {
            if (minimizeToTray && WindowState == FormWindowState.Minimized) Hide();
        }
        Resize += (_, _) => HideMinimized();
        HideMinimized();
        FormClosed += (_, _) =>
        {
            stop.Cancel();
            tray.Dispose();
            menu.Dispose();
            stop.Dispose();
        };
        _ = WatchMail(service, tray, stop.Token);
    }

    static string Preview(string text, int limit, string fallback)
    {
        var clean = string.Concat(text.Where(c => !char.IsControl(c))).Trim();
        if (clean.Length == 0) return fallback;
        if (clean.Length <= limit) return clean;
        return clean[..(char.IsHighSurrogate(clean[limit-1]) ? limit-1 : limit)] + "…";
    }

    async Task WatchMail(MailService service, NotifyIcon tray, CancellationToken token)
    {
        long? previous = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            do
            {
                MailService.Arrival mail;
                try { mail = await service.Arrivals(token); }
                catch (HttpRequestException) { continue; }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
                if (token.IsCancellationRequested) return;
                var count = mail.Count - (previous ?? mail.Count);
                previous = mail.Count;
                if (!notifications || count <= 0) continue;
                var more = count > 1 ? $" (+{count - 1} more)" : "";
                ShowArrival(tray, Preview(mail.Sender, 55, "New mail"),
                    Preview(mail.Subject, 210, "(No subject)") + more);
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}

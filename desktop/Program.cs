using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

internal sealed partial class MailWindow : Form
{
    const string Host = "litemail.example";
    internal const string Home = "https://" + Host + "/";
    const string Composer = Home + "compose.html";
    readonly WebView2 view = new() { Dock = DockStyle.Fill };
    readonly HashSet<MailWindow> editors = [];
    bool allowClose;
    bool darkTitle;
    string? themePath;
    string? savedTheme;

    void RestoreTheme(string path)
    {
        themePath = path;
        try { savedTheme = File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        SetTitleTheme(savedTheme == "dark");
    }

    void RememberTheme(string theme)
    {
        SetTitleTheme(theme == "dark");
        if (themePath == null || savedTheme == theme) return;
        try
        {
            File.WriteAllText(themePath, theme);
            savedTheme = theme;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    void SetTitleTheme(bool dark)
    {
        darkTitle = dark;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return;
        void Set(int attribute, int value) => DwmSetWindowAttribute(Handle, attribute, ref value, sizeof(int));
        Set(20, dark ? 1 : 0); // DWMWA_USE_IMMERSIVE_DARK_MODE
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            Set(34, dark ? 0x302A25 : -1); // border, caption and text use COLORREF
            Set(35, dark ? 0x241F1C : -1);
            Set(36, dark ? 0xFFFFFF : -1);
        }
        foreach (var editor in editors) editor.SetTitleTheme(dark);
    }

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset,
            @"Local\LiteMail.Activate." + System.Security.Principal.WindowsIdentity.GetCurrent().User, out var first);
        if (!first)
        {
            activation.Set();
            return;
        }
        var main = new MailWindow(new Size(1260, 850));
        main.RememberPlacement(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiteMail", "window.json"));
        main.ListenForActivation(activation);
        if (args is [] or ["--local"] || ToastNotificationManagerCompat.WasCurrentProcessToastActivated())
        {
            try
            {
                ToastNotificationManagerCompat.OnActivated += _ => activation.Set();
            }
            catch (Exception) { /* ShowArrival can still use the Windows tray. */ }
            args = [];
        }
        var demo = args is ["--demo"];
        var local = args is [] or ["--local"];
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LiteMail", demo ? "WebView2" : "ServiceProfile");
        main.RestoreTheme(profile + ".theme");
        var startup = new Label
        {
            Dock = DockStyle.Fill, Text = "Opening LiteMail…",
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = main.darkTitle ? Color.FromArgb(33, 37, 43) : SystemColors.Window,
            ForeColor = main.darkTitle ? Color.FromArgb(213, 221, 230) : SystemColors.WindowText
        };
        main.BackColor = startup.BackColor;
        main.view.DefaultBackgroundColor = startup.BackColor;
        main.Controls.Add(startup);
        startup.BringToFront();
        main.Shown += async (_, _) =>
        {
            try
            {
                async Task<MailService?> StartService()
                {
                    var service = await Task.Run(() => MailService.Open(args));
                    if (main.IsDisposed) { service?.Dispose(); return null; }
                    if (service != null)
                    {
                        if (local) main.EnableTray(service);
                        main.FormClosed += (_, _) => service.Dispose();
                    }
                    return service;
                }
                var pending = demo ? Task.FromResult<MailService?>(null) : StartService();
                var requested = false;
                Task<MailService?> Connect()
                {
                    if (requested && pending.IsFaulted) pending = StartService();
                    requested = true;
                    return pending;
                }
                var environment = await CoreWebView2Environment.CreateAsync(null, profile);
                if (main.IsDisposed) return;
                await main.Initialize(environment);
                if (main.IsDisposed) return;
                var core = main.view.CoreWebView2;
                if (!demo) await MailService.Attach(core, local, Connect);
                if (main.IsDisposed) return;
                void ShowPage(object? sender, CoreWebView2NavigationCompletedEventArgs e)
                {
                    core.NavigationCompleted -= ShowPage;
                    startup.Dispose();
                }
                core.NavigationCompleted += ShowPage;
                await main.LoadMailbox();
            }
            catch (Exception ex)
            {
                if (main.IsDisposed) return;
                MessageBox.Show(ex.Message, "LiteMail could not start");
                main.Close();
            }
        };
        Application.Run(main);
    }

    void ListenForActivation(EventWaitHandle activation)
    {
        Shown += (_, _) =>
        {
            var listener = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) =>
            {
                try { BeginInvoke(() => { if (!IsDisposed) RestoreFromTray(); }); }
                catch (InvalidOperationException) when (Disposing || IsDisposed) { }
            }, null, Timeout.Infinite, false);
            FormClosed += (_, _) => listener.Unregister(null);
        };
    }

    MailWindow(Size size)
    {
        Text = "LiteMail";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = size;
        MinimumSize = new Size(450, 520);
        chooseFolder = PickFolder;
        startDrag = files =>
        {
            if ((Control.MouseButtons & MouseButtons.Left) != 0)
                DoDragDrop(files, DragDropEffects.Copy);
        };
        Controls.Add(view);
    }

    async Task Initialize(CoreWebView2Environment environment)
    {
        await view.EnsureCoreWebView2Async(environment);
        var core = view.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.SetVirtualHostNameToFolderMapping(Host, Path.Combine(AppContext.BaseDirectory, "wwwroot"),
            CoreWebView2HostResourceAccessKind.Deny);
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri != Home + "index.html" && e.Uri != Composer && e.Uri != "about:blank")
                e.Cancel = true;
        };
        core.DocumentTitleChanged += (_, _) => Text = core.DocumentTitle;
        core.NewWindowRequested += OpenEditor;
        core.WebMessageReceived += OpenAttachment;
        core.NavigationStarting += (_, _) => ResetExport();
        FormClosed += (_, _) => ResetExport();
        FormClosed += (_, _) => ClearPreviews();
        core.WindowCloseRequested += (_, _) =>
        {
            allowClose = true;
            BeginInvoke(Close);
        };
    }

    async void OpenEditor(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (e.IsUserInitiated && Uri.TryCreate(e.Uri, UriKind.Absolute, out var link)
            && link.Scheme is "https" or "http" && link.UserInfo == "" && link.Host != Host)
        {
            try
            {
                var start = new System.Diagnostics.ProcessStartInfo(DefaultBrowser()) { UseShellExecute = false };
                start.ArgumentList.Add(link.AbsoluteUri);
                launchAttachment(start);
            }
            catch (Exception) { MessageBox.Show("Could not open the link in your browser.", "LiteMail"); }
            return;
        }
        if (e.Uri != Composer) return;
        using var pending = e.GetDeferral();
        var features = e.WindowFeatures;
        var size = features.HasSize ? new Size((int)features.Width, (int)features.Height) : new Size(770, 798);
        var child = new MailWindow(size);
        try
        {
            await child.Initialize(view.CoreWebView2.Environment);
            child.SetTitleTheme(darkTitle);
            editors.Add(child);
            child.FormClosed += (_, _) => editors.Remove(child);
            e.NewWindow = child.view.CoreWebView2;
            child.Show();
        }
        catch (Exception ex)
        {
            child.Dispose();
            MessageBox.Show(ex.Message, "Cannot open editor");
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (allowClose || e.CloseReason != CloseReason.UserClosing) return;
        if (editors.Count > 0)
        {
            e.Cancel = true;
            editors.First().Activate();
            MessageBox.Show("Close the open message windows before exiting LiteMail.", "LiteMail");
        }
        else if (view.Source?.AbsoluteUri == Composer)
        {
            // Route the title-bar close through the browser's unsaved changes check.
            e.Cancel = true;
            _ = view.ExecuteScriptAsync("window.close()");
        }
    }
}

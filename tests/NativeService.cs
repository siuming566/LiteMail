using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;

internal sealed partial class MailWindow
{
    static async Task TestService(MailWindow main, DirectoryInfo profile)
    {
        try
        {
            using var invalid = await MailService.Open(["--remote", "http://example.test"]);
            throw new Exception("Plain HTTP remote accepted.");
        }
        catch (ArgumentException) { }

        // Independent process ownership is simulated by an already-bound listener.
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        server.MapGet("/health", (string? challenge) => Results.Ok(new
        {
            mode = "service",
            proof = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key),
                Encoding.UTF8.GetBytes(challenge ?? "")))
        }));
        server.Use(async (context, next) =>
        {
            if (context.Request.Path != "/health" && context.Request.Headers.Authorization != "Bearer " + key)
                context.Response.StatusCode = 401;
            else await next(context);
        });
        server.MapGet("/api/v1/arrivals", () => Results.Ok(new { count = 2, sender = "Test", subject = "中文" }));
        server.MapGet("/api/v1/accounts", () => Results.Ok(new[] {
            new { id = "demo", email = "native@example.test", name = "Fixture", provider = "test",
                enabled = true, unread = 0, folders = Array.Empty<string>() }
        }));
        var sample = new {
            id="notice", account="demo", folder="Inbox", name="Newsletter", from="sender@example.test",
            to="native@example.test", cc="test@example.test", date=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            subject="News", files=Array.Empty<string>(), revision=0,
            html="<style>td{padding:12px}</style><table><tr><td>中文測試</td></tr></table><img src='https://tracker.invalid/pixel'>"
        };
        server.MapGet("/api/v1/messages", () => Results.Ok(new { messages = new[] {sample}, more = false }));
        server.MapGet("/api/v1/messages/notice", () => Results.Ok(sample));
        server.MapGet("/api/v1/outbox", () => Results.Ok(Array.Empty<string>()));
        server.MapGet("/api/v1/ai/catalog", () => Results.Ok(new {
            connections = new[] { new { id = "builtin-codex", kind = "codex", name = "Codex CLI", enabled = true, revision = 1, status = "ready" } },
            entries = new[] { new { connectionId = "builtin-codex", familyId = "gpt-6.1-terra", displayName = "Terra", efforts = new[] { "low", "medium" } } },
            aliases = Array.Empty<object>()
        }));
        server.MapPost("/api/v1/ai/edit", (string connectionId, string familyId, string effort, int connectionRevision) =>
            connectionId == "builtin-codex" && familyId == "gpt-6.1-terra" && effort == "medium" && connectionRevision == 1
                ? Results.Ok(new { edit = new { subject = "Native AI test", bodyHtml = "<b>Draft</b>" },
                    usage = new { input = 2000, cached = 1000, output = 120, reasoning = 30 } })
                : Results.BadRequest());
        server.MapGet("/api/v1/bytes", () => Results.Bytes(new byte[1048589]));
        server.MapPut("/api/v1/echo", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            return Results.Ok(new { field = form["field"].ToString(), size = form.Files.Single().Length });
        });
        await server.StartAsync();
        Environment.SetEnvironmentVariable("LITEMAIL_PORT", new Uri(server.Urls.Single()).Port.ToString());
        Environment.SetEnvironmentVariable("LITEMAIL_DATA_DIR", profile.FullName);
        Environment.SetEnvironmentVariable("LITEMAIL_TOKEN", "wrong-test-key");
        try
        {
            using var rejected = await MailService.Open(["--local"]);
            throw new Exception("Unverified service accepted.");
        }
        catch (InvalidOperationException) { }

        Environment.SetEnvironmentVariable("LITEMAIL_TOKEN", key);
        using var service = await MailService.Open([]);
        var startup = new TaskCompletionSource<MailService?>();
        await MailService.Attach(main.view.CoreWebView2, true, () => startup.Task);
        if (await service!.Arrivals(default) != new MailService.Arrival(2, "Test", "中文"))
            throw new Exception("Notification preview failed");
        using (var window = new MailWindow(new Size(680, 550)) { Opacity = 0 })
        {
            window.RememberPlacement(Path.Combine(profile.FullName, "tray.json"));
            var name = @"Local\LiteMail.Test." + Guid.NewGuid();
            using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            window.ListenForActivation(activation);
            window.Show();
            window.EnableTray(service);
            window.WindowState = FormWindowState.Maximized;
            window.WindowState = FormWindowState.Minimized;
            if (window.Visible) throw new Exception("Minimize to tray failed");
            using var second = new EventWaitHandle(false, EventResetMode.AutoReset, name, out var first);
            if (first) throw new Exception("Second launch failed to find the first instance");
            second.Set();
            for (var i = 0; i < 40 && !window.Visible; i++) await Task.Delay(50);
            if (!window.Visible || window.WindowState != FormWindowState.Maximized)
                throw new Exception("Restoring from tray failed");
            window.Close();
        }
        Console.WriteLine("Verified tray minimize, restore and authenticated notification preview.");
        var themeFile = Path.Combine(profile.FullName, "native.theme");
        main.RestoreTheme(themeFile);
        await main.view.ExecuteScriptAsync("localStorage.setItem('theme', 'dark')");
        main.view.Reload();
        await Smoke.WaitFor(main, "document.querySelector('[role=status]')?.textContent.includes('Opening mailbox')");
        for (var i = 0; i < 40 && !main.darkTitle; i++) await Task.Delay(50);
        if (!main.darkTitle) throw new Exception("Saved dark title theme was not applied during startup.");
        using (var fresh = new MailWindow(new Size(680, 550)))
        {
            fresh.RestoreTheme(themeFile);
            if (!fresh.darkTitle) throw new Exception("Native window did not restore dark theme before WebView2 initialization.");
        }
        startup.SetResult(service);
        await Smoke.WaitFor(main, "window.liteMailAuthorized && !!document.querySelector('.split button')");
        await main.view.ExecuteScriptAsync("document.querySelector('[title=\"Use light theme\"]').click()");
        for (var i = 0; i < 40 && main.darkTitle; i++) await Task.Delay(50);
        if (main.darkTitle || File.ReadAllText(themeFile) != "light")
            throw new Exception("Light title theme was not delivered and saved.");
        if (main.view.DefaultBackgroundColor.ToArgb() != SystemColors.Window.ToArgb())
            throw new Exception("The WebView retained its dark startup background.");
        await Smoke.WaitFor(main, "getComputedStyle(document.documentElement).backgroundColor === 'rgb(255, 255, 255)'");
        await Smoke.WaitFor(main, """
            document.querySelectorAll('.address-row').length===2 &&
            document.querySelector('iframe.mail-document')?.contentDocument?.querySelector('td')?.textContent==='中文測試'
            """);
        await Smoke.WaitFor(main, """
            ['.title strong', '.row strong', '.person strong'].every(selector => {
                const label = document.querySelector(selector);
                return label && getComputedStyle(label).color === 'rgb(0, 0, 0)';
            })
            """);
        await Smoke.WaitFor(main, """
            (() => {
              const doc=document.querySelector('iframe.mail-document').contentDocument;
              const style=doc.defaultView.getComputedStyle(doc.querySelector('td'));
              return style.borderTopWidth==='0px' && style.paddingTop==='12px' && !doc.querySelector('img[src]');
            })()
            """);
        await main.view.ExecuteScriptAsync("""
            (async () => {
              const data = new FormData();
              data.append('field', 'test');
              data.append('file', new File(['hello'], 'test.txt'));
              const echo = await fetch('/api/v1/echo', {method:'PUT', body:data}).then(r => r.json());
              const bytes = await fetch('/api/v1/bytes').then(r => r.arrayBuffer());
              window.proxyPassed = echo.field === 'test' && echo.size === 5 && bytes.byteLength === 1048589;
            })()
            """);
        await Smoke.WaitFor(main, "window.proxyPassed");
        await main.view.ExecuteScriptAsync("document.querySelector('.split button').click()");
        for (int i = 0; i < 40 && main.editors.Count == 0; i++) await Task.Delay(100);
        var popup = main.editors.Single();
        await Smoke.WaitFor(popup, "!!document.querySelector('.editor')");
        await popup.view.ExecuteScriptAsync("document.querySelector('button[title=\"AI Assist (Ctrl+K)\"]:enabled').click()");
        await Smoke.WaitFor(popup, "document.querySelector('.assist textarea[name=instruction]')?.rows === 5 && document.querySelector('.assist .ai-picker-trigger-label')?.textContent === 'Terra' && !!document.querySelector('.assist .ai-effort-select:enabled')");
        await popup.view.ExecuteScriptAsync("""
            const effort = document.querySelector('.assist select[aria-label="Reasoning effort"]');
            effort.value = 'medium';
            effort.dispatchEvent(new Event('change', { bubbles: true }));
            """);
        await popup.view.ExecuteScriptAsync("""
            document.querySelector('.assist textarea[name=instruction]').value = 'Draft a message';
            document.querySelector('.assist').requestSubmit();
            """);
        await Smoke.WaitFor(popup, "document.querySelector('[aria-label=Subject]').value === 'Native AI test' && document.querySelector('.editor b')?.textContent === 'Draft'");
        await popup.view.ExecuteScriptAsync("document.querySelector('.editor').dispatchEvent(new KeyboardEvent('keydown', { key:'z', ctrlKey:true, bubbles:true }))");
        await Smoke.WaitFor(popup, "!document.querySelector('[aria-label=Subject]').value && !document.querySelector('.editor').innerText.trim()");
        await Smoke.WaitFor(popup, "document.querySelector('footer .ai-last')?.textContent.includes('2,120 tokens')");
        Console.WriteLine("Verified desktop AI Assist, edit, token count and undo.");
        popup.Close();
        await server.StopAsync();
        Console.WriteLine("Verified local service proof, authorization, multipart, large response and editor.");
    }
}

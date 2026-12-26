using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.WebView2.Core;

internal sealed partial class MailWindow
{
    static readonly HashSet<string> Extensions = [
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "rtf",
        "png", "jpg", "jpeg", "gif", "bmp", "webp", "avif", "heic", "tif", "tiff",
        "txt", "csv", "log", "md", "json", "mp3", "wav", "m4a", "mp4", "mov", "m4v", "avi"
    ];
    readonly HashSet<string> previewFiles = [];

    async Task LoadMailbox()
    {
        var extensions = System.Text.Json.JsonSerializer.Serialize(Extensions);
        await view.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync("window.liteMailExtensions = " + extensions);
        view.CoreWebView2.Navigate(Home + "index.html");
    }

    DirectoryInfo? previews;
    Action<ProcessStartInfo> launchAttachment = start => Process.Start(start);

    [DllImport("Shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int AssocQueryString(uint flags, uint query, string association,
        string verb, StringBuilder output, ref uint length);

    static string DefaultBrowser()
    {
        const uint IsProtocol = 0x1000, Executable = 2;
        uint size = 32768;
        var path = new StringBuilder((int)size);
        if (AssocQueryString(IsProtocol, Executable, "https", "open", path, ref size) != 0 ||
            !File.Exists(path.ToString()))
            throw new InvalidOperationException("Windows could not locate the default web browser.");
        return path.ToString();
    }

    void OpenAttachment(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Home + "index.html") return;
        try
        {
            string data = e.TryGetWebMessageAsString();
            if (data is "theme:dark" or "theme:light")
            {
                SetTitleTheme(data == "theme:dark");
                return;
            }
            if (data.StartsWith("unread:", StringComparison.Ordinal) &&
                int.TryParse(data.AsSpan(7), out var unread) && unread >= 0)
            {
                SetUnreadBadge(unread);
                return;
            }
            if (data.StartsWith("export:", StringComparison.Ordinal))
            {
                // File pickers and OLE drag loops must start outside WebView2 callbacks.
                BeginInvoke(() => ExportAttachment(data[7..]));
                return;
            }
            if (!data.StartsWith("open:", StringComparison.Ordinal)) return;
            var separator = data.IndexOf(':', 5);
            if (separator < 6 || separator > 10) return;
            var extension = data[5..separator];
            if (!Extensions.Contains(extension)) return;
            byte[] bytes = Convert.FromBase64String(data[(separator + 1)..]);
            if (bytes.Length > 64 * 1024 * 1024) return;
            if (extension == "pdf" && !bytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidDataException("The attachment has no PDF header.");

            // Never pass a sender-supplied filename or command to the Windows shell.
            previews ??= Directory.CreateTempSubdirectory("LiteMail-");
            var path = Path.Combine(previews.FullName, Convert.ToHexString(SHA256.HashData(bytes)) + "." + extension);
            if (!previewFiles.Contains(path))
            {
                File.WriteAllBytes(path, bytes);
                File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
                File.SetAttributes(path, FileAttributes.ReadOnly);
                previewFiles.Add(path);
            }

            if (extension == "pdf")
            {
                var start = new ProcessStartInfo(DefaultBrowser()) { UseShellExecute = false };
                start.ArgumentList.Add(new Uri(path).AbsoluteUri);
                launchAttachment(start);
            }
            else
            {
                launchAttachment(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open" });
            }
        }
        catch (Exception ex)
        {
            BeginInvoke(() => MessageBox.Show(this, ex.Message + " Try Save As.", "Cannot open attachment"));
        }
    }

    void ClearPreviews()
    {
        if (previews == null) return;
        try
        {
            foreach (var path in previewFiles)
            {
                try
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                catch (IOException) { /* Still open in the associated application. */ }
                catch (UnauthorizedAccessException) { }
            }
            previews.Delete();
        }
        catch (IOException) { /* The browser may still have the file open. */ }
        catch (UnauthorizedAccessException) { }
    }
}

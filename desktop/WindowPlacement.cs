using System.Text.Json;

internal sealed partial class MailWindow
{
    record Placement(Rectangle Bounds, bool Maximized, bool Notifications = true, bool MinimizeToTray = true);
    bool maximized;
    bool notifications = true;
    bool minimizeToTray = true;

    void RememberPlacement(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Placement>(File.ReadAllText(path)) is { } saved
                && saved.Bounds.Width >= MinimumSize.Width && saved.Bounds.Height >= MinimumSize.Height)
            {
                var area = Screen.FromRectangle(saved.Bounds).WorkingArea;
                var width = Math.Min(area.Width, saved.Bounds.Width);
                var height = Math.Min(area.Height, saved.Bounds.Height);
                StartPosition = FormStartPosition.Manual;
                Bounds = new Rectangle(Math.Clamp(saved.Bounds.X, area.Left, area.Right - width),
                    Math.Clamp(saved.Bounds.Y, area.Top, area.Bottom - height), width, height);
                maximized = saved.Maximized;
                notifications = saved.Notifications;
                minimizeToTray = saved.MinimizeToTray;
                if (maximized) WindowState = FormWindowState.Maximized;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        Resize += (_, _) =>
        {
            if (WindowState != FormWindowState.Minimized)
                maximized = WindowState == FormWindowState.Maximized;
        };
        FormClosed += (_, _) =>
        {
            var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Placement(bounds, maximized, notifications, minimizeToTray)));
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}

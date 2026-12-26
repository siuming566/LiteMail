using System.Text.Json;

internal sealed partial class MailWindow
{
    // Only Windows chooses destination paths. The page supplies leaf names and file contents.
    sealed record ExportRequest(string Id, string Action, string? Value);
    string? exportId;
    string? exportFolder;
    FileStream? output;
    bool dragging;
    Func<string?> chooseFolder = null!;
    Action<DataObject> startDrag = null!;

    string? PickFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Save all attachments", UseDescriptionForTitle = true };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.SelectedPath : null;
    }

    static FileStream CreateOutput(string folder, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' ') || name.Length > 230)
            throw new InvalidDataException("Invalid attachment name.");
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (int i = 0; ; i++)
        {
            var path = Path.Combine(folder, i == 0 ? name : $"{stem} ({i}){extension}");
            try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { }
        }
    }

    void ResetExport()
    {
        if (output != null)
        {
            var path = output.Name;
            output.Dispose();
            output = null;
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        if (dragging && exportFolder != null)
        {
            try { Directory.Delete(exportFolder); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        exportFolder = exportId = null;
        dragging = false;
    }

    void ExportAttachment(string json)
    {
        ExportRequest? request;
        try { request = JsonSerializer.Deserialize<ExportRequest>(json); }
        catch (JsonException) { return; }
        if (request == null || !Guid.TryParse(request.Id, out _)) return;
        void Reply(string result) => view.CoreWebView2.PostWebMessageAsJson(
            JsonSerializer.Serialize(new { id = request.Id, result }));
        try
        {
            if (request.Action is "drag" or "save")
            {
                if (exportId != null) { Reply("busy"); return; }
                exportId = request.Id;
                dragging = request.Action == "drag";
                exportFolder = dragging ? Directory.CreateTempSubdirectory("LiteMail-drag-").FullName : chooseFolder();
                if (exportFolder == null) { ResetExport(); Reply("cancel"); return; }
            }
            else if (request.Id != exportId || exportFolder == null) { Reply("inactive"); return; }
            else switch (request.Action)
            {
                case "file" when output == null:
                    output = CreateOutput(exportFolder, request.Value!);
                    break;
                case "chunk" when output != null:
                    output.Write(Convert.FromBase64String(request.Value!));
                    break;
                case "end" when output != null:
                    var path = output.Name;
                    output.Dispose();
                    // Carry the attachment's Internet zone into Explorer on NTFS.
                    try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
                    catch (IOException) when (!dragging && !File.Exists(path + ":Zone.Identifier")) { }
                    output = null;
                    if (dragging)
                    {
                        try
                        {
                            var files = new DataObject();
                            files.SetData(DataFormats.FileDrop, new[] { path });
                            startDrag(files);
                        }
                        finally
                        {
                            File.Delete(path);
                            ResetExport();
                        }
                    }
                    break;
                case "finish":
                case "abort":
                    ResetExport();
                    break;
                default: throw new InvalidDataException();
            }
            Reply("ok");
        }
        catch (Exception)
        {
            ResetExport();
            Reply("error");
        }
    }
}

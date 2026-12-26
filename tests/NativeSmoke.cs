internal sealed partial class MailWindow
{
    internal static class Smoke
    {
        [STAThread]
        static void Main()
        {
            ApplicationConfiguration.Initialize();
            using var main = new MailWindow(new Size(1260, 850)) { Opacity = 0 };
            main.Shown += async (_, _) =>
            {
                try
                {
                    var taskbar = (ITaskbarList3)new TaskbarList();
                    try
                    {
                        taskbar.HrInit();
                        taskbar.SetOverlayIcon(main.Handle, IntPtr.Zero, "No unread messages");
                    }
                    finally { System.Runtime.InteropServices.Marshal.ReleaseComObject(taskbar); }
                    Console.WriteLine("Verified Windows taskbar overlay interface.");
                    var profile = Directory.CreateTempSubdirectory("LiteMail-test-");
                    var placementPath = Path.Combine(profile.FullName, "window.json");
                    File.WriteAllText(placementPath, "invalid");
                    var area = Screen.PrimaryScreen!.WorkingArea;
                    var bounds = new Rectangle(area.X + 14, area.Y + 12, 610, 535);
                    using (var first = new MailWindow(bounds.Size) { Opacity = 0 })
                    {
                        first.RememberPlacement(placementPath);
                        first.Show();
                        first.Bounds = bounds;
                        first.WindowState = FormWindowState.Maximized;
                        first.Close();
                    }
                    using (var next = new MailWindow(new Size(700, 600)) { Opacity = 0 })
                    {
                        next.RememberPlacement(placementPath);
                        next.Show();
                        if (next.WindowState != FormWindowState.Maximized) throw new Exception("Maximized state lost");
                        next.WindowState = FormWindowState.Normal;
                        if (next.Bounds != bounds) throw new Exception($"Window moved from {bounds} to {next.Bounds}");
                        next.Close();
                    }
                    Console.WriteLine("Verified saved window position, size and maximized state.");
                    var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, profile.FullName);
                    await main.Initialize(env);
                    await main.LoadMailbox();
                    await WaitFor(main, "!!document.querySelector('.split button')");
                    await WaitFor(main, "typeof window.showSaveFilePicker === 'function'");
                    var destination = profile.CreateSubdirectory("saved");
                    main.chooseFolder = () => destination.FullName;
                    var original = Path.Combine(destination.FullName, "Project report.pdf");
                    File.WriteAllText(original, "existing");
                    await main.view.ExecuteScriptAsync("document.querySelector('.save-all').click()");
                    await WaitFor(main, "document.querySelector('footer').innerText.includes('Saved 1 attachment')");
                    var copy = Path.Combine(destination.FullName, "Project report (1).pdf");
                    if (File.ReadAllText(original) != "existing" || !File.ReadAllText(copy).StartsWith("%PDF-"))
                        throw new Exception("Save all overwrote or lost data");
                    bool dropped = false;
                    main.startDrag = data =>
                    {
                        if (!data.TryGetData<string[]>(DataFormats.FileDrop, out var files)) return;
                        dropped = Path.GetFileName(files.Single()) == "Project report.pdf"
                            && File.ReadAllBytes(files[0]).SequenceEqual(File.ReadAllBytes(copy));
                    };
                    await main.view.ExecuteScriptAsync("document.querySelector('.open-file').scrollIntoView({block:'center'})");
                    var point = await main.view.ExecuteScriptAsync("(()=>{const {x,y}=document.querySelector('.open-file').getBoundingClientRect();return [x+10,y+10]})()");
                    var xy = System.Text.Json.JsonSerializer.Deserialize<double[]>(point)!;
                    async Task Mouse(string type, int offset, int buttons)
                    {
                        var args = new { type, x=xy[0]+offset, y=xy[1], button="left", buttons, clickCount=1 };
                        await main.view.CoreWebView2.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", System.Text.Json.JsonSerializer.Serialize(args));
                    }
                    await Mouse("mousePressed",0,1);
                    await Mouse("mouseMoved",20,1);
                    for(int i=0;i<40 && !dropped;i++) await Task.Delay(50);
                    await Mouse("mouseReleased",20,0);
                    if (!dropped) throw new Exception("Windows file drop payload missing");
                    Console.WriteLine("Verified drag gesture, FileDrop data and folder export without overwrite.");
                    var opened = new List<string>();
                    Console.WriteLine("Browser: " + DefaultBrowser());
                    main.launchAttachment = start => opened.Add(start.UseShellExecute && start.Verb == "open"
                        ? start.FileName : new Uri(start.ArgumentList.Single()).LocalPath);
                    int downloads = 0;
                    main.view.CoreWebView2.DownloadStarting += (_, e) => { downloads++; e.Cancel = true; };
                    for (int i=0; i<2; i++)
                    {
                        await main.view.ExecuteScriptAsync("document.querySelector('.open-file').click()");
                        for(int n=0;n<40 && opened.Count<=i;n++) await Task.Delay(100);
                    }
                    if (opened.Count != 2 || opened[0]!=opened[1] || !File.ReadAllText(opened[0]).StartsWith("%PDF-"))
                        throw new Exception("PDF browser handoff failed");
                    foreach (var extension in new[] { "docx", "xlsx", "png", "txt" })
                    {
                        var count = opened.Count;
                        await main.view.ExecuteScriptAsync($"chrome.webview.postMessage('open:{extension}:SGVsbG8=')");
                        for(int n=0;n<40 && opened.Count==count;n++) await Task.Delay(50);
                        var path = opened.Last();
                        if (opened.Count != count+1 || Path.GetExtension(path) != "."+extension ||
                            File.ReadAllText(path)!="Hello" || !File.ReadAllText(path+":Zone.Identifier").Contains("ZoneId=3"))
                            throw new Exception("Windows association handoff failed: " + extension);
                    }
                    await main.view.ExecuteScriptAsync("chrome.webview.postMessage('open:exe:SGVsbG8=')");
                    await Task.Delay(200);
                    if (opened.Count != 6) throw new Exception("Unexpected app launch");
                    Console.WriteLine("Verified Windows document, spreadsheet, image and text handoffs.");
                    if (downloads != 0) throw new Exception("Preview triggered a download");
                    Console.WriteLine("Verified two browser handoffs with one PDF and no downloads.");
                    await main.view.ExecuteScriptAsync("document.querySelector('.split button').click()");
                    for (int i=0; i<40 && main.editors.Count==0; i++) await Task.Delay(100);
                    var popup = main.editors.Single();
                    await WaitFor(popup,"!!document.querySelector('.editor')");
                    await popup.view.ExecuteScriptAsync("const transfer=new DataTransfer(); transfer.items.add(new File(['demo'],'test.XLSX')); transfer.items.add(new File(['duplicate'],'test.XLSX')); transfer.items.add(new File([new Uint8Array(1048580)],'large.bin')); document.querySelector('.compose').dispatchEvent(new DragEvent('drop',{bubbles:true,dataTransfer:transfer}))");
                    await WaitFor(popup,"!!document.querySelector('.files button')");
                    await popup.view.ExecuteScriptAsync("document.querySelector('.editor').focus(); document.execCommand('insertText',false,'Native draft test'); document.querySelector('.commands button:nth-child(2)').click()");
                    await WaitFor(main,"document.querySelector('.body')?.innerText.includes('Native draft test')");
                    await main.view.ExecuteScriptAsync("document.querySelector('.save-all').click()");
                    await WaitFor(main,"document.querySelector('footer').innerText.includes('Saved 3 attachments')");
                    if (File.ReadAllText(Path.Combine(destination.FullName, "test.XLSX")) != "demo" ||
                        File.ReadAllText(Path.Combine(destination.FullName, "test (1).XLSX")) != "duplicate" ||
                        new FileInfo(Path.Combine(destination.FullName, "large.bin")).Length != 1048580)
                        throw new Exception("Batch export failed");
                    await main.view.ExecuteScriptAsync("document.querySelector('.open-file').click()");
                    await Task.Delay(500);
                    if (opened.Count != 7 || !opened.Last().EndsWith(".xlsx") || File.ReadAllText(opened.Last()) != "demo")
                        throw new Exception("Attachment click did not reach the Windows handler");
                    if (main.editors.Count != 0) throw new Exception("Editor did not close");
                    await main.view.ExecuteScriptAsync("document.querySelector('.split button').click()");
                    for (int i=0; i<40 && main.editors.Count==0; i++) await Task.Delay(100);
                    var second = main.editors.Single();
                    await WaitFor(second,"!!document.querySelector('.editor')");
                    second.Close();
                    await Task.Delay(600);
                    if (main.editors.Count != 0) throw new Exception("Title bar close failed");
                    Console.WriteLine("Native editor opened, saved a draft and closed.");
                    await TestService(main, profile);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    Environment.ExitCode = 1;
                }
                finally
                {
                    main.allowClose = true;
                    main.Close();
                }
            };
            Application.Run(main);
        }

        internal static async Task WaitFor(MailWindow window, string condition)
        {
            for(int i=0; i<50; i++)
            {
                await Task.Delay(100);
                if(await window.view.ExecuteScriptAsync(condition)=="true") return;
            }
            throw new Exception(condition + " failed at " + window.view.Source + " " + await window.view.ExecuteScriptAsync("document.body.innerText.slice(0,120)"));
        }
    }
}

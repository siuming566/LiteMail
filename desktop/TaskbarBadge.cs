using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

internal sealed partial class MailWindow
{
    [ComImport, Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    class TaskbarList { }

    [ComImport, Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, int state);
        void RegisterTab(IntPtr tab, IntPtr mdi);
        void UnregisterTab(IntPtr tab);
        void SetTabOrder(IntPtr tab, IntPtr insertBefore);
        void SetTabActive(IntPtr tab, IntPtr mdi, uint reserved);
        void ThumbBarAddButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarUpdateButtons(IntPtr hwnd, uint count, IntPtr buttons);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr imageList);
        void SetOverlayIcon(IntPtr hwnd, IntPtr icon, [MarshalAs(UnmanagedType.LPWStr)] string description);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    static readonly uint TaskbarButtonCreated = RegisterWindowMessage("TaskbarButtonCreated");
    int? unreadBadge;

    void SetUnreadBadge(int count)
    {
        unreadBadge = Math.Max(0, count);
        UpdateUnreadBadge();
    }

    void UpdateUnreadBadge()
    {
        if (!IsHandleCreated || unreadBadge is not int count) return;
        IntPtr icon = IntPtr.Zero;
        ITaskbarList3? taskbar = null;
        try
        {
            if (count > 0)
            {
                using var image = new Bitmap(32, 32);
                using var graphics = Graphics.FromImage(image);
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                using var background = new SolidBrush(Color.FromArgb(210, 43, 50));
                graphics.FillEllipse(background, 0, 0, 31, 31);
                var text = count > 99 ? "99+" : count.ToString();
                using var font = new FontFamily("Arial");
                using var glyph = new GraphicsPath();
                glyph.AddString(text, font, (int)FontStyle.Bold, 28, PointF.Empty, StringFormat.GenericTypographic);
                var bounds = glyph.GetBounds();
                var scale = Math.Min(24f / bounds.Width, 23f / bounds.Height);
                using var transform = new Matrix();
                transform.Translate(16, 16);
                transform.Scale(scale, scale);
                transform.Translate(-bounds.Left - bounds.Width / 2, -bounds.Top - bounds.Height / 2);
                glyph.Transform(transform);
                graphics.FillPath(Brushes.White, glyph);
                icon = image.GetHicon();
            }
            taskbar = (ITaskbarList3)new TaskbarList();
            taskbar.HrInit();
            taskbar.SetOverlayIcon(Handle, icon, count == 1 ? "1 unread message" : $"{count} unread messages");
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        { /* The taskbar may be restarting or unavailable. */ }
        finally
        {
            if (icon != IntPtr.Zero) DestroyIcon(icon);
            if (taskbar != null) Marshal.ReleaseComObject(taskbar);
        }
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if ((uint)message.Msg == TaskbarButtonCreated) UpdateUnreadBadge();
    }
}

// DshSessionBar — top-of-desktop overlay showing live DeepSeek Harness sessions.
// Single-instance WinForms window; reads %USERPROFILE%\.dsh\session-bar\state-*.json.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace DshSessionBar
{
    internal sealed class Chip
    {
        public string Id = "";
        public string ShortTitle = "";
        public string State = "stopped";
        public int Order = 0;
    }

    internal sealed class BarForm : Form
    {
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        private readonly string stateDir;
        private readonly string pidFile;
        private readonly JavaScriptSerializer serializer = new JavaScriptSerializer();
        private readonly System.Windows.Forms.Timer timer;
        private readonly System.Windows.Forms.Timer blinkTimer;
        private float scale = 1f;
        private int barHeight = 30;
        private Font brandFont;
        private Font chipFont;
        private Font emptyFont;

        private List<Chip> chips = new List<Chip>();
        private int visibleCount = 0;
        private int hiddenCount = 0;
        private string signature = "\u0000";
        private DateTime startedUtc = DateTime.UtcNow;
        private DateTime lastFreshUtc = DateTime.MinValue;
        private DateTime lastPidWriteUtc = DateTime.MinValue;
        private bool hidden = true;
        private bool showAllowed = false;
        private bool blinkBright = true;

        public BarForm(string dir)
        {
            stateDir = dir;
            pidFile = Path.Combine(stateDir, "bar.pid");

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(8, 14, 28);
            Opacity = 0.96;
            DoubleBuffered = true;
            AutoScaleMode = AutoScaleMode.None;
            Text = "DSH Sessions";
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.ResizeRedraw,
                true);

            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                {
                    scale = g.DpiX / 96f;
                }
            }
            catch
            {
                scale = 1f;
            }
            if (scale < 1f) scale = 1f;

            barHeight = (int)Math.Round(44 * scale);
            brandFont = new Font("Segoe UI", 13.5f * scale, FontStyle.Bold, GraphicsUnit.Point);
            chipFont = new Font("Microsoft YaHei UI", 12.5f * scale, FontStyle.Bold, GraphicsUnit.Point);
            emptyFont = new Font("Microsoft YaHei UI", 12.5f * scale, FontStyle.Regular, GraphicsUnit.Point);

            LayoutBar();
            TouchPid();

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 400;
            timer.Tick += OnTick;
            timer.Start();

            // Yellow (interactive) dots flash once per second: bright for 500ms,
            // dim for 500ms. Only repaints while a visible interactive chip exists.
            blinkTimer = new System.Windows.Forms.Timer();
            blinkTimer.Interval = 500;
            blinkTimer.Tick += OnBlink;
            blinkTimer.Start();
        }

        private bool HasVisibleInteractive()
        {
            for (int i = 0; i < visibleCount && i < chips.Count; i++)
            {
                if (chips[i].State == "interactive") return true;
            }
            return false;
        }

        private void OnBlink(object sender, EventArgs e)
        {
            if (!Visible || !HasVisibleInteractive()) return;
            blinkBright = !blinkBright;
            Invalidate();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TRANSPARENT
                cp.ExStyle |= 0x00000080 | 0x08000000 | 0x00000020;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override void SetVisibleCore(bool value)
        {
            // Stay hidden until there is at least one active session to show.
            if (value && !showAllowed) return;
            base.SetVisibleCore(value);
        }

        private void ApplyTopmost()
        {
            try
            {
                if (IsHandleCreated)
                {
                    SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                        SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
            }
            catch
            {
                /* ignore */
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyTopmost();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) ApplyTopmost();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            ApplyTopmost();
        }

        private static long EpochMs(DateTime utc)
        {
            return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private static long ToLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return 0;
            try
            {
                return Convert.ToInt64(v);
            }
            catch
            {
                return 0;
            }
        }

        private static string ToStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return "";
            try
            {
                return Convert.ToString(v) ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static int StatePriority(string state)
        {
            if (state == "interactive") return 0;
            if (state == "running") return 1;
            if (state == "stopped") return 2;
            return 3;
        }

        private static Color StateColor(string state)
        {
            if (state == "running") return Color.FromArgb(0, 235, 120);
            if (state == "interactive") return Color.FromArgb(255, 196, 0);
            return Color.FromArgb(255, 70, 70);
        }

        private static Region RoundedRegion(int w, int h)
        {
            int r = Math.Min(h, w);
            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddArc(0, 0, r, r, 180, 90);
                path.AddArc(w - r, 0, r, r, 270, 90);
                path.AddArc(w - r, h - r, r, r, 0, 90);
                path.AddArc(0, h - r, r, r, 90, 90);
                path.CloseFigure();
                return new Region(path);
            }
        }

        private void TouchPid()
        {
            try
            {
                DateTime now = DateTime.UtcNow;
                if (lastPidWriteUtc != DateTime.MinValue &&
                    (now - lastPidWriteUtc).TotalMilliseconds < 900)
                {
                    return;
                }
                lastPidWriteUtc = now;
                File.WriteAllText(
                    pidFile,
                    Process.GetCurrentProcess().Id.ToString() + "\n" + EpochMs(now).ToString());
            }
            catch
            {
                /* transient IO error */
            }
        }

        private void LayoutBar()
        {
            int pad = (int)Math.Round(18 * scale);
            int gapBrand = (int)Math.Round(12 * scale);
            int divW = 1;
            int gapAfterDiv = (int)Math.Round(14 * scale);
            int dot = (int)Math.Round(12 * scale);
            int gapDotText = (int)Math.Round(8 * scale);
            int chipGap = (int)Math.Round(20 * scale);

            Size brandSize = TextRenderer.MeasureText(
                "DSH", brandFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            int fixedLeft = pad + brandSize.Width + gapBrand + divW + gapAfterDiv;
            int maxW = (int)(Screen.PrimaryScreen.Bounds.Width * 0.92);
            int w = fixedLeft;
            int count = 0;

            if (chips.Count == 0)
            {
                Size es = TextRenderer.MeasureText(
                    "暂无会话", emptyFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                w += es.Width + pad;
            }
            else
            {
                for (int i = 0; i < chips.Count; i++)
                {
                    Size cs = TextRenderer.MeasureText(
                        chips[i].ShortTitle, chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                    int cw = dot + gapDotText + cs.Width;
                    int add = (i == 0 ? 0 : chipGap) + cw;
                    if (w + add + pad > maxW) break;
                    w += add;
                    count++;
                }
                hiddenCount = chips.Count - count;
                if (hiddenCount > 0)
                {
                    Size hs = TextRenderer.MeasureText(
                        "+" + hiddenCount.ToString(), chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                    w += chipGap + hs.Width;
                }
                w += pad;
            }
            visibleCount = count;

            int h = barHeight;
            Rectangle b = Screen.PrimaryScreen.Bounds;
            int x = b.Left + (b.Width - w) / 2;
            bool anyInteractive = false;
            for (int i = 0; i < chips.Count; i++)
            {
                if (chips[i].State == "interactive")
                {
                    anyInteractive = true;
                    break;
                }
            }
            // While any session is waiting for user interaction, move the whole bar
            // to the middle of the screen; return to the top once it is resolved.
            int y = anyInteractive
                ? b.Top + (b.Height - h) / 2
                : b.Top + (int)Math.Round(6 * scale);

            if (Bounds.Width != w || Bounds.Height != h)
            {
                SetBounds(x, y, w, h);
                Region oldRegion = Region;
                Region = RoundedRegion(w, h);
                if (oldRegion != null) oldRegion.Dispose();
            }
            else if (Left != x || Top != y)
            {
                Location = new Point(x, y);
            }
            Invalidate();
        }

        private void OnTick(object sender, EventArgs e)
        {
            try
            {
                TouchPid();
                long nowMs = EpochMs(DateTime.UtcNow);
                bool anyFresh = false;
                Dictionary<string, Chip> union = new Dictionary<string, Chip>();

                if (Directory.Exists(stateDir))
                {
                    string[] files = Directory.GetFiles(stateDir, "state-*.json");
                    for (int i = 0; i < files.Length; i++)
                    {
                        string text;
                        try
                        {
                            text = File.ReadAllText(files[i]);
                        }
                        catch
                        {
                            continue;
                        }

                        Dictionary<string, object> root = null;
                        try
                        {
                            root = serializer.DeserializeObject(text) as Dictionary<string, object>;
                        }
                        catch
                        {
                            root = null;
                        }
                        if (root == null) continue;

                        long updatedAt = ToLong(root, "updatedAt");
                        if (updatedAt <= 0) continue;
                        if (nowMs - updatedAt > 5000 || updatedAt - nowMs > 60000) continue;

                        object[] arr = null;
                        object sessionsObj;
                        if (root.TryGetValue("sessions", out sessionsObj))
                        {
                            arr = sessionsObj as object[];
                        }
                        if (arr == null) continue;
                        anyFresh = true;

                        for (int j = 0; j < arr.Length; j++)
                        {
                            Dictionary<string, object> s = arr[j] as Dictionary<string, object>;
                            if (s == null) continue;
                            Chip c = new Chip();
                            c.Id = ToStr(s, "id");
                            c.ShortTitle = ToStr(s, "short");
                            c.State = ToStr(s, "state");
                            c.Order = (int)ToLong(s, "order");
                            if (c.Id.Length == 0 || c.ShortTitle.Length == 0) continue;
                            if (c.State != "running" && c.State != "interactive") continue;
                            union[c.Id] = c;
                        }
                    }
                }

                if (anyFresh)
                {
                    lastFreshUtc = DateTime.UtcNow;
                    List<Chip> list = new List<Chip>(union.Values);
                    list.Sort(CompareChips);

                    string sig = "";
                    for (int i = 0; i < list.Count; i++)
                    {
                        sig += list[i].Id + "\u0001" + list[i].ShortTitle + "\u0001" +
                               list[i].State + "\u0002";
                    }
                    if (sig != signature)
                    {
                        signature = sig;
                        chips = list;
                        if (chips.Count > 0) LayoutBar();
                    }
                    if (chips.Count > 0)
                    {
                        if (!Visible)
                        {
                            hidden = false;
                            showAllowed = true;
                            Show();
                        }
                    }
                    else if (Visible)
                    {
                        hidden = true;
                        Hide();
                    }
                }
                else
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    DateTime reference = lastFreshUtc == DateTime.MinValue ? startedUtc : lastFreshUtc;
                    double staleMs = (nowUtc - reference).TotalMilliseconds;
                    if (staleMs > 4000 && !hidden)
                    {
                        hidden = true;
                        Hide();
                    }
                    if (staleMs > 15000)
                    {
                        timer.Stop();
                        Close();
                    }
                }
            }
            catch
            {
                /* never let transient errors kill the overlay */
            }
        }

        private int CompareChips(Chip a, Chip b)
        {
            int pa = StatePriority(a.State);
            int pb = StatePriority(b.State);
            if (pa != pb) return pa - pb;
            if (a.Order != b.Order) return a.Order - b.Order;
            return string.Compare(a.ShortTitle, b.ShortTitle, StringComparison.Ordinal);
        }

        private static void DrawV(Graphics g, string text, Font font, Rectangle rect, Color color)
        {
            TextRenderer.DrawText(
                g, text, font, rect, color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            using (System.Drawing.Drawing2D.LinearGradientBrush bg =
                new System.Drawing.Drawing2D.LinearGradientBrush(
                    ClientRectangle,
                    Color.FromArgb(10, 16, 30),
                    Color.FromArgb(4, 8, 18),
                    90f))
            {
                g.FillRectangle(bg, ClientRectangle);
            }

            int h = ClientSize.Height;
            int midY = h / 2;
            int pad = (int)Math.Round(18 * scale);
            int x = pad;

            Size brandSize = TextRenderer.MeasureText(
                g, "DSH", brandFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            DrawV(g, "DSH", brandFont, new Rectangle(x, 0, brandSize.Width + 2, h),
                Color.FromArgb(110, 190, 255));
            x += brandSize.Width + (int)Math.Round(12 * scale);

            using (Pen pen = new Pen(Color.FromArgb(80, 105, 140), Math.Max(1f, scale)))
            {
                g.DrawLine(pen, x + 0.5f, (int)Math.Round(h * 0.25), x + 0.5f, (int)Math.Round(h * 0.75));
            }
            x += 1 + (int)Math.Round(14 * scale);

            int dot = (int)Math.Round(12 * scale);
            int gapDotText = (int)Math.Round(8 * scale);
            int chipGap = (int)Math.Round(20 * scale);

            if (chips.Count == 0)
            {
                Size es = TextRenderer.MeasureText(
                    g, "暂无会话", emptyFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                DrawV(g, "暂无会话", emptyFont, new Rectangle(x, 0, es.Width + 2, h),
                    Color.FromArgb(148, 163, 184));
                return;
            }

            for (int i = 0; i < visibleCount && i < chips.Count; i++)
            {
                Chip c = chips[i];
                Color col = StateColor(c.State);
                if (c.State == "interactive" && !blinkBright)
                {
                    // Dim phase of the 1 Hz yellow flash.
                    using (SolidBrush dim = new SolidBrush(Color.FromArgb(70, col)))
                    {
                        g.FillEllipse(dim, x, midY - dot / 2f, dot, dot);
                    }
                }
                else
                {
                    using (SolidBrush halo = new SolidBrush(Color.FromArgb(80, col)))
                    {
                        float hs = dot + 8 * scale;
                        g.FillEllipse(halo, x - 4 * scale, midY - hs / 2f, hs, hs);
                    }
                    using (SolidBrush sb = new SolidBrush(col))
                    {
                        g.FillEllipse(sb, x, midY - dot / 2f, dot, dot);
                    }
                }
                x += dot + gapDotText;

                Size cs = TextRenderer.MeasureText(
                    g, c.ShortTitle, chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                DrawV(g, c.ShortTitle, chipFont, new Rectangle(x, 0, cs.Width + 2, h),
                    Color.FromArgb(245, 250, 255));
                x += cs.Width;

                if (i + 1 < visibleCount) x += chipGap;
            }

            if (hiddenCount > 0)
            {
                x += chipGap;
                string more = "+" + hiddenCount.ToString();
                Size ms = TextRenderer.MeasureText(
                    g, more, chipFont, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                DrawV(g, more, chipFont, new Rectangle(x, 0, ms.Width + 2, h),
                    Color.FromArgb(148, 163, 184));
            }

            // Subtle bright outline so the pill stands out on any wallpaper or window.
            try
            {
                using (GraphicsPath border = RoundedPath(ClientSize.Width, ClientSize.Height, 1.5f * scale))
                {
                    using (Pen pen = new Pen(Color.FromArgb(110, 150, 200), Math.Max(1.5f, scale * 1.5f)))
                    {
                        g.DrawPath(pen, border);
                    }
                }
            }
            catch
            {
                /* ignore */
            }
        }

        private static GraphicsPath RoundedPath(int w, int h, float inset)
        {
            float x = inset;
            float y = inset;
            float ww = Math.Max(2f, w - 2 * inset);
            float hh = Math.Max(2f, h - 2 * inset);
            float r = Math.Min(ww, hh);
            GraphicsPath path = new GraphicsPath();
            path.AddArc(x, y, r, r, 180, 90);
            path.AddArc(x + ww - r, y, r, r, 270, 90);
            path.AddArc(x + ww - r, y + hh - r, r, r, 0, 90);
            path.AddArc(x, y + hh - r, r, r, 90, 90);
            path.CloseFigure();
            return path;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try
            {
                timer.Stop();
                timer.Dispose();
                blinkTimer.Stop();
                blinkTimer.Dispose();
                if (File.Exists(pidFile))
                {
                    string content = File.ReadAllText(pidFile);
                    string own = Process.GetCurrentProcess().Id.ToString();
                    if (content.StartsWith(own, StringComparison.Ordinal))
                    {
                        File.Delete(pidFile);
                    }
                }
            }
            catch
            {
                /* ignore */
            }
            base.OnFormClosed(e);
        }

        [STAThread]
        private static void Main(string[] args)
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".dsh", "session-bar");
            if (args != null && args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
            {
                dir = args[0];
            }
            bool createdNew;
            using (Mutex mutex = new Mutex(true, "Local\\DshSessionBarV1", out createdNew))
            {
                if (!createdNew) return;
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch
                {
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try
                {
                    Application.Run(new BarForm(dir));
                }
                catch (Exception ex)
                {
                    try
                    {
                        File.AppendAllText(
                            Path.Combine(dir, "bar-error.log"),
                            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + ex.ToString() + "\r\n");
                    }
                    catch
                    {
                        /* ignore */
                    }
                }
            }
        }
    }
}

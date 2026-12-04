// Pi Remote prompts in a "liquid glass" style: a frosted card over a live blurred copy of the
// screen behind it, a light/dark tint that follows the Windows theme, a specular rim, a
// refracting edge band, pill-shaped glass buttons and a soft shadow. Cards stack in the
// bottom-right corner and slide/fade in. Loaded by PiRemote.ps1 with Add-Type (C# 5).
//   p = new PiGlassPrompt(caption, heading, title, details, icon, "Accept", "Decline");
//   p.Show()  -> poll p.Answer ("yes" / "no", null while open)      (toast, no focus steal)
//   p.ShowDialog()                                                  (modal)
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

public class PiGlassPrompt : Form {
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; public POINT(int a, int b) { x = a; y = b; } }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; public SIZE(int a, int b) { cx = a; cy = b; } }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte op, flags, alpha, format; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFO {
        public IntPtr hIcon; public int iIcon; public uint attr;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string type;
    }
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList {
        [PreserveSig] int Add(IntPtr a, IntPtr b, ref int c);
        [PreserveSig] int ReplaceIcon(int i, IntPtr h, ref int c);
        [PreserveSig] int SetOverlayImage(int a, int b);
        [PreserveSig] int Replace(int i, IntPtr a, IntPtr b);
        [PreserveSig] int AddMasked(IntPtr a, int c, ref int i);
        [PreserveSig] int Draw(IntPtr p);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, ref IntPtr icon);
    }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT pt, ref SIZE sz, IntPtr src, ref POINT srcPt, int key, ref BLENDFUNCTION bf, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr h, uint a);
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SHGetFileInfo(string p, uint attr, ref SHFILEINFO fi, uint size, uint flags);
    [DllImport("shell32.dll", EntryPoint = "#727")] static extern int SHGetImageList(int list, ref Guid iid, out IImageList il);

    static readonly List<PiGlassPrompt> stack = new List<PiGlassPrompt>();
    public static int ForceTheme = -1;          // -1 follow Windows, 0 light, 1 dark (testing)
    public string Answer;                       // "yes" / "no"; null while open
    public string Glyph;                        // Segoe Fluent Icons glyph when there is no icon image
    public bool Warn;                           // amber icon tile (problems) instead of teal
    public int AutoCloseMs;                     // notices: close by themselves (paused while the pointer is on them)
    DateTime shownAt; bool pointerIn;
    readonly Timer life = new Timer();

    readonly string caption, heading, title, details, yesText, noText;
    readonly Image icon;
    readonly bool dark;
    readonly Color accent = Color.FromArgb(18, 150, 136);
    readonly Color fg, sub;
    float k = 1f;
    int M, W, H, CW, CH, R, winX, curY, targetY;
    Rectangle card, closeR, iconR, headR, titleR, subR, yesR, noR;
    Font capFont, headFont, titleFont, subFont, btnFont;
    string hot = "";
    Bitmap shadow, backdrop;
    bool live, shown;
    double alpha;
    DateTime nextCapture = DateTime.MinValue;
    readonly Timer tick = new Timer();
    readonly ToolTip tip = new ToolTip();

    int S(double v) { return (int)Math.Round(v * k); }

    // GDI+ adds an invisible margin of about 1/6 em before text, different for each font size,
    // so lines in different sizes did not start at the same x. Typographic formats have none.
    static StringFormat Typo(StringFormatFlags extra, StringAlignment h, StringAlignment v, StringTrimming trim) {
        StringFormat f = (StringFormat)StringFormat.GenericTypographic.Clone();
        f.FormatFlags = (f.FormatFlags & ~StringFormatFlags.NoClip) | extra | StringFormatFlags.MeasureTrailingSpaces;
        f.Alignment = h; f.LineAlignment = v; f.Trimming = trim;
        return f;
    }
    static readonly StringFormat TWrap = Typo(0, StringAlignment.Near, StringAlignment.Near, StringTrimming.EllipsisWord);
    static readonly StringFormat TLine = Typo(StringFormatFlags.NoWrap, StringAlignment.Near, StringAlignment.Near, StringTrimming.None);
    static readonly StringFormat TLineMid = Typo(StringFormatFlags.NoWrap, StringAlignment.Near, StringAlignment.Center, StringTrimming.EllipsisCharacter);
    static readonly StringFormat TCenter = Typo(StringFormatFlags.NoWrap, StringAlignment.Center, StringAlignment.Center, StringTrimming.None);

    public PiGlassPrompt(string caption, string heading, string title, string details, Image icon, string yesText, string noText) {
        this.caption = caption; this.heading = heading; this.title = title ?? ""; this.details = details ?? "";
        this.icon = icon; this.yesText = yesText; this.noText = noText;
        dark = ForceTheme >= 0 ? ForceTheme == 1 : IsDarkTheme();
        fg = dark ? Color.FromArgb(250, 250, 252) : Color.FromArgb(22, 22, 26);
        sub = dark ? Color.FromArgb(200, 235, 235, 245) : Color.FromArgb(200, 50, 50, 60);
        FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; TopMost = true;
        StartPosition = FormStartPosition.Manual; KeyPreview = true; Text = "Pi Remote";
        using (Graphics g = CreateGraphics()) k = g.DpiX / 96f;
        capFont = new Font("Segoe UI Semibold", 8.5f); headFont = new Font("Segoe UI Semibold", 12.5f);
        titleFont = new Font("Segoe UI Semibold", 10f); subFont = new Font("Segoe UI", 9f); btnFont = new Font("Segoe UI Semibold", 9.5f);
        DoLayout();
        if (this.title.Length > 0) tip.SetToolTip(this, this.title);
        tick.Interval = 16; tick.Tick += OnTick;
    }

    protected override CreateParams CreateParams {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x80 | 0x8; return cp; }   // LAYERED | TOOLWINDOW | TOPMOST
    }
    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void OnHandleCreated(EventArgs e) {
        base.OnHandleCreated(e);
        // The backdrop is captured once, just before the card appears. The card is NOT hidden from
        // screen capture (WDA_EXCLUDEFROMCAPTURE), so screenshots and screen sharing show it.
        live = false;
    }

    static bool IsDarkTheme() {
        try {
            object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            return v is int && (int)v == 0;
        } catch { return false; }
    }

    void DoLayout() {
        M = S(26); CW = S(404); R = S(24);
        int pad = S(22), x0 = M, y0 = M;
        closeR = new Rectangle(x0 + CW - pad - S(17), y0 + S(11), S(26), S(26));
        iconR = new Rectangle(x0 + pad, y0 + S(48), S(54), S(54));
        int tx = iconR.Right + S(16), tw = x0 + CW - pad - tx;
        using (Graphics g = CreateGraphics()) {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            int hh = (int)Math.Ceiling(g.MeasureString(heading, headFont, tw, TWrap).Height);
            headR = new Rectangle(tx, y0 + S(44), tw, hh);
            titleR = new Rectangle(tx, headR.Bottom + S(3), tw, title.Length == 0 ? 0 : (int)Math.Ceiling(g.MeasureString("Ag", titleFont, tw, TLine).Height));
            int sh = details.Length == 0 ? 0 : (int)Math.Ceiling(g.MeasureString(details, subFont, tw, TWrap).Height);
            sh = Math.Min(sh, (int)Math.Ceiling(g.MeasureString("A\nA\nA\nA", subFont, tw, TWrap).Height));
            subR = new Rectangle(tx, titleR.Bottom + S(2), tw, sh);
        }
        // Short text (notices): centre the text block on the icon instead of hanging from its top.
        int block = subR.Bottom - headR.Top;
        if (block < iconR.Height) {
            int dy = iconR.Top + (iconR.Height - block) / 2 - headR.Top;
            headR.Offset(0, dy); titleR.Offset(0, dy); subR.Offset(0, dy);
        }
        int bottom = Math.Max(iconR.Bottom, subR.Bottom);
        int bw = S(116), bh = S(38);
        bool hasYes = !string.IsNullOrEmpty(yesText), hasNo = !string.IsNullOrEmpty(noText);
        if (hasYes || hasNo) {
            Rectangle right = new Rectangle(x0 + CW - pad - bw, bottom + S(20), bw, bh);
            yesR = hasYes ? right : Rectangle.Empty;
            noR = hasNo ? (hasYes ? new Rectangle(right.Left - S(10) - bw, right.Top, bw, bh) : right) : Rectangle.Empty;
            CH = right.Bottom + S(20) - y0;
        } else {
            yesR = noR = Rectangle.Empty;
            CH = bottom + S(22) - y0;
        }
        card = new Rectangle(x0, y0, CW, CH);
        W = CW + 2 * M; H = CH + 2 * M;
        Size = new Size(W, H);
        shadow = BuildShadow();
    }

    // ---- placement and animation ----------------------------------------------------------
    protected override void OnShown(EventArgs e) {
        base.OnShown(e);
        stack.Add(this);
        Relayout();
        curY = targetY + S(22); alpha = 0; shown = true;
        CaptureBackdrop(targetY);              // before the first frame: what will be behind it
        Render();
        tick.Start();
        if (Modal) Activate();
        if (AutoCloseMs > 0) {
            shownAt = DateTime.Now; life.Interval = 250;
            life.Tick += delegate { if (!pointerIn && (DateTime.Now - shownAt).TotalMilliseconds > AutoCloseMs) { life.Stop(); Finish("timeout"); } };
            life.Start();
        }
    }
    static void Relayout() {
        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        int bottom = wa.Bottom;
        foreach (PiGlassPrompt p in stack) {
            p.winX = wa.Right - p.W + p.S(4);
            p.targetY = bottom - p.H + p.S(4);
            bottom = p.targetY + p.M - p.S(12) + p.M;   // next card sits 12 px above this one
            if (p.shown) p.tick.Start();
        }
    }
    void OnTick(object s, EventArgs e) {
        bool moving = false;
        if (alpha < 1) { alpha = Math.Min(1, alpha + 0.085); moving = true; }
        if (curY != targetY) {
            int d = targetY - curY, step = (int)(d * 0.28);
            if (step == 0) step = Math.Sign(d);
            curY += step; moving = true;
        }
        if (moving) { if (live) CaptureBackdrop(curY); Render(); return; }
        if (!live) { tick.Stop(); return; }
        if (DateTime.Now >= nextCapture) {      // keep the glass live while things move behind it
            nextCapture = DateTime.Now.AddMilliseconds(220);
            CaptureBackdrop(curY); Render();
        }
    }

    // ---- glass backdrop: blurred, saturated copy of the screen behind the card ---------------
    void CaptureBackdrop(int y) {
        int ex = S(18);
        Rectangle src = new Rectangle(winX + card.X - ex, y + card.Y - ex, CW + 2 * ex, CH + 2 * ex);
        try {
            using (Bitmap cap = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb)) {
                using (Graphics g = Graphics.FromImage(cap)) g.CopyFromScreen(src.Location, Point.Empty, src.Size);
                int sw = Math.Max(4, src.Width / 14), sh = Math.Max(4, src.Height / 14);
                using (Bitmap small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb)) {
                    using (Graphics g = Graphics.FromImage(small)) {
                        g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                        g.DrawImage(cap, new Rectangle(0, 0, sw, sh));
                    }
                    Bitmap blurred = new Bitmap(src.Width, src.Height, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(blurred))
                    using (ImageAttributes ia = new ImageAttributes()) {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        ia.SetColorMatrix(Saturation(1.7f, dark ? -0.05f : 0.05f));
                        ia.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(small, new Rectangle(0, 0, src.Width, src.Height), 0, 0, sw, sh, GraphicsUnit.Pixel, ia);
                    }
                    if (backdrop != null) backdrop.Dispose();
                    backdrop = blurred;
                }
            }
        } catch { }                              // locked screen etc.: keep the previous backdrop
    }
    static ColorMatrix Saturation(float s, float b) {
        float r = 0.3086f * (1 - s), g = 0.6094f * (1 - s), bl = 0.0820f * (1 - s);
        return new ColorMatrix(new float[][] {
            new float[] { r + s, r, r, 0, 0 }, new float[] { g, g + s, g, 0, 0 },
            new float[] { bl, bl, bl + s, 0, 0 }, new float[] { 0, 0, 0, 1, 0 }, new float[] { b, b, b, 0, 1 } });
    }
    Bitmap BuildShadow() {
        int f = 9;
        Bitmap sh = new Bitmap(W, H, PixelFormat.Format32bppArgb);
        using (Bitmap sm = new Bitmap(W / f + 2, H / f + 2, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(sm)) {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(1f / f, 1f / f);
                using (GraphicsPath p = Round(card, R))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(dark ? 150 : 85, 0, 0, 0))) g.FillPath(b, p);
            }
            using (Graphics g = Graphics.FromImage(sh)) {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(sm, new Rectangle(0, S(5), sm.Width * f, sm.Height * f));
            }
        }
        return sh;
    }

    // ---- drawing --------------------------------------------------------------------------
    static GraphicsPath Round(Rectangle r, int rad) {
        GraphicsPath p = new GraphicsPath();
        int d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90); p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90); p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure(); return p;
    }
    static Color A(int a, Color c) { return Color.FromArgb(Math.Max(0, Math.Min(255, a)), c.R, c.G, c.B); }
    static Color Mix(Color a, Color b, float t) {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    }

    void DrawCard(Graphics g) {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(shadow, 0, 0);
        Color white = Color.White;
        using (GraphicsPath cardPath = Round(card, R)) {
            g.SetClip(cardPath);
            int ex = S(18);
            if (backdrop != null) {
                g.DrawImage(backdrop, new Rectangle(card.X - ex, card.Y - ex, CW + 2 * ex, CH + 2 * ex));
                // Refraction: near the rim the background is magnified, as through a curved edge.
                Rectangle inner = Rectangle.Inflate(card, -S(9), -S(9));
                using (GraphicsPath innerPath = Round(inner, R - S(9)))
                using (Region ring = new Region(cardPath))
                using (ImageAttributes ia = new ImageAttributes()) {
                    ring.Exclude(innerPath);
                    g.SetClip(ring, CombineMode.Replace);
                    ColorMatrix cm = new ColorMatrix(); cm.Matrix33 = 0.75f; ia.SetColorMatrix(cm);
                    int mx = (int)(CW * 0.07), my = (int)(CH * 0.10);
                    g.DrawImage(backdrop, new Rectangle(card.X - ex - mx, card.Y - ex - my, CW + 2 * (ex + mx), CH + 2 * (ex + my)),
                                0, 0, backdrop.Width, backdrop.Height, GraphicsUnit.Pixel, ia);
                    g.SetClip(cardPath);
                }
            } else {
                using (SolidBrush b = new SolidBrush(dark ? Color.FromArgb(48, 50, 56) : Color.FromArgb(236, 238, 242))) g.FillPath(b, cardPath);
            }
            // Tint: frosted white in light mode, smoked glass in dark mode.
            Rectangle tr = Rectangle.Inflate(card, 1, 1);
            using (LinearGradientBrush tint = dark
                ? new LinearGradientBrush(tr, Color.FromArgb(120, 44, 48, 58), Color.FromArgb(150, 14, 16, 22), 90f)
                : new LinearGradientBrush(tr, Color.FromArgb(150, 255, 255, 255), Color.FromArgb(105, 248, 250, 255), 90f))
                g.FillPath(tint, cardPath);
            // Sheen across the top, like light caught in the glass.
            Rectangle sr = new Rectangle(card.X, card.Y - 1, CW, CH / 2 + 2);
            using (LinearGradientBrush sheen = new LinearGradientBrush(sr, A(dark ? 34 : 90, white), A(0, white), 90f))
                g.FillRectangle(sheen, sr);
            g.ResetClip();
            // Rim: a faint dark outline for definition, then a bright specular edge.
            using (Pen p = new Pen(Color.FromArgb(dark ? 110 : 34, 0, 0, 0), 1f * k)) g.DrawPath(p, cardPath);
            Rectangle rr = Rectangle.Inflate(card, -1, -1);
            using (GraphicsPath rim = Round(rr, R - 1))
            using (LinearGradientBrush rb = new LinearGradientBrush(Rectangle.Inflate(rr, 1, 1), white, white, 60f)) {
                ColorBlend cb = new ColorBlend(3);
                cb.Colors = new Color[] { A(dark ? 170 : 245, white), A(dark ? 18 : 60, white), A(dark ? 90 : 170, white) };
                cb.Positions = new float[] { 0f, 0.5f, 1f };
                rb.InterpolationColors = cb;
                using (Pen p = new Pen(rb, 1.5f * k)) g.DrawPath(p, rim);
            }
        }

        // Caption row: accent dot, app name, close button.
        using (SolidBrush b = new SolidBrush(accent)) g.FillEllipse(b, card.X + S(22), card.Y + S(20), S(8), S(8));
        using (SolidBrush b = new SolidBrush(sub))
            g.DrawString(caption, capFont, b, new RectangleF(card.X + S(36), card.Y + S(12), closeR.Left - card.X - S(40), S(24)), TLineMid);
        if (hot == "close") GlassCircle(g, closeR);
        using (Pen p = new Pen(sub, 1.4f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round }) {
            int cx = closeR.X + closeR.Width / 2, cy = closeR.Y + closeR.Height / 2, d = S(4.5);
            g.DrawLine(p, cx - d, cy - d, cx + d, cy + d); g.DrawLine(p, cx - d, cy + d, cx + d, cy - d);
        }

        // Icon in its own little glass tile.
        using (GraphicsPath tp = Round(iconR, S(15))) {
            using (LinearGradientBrush b = new LinearGradientBrush(Rectangle.Inflate(iconR, 1, 1), A(dark ? 90 : 70, Mix(Warn ? Color.FromArgb(214, 140, 20) : accent, white, 0.35f)), A(dark ? 50 : 34, Warn ? Color.FromArgb(214, 140, 20) : accent), 90f))
                g.FillPath(b, tp);
            using (LinearGradientBrush rb = new LinearGradientBrush(Rectangle.Inflate(iconR, 1, 1), A(dark ? 150 : 230, white), A(20, white), 90f))
            using (Pen p = new Pen(rb, 1.2f * k)) g.DrawPath(p, tp);
        }
        if (icon != null) {
            int s = S(36);
            g.DrawImage(icon, new Rectangle(iconR.X + (iconR.Width - s) / 2, iconR.Y + (iconR.Height - s) / 2, s, s));
        } else if (!string.IsNullOrEmpty(Glyph)) {
            using (Font gf = new Font(FontFamilyOr("Segoe Fluent Icons", "Segoe MDL2 Assets"), 20f))
            using (SolidBrush b = new SolidBrush(Warn ? Color.FromArgb(dark ? 255 : 255, dark ? 255 : 196, dark ? 193 : 120, dark ? 90 : 0) : dark ? Mix(accent, white, 0.55f) : Mix(accent, Color.Black, 0.1f)))
                g.DrawString(Glyph, gf, b, new RectangleF(iconR.X, iconR.Y, iconR.Width, iconR.Height), TCenter);
        }

        // Text.
        using (SolidBrush b = new SolidBrush(fg)) {
            g.DrawString(heading, headFont, b, headR, TWrap);
            if (title.Length > 0) g.DrawString(MidEllipsis(g, title, titleFont, titleR.Width), titleFont, b, titleR, TLine);
        }
        using (SolidBrush b = new SolidBrush(sub))
            g.DrawString(details, subFont, b, subR, TWrap);

        if (!noR.IsEmpty) Pill(g, noR, noText, false, hot == "no");
        if (!yesR.IsEmpty) Pill(g, yesR, yesText, true, hot == "yes");
    }

    static FontFamily FontFamilyOr(string a, string b) {
        foreach (FontFamily f in FontFamily.Families) if (f.Name == a) return f;
        return new FontFamily(b);
    }
    static string MidEllipsis(Graphics g, string s, Font f, int w) {
        if (g.MeasureString(s, f, int.MaxValue, TLine).Width <= w) return s;
        int keepEnd = Math.Min(12, s.Length / 3);
        string end = s.Substring(s.Length - keepEnd);
        for (int n = s.Length - keepEnd - 1; n > 0; n--) {
            string t = s.Substring(0, n) + "…" + end;
            if (g.MeasureString(t, f, int.MaxValue, TLine).Width <= w) return t;
        }
        return "…" + end;
    }
    void GlassCircle(Graphics g, Rectangle r) {
        using (SolidBrush b = new SolidBrush(dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(130, 255, 255, 255))) g.FillEllipse(b, r);
        using (Pen p = new Pen(Color.FromArgb(dark ? 70 : 200, 255, 255, 255), 1f * k)) g.DrawEllipse(p, r);
    }
    void Pill(Graphics g, Rectangle r, string text, bool primary, bool hover) {
        Color white = Color.White;
        using (GraphicsPath p = Round(r, r.Height / 2)) {
            Rectangle gr = Rectangle.Inflate(r, 1, 1);
            Color top, bot;
            if (primary) {
                top = A(hover ? 250 : 236, Mix(accent, white, hover ? 0.38f : 0.30f));
                bot = A(hover ? 250 : 236, hover ? Mix(accent, white, 0.08f) : accent);
            } else if (dark) {
                top = A(hover ? 78 : 56, white); bot = A(hover ? 46 : 30, white);
            } else {
                top = A(hover ? 225 : 185, white); bot = A(hover ? 175 : 130, white);
            }
            using (LinearGradientBrush b = new LinearGradientBrush(gr, top, bot, 90f)) g.FillPath(b, p);
            // Glossy highlight on the upper half.
            Rectangle hl = new Rectangle(r.X + S(3), r.Y + S(2), r.Width - S(6), r.Height / 2 - S(1));
            using (GraphicsPath hp = Round(hl, hl.Height / 2))
            using (LinearGradientBrush b = new LinearGradientBrush(Rectangle.Inflate(hl, 1, 1), A(primary ? 70 : (dark ? 30 : 110), white), A(0, white), 90f))
                g.FillPath(b, hp);
            using (LinearGradientBrush rb = new LinearGradientBrush(gr, A(primary ? 190 : (dark ? 120 : 250), white), A(primary ? 40 : 20, white), 90f))
            using (Pen pen = new Pen(rb, 1.1f * k)) g.DrawPath(pen, p);
            if (!primary)
                using (Pen pen = new Pen(Color.FromArgb(dark ? 60 : 26, 0, 0, 0), 1f * k)) g.DrawPath(pen, p);
        }
        using (SolidBrush b = new SolidBrush(primary ? Color.White : fg))
            g.DrawString(text, btnFont, b, new RectangleF(r.X, r.Y, r.Width, r.Height), TCenter);
    }

    void Render() {
        if (!IsHandleCreated) return;
        Point at = new Point(winX, curY);
        if (Location != at) Location = at;      // keep WinForms' idea of the position in step
        using (Bitmap bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) DrawCard(g);
            IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen);
            IntPtr hb = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(mem, hb);
            try {
                POINT dst = new POINT(winX, curY), src = new POINT(0, 0);
                SIZE sz = new SIZE(W, H);
                BLENDFUNCTION bf = new BLENDFUNCTION { op = 0, flags = 0, alpha = (byte)(255 * alpha), format = 1 };
                UpdateLayeredWindow(Handle, screen, ref dst, ref sz, mem, ref src, 0, ref bf, 2);
            } finally {
                SelectObject(mem, old); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    /// <summary>Draws the card over the given screen position into a PNG (testing).</summary>
    public void RenderToFile(string path, int x, int y) {
        winX = x; curY = y; targetY = y;
        CaptureBackdrop(y);
        using (Bitmap bmp = new Bitmap(W, H, PixelFormat.Format32bppArgb)) {
            using (Graphics g = Graphics.FromImage(bmp)) {
                using (Bitmap under = new Bitmap(W, H)) {
                    using (Graphics u = Graphics.FromImage(under)) u.CopyFromScreen(new Point(x, y), Point.Empty, new Size(W, H));
                    g.DrawImage(under, 0, 0);
                }
                DrawCard(g);
            }
            bmp.Save(path, ImageFormat.Png);
        }
    }
    public void SetHot(string h) { hot = h; }

    // ---- input ----------------------------------------------------------------------------
    string HitTest(Point p) {
        if (closeR.Contains(p)) return "close";
        if (yesR.Contains(p)) return "yes";
        if (noR.Contains(p)) return "no";
        if (yesR.IsEmpty && noR.IsEmpty && card.Contains(p)) return "body";   // notice without buttons
        return "";
    }
    protected override void OnMouseMove(MouseEventArgs e) {
        base.OnMouseMove(e);
        string h = HitTest(e.Location);
        Cursor = h.Length > 0 ? Cursors.Hand : Cursors.Default;
        if (h != hot) { hot = h; Render(); }
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); pointerIn = true; }
    protected override void OnMouseLeave(EventArgs e) {
        base.OnMouseLeave(e);
        pointerIn = false; shownAt = DateTime.Now;          // reading time starts again after hover
        if (hot.Length > 0) { hot = ""; Render(); }
    }
    protected override void OnMouseUp(MouseEventArgs e) {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        string h = HitTest(e.Location);
        if (h == "yes") Finish("yes"); else if (h == "no" || h == "close" || h == "body") Finish("no");
    }
    protected override void OnKeyDown(KeyEventArgs e) {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape) Finish("no");
    }
    void Finish(string a) { if (Answer == null) Answer = a; Close(); }

    protected override void OnFormClosed(FormClosedEventArgs e) {
        if (Answer == null) Answer = "no";
        tick.Stop(); life.Stop();
        stack.Remove(this);
        Relayout();
        base.OnFormClosed(e);
    }
    protected override void Dispose(bool disposing) {
        if (disposing) {
            tick.Dispose(); life.Dispose(); tip.Dispose();
            if (shadow != null) shadow.Dispose();
            if (backdrop != null) backdrop.Dispose();
            foreach (Font f in new Font[] { capFont, headFont, titleFont, subFont, btnFont }) if (f != null) f.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---- file icons -----------------------------------------------------------------------
    public static Image FileIcon(string name) {
        // 48 px "extra large" shell icon for the file type (no file needs to exist).
        try {
            SHFILEINFO fi = new SHFILEINFO();
            SHGetFileInfo(name, 0x80, ref fi, (uint)Marshal.SizeOf(fi), 0x4000 | 0x10);   // SYSICONINDEX | USEFILEATTRIBUTES
            Guid iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
            IImageList il;
            if (SHGetImageList(2, ref iid, out il) == 0) {
                IntPtr h = IntPtr.Zero;
                il.GetIcon(fi.iIcon, 1, ref h);
                if (h != IntPtr.Zero) {
                    using (Icon ic = Icon.FromHandle(h)) { Bitmap b = ic.ToBitmap(); DestroyIcon(h); return b; }
                }
            }
        } catch { }
        try {
            SHFILEINFO fi = new SHFILEINFO();
            SHGetFileInfo(name, 0x80, ref fi, (uint)Marshal.SizeOf(fi), 0x100 | 0x10);      // ICON | USEFILEATTRIBUTES
            if (fi.hIcon != IntPtr.Zero) using (Icon ic = Icon.FromHandle(fi.hIcon)) { Bitmap b = ic.ToBitmap(); DestroyIcon(fi.hIcon); return b; }
        } catch { }
        return null;
    }
    public static string FileTypeName(string name) {
        try {
            SHFILEINFO fi = new SHFILEINFO();
            SHGetFileInfo(name, 0x80, ref fi, (uint)Marshal.SizeOf(fi), 0x400 | 0x10);       // TYPENAME | USEFILEATTRIBUTES
            return fi.type ?? "";
        } catch { return ""; }
    }
}

// Acrylic "glass" backdrop and dark title bar for the WPF settings window (Windows 11).
public static class PiDwm {
    [StructLayout(LayoutKind.Sequential)] struct MARGINS { public int l, r, t, b; }
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr h, ref MARGINS m);

    public static bool IsDark() {
        try {
            object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            return v is int && (int)v == 0;
        } catch { return false; }
    }
    /// <summary>Returns true when the acrylic backdrop is on (else paint a solid background).</summary>
    public static bool Apply(IntPtr h, bool dark) {
        try {
            int d = dark ? 1 : 0;
            DwmSetWindowAttribute(h, 20, ref d, 4);              // DWMWA_USE_IMMERSIVE_DARK_MODE
            int round = 2; DwmSetWindowAttribute(h, 33, ref round, 4);   // rounded corners
            MARGINS m = new MARGINS { l = -1, r = -1, t = -1, b = -1 };
            DwmExtendFrameIntoClientArea(h, ref m);
            int backdrop = 3;                                     // DWMSBT_TRANSIENTWINDOW = acrylic
            return DwmSetWindowAttribute(h, 38, ref backdrop, 4) == 0;
        } catch { return false; }
    }
}

// Windows notification centre: Pi Remote's app identity (AppUserModelID) on its Start menu
// shortcut and in the registry, so its notices are kept there after the glass card closes.
public static class PiNotify {
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class CShellLink { }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    interface IPersistFile {
        void GetClassID(out Guid id);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string file);
    }
    [StructLayout(LayoutKind.Sequential, Pack = 4)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p; public IntPtr p2; }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    interface IPropertyStore {
        void GetCount(out uint n);
        void GetAt(uint i, out PROPERTYKEY key);
        void GetValue(ref PROPERTYKEY key, out PROPVARIANT v);
        void SetValue(ref PROPERTYKEY key, ref PROPVARIANT v);
        void Commit();
    }

    /// <summary>Stamps the AppUserModelID on a .lnk (needed for notifications from a desktop app).</summary>
    public static void SetShortcutAppId(string lnk, string appId) {
        object link = new CShellLink();
        try {
            IPersistFile pf = (IPersistFile)link;
            pf.Load(lnk, 2);                                            // STGM_READWRITE
            IPropertyStore ps = (IPropertyStore)link;
            PROPERTYKEY key = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };
            PROPVARIANT v = new PROPVARIANT { vt = 31, p = Marshal.StringToCoTaskMemUni(appId) };   // VT_LPWSTR
            try { ps.SetValue(ref key, ref v); ps.Commit(); }
            finally { Marshal.FreeCoTaskMem(v.p); }
            pf.Save(lnk, true);
        } finally { Marshal.ReleaseComObject(link); }
    }
    /// <summary>Name and icon Windows shows for this app id in the notification centre.</summary>
    public static void RegisterAppId(string appId, string displayName, string iconPath) {
        using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + appId)) {
            k.SetValue("DisplayName", displayName);
            if (!string.IsNullOrEmpty(iconPath)) k.SetValue("IconUri", iconPath);
            k.SetValue("ShowInSettings", 1, Microsoft.Win32.RegistryValueKind.DWord);
        }
    }
}

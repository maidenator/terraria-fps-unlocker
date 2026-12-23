using System.Runtime.InteropServices;

namespace unlockfps_terraria.UI;

/// <summary>
/// Applies Windows 11's native File Explorer dark mode (<c>uxtheme.dll</c>
/// <c>DarkMode_Explorer</c> / <c>DarkMode_CFD</c>, <c>SetPreferredAppMode</c>, and DWM dark title bars)
/// to WinForms windows and controls.
/// </summary>
internal static class DarkTheme
{
    // Windows 11 File Explorer dark surfaces for GDI+-painted WinForms elements
    // (Form canvas, MenuStrip/ContextMenuStrip, TabControl) that uxtheme does not paint directly.
    internal static readonly Color ExplorerCanvas = Color.FromArgb(32, 32, 32);      // #202020
    internal static readonly Color ExplorerSurface = Color.FromArgb(44, 44, 44);     // #2C2C2C
    internal static readonly Color ExplorerInput = Color.FromArgb(45, 45, 45);       // #2D2D2D
    internal static readonly Color ExplorerHover = Color.FromArgb(56, 56, 56);       // #383838
    internal static readonly Color ExplorerPressed = Color.FromArgb(66, 66, 66);     // #424242
    internal static readonly Color ExplorerBorder = Color.FromArgb(61, 61, 61);      // #3D3D3D
    internal static readonly Color ExplorerInputBorder = Color.FromArgb(96, 96, 96); // matches DarkMode_CFD ComboBox border
    internal static readonly Color ExplorerText = Color.FromArgb(255, 255, 255);     // #FFFFFF
    internal static readonly Color ExplorerMutedText = Color.FromArgb(157, 157, 157);// #9D9D9D

    private static readonly ExplorerMenuRenderer MenuRenderer = new();

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    private enum PreferredAppMode
    {
        Default = 0,
        AllowDark = 1,
        ForceDark = 2,
        ForceLight = 3,
        Max = 4
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("uxtheme.dll", EntryPoint = "#133")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowDarkModeForWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern PreferredAppMode SetPreferredAppMode(PreferredAppMode appMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    /// <summary>
    /// Enables Windows 10/11 native dark mode process-wide (scrollbars, tooltips, common dialogs,
    /// and <c>DarkMode_Explorer</c> controls). Call once at startup before creating forms.
    /// </summary>
    public static void EnableProcessDarkMode()
    {
        try
        {
            SetPreferredAppMode(PreferredAppMode.ForceDark);
            FlushMenuThemes();
        }
        catch
        {
            // Ignore on older Windows versions without uxtheme dark mode ordinals.
        }
    }

    public static void Apply(Form form)
    {
        form.BackColor = ExplorerCanvas;
        form.ForeColor = ExplorerText;

        HookNativeTheme(form, "DarkMode_Explorer", isTopLevelForm: true);
        ApplyRecursive(form);
    }

    public static void ApplyMenu(ToolStrip strip)
    {
        strip.Renderer = MenuRenderer;
        strip.BackColor = ExplorerSurface;
        strip.ForeColor = ExplorerText;
        foreach (ToolStripItem item in strip.Items)
        {
            ApplyMenuItem(item);
        }
    }

    private static void HookNativeTheme(Control control, string themeName, bool isTopLevelForm = false)
    {
        void ApplyHandle(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return;
            try
            {
                AllowDarkModeForWindow(hwnd, true);
                if (isTopLevelForm)
                {
                    int enabled = 1;
                    if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref enabled, sizeof(int)) != 0)
                    {
                        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref enabled, sizeof(int));
                    }
                }
                SetWindowTheme(hwnd, themeName, null);
            }
            catch
            {
                // Ignore on older Windows versions.
            }
        }

        if (control.IsHandleCreated)
            ApplyHandle(control.Handle);
        control.HandleCreated += (_, _) => ApplyHandle(control.Handle);
    }

    private static void ApplyMenuItem(ToolStripItem item)
    {
        item.BackColor = ExplorerSurface;
        item.ForeColor = ExplorerText;
        if (item is ToolStripDropDownItem dd)
        {
            dd.DropDown.BackColor = ExplorerSurface;
            dd.DropDown.ForeColor = ExplorerText;
            dd.DropDown.Renderer = MenuRenderer;
            foreach (ToolStripItem child in dd.DropDownItems)
                ApplyMenuItem(child);
        }
    }

    private static void ApplyRecursive(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            switch (c)
            {
                case MenuStrip ms:
                    ApplyMenu(ms);
                    break;

                case TabControl tc:
                    tc.BackColor = ExplorerCanvas;
                    tc.ForeColor = ExplorerText;
                    foreach (TabPage page in tc.TabPages)
                    {
                        page.BackColor = ExplorerSurface;
                        page.ForeColor = ExplorerText;
                        HookNativeTheme(page, "DarkMode_Explorer");
                        ApplyRecursive(page);
                    }
                    break;

                case Button btn:
                    btn.FlatStyle = FlatStyle.System;
                    btn.UseVisualStyleBackColor = true;
                    HookNativeTheme(btn, "DarkMode_Explorer");
                    break;

                case ComboBox cb:
                    cb.FlatStyle = FlatStyle.System;
                    cb.BackColor = ExplorerInput;
                    cb.ForeColor = ExplorerText;
                    HookNativeTheme(cb, "DarkMode_CFD");
                    break;

                case TextBox tb:
                    tb.BackColor = ExplorerInput;
                    tb.ForeColor = ExplorerText;
                    tb.BorderStyle = BorderStyle.FixedSingle;
                    HookNativeTheme(tb, "DarkMode_Explorer");
                    DarkBorderPainter.Attach(tb);
                    break;

                case NumericUpDown nud:
                    nud.BackColor = ExplorerInput;
                    nud.ForeColor = ExplorerText;
                    nud.BorderStyle = BorderStyle.FixedSingle;
                    HookNativeTheme(nud, "DarkMode_Explorer");
                    DarkBorderPainter.Attach(nud);
                    foreach (Control child in nud.Controls)
                    {
                        child.BackColor = ExplorerInput;
                        child.ForeColor = ExplorerText;
                        HookNativeTheme(child, "DarkMode_Explorer");
                    }
                    break;

                case CheckBox chk:
                    chk.BackColor = Color.Transparent;
                    chk.ForeColor = ExplorerText;
                    HookNativeTheme(chk, "DarkMode_Explorer");
                    break;

                case TrackBar tb:
                    tb.BackColor = parent is TabPage ? ExplorerSurface : ExplorerCanvas;
                    HookNativeTheme(tb, "DarkMode_Explorer");
                    break;

                case ProgressBar pb:
                    HookNativeTheme(pb, "DarkMode_Explorer");
                    break;

                case Label lbl:
                    lbl.BackColor = Color.Transparent;
                    lbl.ForeColor = lbl.ForeColor == SystemColors.GrayText ? ExplorerMutedText : ExplorerText;
                    break;

                case Panel pnl:
                    // Preserve small colored status indicator dots (e.g. 10x10 status dot in MainForm).
                    if (pnl.Width <= 14 && pnl.Height <= 14 && pnl.Controls.Count == 0)
                        break;
                    pnl.BackColor = parent is TabPage ? ExplorerSurface : ExplorerCanvas;
                    pnl.ForeColor = ExplorerText;
                    HookNativeTheme(pnl, "DarkMode_Explorer");
                    ApplyRecursive(pnl);
                    break;

                default:
                    HookNativeTheme(c, "DarkMode_Explorer");
                    if (c.HasChildren)
                        ApplyRecursive(c);
                    break;
            }
        }
    }

    /// <summary>
    /// Replaces the bright white Win32 <c>FixedSingle</c>/<c>Fixed3D</c> border on <see cref="TextBox"/>
    /// and <see cref="NumericUpDown"/> with the subtle dark border used by Windows 11 <c>DarkMode_CFD</c>.
    /// </summary>
    private sealed class DarkBorderPainter : NativeWindow
    {
        private const int WM_PAINT = 0x000F;
        private const int WM_NCPAINT = 0x0085;

        private readonly Control _control;

        private DarkBorderPainter(Control control)
        {
            _control = control;
            if (control.IsHandleCreated)
                AssignHandle(control.Handle);
            control.HandleCreated += (_, _) => AssignHandle(control.Handle);
            control.HandleDestroyed += (_, _) => ReleaseHandle();
        }

        public static void Attach(Control control) => _ = new DarkBorderPainter(control);

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == WM_NCPAINT || m.Msg == WM_PAINT)
            {
                DrawBorder();
            }
        }

        private void DrawBorder()
        {
            if (Handle == IntPtr.Zero) return;
            IntPtr hdc = GetWindowDC(Handle);
            if (hdc == IntPtr.Zero) return;
            try
            {
                using var g = Graphics.FromHdc(hdc);
                using var pen = new Pen(ExplorerInputBorder);
                g.DrawRectangle(pen, 0, 0, _control.Width - 1, _control.Height - 1);
            }
            finally
            {
                ReleaseDC(Handle, hdc);
            }
        }
    }

    private sealed class ExplorerMenuRenderer : ToolStripProfessionalRenderer
    {
        public ExplorerMenuRenderer() : base(new ExplorerColorTable()) { }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? ExplorerText : ExplorerMutedText;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(ExplorerBorder);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 4, y, e.Item.Width - 4, y);
        }
    }

    private sealed class ExplorerColorTable : ProfessionalColorTable
    {
        public override Color MenuStripGradientBegin => ExplorerCanvas;
        public override Color MenuStripGradientEnd => ExplorerCanvas;
        public override Color ToolStripDropDownBackground => ExplorerSurface;
        public override Color ImageMarginGradientBegin => ExplorerSurface;
        public override Color ImageMarginGradientMiddle => ExplorerSurface;
        public override Color ImageMarginGradientEnd => ExplorerSurface;
        public override Color MenuBorder => ExplorerBorder;
        public override Color MenuItemBorder => ExplorerBorder;
        public override Color MenuItemSelected => ExplorerHover;
        public override Color MenuItemSelectedGradientBegin => ExplorerHover;
        public override Color MenuItemSelectedGradientEnd => ExplorerHover;
        public override Color MenuItemPressedGradientBegin => ExplorerPressed;
        public override Color MenuItemPressedGradientEnd => ExplorerPressed;
        public override Color SeparatorDark => ExplorerBorder;
        public override Color SeparatorLight => ExplorerBorder;
    }
}

/// <summary>
/// Full user-painted <see cref="TabControl"/> that eliminates the light Win32 tab strip background
/// and white outer frame around <see cref="TabPage"/> content.
/// </summary>
internal sealed class DarkTabControl : TabControl
{
    private int _hoverIndex = -1;

    public DarkTabControl()
    {
        SetStyle(
            ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hovered = -1;
        for (int i = 0; i < TabCount; i++)
        {
            if (GetTabRect(i).Contains(e.Location))
            {
                hovered = i;
                break;
            }
        }
        if (hovered != _hoverIndex)
        {
            _hoverIndex = hovered;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hoverIndex != -1)
        {
            _hoverIndex = -1;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;

        using var canvasBrush = new SolidBrush(DarkTheme.ExplorerCanvas);
        using var surfaceBrush = new SolidBrush(DarkTheme.ExplorerSurface);
        using var hoverBrush = new SolidBrush(DarkTheme.ExplorerHover);
        using var borderPen = new Pen(DarkTheme.ExplorerBorder);

        // Fill entire control background (including empty strip to the right of tabs)
        g.FillRectangle(canvasBrush, ClientRectangle);

        // Draw dark page area border around DisplayRectangle
        Rectangle pageBounds = DisplayRectangle;
        Rectangle frameRect = new(
            pageBounds.Left - 2,
            pageBounds.Top - 2,
            pageBounds.Width + 3,
            pageBounds.Height + 3);
        g.FillRectangle(surfaceBrush, frameRect);
        g.DrawRectangle(borderPen, frameRect);

        // Draw unselected tabs first, then selected tab on top so its bottom merges seamlessly
        for (int i = 0; i < TabCount; i++)
        {
            if (i == SelectedIndex) continue;
            DrawTab(g, i, selected: false, hovered: i == _hoverIndex, canvasBrush, surfaceBrush, hoverBrush, borderPen, frameRect.Top);
        }

        if (SelectedIndex >= 0 && SelectedIndex < TabCount)
        {
            DrawTab(g, SelectedIndex, selected: true, hovered: false, canvasBrush, surfaceBrush, hoverBrush, borderPen, frameRect.Top);
        }
    }

    private void DrawTab(
        Graphics g,
        int index,
        bool selected,
        bool hovered,
        Brush canvasBrush,
        Brush surfaceBrush,
        Brush hoverBrush,
        Pen borderPen,
        int frameTop)
    {
        Rectangle rect = GetTabRect(index);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        int bottom = Math.Max(rect.Bottom, frameTop);
        Rectangle drawRect = new(rect.Left, rect.Top, rect.Width, bottom - rect.Top + (selected ? 1 : 0));

        Brush fill = selected ? surfaceBrush : (hovered ? hoverBrush : canvasBrush);
        g.FillRectangle(fill, drawRect);

        // Left, top, right borders
        g.DrawLine(borderPen, drawRect.Left, drawRect.Top, drawRect.Right - 1, drawRect.Top);
        g.DrawLine(borderPen, drawRect.Left, drawRect.Top, drawRect.Left, drawRect.Bottom - 1);
        g.DrawLine(borderPen, drawRect.Right - 1, drawRect.Top, drawRect.Right - 1, drawRect.Bottom - 1);

        TextRenderer.DrawText(
            g,
            TabPages[index].Text,
            Font,
            rect,
            selected ? DarkTheme.ExplorerText : DarkTheme.ExplorerMutedText,
            TextFormatFlags.HorizontalCenter |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix);
    }
}

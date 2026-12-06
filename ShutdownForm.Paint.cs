using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

internal sealed partial class ShutdownForm
{
    // 配色（Ave Mujica《Oblivionis》深海夜色）
    static readonly Color ColBg1 = Color.FromArgb(26, 35, 64),      // #1A2340
                          ColBg2 = Color.FromArgb(18, 26, 48),      // #121A30
                          ColBorder = Color.FromArgb(46, 59, 96),   // #2E3B60
                          ColInk = Color.FromArgb(232, 236, 244),   // 主文字
                          ColDim = Color.FromArgb(154, 167, 194),   // 辅助文字
                          ColCyan = Color.FromArgb(94, 234, 212),   // 强调青
                          ColRose = Color.FromArgb(225, 29, 72),    // 关机钮
                          ColRoseHi = Color.FromArgb(244, 63, 94),  // 关机钮悬停
                          ColTrack = Color.FromArgb(42, 53, 84),    // 内嵌卡描边
                          ColBtnLn = Color.FromArgb(58, 71, 112),   // 幽灵钮描边
                          ColMoonA = Color.FromArgb(254, 243, 199), // 月亮亮面
                          ColMoonB = Color.FromArgb(234, 179, 8);   // 月亮暗面

    // 下拉菜单深色主题
    sealed class MenuTheme : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Color.FromArgb(15, 22, 40);
        public override Color MenuBorder => Color.FromArgb(46, 59, 96);
        public override Color MenuItemSelected => Color.FromArgb(35, 46, 78);
        public override Color MenuItemBorder => Color.FromArgb(58, 71, 112);
        public override Color SeparatorDark => Color.FromArgb(46, 59, 96);
        public override Color SeparatorLight => Color.FromArgb(46, 59, 96);
    }

    // 圆角路径（按缩放）
    GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void PaintScene(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var bg = new LinearGradientBrush(ClientRectangle, ColBg1, ColBg2, 105f))
            g.FillRectangle(bg, ClientRectangle);

        // 顶部青色氛围光（随缩放）
        using (var glow = new GraphicsPath())
        {
            glow.AddEllipse(Width - P(220), -P(120), P(380), P(200));
            using (var pg = new PathGradientBrush(glow))
            {
                pg.CenterColor = Color.FromArgb(28, ColCyan);
                pg.SurroundColors = new[] { Color.FromArgb(0, ColCyan) };
                g.FillPath(pg, glow);
            }
        }

        // 月牙：用 GraphicsPath 挖空，背景渐变透出，无接缝
        using (var halo = new GraphicsPath())
        {
            halo.AddEllipse(MoonRect.X - P(6), MoonRect.Y - P(6), MoonRect.Width + P(12), MoonRect.Height + P(12));
            using (var pg = new PathGradientBrush(halo))
            {
                pg.CenterColor = Color.FromArgb(70, ColMoonB);
                pg.SurroundColors = new[] { Color.FromArgb(0, ColMoonB) };
                g.FillPath(pg, halo);
            }
        }
        // 真正的集合差集：外椭圆减去内椭圆。注意 Region(Rectangle) 是矩形区域，
        // 必须先用 GraphicsPath.AddEllipse 定义外圆，否则会画出方块被挖洞的形状。
        using (var outer = new GraphicsPath())
        {
            outer.AddEllipse(MoonRect);
            using (var crescent = new Region(outer))
            using (var cut = new GraphicsPath())
            {
                cut.AddEllipse(new Rectangle(MoonRect.X + P(10), MoonRect.Y - P(4), MoonRect.Width, MoonRect.Height));
                crescent.Exclude(cut);
                using (var brush = new LinearGradientBrush(MoonRect, ColMoonA, ColMoonB, 45f))
                    g.FillRegion(brush, crescent);
            }
        }

        using (var pen = new Pen(ColBorder))
            using (var border = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), P(14))) g.DrawPath(pen, border);
    }

    // 自绘焦点框：键盘 Tab 到危险按钮时可见，避免"焦点看不出来"
    sealed class FocusButton : Button
    {
        public FocusButton() { SetStyle(ControlStyles.OptimizedDoubleBuffer, true); }
        protected override void OnPaint(PaintEventArgs pevent)
        {
            base.OnPaint(pevent);
            if (Focused && ShowFocusCues)
            {
                var r = ClientRectangle;
                using (var pen = new Pen(Color.FromArgb(180, 255, 255, 255), 2))
                    pevent.Graphics.DrawRectangle(pen, r.X + 2, r.Y + 2, r.Width - 5, r.Height - 5);
            }
        }
    }
}

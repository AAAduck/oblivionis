// Oblivionis — 关机/重启确认对话框（立即执行，无缓冲无撤销）
// .NET 8 WinForms 单文件发布：dotnet publish -c Release
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Timer = System.Windows.Forms.Timer;

static class Program
{
    const string MutexName = @"Local\Oblivionis_SingleInstance";

    [STAThread]
    static void Main()
    {
        bool created;
        using (var mutex = new Mutex(true, MutexName, out created))
        {
            if (!created)
            {
                // 已有实例在运行：激活其窗口后直接退出
                using (var existing = Mutex.OpenExisting(MutexName))
                {
                    try { existing.ReleaseMutex(); } catch { }
                }
                Native.BringExistingWindow();
                return;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new ShutdownForm());
            GC.KeepAlive(mutex); // 保持 mutex 存活至 Application.Run 返回
        }
    }
}

public class ShutdownForm : Form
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

    // 单一 UI 状态机，取代散落的 bool，统一驱动按钮与状态栏
    enum UiState { Idle, Immediate, Scheduled, Error }
    UiState state = UiState.Idle;

    float S => DeviceDpi / 96f;                       // 设计基准 96 DPI
    int P(int designPx) => (int)Math.Round(designPx * S); // 所有像素布局统一缩放
    Size PS(int w, int h) => new Size(P(w), P(h));
    Rectangle MoonRect => new Rectangle(P(28), P(24), P(42), P(42));

    int menuClosedAt = -10000;                        // 菜单关闭节流（TickCount64）
    bool dropdown = true, arrowHit;                   // 忘却钮右侧 ▼ 下拉热区
    Timer countdown, stateTimer, fadeTimer;           // 倒计时 / 瞬时提示 / 渐隐
    float fadeStep;                                   // 渐隐进度 0→1
    Stopwatch countdownClock;                         // 单调时钟，不受系统改时间影响
    double scheduledSeconds;                          // 定时关机总秒数
    Label lblState;
    Button btnRestart, btnConfirm;
    Font fontUi, fontTitle, fontSub, fontCard, fontArrow, fontState;
    Image sakiko;
    System.IO.Stream sakikoStream, voiceStream;
    SoundPlayer voice;
    bool voiceLoaded;

    public ShutdownForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        TopMost = true;
        Text = "Oblivionis · 忘却时刻";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = PS(420, 318);                   // 统一缩放窗体尺寸
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = ColBg1;
        fontUi = new Font("Microsoft YaHei UI", 9.5f);
        Font = fontUi;
        Paint += OnPaint;
        Load += delegate { Region = new Region(Rounded(new Rectangle(0, 0, Width, Height), P(14))); };
        DpiChanged += delegate { Region = new Region(Rounded(new Rectangle(0, 0, Width, Height), P(14))); };
        MouseDown += OnFormMouseDown;

        fontTitle = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold);
        fontSub = new Font("Segoe UI", 7.5f);
        fontCard = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        fontArrow = new Font("Segoe UI", 9f, FontStyle.Bold);
        fontState = new Font("Microsoft YaHei UI", 9f);

        var title = MakeLabel("Oblivionis · 忘却时刻", fontTitle, ColInk, 84, 22);
        var sub = MakeLabel("SHUTDOWN CONFIRMATION", fontSub, ColDim, 86, 50);
        title.MouseDown += Drag;
        sub.MouseDown += Drag;
        MakeLabel("确定让这台电脑进入忘却吗？", new Font("Microsoft YaHei UI", 10f, FontStyle.Bold), ColInk, 28, 84);
        MakeLabel("未保存的工作将会丢失。", new Font("Microsoft YaHei UI", 9f), ColDim, 28, 110);

        var info = new Panel { Bounds = new Rectangle(P(28), P(138), P(364), P(76)) };
        info.Paint += (s, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            var card = new Rectangle(0, 0, info.Width - 1, info.Height - 1);
            using (var path = Rounded(card, P(10)))
            using (var fill = new SolidBrush(Color.FromArgb(15, 22, 40)))
            using (var pen = new Pen(ColTrack))
            {
                e.Graphics.FillPath(fill, path);
                e.Graphics.DrawPath(pen, path);
            }
            using (var b = new SolidBrush(ColInk))
                e.Graphics.DrawString("さあ始めよう、今宵のマスカレイド。", fontCard, b, P(20), P(28));
        };

        lblState = MakeLabel("", fontState, ColCyan, 28, 288);
        lblState.TextAlign = ContentAlignment.MiddleCenter;
        lblState.Size = PS(364, 20);
        stateTimer = new Timer { Interval = 10000 };
        stateTimer.Tick += delegate { StartFade(); };
        fadeTimer = new Timer { Interval = 40 };
        fadeTimer.Tick += delegate
        {
            fadeStep += 0.15f;
            if (fadeStep >= 1f)
            {
                fadeTimer.Stop();
                fadeStep = 0f;
                lblState.ForeColor = ColCyan;
                lblState.Text = "";
                return;
            }
            lblState.ForeColor = Blend(ColCyan, SampleGradientAt(lblState.Top + lblState.Height / 2), fadeStep);
        };

        var cancel = Ghost("再等等", 28, 1, ColInk, ColBtnLn);
        cancel.Click += delegate { Close(); };

        btnRestart = Ghost("重返舞会", 152, 2, ColCyan, ColCyan, true);
        btnRestart.Click += delegate { FireShutdown("/r /t 0", "已执行立即重启（shutdown /r /t 0）"); };

        btnConfirm = Solid("忘却", 276, 0);
        btnConfirm.Paint += (s, e) =>
        {
            if (!dropdown) return;
            TextRenderer.DrawText(e.Graphics, "▼", fontArrow,
                new Rectangle(P(75), 0, P(39), btnConfirm.Height), Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        };
        btnConfirm.MouseMove += (s, e) => btnConfirm.Cursor = dropdown && e.X >= P(75) ? Cursors.Hand : Cursors.Default;
        btnConfirm.MouseLeave += (s, e) => { btnConfirm.Cursor = Cursors.Default; arrowHit = false; };
        btnConfirm.MouseDown += (s, e) => arrowHit = dropdown && e.X >= P(75);
        btnConfirm.MouseUp += (s, e) => { if (!btnConfirm.ClientRectangle.Contains(e.Location)) arrowHit = false; };
        btnConfirm.Click += delegate
        {
            if (arrowHit) { arrowHit = false; ShowSleepMenu(btnConfirm); return; }
            if (FireShutdown("/s /t 0", "已执行立即关机（shutdown /s /t 0）"))
            {
                dropdown = false;
                btnConfirm.Text = "忘却进行中…";
            }
        };

        Controls.AddRange(new Control[] { title, sub, info, lblState, cancel, btnRestart, btnConfirm });

        // 右上角 Q版祥子贴纸：图片延迟到布局后加载，语音首次点击才加载
        var asm = GetType().Assembly;
        sakikoStream = asm.GetManifestResourceStream("sakiko.png");
        voiceStream = asm.GetManifestResourceStream("cn019.wav");
        var sticker = new PictureBox
        {
            Bounds = new Rectangle(P(314), P(16), P(98), P(96)),
            SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent,
            Cursor = Cursors.Hand, AccessibleName = "丰川祥子贴纸，点击播放语音"
        };
        sticker.Click += delegate
        {
            if (!voiceLoaded)
            {
                voice = new SoundPlayer(voiceStream);
                voice.Load();
                voiceLoaded = true;
            }
            voice.Play();
        };
        Controls.Add(sticker);
        sticker.BringToFront();
        Shown += delegate
        {
            sakiko = Image.FromStream(sakikoStream);
            sticker.Image = sakiko;
            cancel.Focus();
        };

        // 安全默认：不设 AcceptButton，回车不会误触关机；Esc 仍由 CancelButton 处理
        CancelButton = cancel;
        ActiveControl = cancel;
    }

    Label MakeLabel(string text, Font font, Color color, int x, int y) => new Label
    {
        Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent,
        Bounds = new Rectangle(P(x), P(y), P(364), P(24))
    };

    // 幽灵钮（描边，半透明底色 + 自绘焦点框）
    Button Ghost(string text, int x, int tab, Color fg, Color border, bool bold = false)
    {
        var b = new FocusButton
        {
            Text = text, ForeColor = fg,
            BackColor = Color.FromArgb(18, 26, 48),
            FlatStyle = FlatStyle.Flat,
            Bounds = new Rectangle(P(x), P(234), P(114), P(42)),
            TabIndex = tab,
            Font = new Font("Microsoft YaHei UI", 9.5f * S, bold ? FontStyle.Bold : FontStyle.Regular),
            AccessibleName = text
        };
        b.FlatAppearance.BorderColor = border;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(35, 46, 78);
        return b;
    }

    // 主行动钮（玫红实心）
    Button Solid(string text, int x, int tab) => new FocusButton
    {
        Text = text, ForeColor = Color.White, BackColor = ColRose,
        FlatStyle = FlatStyle.Flat,
        Bounds = new Rectangle(P(x), P(234), P(114), P(42)),
        TabIndex = tab,
        Font = new Font("Microsoft YaHei UI", 9.5f * S, FontStyle.Bold),
        FlatAppearance = { BorderSize = 0, MouseOverBackColor = ColRoseHi },
        AccessibleName = text
    };

    // 投出立即类命令：仅退出码 0 算成功；失败保持界面可用并提示
    bool FireShutdown(string args, string okState)
    {
        if (state != UiState.Idle) return false;
        var r = RunShutdown(args);
        if (!r.Ok)
        {
            state = UiState.Error;
            StickyText("执行失败：" + r.Message);
            return false;
        }
        state = UiState.Immediate;
        StateText(okState);
        return true;
    }

    // 到点退场；倒计时进行中绝不启动渐隐
    void StateText(string text)
    {
        StopFade();
        stateTimer.Stop(); stateTimer.Start();
        lblState.ForeColor = ColCyan;
        lblState.Text = text;
    }

    void StartFade()
    {
        if (state == UiState.Scheduled) return;
        stateTimer.Stop();
        fadeStep = 0f;
        fadeTimer.Start();
    }

    void StopFade()
    {
        fadeTimer.Stop();
        fadeStep = 0f;
    }

    void StickyText(string text)
    {
        StopFade();
        stateTimer.Stop();
        lblState.ForeColor = ColCyan;
        lblState.Text = text;
    }

    static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));

    // 渐变底色采样：让渐隐终点与背景自然融合
    Color SampleGradientAt(int y)
    {
        float t = Math.Max(0f, Math.Min(1f, y / (float)Math.Max(1, ClientSize.Height)));
        double angle = 105 * Math.PI / 180.0;
        float fx = (float)(Math.Cos(angle) * 0.5 + Math.Sin(angle) * 0.5);
        float fy = (float)(Math.Sin(angle) * 0.5 - Math.Cos(angle) * 0.5);
        float k = Math.Max(0f, Math.Min(1f, fx * 0.5f + fy * t));
        return Blend(ColBg1, ColBg2, k);
    }

    struct CmdResult { public bool Ok; public string Message; }

    // 统一执行 shutdown.exe：全路径、重定向 stderr、等退出码
    CmdResult RunShutdown(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "shutdown.exe"), args)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            using (var p = Process.Start(psi))
            {
                if (p == null) return new CmdResult { Ok = false, Message = "无法启动 shutdown.exe" };
                string err = p.StandardError.ReadToEnd();
                string output = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(3000)) { try { p.Kill(); } catch { } return new CmdResult { Ok = false, Message = "命令执行超时" }; }
                if (p.ExitCode != 0)
                {
                    string msg = string.IsNullOrWhiteSpace(err) ? string.IsNullOrWhiteSpace(output) ? "系统命令返回错误 " + p.ExitCode : output.Trim() : err.Trim();
                    return new CmdResult { Ok = false, Message = msg };
                }
                return new CmdResult { Ok = true, Message = "" };
            }
        }
        catch (Exception ex)
        {
            return new CmdResult { Ok = false, Message = ex.Message };
        }
    }

    // 覆盖式投递：先 /a，区分“无在途计划”，超时/真错误不再投递新命令
    bool ReplaceShutdown(string args)
    {
        var cancel = RunShutdown("/a");
        if (!cancel.Ok && !cancel.Message.Contains("1116") && !cancel.Message.Contains("not scheduled"))
        {
            StickyText("取消旧计划失败：" + cancel.Message);
            return false;
        }
        return RunShutdown(args).Ok;
    }

    // 「晚点睡」下拉菜单
    void ShowSleepMenu(Control anchor)
    {
        if (Environment.TickCount64 - menuClosedAt < 250) return;
        var menu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            Font = fontUi,
            Renderer = new ToolStripProfessionalRenderer(new MenuTheme()),
            BackColor = Color.FromArgb(15, 22, 40)
        };
        menu.Closed += delegate { menuClosedAt = (int)Environment.TickCount64; };

        var sleep = new ToolStripMenuItem("晚点睡") { ForeColor = ColInk };
        foreach (var (text, secs) in new[] { ("15 分钟后", 900), ("30 分钟后", 1800), ("1 小时后", 3600), ("2 小时后", 7200) })
        {
            var item = new ToolStripMenuItem(text) { ForeColor = ColInk };
            item.Click += delegate { Schedule(secs, text); };
            sleep.DropDownItems.Add(item);
        }
        sleep.DropDown.Renderer = menu.Renderer;
        sleep.DropDown.Font = menu.Font;
        ((ToolStripDropDownMenu)sleep.DropDown).ShowImageMargin = false;
        ((ToolStripDropDown)sleep.DropDown).BackColor = Color.FromArgb(15, 22, 40);

        var cancel = new ToolStripMenuItem("取消已定的关机") { ForeColor = ColInk, Enabled = state == UiState.Scheduled };
        cancel.Click += delegate { CancelSchedule(); };

        menu.Items.Add(sleep);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(cancel);
        menu.Show(anchor, new Point(P(anchor.Width - 39), P(anchor.Height)));
    }

    // 定时关机：覆盖旧计划；仅成功后进入 Scheduled
    void Schedule(int secs, string text)
    {
        if (state == UiState.Scheduled && !ReplaceShutdown("/s /t " + secs))
        {
            StickyText("执行失败：无法投递定时关机");
            return;
        }
        if (state != UiState.Scheduled && !RunShutdown("/s /t " + secs).Ok)
        {
            StickyText("执行失败：无法投递定时关机");
            return;
        }
        state = UiState.Scheduled;
        dropdown = true;
        scheduledSeconds = secs;
        countdownClock = Stopwatch.StartNew();
        StopFade(); stateTimer.Stop();
        lblState.ForeColor = ColCyan;
        lblState.Text = CountText(TimeSpan.FromSeconds(secs));
        StartCountdown();
    }

    void CancelSchedule()
    {
        var r = RunShutdown("/a");
        if (!r.Ok)
        {
            StickyText("取消失败：" + r.Message);
            return;
        }
        state = UiState.Idle;
        StopCountdown();
        StateText("回想.....");
    }

    static string CountText(TimeSpan left)
    {
        var fmt = left.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss";
        return "距忘却还剩 " + left.ToString(fmt);
    }

    void StartCountdown()
    {
        StopCountdown();
        countdown = new Timer { Interval = 1000 };
        countdown.Tick += delegate
        {
            double leftSec = scheduledSeconds - countdownClock.Elapsed.TotalSeconds;
            if (leftSec <= 0)
            {
                StopCountdown();
                lblState.ForeColor = ColCyan;
                lblState.Text = "忘却已至";
                return;
            }
            lblState.Text = CountText(TimeSpan.FromSeconds(Math.Ceiling(leftSec)));
        };
        countdown.Start();
    }

    void StopCountdown()
    {
        if (countdown == null) return;
        countdown.Stop(); countdown.Dispose(); countdown = null;
    }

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

    void OnPaint(object sender, PaintEventArgs e)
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
        using (var crescent = new GraphicsPath())
        {
            crescent.AddEllipse(MoonRect);
            var cut = new Rectangle(MoonRect.X + P(10), MoonRect.Y - P(4), MoonRect.Width, MoonRect.Height);
            using (var inner = new GraphicsPath())
            {
                inner.AddEllipse(cut);
                inner.Reverse(); // 反转内圆绕向，FillPath 才会把它当作“洞”而不是第二个实心圆
                crescent.AddPath(inner, false);
            }
            using (var brush = new LinearGradientBrush(MoonRect, ColMoonA, ColMoonB, 45f))
                g.FillPath(brush, crescent);
        }

        using (var pen = new Pen(ColBorder))
            g.DrawPath(pen, Rounded(new Rectangle(0, 0, Width - 1, Height - 1), P(14)));
    }

    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    void Drag(object sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1, 0x2, 0); }
    }

    void OnFormMouseDown(object sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (MoonRect.Contains(e.Location)) { WindowState = FormWindowState.Minimized; return; }
        Drag(sender, e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stateTimer?.Dispose(); fadeTimer?.Dispose(); StopCountdown();
            fontUi?.Dispose(); fontTitle?.Dispose(); fontSub?.Dispose();
            fontCard?.Dispose(); fontArrow?.Dispose(); fontState?.Dispose();
            sakiko?.Dispose(); sakikoStream?.Dispose(); voiceStream?.Dispose();
            voice?.Dispose(); Icon?.Dispose();
        }
        base.Dispose(disposing);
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

static class Native
{
    const int WM_SETTEXT = 0x000C;
    const int WM_SYSCOMMAND = 0x0112;
    const int SC_RESTORE = 0xF120;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    public static void BringExistingWindow()
    {
        var h = FindWindow(null, "Oblivionis · 忘却时刻");
        if (h == IntPtr.Zero) return;
        if (IsIconic(h)) SendMessage(h, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
        SetForegroundWindow(h);
    }
}

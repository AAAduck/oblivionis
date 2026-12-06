using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed partial class ShutdownForm : Form
{
    readonly PowerController power;
    readonly Timer clock = new() { Interval = 1000 };
    readonly Timer hintTimer = new() { Interval = 10000 };
    readonly Timer fade = new() { Interval = 40 };
    readonly ToolTip tips = new();
    readonly Font ui = new("Microsoft YaHei UI", 9.5f), bold = new("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
        titleFont = new("Microsoft YaHei UI", 12f, FontStyle.Bold), subFont = new("Segoe UI", 7.5f);
    readonly Label status;
    readonly Button close, restart, confirm, arrow;
    readonly ContextMenuStrip menu;
    readonly ToolStripMenuItem durations, cancelPlan, refreshPlan, details;
    Image stickerImage;
    Stream stickerStream, voiceStream;
    SoundPlayer voice;
    bool shown, closeWhenDone;
    long nextSyncAt, menuClosedAt = -1000;
    string transient;
    int fadeStep;

    int P(int n) => (int)Math.Round(n * DeviceDpi / 96.0);
    Rectangle MoonRect => new(P(28), P(24), P(42), P(42));

    internal ShutdownForm(PowerController power)
    {
        this.power = power;
        SuspendLayout();
        // 控件用 96 DPI 设计尺寸交给 WinForms 缩放；自绘部分才手动乘 DPI。
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = ui;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = ShowInTaskbar = DoubleBuffered = true;
        Text = NativeWindow.Title;
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ClientSize = new Size(420, 318);
        BackColor = ColBg1;
        Paint += PaintScene;
        SizeChanged += (_, _) => UpdateCorners();
        DpiChanged += (_, _) => UpdateCorners();
        MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            if (MoonRect.Contains(e.Location)) WindowState = FormWindowState.Minimized;
            else NativeWindow.Drag(Handle);
        };

        AddLabel(Text, titleFont, ColInk, 84, 22, 226, 26).MouseDown += DragLabel;
        AddLabel("SHUTDOWN CONFIRMATION", subFont, ColDim, 86, 50, 210, 20).MouseDown += DragLabel;
        AddLabel("确定让这台电脑进入忘却吗？", bold, ColInk, 28, 84, 282, 25);
        AddLabel("请先保存工作。立即关机和重启不可撤销。", ui, ColDim, 28, 110, 360, 23);
        var card = new Panel { Bounds = new Rectangle(28, 138, 364, 76) };
        card.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Rounded(new Rectangle(0, 0, card.Width - 1, card.Height - 1), P(10));
            using var fill = new SolidBrush(Color.FromArgb(15, 22, 40));
            using var pen = new Pen(ColTrack);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(pen, path);
            TextRenderer.DrawText(e.Graphics, "さあ始めよう、今宵のマスカレイド。", bold,
                new Rectangle(P(18), 0, card.Width - P(20), card.Height), ColInk, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        };
        Controls.Add(card);

        close = AddButton("再等等", 28, 114, 0, ColInk);
        restart = AddButton("重返舞会", 152, 114, 1, ColCyan);
        confirm = AddButton("忘却", 276, 77, 2, Color.White, solid: true);
        arrow = AddButton("▼", 354, 38, 3, Color.White, solid: true);
        confirm.AccessibleName = "忘却（立即关机）";
        restart.AccessibleName = "重返舞会（立即重启）";
        arrow.AccessibleName = "晚点睡：定时关机、取消与刷新";
        tips.SetToolTip(arrow, arrow.AccessibleName);
        close.Click += (_, _) => Close();
        restart.Click += async (_, _) => await power.ImmediateAsync(PowerAction.Restart);
        confirm.Click += async (_, _) => await power.ImmediateAsync(PowerAction.Shutdown);
        arrow.Click += (_, _) => ShowSleepMenu();

        menu = new ContextMenuStrip
        {
            ShowImageMargin = false, Font = ui, Renderer = new ToolStripProfessionalRenderer(new MenuTheme()),
            BackColor = Color.FromArgb(15, 22, 40)
        };
        menu.Closed += (_, _) => menuClosedAt = Environment.TickCount64;
        durations = MenuItem("晚点睡");
        foreach (var (caption, minutes) in new[] { ("15 分钟后", 15), ("30 分钟后", 30), ("1 小时后", 60), ("2 小时后", 120) })
        {
            var item = MenuItem(caption);
            item.Click += async (_, _) => await power.ScheduleAsync(TimeSpan.FromMinutes(minutes));
            durations.DropDownItems.Add(item);
        }
        durations.DropDown.Renderer = menu.Renderer;
        durations.DropDown.BackColor = menu.BackColor;
        ((ToolStripDropDownMenu)durations.DropDown).ShowImageMargin = false;
        cancelPlan = MenuItem("取消已定的关机");
        cancelPlan.Click += async (_, _) => await power.CancelAsync();
        refreshPlan = MenuItem("重新读取系统计划");
        refreshPlan.Click += async (_, _) => await power.RefreshAsync();
        details = MenuItem("查看错误详情…");
        details.Click += (_, _) => ShowError();
        menu.Items.AddRange(new ToolStripItem[] { durations, cancelPlan, new ToolStripSeparator(), refreshPlan, details });

        status = AddLabel("", ui, ColCyan, 28, 282, 364, 28);
        status.TextAlign = ContentAlignment.MiddleCenter;
        status.AutoEllipsis = true;
        status.Click += (_, _) => ShowError();
        hintTimer.Tick += (_, _) => { hintTimer.Stop(); fadeStep = 0; fade.Start(); };
        fade.Tick += (_, _) =>
        {
            if (transient == null || ++fadeStep >= 7) { StopHint(); UpdateStatus(); return; }
            float t = fadeStep / 7f;
            status.ForeColor = Color.FromArgb((int)(ColCyan.R * (1 - t) + ColBg2.R * t),
                (int)(ColCyan.G * (1 - t) + ColBg2.G * t), (int)(ColCyan.B * (1 - t) + ColBg2.B * t));
        };

        var sticker = new PictureBox
        {
            Bounds = new Rectangle(314, 16, 98, 96), SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.Transparent, Cursor = Cursors.Hand, AccessibleName = "丰川祥子贴纸，点击播放语音"
        };
        sticker.Click += (_, _) =>
        {
            if (voice == null)
            {
                voiceStream = typeof(ShutdownForm).Assembly.GetManifestResourceStream("cn019.wav");
                if (voiceStream == null) return;
                voice = new SoundPlayer(voiceStream);
            }
            voice.Play();
        };
        Controls.Add(sticker);
        CancelButton = close; // 不设 AcceptButton；默认焦点永远不落在危险操作上。
        ActiveControl = close;
        power.Changed += OnPowerChanged;
        clock.Tick += async (_, _) => await TickAsync();
        Shown += async (_, _) =>
        {
            stickerStream = typeof(ShutdownForm).Assembly.GetManifestResourceStream("sakiko.png");
            if (stickerStream != null) sticker.Image = stickerImage = Image.FromStream(stickerStream);
            shown = true;
            close.Focus();
            clock.Start();
            await power.RefreshAsync();
        };
        Activated += async (_, _) => { if (shown && power.CanRefresh) await power.RefreshAsync(manual: false); };
        ResumeLayout(false);
        UpdateCorners();
        OnPowerChanged();
    }

    void OnPowerChanged()
    {
        restart.Enabled = confirm.Enabled = power.CanImmediate;
        arrow.Enabled = power.CanRefresh;
        durations.Enabled = power.CanSchedule;
        cancelPlan.Enabled = power.CanCancel;
        refreshPlan.Enabled = power.CanRefresh;
        details.Visible = power.Error != null;
        if (power.Operation == null)
        {
            nextSyncAt = Environment.TickCount64 + (power.Plan?.Phase == PlanPhase.Executing ? 3000 : 30000);
            if (power.Feedback != null) { StopHint(); transient = power.Feedback; hintTimer.Start(); }
            if (closeWhenDone) { BeginInvoke((Action)Close); return; }
        }
        if (power.Error != null || power.Writing || power.Plan?.Phase == PlanPhase.Scheduled) StopHint();
        UpdateStatus();
    }

    async Task TickAsync()
    {
        UpdateStatus();
        if (!power.CanRefresh) return;
        // 睡眠、调时、其他窗口修改/禁用/删除任务：到期立刻核对，等待或倒计时时定期读回。
        bool expired = power.Plan?.Phase == PlanPhase.Scheduled && power.Remaining == TimeSpan.Zero;
        if (expired || (power.Plan?.Phase is PlanPhase.Scheduled or PlanPhase.Executing && Environment.TickCount64 >= nextSyncAt))
            await power.RefreshAsync(manual: false);
    }

    void UpdateStatus()
    {
        string error = power.Error;
        string text;
        if (power.Writing) text = power.Operation;
        else if (error != null) text = "操作未完成（点此查看）：" + error.Split('\n')[0].Trim();
        else if (power.ImmediateSent is PowerAction action) text = action == PowerAction.Restart ? "立即重启请求已提交。" : "立即关机请求已提交。";
        else if (power.Plan?.Phase == PlanPhase.Scheduled)
        {
            var left = TimeSpan.FromSeconds(Math.Ceiling(power.Remaining.TotalSeconds));
            text = left <= TimeSpan.Zero ? "计划已到点，正在核对…" : "距忘却还剩 " + left.ToString(left.TotalHours >= 1 ? @"hh\:mm\:ss" : @"mm\:ss");
        }
        else text = power.Plan?.Notice ?? transient ?? (power.Plan == null ? power.Operation ?? "正在读取定时计划…" : "");
        if (status.Text != text) status.Text = text;
        if (!fade.Enabled) status.ForeColor = error == null ? ColCyan : ColMoonA;
        status.Cursor = error == null ? Cursors.Default : Cursors.Hand;
        string tip = error ?? (power.Plan?.Phase == PlanPhase.Scheduled ? $"系统计划：{power.Plan.DueUtc?.ToLocalTime():yyyy-MM-dd HH:mm:ss}" : "");
        if (tips.GetToolTip(status) != tip) tips.SetToolTip(status, tip);
    }

    void StopHint() { hintTimer.Stop(); fade.Stop(); fadeStep = 0; transient = null; }

    void ShowError()
    {
        if (power.Error is string error) MessageBox.Show(this, error + "\n\n可从 ▼ 重新读取系统计划，再手动重试。", "忘却时刻 · 系统返回", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    static ToolStripMenuItem MenuItem(string text) => new(text) { ForeColor = ColInk };
    void ShowSleepMenu()
    {
        if (power.CanRefresh && Environment.TickCount64 - menuClosedAt >= 250)
            menu.Show(arrow, new Point(0, arrow.Height)); // 控件坐标已经是实际像素
    }

    Label AddLabel(string text, Font font, Color color, int x, int y, int w, int h)
    {
        var label = new Label { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent, Bounds = new Rectangle(x, y, w, h) };
        Controls.Add(label);
        return label;
    }

    Button AddButton(string text, int x, int w, int tab, Color color, bool solid = false)
    {
        var b = new FocusButton
        {
            Text = text, ForeColor = color, AccessibleName = text, TabIndex = tab,
            Font = tab == 0 ? ui : bold, BackColor = solid ? ColRose : ColBg2,
            FlatStyle = FlatStyle.Flat, Bounds = new Rectangle(x, 234, w, 42)
        };
        b.FlatAppearance.BorderSize = solid ? 0 : 1;
        b.FlatAppearance.BorderColor = tab == 0 ? ColBtnLn : color;
        b.FlatAppearance.MouseOverBackColor = solid ? ColRoseHi : Color.FromArgb(35, 46, 78);
        Controls.Add(b);
        return b;
    }

    void UpdateCorners()
    {
        if (ClientSize.Width <= P(28) || ClientSize.Height <= P(28)) return;
        using var outline = Rounded(ClientRectangle, P(14));
        Region = new Region(outline); // WinForms 负责替换和释放旧 Region
    }

    void DragLabel(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) NativeWindow.Drag(Handle); }

    // 使用窗口电源消息而非静态 SystemEvents 订阅；消息已投递到 UI 线程。
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if (shown && !IsDisposed && m.Msg == 0x0218 && m.WParam.ToInt32() is 7 or 18) // WM_POWERBROADCAST / resume
            BeginInvoke((Action)(async () => await power.RefreshAsync(manual: false)));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && power.Writing)
        {
            closeWhenDone = true; // 不打断已经明确请求的任务注册/删除；完成即退出，不弹确认框。
            e.Cancel = true;
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            shown = false;
            power.Changed -= OnPowerChanged;
            clock.Dispose(); hintTimer.Dispose(); fade.Dispose(); tips.Dispose(); menu.Dispose();
            voice?.Dispose(); voiceStream?.Dispose(); stickerImage?.Dispose(); stickerStream?.Dispose();
            ui.Dispose(); bold.Dispose(); titleFont.Dispose(); subFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

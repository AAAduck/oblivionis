using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Xml.Linq;
using System.Windows.Forms;

// 默认只操作内存；--windows-readonly 另做一次系统只读查询和未注册任务定义的往返解析。
internal static class Checks
{
    static readonly DateTimeOffset Now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
    const string SampleSid = "S-1-5-21-111-222-333-1001";
    static readonly TimeSpan Delay = TimeSpan.FromMinutes(15);
    static int passed;

    static async Task<int> Main(string[] args)
    {
        // RunAsync 的子进程始终是本测试程序，不启动任何电源工具。
        if (args is ["--child-output"]) { Console.Out.Write(new string('x', 96000)); Console.Error.Write(new string('y', 96000)); return 0; }
        if (args is ["--child-error"]) { Console.Error.WriteLine("simulated error"); return 23; }
        if (args is ["--child-wait"]) { await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }
        try
        {
            await Check("恢复与跨睡眠倒计时", Restore);
            await Check("设置、替换、取消均读回系统结果", ReplaceAndCancel);
            await Check("替换/取消失败保留旧计划和错误详情", WriteFailures);
            await Check("读回失败保守锁定，手动刷新可恢复", ReadFailures);
            await Check("命令执行中不重复投递", InFlight);
            await Check("立即命令的失败重试与投递前复核", Immediate);
            await Check("一次性 UTC 任务、权限与电源策略", Definition);
            await Check("到期、错过、运行、禁用与非本程序的任务", Inspect);
            await Check("立即命令参数无缓冲且不通过 shell", ArgsOnly);
            await Check("进程双管道、退出码与超时（无害子进程）", Runner);
            await Check("窗体初始焦点和定时锁（不显示窗口）", FormControls);
            if (args.Contains("--windows-readonly")) await Check("Windows 只读查询和未注册任务定义解析", WindowsReadOnly);
            Console.WriteLine($"通过 {passed} 组检查；未注册或删除系统任务，未执行关机或重启。");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    static async Task Check(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }
    static void Expect(bool ok, string why) { if (!ok) throw new InvalidOperationException(why); }
    static async Task<T> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); } catch (T ex) { return ex; }
        throw new InvalidOperationException("应当报告 " + typeof(T).Name);
    }

    sealed class Clock : TimeProvider { public DateTimeOffset NowUtc = Now; public override DateTimeOffset GetUtcNow() => NowUtc; }
    sealed class FakeSchedule : IShutdownSchedule
    {
        public PlanSnapshot Current = new(PlanPhase.None);
        public int Reads, Writes, Cancels;
        public bool FailRead, FailWrite, FailCancel;
        public Task<PlanSnapshot> ReadAsync() { Reads++; if (FailRead) throw new IOException("read denied"); return Task.FromResult(Current); }
        public Task ScheduleAsync(DateTimeOffset due) { Writes++; if (FailWrite) throw new IOException("update denied"); Current = new(PlanPhase.Scheduled, due); return Task.CompletedTask; }
        public Task CancelAsync() { Cancels++; if (FailCancel) throw new IOException("delete denied"); Current = new(PlanPhase.None); return Task.CompletedTask; }
    }
    sealed class FakeCommand : IPowerCommand
    {
        public int Calls; public bool Fail; public TaskCompletionSource Gate;
        public Task ExecuteAsync(PowerAction _) { Calls++; if (Fail) throw new InvalidOperationException("system rejected"); return Gate?.Task ?? Task.CompletedTask; }
    }
    sealed class Setup
    {
        public readonly Clock Time = new(); public readonly FakeSchedule Tasks = new(); public readonly FakeCommand Cmd = new();
        public readonly PowerController Ui;
        public Setup() => Ui = new(Tasks, Cmd, Time);
    }

    static async Task Restore()
    {
        var s = new Setup(); var due = Now + Delay;
        s.Tasks.Current = new(PlanPhase.Scheduled, due);
        Expect(!s.Ui.CanImmediate, "未查询前未锁住立即操作");
        await s.Ui.RefreshAsync();
        s.Time.NowUtc = Now.AddMinutes(11); // 没有任何计时器 tick，模拟睡眠
        Expect(s.Ui.Remaining == TimeSpan.FromMinutes(4) && !s.Ui.CanImmediate && s.Ui.CanCancel, "恢复后倒计时不正确");
        s.Time.NowUtc = due.AddDays(1);
        Expect(s.Ui.Remaining == TimeSpan.Zero, "倒计时不能为负");
        s.Tasks.Current = new(PlanPhase.None); // 系统中已有外部变更
        await s.Ui.RefreshAsync(false);
        Expect(s.Ui.CanImmediate && s.Tasks.Writes == 0 && s.Tasks.Cancels == 0 && s.Cmd.Calls == 0, "查询不应有写副作用");
    }

    static async Task ReplaceAndCancel()
    {
        var s = new Setup(); await s.Ui.RefreshAsync();
        await s.Ui.ScheduleAsync(Delay); Expect(s.Ui.Plan.DueUtc == Now + Delay, "设置失败");
        await s.Ui.ScheduleAsync(Delay * 2); Expect(s.Ui.Plan.DueUtc == Now + Delay * 2 && s.Tasks.Cancels == 0, "不应先删后建");
        await s.Ui.ImmediateAsync(PowerAction.Restart); Expect(s.Cmd.Calls == 0, "定时期间允许了立即命令");
        await s.Ui.CancelAsync();
        Expect(s.Ui.CanImmediate && !s.Ui.CanCancel && s.Tasks.Reads == 4 && s.Tasks.Writes == 2 && s.Tasks.Cancels == 1, "修改后未正确读回/解锁");
    }

    static async Task WriteFailures()
    {
        var s = new Setup(); s.Tasks.Current = new(PlanPhase.Scheduled, Now + Delay);
        await s.Ui.RefreshAsync(); s.Tasks.FailWrite = s.Tasks.FailCancel = true;
        await s.Ui.ScheduleAsync(Delay * 2);
        Expect(s.Ui.Error.Contains("update denied") && s.Ui.Plan.DueUtc == Now + Delay && s.Ui.CanCancel, "替换失败丢失旧计划或错误详情");
        await s.Ui.CancelAsync(); await s.Ui.RefreshAsync(false);
        Expect(s.Ui.Error.Contains("delete denied") && !s.Ui.CanImmediate, "后台刷新不应抹掉操作错误");
        s.Tasks.FailCancel = false; await s.Ui.CancelAsync();
        Expect(s.Ui.Error == null && s.Ui.CanImmediate, "失败后未能重试");
    }

    static async Task ReadFailures()
    {
        var s = new Setup(); s.Tasks.FailRead = true; await s.Ui.RefreshAsync();
        Expect(!s.Ui.CanImmediate && !s.Ui.CanSchedule && s.Ui.CanRefresh && s.Ui.Error.Contains("read denied"), "查不明时应锁定并可恢复");
        s.Tasks.FailRead = false; await s.Ui.RefreshAsync(); Expect(s.Ui.CanImmediate && s.Ui.Error == null, "刷新后仍锁死");
        s.Tasks.FailRead = true; await s.Ui.ScheduleAsync(Delay);
        Expect(s.Ui.Plan == null && s.Ui.Error.Contains("read denied") && !s.Ui.CanImmediate, "写后读回失败时不应宣称 Idle");
        s.Tasks.FailRead = false; await s.Ui.RefreshAsync(); Expect(s.Ui.CanCancel && s.Tasks.Writes == 1, "读回成功后不应重复写入");
    }

    static async Task InFlight()
    {
        var s = new Setup(); await s.Ui.RefreshAsync(); s.Cmd.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = s.Ui.ImmediateAsync(PowerAction.Shutdown);
        Expect(!pending.IsCompleted && s.Ui.Writing && !s.Ui.CanRefresh, "执行中未上锁");
        await s.Ui.ImmediateAsync(PowerAction.Restart); await s.Ui.ScheduleAsync(Delay);
        s.Cmd.Gate.SetResult(); await pending; await s.Ui.ImmediateAsync(PowerAction.Restart);
        Expect(s.Cmd.Calls == 1 && s.Tasks.Writes == 0 && s.Ui.ImmediateSent == PowerAction.Shutdown && !s.Ui.CanImmediate, "重复命令或成功状态错误");
    }

    static async Task Immediate()
    {
        var s = new Setup(); await s.Ui.RefreshAsync(); s.Cmd.Fail = true;
        await s.Ui.ImmediateAsync(PowerAction.Restart);
        Expect(s.Ui.CanImmediate && s.Ui.ImmediateSent == null && s.Ui.Error.Contains("system rejected"), "失败后不应锁死或虚报成功");
        s.Tasks.Current = new(PlanPhase.Scheduled, Now + Delay); await s.Ui.ImmediateAsync(PowerAction.Restart);
        Expect(s.Cmd.Calls == 1 && s.Ui.CanCancel, "未复核刚出现的系统计划");
        await s.Ui.CancelAsync(); s.Cmd.Fail = false; await s.Ui.ImmediateAsync(PowerAction.Restart);
        Expect(s.Cmd.Calls == 2 && s.Ui.ImmediateSent == PowerAction.Restart, "手动重试失败");
    }

    static Task Definition()
    {
        var root = XElement.Parse(WindowsShutdownSchedule.MakeDefinition(SampleSid, Now.ToOffset(TimeSpan.FromHours(8))));
        string Value(string name) => root.Descendants().Single(e => e.Name.LocalName == name).Value;
        Expect(Value("StartBoundary") == "2030-01-02T03:04:05Z" && Value("EndBoundary") == "2030-01-02T03:06:05Z", "必须是绝对 UTC 时间");
        Expect(Value("WakeToRun") == "true" && Value("StartWhenAvailable") == "false" && Value("DisallowStartIfOnBatteries") == "false", "唤醒或错过策略错误");
        Expect(Value("LogonType") == "InteractiveToken" && Value("RunLevel") == "LeastPrivilege" && Value("UserId") == SampleSid, "运行身份错误");
        Expect(Value("Arguments") == "/s /t 0" && Value("Command") == Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "定时动作不正确");
        return Task.CompletedTask;
    }

    static async Task Inspect()
    {
        string xml = WindowsShutdownSchedule.MakeDefinition(SampleSid, Now);
        PlanSnapshot Get(int state, int seconds, DateTime last = default, int result = 0) => WindowsShutdownSchedule.Describe(xml, SampleSid, state, last, result, Now.AddSeconds(seconds));
        Expect(Get(3, -60).DueUtc == Now && Get(3, -60).Phase == PlanPhase.Scheduled, "未恢复未来计划");
        Expect(Get(1, -60).Phase == PlanPhase.None && Get(4, 5).Phase == PlanPhase.Executing && Get(2, 0).Phase == PlanPhase.Executing, "禁用/已启动状态不正确");
        Expect(Get(3, 45).Phase == PlanPhase.Executing && Get(3, 130).Phase == PlanPhase.None, "未正确处理尚无结果与过期");
        Expect(Get(3, 5, Now.LocalDateTime, 5).Notice.Contains("00000005"), "缺少任务执行错误码");
        Expect(Get(3, 5, Now.LocalDateTime).Notice.Contains("已提交"), "结果不应当作计算机已关机");
        await Throws<InvalidOperationException>(() => Task.FromResult(WindowsShutdownSchedule.Describe(xml, SampleSid + "0", 3, default, 0, Now)));
        await Throws<InvalidOperationException>(() => Task.FromResult(WindowsShutdownSchedule.Describe(xml.Replace("/s /t 0", "/?"), SampleSid, 3, default, 0, Now)));
    }

    static Task ArgsOnly()
    {
        foreach (var action in new[] { PowerAction.Shutdown, PowerAction.Restart })
        {
            var psi = WindowsPowerCommand.CommandFor(action);
            Expect(!psi.UseShellExecute && psi.FileName == Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "应直接使用系统程序");
            Expect(psi.ArgumentList.SequenceEqual(new[] { action == PowerAction.Shutdown ? "/s" : "/r", "/t", "0" }), "不允许给立即命令添加缓冲");
        }
        return Task.CompletedTask;
    }

    static async Task Runner()
    {
        ProcessStartInfo Child(string arg)
        {
            var p = new ProcessStartInfo(Environment.ProcessPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            if (Path.GetFileNameWithoutExtension(p.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) p.ArgumentList.Add(typeof(Checks).Assembly.Location);
            p.ArgumentList.Add(arg); return p;
        }
        await WindowsPowerCommand.RunAsync(Child("--child-output"), TimeSpan.FromSeconds(8));
        var ex = await Throws<InvalidOperationException>(() => WindowsPowerCommand.RunAsync(Child("--child-error"), TimeSpan.FromSeconds(8)));
        Expect(ex.Message.Contains("23") && ex.Message.Contains("simulated error"), "未保留原始退出码/错误输出");
        await Throws<TimeoutException>(() => WindowsPowerCommand.RunAsync(Child("--child-wait"), TimeSpan.FromMilliseconds(350)).WaitAsync(TimeSpan.FromSeconds(7)));
    }

    static Task FormControls()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var s = new Setup(); using var form = new ShutdownForm(s.Ui);
                var b = form.Controls.OfType<Button>().ToDictionary(b => b.Text);
                Expect(form.AcceptButton == null && form.ActiveControl == b["再等等"] && !b["忘却"].Enabled, "初始焦点/按钮不安全");
                s.Ui.RefreshAsync().GetAwaiter().GetResult(); Expect(b["忘却"].Enabled && b["重返舞会"].Enabled, "空闲按钮未解锁");
                s.Ui.ScheduleAsync(Delay).GetAwaiter().GetResult();
                Expect(!b["忘却"].Enabled && !b["重返舞会"].Enabled && b["▼"].Enabled, "定时后应只保留下拉按钮和关闭");
                done.SetResult();
            }
            catch (Exception ex) { done.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); return done.Task;
    }

    static async Task WindowsReadOnly()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User.Value;
        object service = null, definition = null;
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
            ((dynamic)service).Connect(); definition = ((dynamic)service).NewTask(0);
            ((dynamic)definition).XmlText = WindowsShutdownSchedule.MakeDefinition(sid, Now);
            var parsed = WindowsShutdownSchedule.Describe((string)((dynamic)definition).XmlText, sid, 3, default, 0, Now.AddMinutes(-1));
            Expect(parsed.DueUtc == Now, "Windows 规范化后的定义无法读回");
        }
        finally
        {
            if (definition != null) Marshal.ReleaseComObject(definition);
            if (service != null) Marshal.ReleaseComObject(service);
        }
        _ = await new WindowsShutdownSchedule().ReadAsync(); // 唯一的真实系统计划操作：GetTask
    }
}

using System;
using System.Threading.Tasks;

// 只在调用者（窗体的 UI 线程）上更新内存状态。系统任务是定时计划的唯一来源。
internal sealed class PowerController
{
    readonly IShutdownSchedule schedule;
    readonly IPowerCommand command;
    readonly TimeProvider clock;

    internal PowerController(IShutdownSchedule schedule, IPowerCommand command, TimeProvider clock = null)
    {
        this.schedule = schedule;
        this.command = command;
        this.clock = clock ?? TimeProvider.System;
    }

    internal event Action Changed;
    internal PlanSnapshot Plan { get; private set; } // null = 尚未查明，不等于没有计划
    internal string Error { get; private set; }
    internal string Feedback { get; private set; }
    internal string Operation { get; private set; }
    internal bool Writing { get; private set; }
    internal PowerAction? ImmediateSent { get; private set; }
    internal bool CanRefresh => Operation == null && ImmediateSent == null;
    internal bool CanImmediate => CanRefresh && Plan?.Phase == PlanPhase.None;
    internal bool CanSchedule => CanRefresh && Plan?.Phase is PlanPhase.None or PlanPhase.Scheduled;
    internal bool CanCancel => CanRefresh && Plan?.Phase == PlanPhase.Scheduled;
    internal TimeSpan Remaining
    {
        get
        {
            var left = Plan?.DueUtc - clock.GetUtcNow();
            return left > TimeSpan.Zero ? left.Value : TimeSpan.Zero;
        }
    }

    void Begin(string operation, bool writing = false)
    {
        Operation = operation;
        Writing = writing;
        Changed?.Invoke();
    }

    void End()
    {
        Writing = false;
        Operation = null;
        Changed?.Invoke();
    }

    async Task ReadPlanAsync()
    {
        try { Plan = await schedule.ReadAsync(); }
        catch { Plan = null; throw; } // 读取失败时绝不能假装 Idle
    }

    internal async Task RefreshAsync(bool manual = true)
    {
        if (!CanRefresh) return;
        Begin("正在核对系统计划…");
        try
        {
            var previous = Plan;
            await ReadPlanAsync();
            // 后台检查不抹去上一次写操作的错误；手动刷新成功才清理提示。
            if (manual || previous == null) Error = null;
            Feedback = previous?.Phase == PlanPhase.Scheduled && Plan.Phase == PlanPhase.None
                ? "系统已无待执行计划。" : null;
        }
        catch (Exception ex) { Error = "无法读取定时计划：" + ex.Message; }
        finally { End(); }
    }

    internal Task ScheduleAsync(TimeSpan delay)
    {
        if (!CanSchedule) return Task.CompletedTask;
        if (delay <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(delay));
        // 任务计划程序以秒为精度；写入、读回和倒计时使用同一个 UTC 基准。
        var due = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().Add(delay).ToUnixTimeSeconds());
        return ChangePlanAsync("设置定时关机", () => schedule.ScheduleAsync(due), null);
    }

    internal Task CancelAsync() => CanCancel
        ? ChangePlanAsync("取消定时关机", schedule.CancelAsync, "回想…… 已取消定时关机。")
        : Task.CompletedTask;

    async Task ChangePlanAsync(string name, Func<Task> change, string success)
    {
        Begin("正在" + name + "…", writing: true);
        Error = Feedback = null;
        try
        {
            try { await change(); Feedback = success; }
            catch (Exception ex) { Error = name + "失败：" + ex.Message; }
            // 更新失败也读回：旧任务可能仍然有效，不凭返回错误或本地旧时间猜测。
            try { await ReadPlanAsync(); }
            catch (Exception ex)
            {
                Feedback = null;
                string detail = "无法核对当前系统计划：" + ex.Message;
                Error = Error == null ? detail : Error + Environment.NewLine + detail;
            }
        }
        finally { End(); }
    }

    internal async Task ImmediateAsync(PowerAction action)
    {
        if (!CanImmediate) return;
        Begin(action == PowerAction.Restart ? "正在提交立即重启…" : "正在提交立即关机…", writing: true);
        Error = Feedback = null;
        try
        {
            // 另一个同用户会话或任务计划程序可能刚刚改变计划；不要凭旧 UI 越过定时锁。
            try { await ReadPlanAsync(); }
            catch (Exception ex) { Error = "未执行立即操作，无法核对定时计划：" + ex.Message; return; }
            if (Plan.Phase != PlanPhase.None) return;
            await command.ExecuteAsync(action);
            ImmediateSent = action;
        }
        catch (Exception ex) { Error = "立即操作未能确认成功：" + ex.Message; }
        finally { End(); }
    }
}

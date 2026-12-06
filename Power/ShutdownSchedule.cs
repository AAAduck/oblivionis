using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Xml.Linq;

internal enum PlanPhase { None, Scheduled, Executing }
internal sealed record PlanSnapshot(PlanPhase Phase, DateTimeOffset? DueUtc = null, string Notice = null);

internal interface IShutdownSchedule
{
    Task<PlanSnapshot> ReadAsync();
    Task ScheduleAsync(DateTimeOffset dueUtc);
    Task CancelAsync();
}

// 无本地镜像/偏好文件。只管理当前用户的这个任务，不枚举、不取消机器上的其他关机请求。
internal sealed class WindowsShutdownSchedule : IShutdownSchedule
{
    const int Create = 2, Update = 4, InteractiveToken = 3;
    const int FileNotFound = unchecked((int)0x80070002);
    static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    static string Name(string sid) => "Oblivionis.Sleep." + sid;
    static string Source(string sid) => "Oblivionis:Sleep:v1:" + sid;
    static string ShutdownExe => Path.Combine(Environment.SystemDirectory, "shutdown.exe");
    static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public Task<PlanSnapshot> ReadAsync() => WithTask((folder, task, sid) =>
        task == null ? new PlanSnapshot(PlanPhase.None) : InspectTask(task, sid));

    public Task ScheduleAsync(DateTimeOffset dueUtc) => WithTask((folder, task, sid) =>
    {
        if (task != null) CheckWritable(task, sid);
        if (dueUtc <= DateTimeOffset.UtcNow) throw new InvalidOperationException("计划时刻已过，请重新选择时长。");
        // 一次注册，不先删旧任务；CREATE 不覆盖并发出现的同名任务，UPDATE 不会意外新建。
        object updated = ((dynamic)folder).RegisterTask(Name(sid), MakeDefinition(sid, dueUtc),
            task == null ? Create : Update, sid, null, InteractiveToken, null);
        Release(updated);
        return true;
    });

    public Task CancelAsync() => WithTask((folder, task, sid) =>
    {
        if (task != null)
        {
            CheckWritable(task, sid);
            try { ((dynamic)folder).DeleteTask(Name(sid), 0); }
            catch (Exception ex) when (ex.HResult == FileNotFound) { /* 已被用户删除 */ }
        }
        return true;
    });

    static Task<T> WithTask<T>(Func<object, object, string, T> operation) => Task.Run(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("无法识别当前 Windows 用户。");
        object service = null, folder = null, task = null;
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true));
            ((dynamic)service).Connect();
            folder = ((dynamic)service).GetFolder(@"\");
            try { task = ((dynamic)folder).GetTask(Name(sid)); }
            catch (Exception ex) when (ex.HResult == FileNotFound) { /* 正常：无计划 */ }
            return operation(folder, task, sid);
        }
        catch (COMException ex)
        {
            throw new InvalidOperationException($"任务计划程序：{ex.Message} (0x{ex.HResult:X8})", ex);
        }
        finally { Release(task); Release(folder); Release(service); }
    });

    static void Release(object value)
    {
        if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    static PlanSnapshot InspectTask(object task, string sid)
    {
        dynamic t = task;
        return Describe((string)t.Xml, sid, (int)t.State, (DateTime)t.LastRunTime, (int)t.LastTaskResult, DateTimeOffset.UtcNow);
    }

    static void CheckWritable(object task, string sid)
    {
        if (InspectTask(task, sid).Phase == PlanPhase.Executing)
            throw new InvalidOperationException("计划已到执行阶段，不能再修改；请刷新查看结果。");
    }

    internal static string MakeDefinition(string sid, DateTimeOffset dueUtc)
    {
        XElement E(string name, params object[] children) => new XElement(Ns + name, children);
        return E("Task", new XAttribute("version", "1.2"),
            E("RegistrationInfo", E("Author", "Oblivionis"), E("Description", "忘却时刻 · 晚点睡（一次性定时关机）"), E("Source", Source(sid))),
            E("Triggers", E("TimeTrigger", E("StartBoundary", Stamp(dueUtc)), E("EndBoundary", Stamp(dueUtc.AddMinutes(2))))),
            E("Principals", E("Principal", new XAttribute("id", "User"), E("UserId", sid), E("LogonType", "InteractiveToken"), E("RunLevel", "LeastPrivilege"))),
            E("Settings", E("MultipleInstancesPolicy", "IgnoreNew"), E("DisallowStartIfOnBatteries", false), E("StopIfGoingOnBatteries", false),
                E("StartWhenAvailable", false), E("AllowStartOnDemand", false), E("WakeToRun", true), E("DeleteExpiredTaskAfter", "PT1H")),
            E("Actions", new XAttribute("Context", "User"), E("Exec", E("Command", ShutdownExe), E("Arguments", "/s /t 0")))
        ).ToString(SaveOptions.DisableFormatting);
    }

    // 读取系统当前定义，而非进程里保存的最初选择。拒绝接管同名的外来/已改作他用的任务。
    internal static PlanSnapshot Describe(string xml, string sid, int state, DateTime lastRun, int result, DateTimeOffset now)
    {
        var root = XElement.Parse(xml);
        XElement Only(string group)
        {
            var nodes = root.Element(Ns + group)?.Elements().Take(2).ToArray();
            return nodes?.Length == 1 ? nodes[0] : null;
        }
        var trigger = Only("Triggers");
        var action = Only("Actions");
        var principal = Only("Principals");
        string start = (string)trigger?.Element(Ns + "StartBoundary");
        string end = (string)trigger?.Element(Ns + "EndBoundary");
        if ((string)root.Element(Ns + "RegistrationInfo")?.Element(Ns + "Source") != Source(sid) ||
            (string)principal?.Element(Ns + "UserId") != sid ||
            trigger?.Name != Ns + "TimeTrigger" || trigger.Element(Ns + "Repetition") != null ||
            action?.Name != Ns + "Exec" || !string.Equals((string)action.Element(Ns + "Command"), ShutdownExe, StringComparison.OrdinalIgnoreCase) ||
            (string)action.Element(Ns + "Arguments") != "/s /t 0" ||
            !DateTimeOffset.TryParse(start, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var boundary) ||
            !DateTimeOffset.TryParse(end, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var expiry) || expiry <= boundary)
            throw new InvalidOperationException("同名系统任务不属于本程序或其定义已被修改；请在任务计划程序中核对。不会覆盖或删除它。");
        var due = boundary.ToUniversalTime();
        if (state == 1 || (bool?)trigger.Element(Ns + "Enabled") == false)
            return new(PlanPhase.None, Notice: "定时任务已在系统中禁用。可重新选择时长。");
        if (state == 2 || state == 4) return new(PlanPhase.Executing, due, "系统正在处理到期的定时任务。");
        if (state != 3) throw new InvalidOperationException("系统无法确认任务状态，请稍后刷新。");
        if (due > now) return new(PlanPhase.Scheduled, due);
        // 读取与触发并非原子操作：到达计划时刻并不代表系统已经执行成功。
        if (lastRun.Year > 1900 && lastRun.ToUniversalTime() >= due.UtcDateTime.AddSeconds(-1))
            return new(PlanPhase.None, Notice: result == 0 ? "本次定时任务已提交关机命令。" : $"到期任务未成功：系统返回 0x{result:X8}。可重新定时。");
        if (now < expiry) return new(PlanPhase.Executing, due, "计划已到点，等待系统报告结果…");
        return new(PlanPhase.None, Notice: "计划已过期，未见本次执行记录；不会补发关机。");
    }
}

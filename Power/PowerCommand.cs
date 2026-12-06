using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

internal enum PowerAction { Shutdown, Restart }

internal interface IPowerCommand
{
    Task ExecuteAsync(PowerAction action);
}

internal sealed class WindowsPowerCommand : IPowerCommand
{
    // 仅这两个由界面明确选择的立即操作。不给 shell 拼命令，不引入宽限期。
    internal static ProcessStartInfo CommandFor(PowerAction action)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        psi.ArgumentList.Add(action switch
        {
            PowerAction.Shutdown => "/s", PowerAction.Restart => "/r",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        });
        psi.ArgumentList.Add("/t");
        psi.ArgumentList.Add("0");
        return psi;
    }

    public Task ExecuteAsync(PowerAction action) => RunAsync(CommandFor(action), TimeSpan.FromSeconds(5));

    internal static async Task RunAsync(ProcessStartInfo command, TimeSpan timeout)
    {
        using var process = Process.Start(command) ?? throw new InvalidOperationException("无法启动系统命令。");
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            // 同时排空两条管道；超时覆盖读取和退出，不因某一条管道写满而互等。
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            // 有些 Windows 管道的进行中读取不能立即取消；不能等所有读取都退出后才处理超时。
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token))
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            if (process.ExitCode == 0) return;
            string reason = (await error.ConfigureAwait(false)).Trim();
            if (reason.Length == 0) reason = (await output.ConfigureAwait(false)).Trim();
            if (reason.Length == 0) reason = new Win32Exception(process.ExitCode).Message;
            throw new InvalidOperationException($"{Path.GetFileName(command.FileName)} 返回 {process.ExitCode}：{reason}");
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { }
            throw new TimeoutException("等待系统命令响应超时。Windows 可能已经收到请求；请先检查系统状态，程序不会自动重试。");
        }
    }
}

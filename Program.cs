using System;
using System.Threading;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // 只以此命名对象的生命周期标识实例；第二个进程不应释放第一个进程的锁。
        using var instance = new Mutex(false, @"Local\Oblivionis_SingleInstance", out bool first);
        if (!first)
        {
            NativeWindow.BringExistingWindow();
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new ShutdownForm(new PowerController(new WindowsShutdownSchedule(), new WindowsPowerCommand())));
    }
}

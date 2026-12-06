using System;
using System.Runtime.InteropServices;

internal static class NativeWindow
{
    internal const string Title = "Oblivionis · 忘却时刻";
    const int WM_SYSCOMMAND = 0x0112, SC_RESTORE = 0xF120, WM_NCLBUTTONDOWN = 0x00A1, HTCAPTION = 2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr handle, int msg, IntPtr wParam, IntPtr lParam);

    internal static void BringExistingWindow()
    {
        var handle = FindWindow(null, Title);
        if (handle == IntPtr.Zero) return;
        if (IsIconic(handle)) SendMessage(handle, WM_SYSCOMMAND, (IntPtr)SC_RESTORE, IntPtr.Zero);
        SetForegroundWindow(handle);
    }

    internal static void Drag(IntPtr handle)
    {
        ReleaseCapture();
        SendMessage(handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }
}

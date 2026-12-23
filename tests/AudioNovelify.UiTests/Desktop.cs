using System.Runtime.InteropServices;
using Xunit;

namespace AudioNovelify.UiTests;

internal static class Desktop
{
    /// <summary>Skips the calling [SkippableFact] when there is no visible Windows desktop to automate.</summary>
    public static void SkipIfNotInteractive()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "UI tests need Windows UI Automation.");
        Skip.IfNot(HasVisibleWindowStation(), "UI tests need an interactive desktop (not a service, headless or locked session).");
    }

    private static bool HasVisibleWindowStation()
    {
        const int UoiFlags = 1;
        const int WsfVisible = 1;
        return Environment.UserInteractive
            && GetUserObjectInformation(GetProcessWindowStation(), UoiFlags, out var info, Marshal.SizeOf<UserObjectFlags>(), out _)
            && (info.Flags & WsfVisible) != 0
            && GetForegroundWindow() != IntPtr.Zero; // zero while the workstation is locked
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UserObjectFlags
    {
        public int Inherit;
        public int Reserved;
        public int Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, out UserObjectFlags info, int length, out int needed);
}

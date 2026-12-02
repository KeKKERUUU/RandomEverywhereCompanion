using System.Diagnostics;
using System.Runtime.InteropServices;
using RandomEverywhereInstaller.App.Services;
using RandomEverywhereInstaller.Core.Services;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    private static int RunChoiceFixture(string title, bool accept)
    {
        var result = new WindowsDialogService().Choose(title, "Select defaults",
            [new("one", "One", "", true), new("two", "Two", "", false), new("three", "Three", "", true)]);
        return (accept ? result?.SequenceEqual(["one", "three"]) == true : result is null) ? 0 : 1;
    }

    private static void NativeChoiceFallback()
    {
        foreach (var accept in new[] { true, false })
        {
            var title = "RE choice " + Guid.NewGuid().ToString("N");
            using var child = StartExitFixture("--choice-fixture", title, accept.ToString());
            try
            {
                IntPtr prompt = IntPtr.Zero;
                Check(SpinWait.SpinUntil(() =>
                {
                    prompt = FindWindow("#32770", title);
                    return child.HasExited || prompt != IntPtr.Zero && GetWindowThreadProcessId(prompt, out var pid) != 0 && pid == child.Id;
                }, TimeSpan.FromSeconds(15)) && !child.HasExited, "The fallback failed before showing its native confirmation");
                const uint wmCommand = 0x0111;
                Check(PostMessage(prompt, wmCommand, new IntPtr(accept ? 6 : 7), IntPtr.Zero), "Could not answer the fixture confirmation");
                Check(child.WaitForExit(10000) && child.ExitCode == 0, "The native fallback returned the wrong choices");
            }
            finally { if (!child.HasExited) { child.Kill(true); child.WaitForExit(); } }
        }
    }
}

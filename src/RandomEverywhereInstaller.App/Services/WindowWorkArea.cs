using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using RandomEverywhereInstaller.Diagnostics;

namespace RandomEverywhereInstaller.App.Services;

/// <summary>Keep borderless maximization inside the current monitor's physical work area.</summary>
public static class WindowWorkArea
{
    public static Size MinimumSize(Size work) => new(Math.Min(1060, work.Width), Math.Min(700, work.Height));
    public static Rect RelativeBounds(Rect monitor, Rect work) =>
        new(work.Left - monitor.Left, work.Top - monitor.Top, work.Width, work.Height);

    public static void Attach(Window window)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source is null) return;
        var updating = false;
        void Update(bool trace)
        {
            if (updating) return;
            updating = true;
            try
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (!GetMonitorInfo(MonitorFromWindow(source.Handle, 2), ref info)) return;
                var dpi = VisualTreeHelper.GetDpi(window);
                var work = new Size(info.Work.AsRect().Width / dpi.DpiScaleX, info.Work.AsRect().Height / dpi.DpiScaleY);
                var minimum = MinimumSize(work);
                window.MinWidth = minimum.Width; window.MinHeight = minimum.Height;
                if (window.WindowState == WindowState.Normal)
                { window.Width = Math.Min(window.Width, work.Width); window.Height = Math.Min(window.Height, work.Height); }
                if (trace) SessionDiagnostics.Write(FormattableString.Invariant(
                    $"[WINDOW] work_pixels={info.Work.Right-info.Work.Left}x{info.Work.Bottom-info.Work.Top}; dpi={dpi.PixelsPerInchX:F0}x{dpi.PixelsPerInchY:F0}; work_dip={work.Width:F1}x{work.Height:F1}; minimum_dip={minimum.Width:F1}x{minimum.Height:F1}"));
            }
            finally { updating = false; }
        }
        source.AddHook(HandleMessage);
        window.DpiChanged += (_, _) => Update(true);
        window.LocationChanged += (_, _) => Update(false);
        window.Closed += (_, _) => { if (!source.IsDisposed) source.RemoveHook(HandleMessage); };
        Update(true);
    }

    private static nint HandleMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int getMinMaxInfo = 0x24;
        if (message != getMinMaxInfo) return 0;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, 2), ref info)) return 0;
        var bounds = RelativeBounds(info.Monitor.AsRect(), info.Work.AsRect());
        var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        limits.MaxPosition = new PointI { X = (int)bounds.X, Y = (int)bounds.Y };
        limits.MaxSize = new PointI { X = (int)bounds.Width, Y = (int)bounds.Height };
        var dpi = GetDpiForWindow(hwnd) / 96d;
        if (dpi <= 0) dpi = 1;
        var minimum = MinimumSize(new Size(bounds.Width / dpi, bounds.Height / dpi));
        limits.MinTrackSize = new PointI { X = (int)Math.Ceiling(minimum.Width * dpi), Y = (int)Math.Ceiling(minimum.Height * dpi) };
        Marshal.StructureToPtr(limits, lParam, false);
        handled = true;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointI { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RectI
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect AsRect() => new(Left, Top, Right - Left, Bottom - Top);
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public RectI Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo { public PointI Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}

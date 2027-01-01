using System.Diagnostics;
using System.ComponentModel;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ModelContextProtocol;

namespace CsiMcp;

internal static class WindowCapture
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint window, nint deviceContext, uint flags);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint window, uint command);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);

    public static string SavePng(int processId, string pngPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = ToolPath.Absolute(pngPath, "PNG file");
        if (!Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new McpException("invalid_path: A screenshot path must end in .png.");
        using var process = Process.GetProcessById(processId);
        nint window = 0;
        for (int i = 0; i < 20 && window == 0; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            process.Refresh();
            window = process.MainWindowHandle;
            if (window == 0) Thread.Sleep(100);
        }
        if (window == 0) throw new McpException($"window_unavailable: CSI PID {processId} has no visible main window.");
        bool minimized = IsIconic(window);
        nint previousForeground = GetForegroundWindow();
        bool raised = false;
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (minimized) ShowWindow(window, 9); // SW_RESTORE
            UpdateWindow(window);
            if (!GetWindowRect(window, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top)
                throw new McpException("screenshot_failed: Could not read the CSI window bounds.");
            using var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var graphics = Graphics.FromImage(bitmap);
                nint dc = graphics.GetHdc();
                try
                {
                    // Request the window's own pixels, including its rendered client area.
                    // Copying from the desktop would capture overlapping applications.
                    PrintWindow(window, dc, attempt % 2 == 0 ? 2u : 0u);
                }
                finally { graphics.ReleaseHdc(dc); }
                if (HasDetail(bitmap)) break;
                Thread.Sleep(150); // A restored GPU view may need a few frames to repaint.
            }
            if (!HasDetail(bitmap))
            {
                // Some CSI renderers do not paint into PrintWindow's device context. Use
                // screen pixels only if the entire rectangle belongs to the visible CSI window.
                raised = previousForeground != window && SetForegroundWindow(window);
                var bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                if (!Uncovered(window, bounds)) throw new McpException("screenshot_failed: CSI returned a blank image and its window is obscured or off screen.");
                try
                {
                    using var graphics = Graphics.FromImage(bitmap);
                    graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
                }
                catch (Win32Exception ex)
                {
                    throw new McpException($"screenshot_failed: Windows could not read desktop pixels for CSI. Use an interactive Windows desktop. {ex.Message}", ex);
                }
                if (!Uncovered(window, bounds) || !HasDetail(bitmap))
                    throw new McpException("screenshot_failed: The desktop could not provide an unobscured CSI window image.");
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            bitmap.Save(temp, ImageFormat.Png);
            File.Move(temp, path, true);
            return path;
        }
        finally
        {
            if (minimized) ShowWindow(window, 6); // SW_MINIMIZE
            if (raised && GetForegroundWindow() == window) SetForegroundWindow(previousForeground);
            Cleanup.DeleteTemporaryFile(temp);
        }
    }

    private static bool HasDetail(Bitmap image)
    {
        var first = image.GetPixel(0, 0);
        for (int y = 0; y < image.Height; y += Math.Max(1, image.Height / 50))
            for (int x = 0; x < image.Width; x += Math.Max(1, image.Width / 50))
                if (image.GetPixel(x, y) != first) return true;
        return false;
    }

    private static bool Uncovered(nint window, Rectangle bounds)
    {
        if (!IsWindowVisible(window) || !Screen.AllScreens.Any(s => s.Bounds.Contains(bounds)) ||
            !GetWindowRect(window, out var current) ||
            bounds != Rectangle.FromLTRB(current.Left, current.Top, current.Right, current.Bottom)) return false;
        for (nint above = GetWindow(window, 3); above != 0; above = GetWindow(above, 3)) // GW_HWNDPREV
        {
            if (IsWindowVisible(above) && !IsIconic(above) && GetWindowRect(above, out var r) &&
                bounds.IntersectsWith(Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom))) return false;
        }
        return true;
    }
}

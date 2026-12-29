using Screen = System.Windows.Forms.Screen;
using SkiaSharp;

namespace Wayu;

internal sealed record CaptureScreen(string Device, int X, int Y, int Width, int Height)
{
    static readonly Lock gate = new();
    static CaptureScreen[]? snapshot;
    static long refreshed;

    static CaptureScreen() => Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => InvalidateCache();

    internal static void InvalidateCache()
    {
        lock (gate) snapshot = null;
    }

    internal static CaptureScreen? Find(string device)
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            if (snapshot == null || now - refreshed >= 2000)
            {
                snapshot = Screen.AllScreens.OrderByDescending(s => s.Primary).Select(s =>
                {
                    var b = s.Bounds;
                    return new CaptureScreen(s.DeviceName, b.X, b.Y, b.Width, b.Height);
                }).ToArray();
                refreshed = now;
            }
            return string.IsNullOrEmpty(device) ? snapshot.FirstOrDefault() :
                snapshot.FirstOrDefault(s => string.Equals(s.Device, device, StringComparison.OrdinalIgnoreCase));
        }
    }

    internal Region? Resolve(Options options)
    {
        if (!string.IsNullOrEmpty(options.ChatDisplay) &&
            !string.Equals(options.ChatDisplay, Device, StringComparison.OrdinalIgnoreCase)) return null;
        if (!options.SizeMatches(Width, Height)) return null;
        var box = options.ChatArea(Width, Height);
        return box.Within(Width, Height) ? box : null;
    }
}

internal interface ICaptureFeed : IDisposable
{
    SKBitmap? Read();
}

internal sealed class CaptureUnavailableException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    // Diagnostic reasons are selected from fixed tokens, not exception text.
    internal string DiagnosticReason { get; } = reason switch
    {
        "unsupported" or "initialize_failed" or "target_missing" or "target_closed" or
        "size_changed" or "frame_failed" or "access_lost" or "device_lost" => reason,
        _ => "error"
    };
}

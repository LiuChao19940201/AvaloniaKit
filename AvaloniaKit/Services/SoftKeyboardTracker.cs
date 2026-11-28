using Avalonia.Threading;
using System;

namespace AvaloniaKit.Services;

/// <summary>
/// 跨平台软键盘高度同步器（用于 Android WindowInsetsCompat.Type.Ime 与页面同步避让）
/// </summary>
public static class SoftKeyboardTracker
{
    private static double _currentHeightDip;

    public static double CurrentHeightDip => _currentHeightDip;

    public static event EventHandler<double>? HeightChanged;

    public static void UpdateHeight(double dipHeight)
    {
        var clamped = dipHeight > 1 ? Math.Round(dipHeight, 1) : 0;
        if (Math.Abs(clamped - _currentHeightDip) < 1.0)
            return;

        _currentHeightDip = clamped;
        if (Dispatcher.UIThread.CheckAccess())
        {
            HeightChanged?.Invoke(null, clamped);
        }
        else
        {
            Dispatcher.UIThread.Post(() => HeightChanged?.Invoke(null, clamped));
        }
    }
}

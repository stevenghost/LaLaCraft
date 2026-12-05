using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using ThreadingTimer = System.Threading.Timer;

namespace LaLaCraft;

/// <summary>
/// 通过 Windows 任务栏通知区域显示系统通知。
/// 气泡显示后自动隐藏托盘图标，避免常驻。
/// </summary>
internal static class WindowsNotification
{
    private static readonly object Sync = new();
    private static NotifyIcon? notifyIcon;
    private static ThreadingTimer? hideTimer;
    private static int notificationGeneration;

    public static bool TryShow(string title, string message, out string error)
    {
        error = string.Empty;

        try
        {
            lock (Sync)
            {
                notifyIcon ??= new NotifyIcon
                {
                    Icon = SystemIcons.Information,
                    Text = "LaLaCraft",
                };

                var generation = ++notificationGeneration;
                notifyIcon.BalloonTipTitle = title;
                notifyIcon.BalloonTipText = message;
                notifyIcon.BalloonTipIcon = ToolTipIcon.Info;
                notifyIcon.Visible = true;
                notifyIcon.ShowBalloonTip(5000);

                hideTimer?.Dispose();
                hideTimer = new ThreadingTimer(
                    _ => HideAfterBalloon(generation),
                    null,
                    6000,
                    Timeout.Infinite);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void HideAfterBalloon(int generation)
    {
        lock (Sync)
        {
            if (generation != notificationGeneration || notifyIcon is null)
                return;

            notifyIcon.Visible = false;
        }
    }

    public static void Dispose()
    {
        lock (Sync)
        {
            hideTimer?.Dispose();
            hideTimer = null;

            if (notifyIcon is null)
                return;

            notifyIcon.Visible = false;
            notifyIcon.Dispose();
            notifyIcon = null;
        }
    }
}

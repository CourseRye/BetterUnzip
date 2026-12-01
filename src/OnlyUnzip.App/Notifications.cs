using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

/// <summary>系统通知：窗口不在前台时，一轮处理完成后提醒一次。</summary>
public static class Notifications
{
    private static bool _registered;

    public static void Register(MainWindow window)
    {
        try
        {
            // 点击通知时把窗口调到前台
            AppNotificationManager.Default.NotificationInvoked += (_, _) =>
                window.DispatcherQueue.TryEnqueue(window.BringToFront);
            AppNotificationManager.Default.Register();
            _registered = true;
        }
        catch (Exception e)
        {
            // 少数系统环境不支持通知，不影响其他功能
            Services.Log(new Exception("系统通知不可用：" + e.Message));
        }
    }

    public static void Unregister()
    {
        if (!_registered) return;
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
    }

    public static void NotifyIfInBackground(MainWindow window, RunSummary summary)
    {
        if (!_registered || summary.Total == 0 || window.IsForeground) return;
        if (!Services.Settings.Snapshot().NotifyWhenDone) return;
        var title = summary.Stopped ? "已停止" : summary.Fail > 0 ? $"处理完成，{summary.Fail} 个失败" : "处理完成";
        var body = $"成功 {summary.Success} 个" +
                   (summary.Fail > 0 ? $"，失败 {summary.Fail} 个" : string.Empty) +
                   (summary.Skip > 0 ? $"，跳过 {summary.Skip} 个" : string.Empty);
        try
        {
            var notification = new AppNotificationBuilder().AddText(title).AddText(body).BuildNotification();
            AppNotificationManager.Default.Show(notification);
        }
        catch (Exception e)
        {
            Services.Log(new Exception("发送系统通知失败：" + e.Message));
        }
    }
}

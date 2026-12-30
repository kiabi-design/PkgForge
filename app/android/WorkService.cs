using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace PkgForge.Droid
{
  /// <summary>Keeps the process alive while a long job runs.</summary>
  [Service(Exported = false, ForegroundServiceType = ForegroundService.TypeDataSync)]
  public class WorkService : Service
  {
    PowerManager.WakeLock wake;

    public override IBinder OnBind(Intent intent) => null;

    public override StartCommandResult OnStartCommand(Intent intent, StartCommandFlags flags, int startId)
    {
      var manager = (NotificationManager)GetSystemService(NotificationService);
      manager.CreateNotificationChannel(new NotificationChannel("work", "PKG Forge", NotificationImportance.Low));
      var note = new Notification.Builder(this, "work")
        .SetContentTitle("PKG Forge")
        .SetContentText("…")
        .SetSmallIcon(Android.Resource.Drawable.StatSysDownload)
        .SetOngoing(true)
        .Build();
      // Every start command must promote the service, including the one that stops it.
      StartForeground(1, note, ForegroundService.TypeDataSync);

      if (intent?.Action == "start")
      {
        if (wake == null)
        {
          wake = ((PowerManager)GetSystemService(PowerService)).NewWakeLock(WakeLockFlags.Partial, "PkgForge:job");
          wake.Acquire(6L * 60 * 60 * 1000);
        }
      }
      else
      {
        StopForeground(StopForegroundFlags.Remove);
        StopSelf(startId);
      }
      return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
      if (wake?.IsHeld == true) wake.Release();
      wake = null;
      base.OnDestroy();
    }
  }
}

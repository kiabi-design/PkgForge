using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace PkgForge.Engine
{
  /// <summary>Progress and cancellation of one long operation.</summary>
  public class Job
  {
    public readonly CancellationTokenSource Cancel = new CancellationTokenSource();
    public Action<string, long, long, string> Report;
    public string File = "";
    string stage = "";
    long done, total;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly object gate = new object();

    public void Start(string name, long totalBytes)
    {
      lock (gate) { stage = name; done = 0; total = totalBytes; }
      Emit(true);
    }

    public void Add(long n)
    {
      Cancel.Token.ThrowIfCancellationRequested();
      lock (gate) done += n;
      Emit(false);
    }

    public void Set(string name, long d, long t)
    {
      Cancel.Token.ThrowIfCancellationRequested();
      lock (gate) { stage = name; done = d; total = t; }
      File = "";
      Emit(false);
    }

    void Emit(bool force)
    {
      lock (gate)
      {
        if (!force && clock.ElapsedMilliseconds < 200) return;
        clock.Restart();
        Report?.Invoke(stage, Math.Min(done, total), total, File);
      }
    }

    public void NeedSpace(string dir, long bytes)
    {
      long free;
      try { free = new DriveInfo(Path.GetFullPath(dir)).AvailableFreeSpace; }
      catch { return; }   // some mounts do not report it
      if (free > 0 && free < bytes) throw new ForgeException("NO_SPACE", $"{bytes}|{free}");
    }
  }
}

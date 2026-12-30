using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace PkgForge.Engine
{
  public class Record
  {
    public long Size;
    public long Time;
    public string Hash;
  }

  public class Changes
  {
    public List<string> Modified = new List<string>();
    public List<string> Added = new List<string>();
    public List<string> Removed = new List<string>();
  }

  /// <summary>A working folder: extracted files plus a manifest describing where they came from.</summary>
  public class Project
  {
    public const string ManifestName = ".pkgforge.json";

    public string Dir;
    public string Source;
    public string Passcode = PkgSource.ZeroPasscode;
    public string ContentId;
    public Dictionary<string, long> All = new Dictionary<string, long>(StringComparer.Ordinal);
    public Dictionary<string, Record> Extracted = new Dictionary<string, Record>(StringComparer.Ordinal);

    public static bool HasManifest(string dir) => File.Exists(System.IO.Path.Combine(dir, ManifestName));
    public string Full(string rel) => System.IO.Path.Combine(Dir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public static Project Load(string dir)
    {
      var p = new Project { Dir = dir };
      if (!HasManifest(dir)) return p;
      try
      {
        var j = JsonNode.Parse(File.ReadAllText(System.IO.Path.Combine(dir, ManifestName)));
        p.Source = (string)j["source"];
        p.Passcode = (string)j["passcode"];
        p.ContentId = (string)j["contentId"];
        foreach (var kv in j["all"].AsObject()) p.All[kv.Key] = (long)kv.Value;
        foreach (var kv in j["extracted"].AsObject())
          p.Extracted[kv.Key] = new Record { Size = (long)kv.Value["s"], Time = (long)kv.Value["t"], Hash = (string)kv.Value["h"] };
      }
      catch (Exception e) { throw new ForgeException("BAD_MANIFEST", e.Message); }
      return p;
    }

    public void Save()
    {
      var all = new JsonObject();
      foreach (var kv in All) all[kv.Key] = kv.Value;
      var ex = new JsonObject();
      foreach (var kv in Extracted)
        ex[kv.Key] = new JsonObject { ["s"] = kv.Value.Size, ["t"] = kv.Value.Time, ["h"] = kv.Value.Hash };
      var j = new JsonObject { ["source"] = Source, ["passcode"] = Passcode, ["contentId"] = ContentId, ["all"] = all, ["extracted"] = ex };
      var path = System.IO.Path.Combine(Dir, ManifestName);
      File.WriteAllText(path + ".tmp", j.ToJsonString());
      File.Move(path + ".tmp", path, true);
    }

    static bool Junk(string name)
      => name == ManifestName || name == ManifestName + ".tmp" || name == ".DS_Store" || name == ".nomedia"
         || name == "Thumbs.db" || name == "desktop.ini" || name.StartsWith("._") || name.EndsWith(".forgepart");

    public IEnumerable<string> DiskFiles()
    {
      var stack = new Stack<string>();
      stack.Push("");
      while (stack.Count > 0)
      {
        var rel = stack.Pop();
        var abs = rel == "" ? Dir : Full(rel);
        foreach (var d in Directory.GetDirectories(abs))
          stack.Push((rel == "" ? "" : rel + "/") + System.IO.Path.GetFileName(d));
        foreach (var f in Directory.GetFiles(abs))
        {
          var name = System.IO.Path.GetFileName(f);
          if (!Junk(name)) yield return (rel == "" ? "" : rel + "/") + name;
        }
      }
    }

    bool Unchanged(string rel, Record r)
    {
      var info = new FileInfo(Full(rel));
      if (info.Length != r.Size) return false;
      if (info.LastWriteTimeUtc.Ticks == r.Time) return true;
      using var f = info.OpenRead();
      using var sha = SHA256.Create();
      return Convert.ToHexString(sha.ComputeHash(f)) == r.Hash;
    }

    public Changes GetChanges()
    {
      var c = new Changes();
      var onDisk = new HashSet<string>(DiskFiles(), StringComparer.Ordinal);
      foreach (var rel in onDisk)
      {
        if (Extracted.TryGetValue(rel, out var r)) { if (!Unchanged(rel, r)) c.Modified.Add(rel); }
        else if (All.ContainsKey(rel)) c.Modified.Add(rel);   // hand-made replacement of a file that was not extracted
        else c.Added.Add(rel);
      }
      c.Removed.AddRange(Extracted.Keys.Where(k => !onDisk.Contains(k)));
      c.Modified.Sort(StringComparer.Ordinal); c.Added.Sort(StringComparer.Ordinal); c.Removed.Sort(StringComparer.Ordinal);
      return c;
    }

    /// <summary>Copies the selected files (all when the selection is empty). Never overwrites edited files.</summary>
    public static (int written, int kept) Extract(PkgSource src, string dir, IList<string> selection, Job job)
    {
      Directory.CreateDirectory(dir);
      var p = Load(dir);
      if (p.ContentId != null && p.ContentId != src.ContentId) throw new ForgeException("OTHER_GAME", p.ContentId);
      p.Source = src.Path; p.Passcode = src.Passcode; p.ContentId = src.ContentId;
      p.All = src.Items.ToDictionary(k => k.Key, k => k.Value.Size, StringComparer.Ordinal);

      bool Selected(string path) => selection == null || selection.Count == 0
        || selection.Any(s => path == s || path.StartsWith(s + "/", StringComparison.Ordinal));

      var items = src.Items.Values.Where(i => Selected(i.Path)).OrderBy(i => i.Path, StringComparer.Ordinal).ToList();
      job.Start("extract", items.Sum(i => i.Size));
      job.NeedSpace(dir, items.Where(i => !File.Exists(p.Full(i.Path))).Sum(i => i.Size));
      foreach (var d in src.Dirs.Where(Selected)) Directory.CreateDirectory(p.Full(d));

      int written = 0, kept = 0;
      try
      {
        foreach (var item in items)
        {
          job.File = item.Path;
          var target = p.Full(item.Path);
          if (File.Exists(target) && !(p.Extracted.TryGetValue(item.Path, out var old) && p.Unchanged(item.Path, old)))
          {
            kept++; job.Add(item.Size); continue;
          }
          Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
          var part = target + ".forgepart";
          string hash;
          try
          {
            using (var f = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var h = new HashingStream(f))
            {
              item.Write(h, job.Add);
              hash = h.Finish();
            }
            File.Move(part, target, true);
          }
          finally { if (File.Exists(part)) File.Delete(part); }
          var info = new FileInfo(target);
          p.Extracted[item.Path] = new Record { Size = info.Length, Time = info.LastWriteTimeUtc.Ticks, Hash = hash };
          written++;
        }
      }
      finally { p.Save(); }
      return (written, kept);
    }
  }

  sealed class HashingStream : Stream
  {
    readonly Stream inner;
    readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    public HashingStream(Stream s) { inner = s; }
    public override void Write(byte[] b, int o, int c) { hash.AppendData(b, o, c); inner.Write(b, o, c); }
    public string Finish() => Convert.ToHexString(hash.GetHashAndReset());
    public override void Flush() => inner.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
    public override long Seek(long o, SeekOrigin r) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    protected override void Dispose(bool d) { if (d) hash.Dispose(); base.Dispose(d); }
  }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.Util;

namespace PkgForge.Engine
{
  public class ForgeException : Exception
  {
    public readonly string Code;
    public ForgeException(string code, string detail = "") : base(detail) { Code = code; }
  }

  /// <summary>One file that can be copied into a folder or into a new package.</summary>
  public class Item
  {
    public string Path;                 // "eboot.bin", "sce_sys/param.sfo"
    public long Size;
    public bool Meta;                   // stored in the PKG entry table
    public Action<Stream, Action<long>> Write;

    public static Item FromBytes(string path, byte[] data, bool meta = true)
      => new Item { Path = path, Size = data.Length, Meta = meta, Write = (s, p) => { s.Write(data, 0, data.Length); p?.Invoke(data.Length); } };

    public static Item FromDisk(string path, string file) => new Item
    {
      Path = path,
      Size = new FileInfo(file).Length,
      Write = (s, p) =>
      {
        using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        var buf = new byte[1 << 20];
        long left = f.Length;
        while (left > 0)
        {
          int n = f.Read(buf, 0, (int)Math.Min(buf.Length, left));
          if (n <= 0) throw new ForgeException("FILE_CHANGED", file);
          s.Write(buf, 0, n); left -= n; p?.Invoke(n);
        }
      }
    };

    public byte[] Bytes()
    {
      var ms = new MemoryStream();
      Write(ms, null);
      return ms.ToArray();
    }
  }

  sealed class StreamWindow : IMemoryReader
  {
    readonly Stream s; readonly long start;
    public StreamWindow(Stream s, long start) { this.s = s; this.start = start; }
    public void Read(long pos, byte[] buf, int offset, int count)
    {
      lock (s)
      {
        s.Position = start + pos;
        int n = s.ReadAtLeast(buf.AsSpan(offset, count), count, false);
        if (n < count) Array.Clear(buf, offset + n, count - n);
      }
    }
    public void Dispose() { }
  }

  /// <summary>Read access to a fake PKG.</summary>
  public sealed class PkgSource : IDisposable
  {
    public const string ZeroPasscode = "00000000000000000000000000000000";

    static readonly EntryId[] Generated =
    {
      EntryId.DIGESTS, EntryId.ENTRY_KEYS, EntryId.IMAGE_KEY, EntryId.GENERAL_DIGESTS, EntryId.METAS,
      EntryId.ENTRY_NAMES, EntryId.LICENSE_DAT, EntryId.LICENSE_INFO, EntryId.PSRESERVED_DAT,
      EntryId.PLAYGO_CHUNK_DAT, EntryId.PLAYGO_CHUNK_SHA, EntryId.PLAYGO_MANIFEST_XML,
    };

    public readonly string Path;
    public readonly Pkg Pkg;
    public readonly bool PasscodeOk;
    public readonly string Passcode;
    public readonly Dictionary<string, Item> Items = new Dictionary<string, Item>(StringComparer.Ordinal);
    public readonly List<string> Dirs = new List<string>();
    public readonly List<string> Skipped = new List<string>();
    readonly FileStream fs;

    public string ContentId => Pkg.Header.content_id;

    public PkgSource(string path, string passcode = null)
    {
      Path = path;
      if (string.IsNullOrEmpty(passcode)) passcode = ZeroPasscode;
      if (passcode.Length != 32) throw new ForgeException("BAD_PASSCODE");
      fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
      try
      {
        try { Pkg = new PkgReader(fs).ReadPkg(); }
        catch (Exception e) { throw new ForgeException("NOT_PKG", e.Message); }
        if (Pkg.Header.package_size > (ulong)fs.Length && Pkg.Header.package_size != 0)
          throw new ForgeException("TRUNCATED");
        PasscodeOk = Pkg.CheckPasscode(passcode);
        Passcode = passcode;
        ReadMeta();
        if (Pkg.Header.content_type != ContentType.AL) ReadImage();
      }
      catch { fs.Dispose(); throw; }
    }

    void Add(Item item)
    {
      if (!IsSafe(item.Path)) { Skipped.Add(item.Path); return; }
      Items[item.Path] = item;
    }

    /// <summary>Rejects names that would escape the output folder.</summary>
    public static bool IsSafe(string rel)
      => rel.Length > 0 && !rel.StartsWith("/") && !rel.Contains('\\') && !rel.Contains('\0')
         && rel.Split('/').All(p => p != "" && p != "." && p != "..");

    void ReadMeta()
    {
      foreach (var meta in Pkg.Metas.Metas)
      {
        if (Generated.Contains(meta.id) || !EntryNames.IdToName.TryGetValue(meta.id, out var name)) continue;
        var m = meta;
        var path = "sce_sys/" + name;
        if (m.Encrypted && !PasscodeOk && m.KeyIndex != 3) { Skipped.Add(path); continue; }
        Add(new Item
        {
          Path = path, Size = m.DataSize, Meta = true,
          Write = (s, p) => { var d = ReadEntry(m); s.Write(d, 0, d.Length); p?.Invoke(d.Length); }
        });
      }
    }

    byte[] ReadEntry(MetaEntry m)
    {
      int stored = m.Encrypted ? (int)((m.DataSize + 15) & ~15u) : (int)m.DataSize;
      var data = new byte[stored];
      new StreamWindow(fs, m.DataOffset).Read(0, data, 0, stored);
      if (m.Encrypted)
        data = PasscodeOk ? Entry.Decrypt(data, ContentId, Passcode, m) : Entry.Decrypt(data, Pkg, m);
      Array.Resize(ref data, (int)m.DataSize);
      return data;
    }

    void ReadImage()
    {
      var ekpfs = PasscodeOk ? Crypto.ComputeKeys(ContentId, Passcode, 1) : Pkg.GetEkpfs();
      if (ekpfs == null) throw new ForgeException("ENCRYPTED");
      PfsReader inner;
      try
      {
        var outer = new PfsReader(new StreamWindow(fs, (long)Pkg.Header.pfs_image_offset), Pkg.Header.pfs_flags, ekpfs);
        inner = new PfsReader(new PFSCReader(outer.GetFile("pfs_image.dat").GetView()));
      }
      catch (Exception e) { throw new ForgeException("ENCRYPTED", e.Message); }
      Walk(inner.GetURoot(), "");
    }

    void Walk(PfsReader.Dir dir, string prefix)
    {
      foreach (var node in dir.children)
      {
        var path = prefix + node.name;
        if (node is PfsReader.Dir d)
        {
          if (!IsSafe(path)) { Skipped.Add(path); continue; }
          Dirs.Add(path);
          Walk(d, path + "/");
        }
        else if (node is PfsReader.File f)
        {
          Add(new Item
          {
            Path = path, Size = f.size,
            Write = (s, p) =>
            {
              var view = f.GetView();
              var buf = new byte[1 << 20];
              for (long pos = 0; pos < f.size;)
              {
                int n = (int)Math.Min(buf.Length, f.size - pos);
                view.Read(pos, buf, 0, n);
                s.Write(buf, 0, n); pos += n; p?.Invoke(n);
              }
            }
          });
        }
      }
    }

    public void Dispose() => fs.Dispose();
  }
}

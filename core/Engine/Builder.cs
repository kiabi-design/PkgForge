using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using LibOrbisPkg.Util;

namespace PkgForge.Engine
{
  public class BuildRequest
  {
    public string Dir;
    public string OutDir;
    public bool Patch;
    public bool OfficialPatchLayout;
    public string AppVer;
  }

  public class BuildResult
  {
    public string Path;
    public long Size;
    public int Files;
    public List<string> SfoChanges = new List<string>();
    public List<string> Warnings = new List<string>();
  }

  public static class Builder
  {
    public static BuildResult Build(BuildRequest r, Job job)
    {
      if (!Directory.Exists(r.Dir)) throw new ForgeException("NO_FOLDER", r.Dir);
      var p = Project.Load(r.Dir);
      var result = new BuildResult();
      bool managed = p.ContentId != null;
      PkgSource src = null;
      if (managed && File.Exists(p.Source)) src = new PkgSource(p.Source, p.Passcode);
      try
      {
        if (src != null && src.ContentId != p.ContentId) throw new ForgeException("OTHER_GAME", src.ContentId);
        var changes = managed ? p.GetChanges() : null;
        var disk = p.DiskFiles().ToList();
        var files = new SortedDictionary<string, Item>(StringComparer.Ordinal);
        bool sourceIsPatch = src != null && src.Pkg.Header.content_type == ContentType.DP;
        bool addon = src != null && (src.Pkg.Header.content_type == ContentType.AC || src.Pkg.Header.content_type == ContentType.AL);
        if (r.Patch && addon) throw new ForgeException("ADDON_PATCH");

        if (r.Patch && managed)
        {
          if (src == null) throw new ForgeException("NEED_SOURCE", p.Source);
          if (changes.Modified.Count + changes.Added.Count == 0) throw new ForgeException("NO_CHANGES");
          // package metadata of the base, then only what was changed
          foreach (var i in src.Items.Values.Where(i => i.Meta || i.Path == "sce_sys/keystone")) files[i.Path] = i;
          foreach (var rel in changes.Modified.Concat(changes.Added)) files[rel] = Item.FromDisk(rel, p.Full(rel));
          if (changes.Removed.Count > 0) result.Warnings.Add("PATCH_NO_DELETE");
        }
        else
        {
          if (managed && !r.Patch)
          {
            if (src == null && p.All.Keys.Any(k => !p.Extracted.ContainsKey(k))) throw new ForgeException("NEED_SOURCE", p.Source);
            if (src != null)
            {
              foreach (var i in src.Items.Values) files[i.Path] = i;
              foreach (var rel in changes.Removed) files.Remove(rel);
            }
          }
          foreach (var rel in disk) files[rel] = Item.FromDisk(rel, p.Full(rel));
        }

        if (!files.TryGetValue("sce_sys/param.sfo", out var sfoItem))
        {
          if (!disk.Contains("sce_sys/param.sfo")) throw new ForgeException("NO_SFO");
          sfoItem = Item.FromDisk("sce_sys/param.sfo", p.Full("sce_sys/param.sfo"));
        }
        var sfo = Sfo.Parse(sfoItem.Bytes());
        bool patch = r.Patch || sourceIsPatch || (!managed && (Sfo.Get(sfo, "CATEGORY") ?? "").StartsWith("gp"));
        if (!managed) addon = Sfo.Get(sfo, "CATEGORY") == "ac";
        var version = r.AppVer;
        if (r.Patch && string.IsNullOrEmpty(version) && src != null)
        {
          var baseVer = src.Items.TryGetValue("sce_sys/param.sfo", out var b) ? Sfo.Get(Sfo.Parse(b.Bytes()), "APP_VER") : null;
          var mine = Sfo.Get(sfo, "APP_VER");
          version = mine != null && baseVer != null && string.CompareOrdinal(mine, baseVer) > 0 ? mine : Sfo.NextVersion(baseVer);
        }
        result.SfoChanges = Sfo.Prepare(sfo, patch, addon, version);
        var contentId = Sfo.Get(sfo, "CONTENT_ID");
        if (src != null && contentId != src.ContentId)
        {
          if (r.Patch) throw new ForgeException("PATCH_ID", src.ContentId);
          result.Warnings.Add("ID_CHANGED");
        }
        files["sce_sys/param.sfo"] = Item.FromBytes("sce_sys/param.sfo", sfo.Serialize());

        var type = addon
          ? (src?.Pkg.Header.content_type == ContentType.AL ? VolumeType.pkg_ps4_ac_nodata : VolumeType.pkg_ps4_ac_data)
          : patch ? VolumeType.pkg_ps4_patch : VolumeType.pkg_ps4_app;
        if (type == VolumeType.pkg_ps4_app && !files.ContainsKey("eboot.bin")) result.Warnings.Add("NO_EBOOT");

        var passcode = src != null && src.PasscodeOk ? src.Passcode : PkgSource.ZeroPasscode;
        if (src != null && !src.PasscodeOk) result.Warnings.Add("PASSCODE_UNKNOWN");
        if (src != null && src.Skipped.Count > 0) result.Warnings.Add("SKIPPED:" + src.Skipped.Count);

        var root = new FSDir();
        var dirs = new Dictionary<string, FSDir>(StringComparer.Ordinal) { [""] = root };
        FSDir Dir(string path)
        {
          if (dirs.TryGetValue(path, out var d)) return d;
          int cut = path.LastIndexOf('/');
          var parent = Dir(cut < 0 ? "" : path.Substring(0, cut));
          d = new FSDir { name = path.Substring(cut + 1), Parent = parent };
          parent.Dirs.Add(d);
          return dirs[path] = d;
        }
        Dir("sce_sys");
        if (!r.Patch && src != null) foreach (var d in src.Dirs) Dir(d);

        long total = files.Values.Sum(i => i.Size);
        foreach (var item in files.Values)
        {
          int cut = item.Path.LastIndexOf('/');
          var parent = Dir(cut < 0 ? "" : item.Path.Substring(0, cut));
          var it = item;
          parent.Files.Add(new FSFile(s => { job.File = it.Path; it.Write(s, job.Add); }, item.Path.Substring(cut + 1), item.Size) { Parent = parent });
        }

        var props = new PkgProperties
        {
          ContentId = contentId,
          Passcode = passcode,
          VolumeType = type,
          TimeStamp = DateTime.UtcNow,
          UseCreationTime = true,
          RootDir = root,
          EntitlementKey = addon ? EntitlementKey(src) : null,
        };

        Directory.CreateDirectory(r.OutDir);
        var ver = Sfo.Get(sfo, "APP_VER") ?? Sfo.Get(sfo, "VERSION") ?? "01.00";
        var name = $"{contentId}-A{ver.Replace(".", "")}{(patch ? "-patch" : "")}.pkg";
        var final = Path.Combine(r.OutDir, name);
        if (src != null && Path.GetFullPath(final) == Path.GetFullPath(src.Path))
          final = Path.Combine(r.OutDir, name.Replace(".pkg", "-new.pkg"));
        var temp = final + ".part";
        job.NeedSpace(r.OutDir, total + total / 100 + 0x1000000);
        job.Start("pack", total);

        long hashed = 0, expect = 1;
        PfsBuilder.Progress = job.Set;
        Crypto.HashProgress = n => job.Set("digest", hashed += n, Math.Max(expect, hashed));
        try
        {
          using (var fs = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16))
          {
            var builder = new PkgBuilder(props) { OfficialPatchLayout = r.Patch && r.OfficialPatchLayout };
            expect = (total + 0x200000) * 3;
            builder.Write(fs, _ => job.Cancel.Token.ThrowIfCancellationRequested());
            fs.Flush(true);
          }
          File.Move(temp, final, true);
        }
        catch (IOException e) when (!(e is FileNotFoundException))
        {
          throw new ForgeException(total > uint.MaxValue ? "WRITE_BIG" : "WRITE", e.Message);
        }
        finally
        {
          PfsBuilder.Progress = null;
          Crypto.HashProgress = null;
          if (File.Exists(temp)) File.Delete(temp);
        }
        result.Path = final;
        result.Size = new FileInfo(final).Length;
        result.Files = files.Count;
        return result;
      }
      finally { src?.Dispose(); }
    }

    static string EntitlementKey(PkgSource src)
    {
      try
      {
        var lic = src.Pkg.LicenseDat;
        lic.DecryptSecretWithDebugKey();
        var key = lic.Secret.AsSpan(0x70, 16).ToArray();
        lic.EncryptSecretWithDebugKey();
        return key.ToHexCompact();
      }
      catch { return PkgSource.ZeroPasscode; }
    }

    public static (int ok, List<string> failed) Verify(string path, Job job)
    {
      using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
      Pkg pkg;
      try { pkg = new PkgReader(fs).ReadPkg(); }
      catch (Exception e) { throw new ForgeException("NOT_PKG", e.Message); }
      long hashed = 0, total = fs.Length * 3;
      job.Start("verify", total);
      Crypto.HashProgress = n => job.Set("verify", hashed += n, Math.Max(total, hashed));
      try
      {
        int ok = 0;
        var failed = new List<string>();
        foreach (var v in new PkgValidator(pkg).Validations(fs))
        {
          job.Cancel.Token.ThrowIfCancellationRequested();
          var res = v.Validate();
          if (res == PkgValidator.ValidationResult.Ok) ok++;
          else if (res == PkgValidator.ValidationResult.Fail) failed.Add(v.Name);
        }
        return (ok, failed);
      }
      finally { Crypto.HashProgress = null; }
    }
  }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using LibOrbisPkg.PKG;

namespace PkgForge.Engine
{
  /// <summary>What the shell (Android / iOS / test host) must provide.</summary>
  public interface IHost
  {
    /// <summary>Sends a JSON message to the UI. Safe to call from any thread.</summary>
    void Emit(string json);
    /// <summary>Platform methods (roots, permissions, pickers, theme). Returns null if unknown.</summary>
    Task<JsonNode> Platform(string method, JsonObject args);
    /// <summary>A long job started or ended.</summary>
    void Busy(bool busy);
  }

  public class Api
  {
    readonly IHost host;
    Job current;
    readonly object gate = new object();

    public Api(IHost host)
    {
      this.host = host;
      CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
    }

    /// <summary>Entry point for a message from the UI: {id, method, args}.</summary>
    public void Receive(string message) => Task.Run(async () =>
    {
      int id = 0;
      try
      {
        var m = JsonNode.Parse(message).AsObject();
        id = (int)m["id"];
        var method = (string)m["method"];
        var args = m["args"] as JsonObject ?? new JsonObject();
        var result = await Handle(method, args);
        Send(new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = result });
      }
      catch (Exception e) { Send(Error(id, e)); }
    });

    void Send(JsonObject o) => host.Emit(o.ToJsonString());

    static JsonObject Error(int id, Exception e)
    {
      while (e is AggregateException a && a.InnerException != null) e = a.InnerException;
      // exceptions thrown inside Parallel loops or builder callbacks may wrap a cancel
      var code = e is ForgeException f ? f.Code
        : e is OperationCanceledException ? "CANCELLED"
        : e is UnauthorizedAccessException ? "NO_ACCESS"
        : e is FileNotFoundException || e is DirectoryNotFoundException ? "NOT_FOUND"
        : e is OutOfMemoryException ? "MEMORY"
        : "ERROR";
      return new JsonObject { ["id"] = id, ["ok"] = false, ["code"] = code, ["detail"] = e.Message };
    }

    static string Str(JsonObject a, string k) => (string)a[k];
    static bool Bool(JsonObject a, string k) => a[k] != null && (bool)a[k];
    static JsonArray Arr(IEnumerable<string> s) => new JsonArray(s.Select(x => (JsonNode)x).ToArray());

    async Task<JsonNode> Handle(string method, JsonObject a)
    {
      switch (method)
      {
        case "job.cancel": current?.Cancel.Cancel(); return null;
        case "pkg.info": return Info(Str(a, "path"), Str(a, "passcode"));
        case "pkg.list": return List(Str(a, "path"), Str(a, "passcode"));
        case "pkg.extract":
          return await Long(job =>
          {
            using var src = new PkgSource(Str(a, "path"), Str(a, "passcode"));
            var sel = (a["selection"] as JsonArray)?.Select(x => (string)x).ToList();
            var (written, kept) = Project.Extract(src, Str(a, "dir"), sel, job);
            return new JsonObject { ["written"] = written, ["kept"] = kept, ["skipped"] = src.Skipped.Count, ["dir"] = Str(a, "dir") };
          });
        case "pkg.verify":
          return await Long(job =>
          {
            var (ok, failed) = Builder.Verify(Str(a, "path"), job);
            return new JsonObject { ["ok"] = ok, ["failed"] = Arr(failed) };
          });
        case "project.status": return await Long(_ => Status(Str(a, "dir")));
        case "sfo.get": return SfoGet(Str(a, "dir"));
        case "sfo.set": return SfoSet(Str(a, "dir"), a["entries"].AsArray());
        case "build":
          return await Long(job =>
          {
            var r = Builder.Build(new BuildRequest
            {
              Dir = Str(a, "dir"), OutDir = Str(a, "outDir"), Patch = Bool(a, "patch"),
              OfficialPatchLayout = Bool(a, "official"), AppVer = Str(a, "appVer")
            }, job);
            return new JsonObject { ["path"] = r.Path, ["size"] = r.Size, ["files"] = r.Files, ["sfo"] = Arr(r.SfoChanges), ["warnings"] = Arr(r.Warnings) };
          });
        case "fs.list": return FsList(Str(a, "path"));
        case "fs.mkdir":
          var made = Path.Combine(Str(a, "path"), Str(a, "name"));
          if (Str(a, "name").IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || Str(a, "name") == "..") throw new ForgeException("BAD_NAME");
          Directory.CreateDirectory(made);
          return made;
        default:
          return await host.Platform(method, a) ?? (method.StartsWith("host.") ? null : throw new ForgeException("UNKNOWN", method));
      }
    }

    /// <summary>Runs one long operation at a time and streams its progress.</summary>
    async Task<JsonNode> Long(Func<Job, JsonNode> work)
    {
      var job = new Job();
      lock (gate)
      {
        if (current != null) throw new ForgeException("BUSY");
        current = job;
      }
      job.Report = (stage, done, total, file) => Send(new JsonObject
      { ["event"] = "progress", ["stage"] = stage, ["done"] = done, ["total"] = total, ["file"] = file });
      host.Busy(true);
      try { return await Task.Run(() => work(job)); }
      catch (Exception e) when (job.Cancel.IsCancellationRequested) { throw new OperationCanceledException("", e); }
      finally
      {
        lock (gate) current = null;
        host.Busy(false);
      }
    }

    static JsonObject SfoJson(byte[] data)
    {
      var o = new JsonObject();
      foreach (var v in Sfo.Parse(data).Values) o[v.Name] = v.ToString();
      return o;
    }

    static JsonNode Info(string path, string passcode)
    {
      using var src = new PkgSource(path, passcode);
      var h = src.Pkg.Header;
      var sfo = src.Items.TryGetValue("sce_sys/param.sfo", out var s) ? SfoJson(s.Bytes()) : new JsonObject();
      string icon = src.Items.TryGetValue("sce_sys/icon0.png", out var i) && i.Size < 2_000_000
        ? "data:image/png;base64," + Convert.ToBase64String(i.Bytes()) : null;
      return new JsonObject
      {
        ["contentId"] = src.ContentId,
        ["type"] = h.content_type == ContentType.GD ? (((string)sfo["CATEGORY"])?.StartsWith("gp") == true ? "patch" : "game")
                 : h.content_type == ContentType.DP ? "patch" : "addon",
        ["size"] = new FileInfo(path).Length,
        ["passcodeOk"] = src.PasscodeOk,
        ["files"] = src.Items.Count,
        ["dataSize"] = src.Items.Values.Sum(x => x.Size),
        ["skipped"] = Arr(src.Skipped),
        ["sfo"] = sfo,
        ["icon"] = icon,
      };
    }

    static JsonNode List(string path, string passcode)
    {
      using var src = new PkgSource(path, passcode);
      return new JsonArray(src.Items.Values.OrderBy(i => i.Path, StringComparer.Ordinal)
        .Select(i => (JsonNode)new JsonArray(i.Path, i.Size)).ToArray());
    }

    static JsonNode Status(string dir)
    {
      if (!Directory.Exists(dir)) throw new ForgeException("NO_FOLDER", dir);
      var p = Project.Load(dir);
      var o = new JsonObject
      {
        ["managed"] = p.ContentId != null,
        ["contentId"] = p.ContentId,
        ["source"] = p.Source,
        ["sourceExists"] = p.Source != null && File.Exists(p.Source),
        ["hasSfo"] = File.Exists(p.Full("sce_sys/param.sfo")),
        ["extracted"] = p.Extracted.Count,
        ["total"] = p.All.Count,
      };
      if (p.ContentId != null)
      {
        var c = p.GetChanges();
        o["modified"] = Arr(c.Modified); o["added"] = Arr(c.Added); o["removed"] = Arr(c.Removed);
      }
      return o;
    }

    /// <summary>param.sfo of a folder; taken from the source PKG if it was not extracted.</summary>
    static byte[] ReadSfo(string dir)
    {
      var file = Path.Combine(dir, "sce_sys", "param.sfo");
      if (File.Exists(file)) return File.ReadAllBytes(file);
      var p = Project.Load(dir);
      if (p.Source != null && File.Exists(p.Source))
      {
        using var src = new PkgSource(p.Source, p.Passcode);
        if (src.Items.TryGetValue("sce_sys/param.sfo", out var i)) return i.Bytes();
      }
      throw new ForgeException("NO_SFO");
    }

    static JsonNode SfoGet(string dir)
      => new JsonArray(Sfo.Parse(ReadSfo(dir)).Values.Select(v => (JsonNode)new JsonObject
      {
        ["key"] = v.Name,
        ["value"] = v.ToString(),
        ["int"] = v.Type == LibOrbisPkg.SFO.SfoEntryType.Integer,
        ["max"] = v.MaxLength,
      }).ToArray());

    static JsonNode SfoSet(string dir, JsonArray entries)
    {
      var sfo = Sfo.Parse(ReadSfo(dir));
      foreach (var e in entries) Sfo.Set(sfo, (string)e["key"], (string)e["value"] ?? "");
      var folder = Path.Combine(dir, "sce_sys");
      Directory.CreateDirectory(folder);
      File.WriteAllBytes(Path.Combine(folder, "param.sfo"), sfo.Serialize());
      return null;
    }

    static JsonNode FsList(string path)
    {
      var d = new DirectoryInfo(path);
      var list = new JsonArray();
      foreach (var x in d.EnumerateFileSystemInfos()
        .Where(x => !x.Name.StartsWith("."))
        .OrderBy(x => x is FileInfo).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(3000))
        list.Add(new JsonObject { ["name"] = x.Name, ["path"] = x.FullName, ["dir"] = x is DirectoryInfo, ["size"] = x is FileInfo f ? f.Length : 0 });
      return list;
    }
  }
}

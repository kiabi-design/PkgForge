using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using LibOrbisPkg.SFO;

namespace PkgForge.Engine
{
  public static class Sfo
  {
    public static readonly Regex ContentIdPattern = new Regex("^[A-Z]{2}[0-9]{4}-[A-Z]{4}[0-9]{5}_00-[A-Z0-9_]{16}$");
    public static readonly Regex VersionPattern = new Regex("^[0-9]{2}\\.[0-9]{2}$");

    public static ParamSfo Parse(byte[] data)
    {
      try { return ParamSfo.Deserialize(data); }
      catch (Exception e) { throw new ForgeException("BAD_SFO", e.Message); }
    }

    public static string Get(ParamSfo s, string key) => s[key]?.ToString();

    /// <summary>Creates or replaces a value, keeping the reserved size of an existing one.</summary>
    public static void Set(ParamSfo s, string key, string value)
    {
      var old = s[key];
      bool isInt = old != null ? old.Type == SfoEntryType.Integer
        : key == "APP_TYPE" || key == "ATTRIBUTE" || key == "ATTRIBUTE2" || key == "SYSTEM_VER" || key == "PARENTAL_LEVEL"
          || key == "DOWNLOAD_DATA_SIZE" || key.StartsWith("USER_DEFINED_PARAM_");
      if (isInt)
      {
        long n;
        bool ok = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
          ? long.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n)
          : long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
        if (!ok || n < int.MinValue || n > uint.MaxValue) throw new ForgeException("SFO_NUMBER", key);
        s[key] = new IntegerValue(key, unchecked((int)n));
        return;
      }
      int max = old?.MaxLength ?? key switch
      {
        "CONTENT_ID" => 48, "TITLE" => 128, "TITLE_ID" => 12, "APP_VER" => 8, "VERSION" => 8,
        "CATEGORY" => 4, "FORMAT" => 4, _ => (Encoding.UTF8.GetByteCount(value) + 4) & ~3
      };
      if (key.StartsWith("TITLE_") && key != "TITLE_ID") max = 128;
      int length = Encoding.UTF8.GetByteCount(value) + (old?.Type == SfoEntryType.Utf8Special ? 0 : 1);
      if (length > max) throw new ForgeException("SFO_TOO_LONG", key);
      s[key] = old?.Type == SfoEntryType.Utf8Special ? new Utf8SpecialValue(key, value, max) : (Value)new Utf8Value(key, value, max);
    }

    public static string NextVersion(string v)
    {
      if (v == null || !VersionPattern.IsMatch(v)) return "01.01";
      int n = int.Parse(v.Substring(0, 2)) * 100 + int.Parse(v.Substring(3)) + 1;
      return $"{Math.Min(n / 100, 99):00}.{n % 100:00}";
    }

    /// <summary>Makes param.sfo consistent with what is being built. Returns the list of changes made.</summary>
    public static List<string> Prepare(ParamSfo s, bool patch, bool addon, string appVer)
    {
      var log = new List<string>();
      void Change(string key, string value)
      {
        var before = Get(s, key);
        Set(s, key, value);
        if (before != Get(s, key)) log.Add($"{key}: {before ?? "—"} → {Get(s, key)}");
      }

      var contentId = Get(s, "CONTENT_ID");
      if (contentId == null || !ContentIdPattern.IsMatch(contentId)) throw new ForgeException("BAD_CONTENT_ID", contentId ?? "");
      var titleId = contentId.Substring(7, 9);
      if (Get(s, "TITLE_ID") != titleId) Change("TITLE_ID", titleId);
      if (string.IsNullOrWhiteSpace(Get(s, "TITLE"))) Change("TITLE", titleId);
      var category = Get(s, "CATEGORY") ?? "";
      if (addon) { if (category != "ac") Change("CATEGORY", "ac"); }
      else if (patch)
      {
        if (!category.StartsWith("gp")) Change("CATEGORY", category.Length == 3 && category.StartsWith("gd") ? "gp" + category[2] : "gp");
      }
      else if (!category.StartsWith("gd")) Change("CATEGORY", category.Length == 3 && category.StartsWith("gp") ? "gd" + category[2] : "gd");
      if (!addon)
      {
        if (s["APP_VER"] == null) Change("APP_VER", "01.00");
        if (s["VERSION"] == null) Change("VERSION", "01.00");
      }
      if (!string.IsNullOrEmpty(appVer))
      {
        if (!VersionPattern.IsMatch(appVer)) throw new ForgeException("BAD_VERSION", appVer);
        Change("APP_VER", appVer);
      }
      return log;
    }
  }
}

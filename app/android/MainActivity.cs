using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.OS.Storage;
using Android.Views;
using Android.Webkit;
using Android.Widget;
using PkgForge.Engine;

namespace PkgForge.Droid
{
  [Activity(Label = "PKG Forge", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTask,
    Theme = "@android:style/Theme.Material.NoActionBar", WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout
      | ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode | ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden
      | ConfigChanges.Density | ConfigChanges.FontScale | ConfigChanges.Locale)]
  public class MainActivity : Activity
  {
    // The engine outlives the activity so that a running job is not lost.
    static Api api;
    static MainActivity current;
    WebView web;
    FrameLayout root;

    protected override void OnCreate(Bundle state)
    {
      base.OnCreate(state);
      current = this;
      api ??= new Api(new Host(Application.Context));

      web = new WebView(this);
      web.Settings.JavaScriptEnabled = true;
      web.Settings.DomStorageEnabled = true;
      web.SetWebViewClient(new LocalOnly());
      web.SetWebChromeClient(new Bridge());

      root = new FrameLayout(this);
      root.AddView(web, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
      root.SetOnApplyWindowInsetsListener(new InsetsListener());
      SetContentView(root);
      ApplyTheme(true);
      web.LoadUrl("file:///android_asset/ui/index.html");

      if (OperatingSystem.IsAndroidVersionAtLeast(33) && state == null)
        RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 2);
    }

    protected override void OnResume()
    {
      base.OnResume();
      current = this;
      Run("window.onForge&&window.onForge({event:'resume'})");
    }

    public override void OnRequestPermissionsResult(int code, string[] permissions, Permission[] results)
    {
      base.OnRequestPermissionsResult(code, permissions, results);
      Run("window.onForge&&window.onForge({event:'resume'})");
    }

#pragma warning disable CS0672, CS0618, CA1422
    public override void OnBackPressed()
      => web.EvaluateJavascript("!!(window.onBack&&window.onBack())", new JsCallback(v => { if (v != "true") MoveTaskToBack(true); }));

    void ApplyTheme(bool dark)
    {
      var color = Color.ParseColor(dark ? "#101013" : "#f4f8f8");
      root.SetBackgroundColor(color);
      web.SetBackgroundColor(color);
      Window.SetStatusBarColor(color);
      Window.SetNavigationBarColor(color);
      var flags = SystemUiFlags.LightStatusBar | SystemUiFlags.LightNavigationBar;
      Window.DecorView.SystemUiVisibility = dark ? 0 : (StatusBarVisibility)flags;
    }
#pragma warning restore CS0672, CS0618, CA1422

    void Run(string js) => web?.Post(() => web.EvaluateJavascript(js, null));

    sealed class JsCallback : Java.Lang.Object, IValueCallback
    {
      readonly System.Action<string> action;
      public JsCallback(System.Action<string> a) { action = a; }
      public void OnReceiveValue(Java.Lang.Object value) => action(value?.ToString());
    }

    sealed class LocalOnly : WebViewClient
    {
      public override bool ShouldOverrideUrlLoading(WebView view, IWebResourceRequest request)
        => !(request.Url?.ToString() ?? "").StartsWith("file:///android_asset/");
    }

    sealed class Bridge : WebChromeClient
    {
      public override bool OnJsPrompt(WebView view, string url, string message, string defaultValue, JsPromptResult result)
      {
        if (url == null || !url.StartsWith("file:///android_asset/") || message == null || !message.StartsWith("forge:"))
          return false;
        api.Receive(message.Substring(6));
        result.Confirm("");
        return true;
      }
    }

    sealed class InsetsListener : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
      public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
      {
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
        {
          var i = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.Ime() | WindowInsets.Type.DisplayCutout());
          v.SetPadding(i.Left, i.Top, i.Right, i.Bottom);
        }
        else
        {
#pragma warning disable CA1422
          v.SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
        }
        return insets;
      }
    }

    sealed class Host : IHost
    {
      readonly Context app;
      public Host(Context c) { app = c; }

      public void Emit(string json) => current?.Run("window.onForge(" + json + ")");

      public void Busy(bool busy)
      {
        current?.RunOnUiThread(() =>
        {
          if (busy) current.Window.AddFlags(WindowManagerFlags.KeepScreenOn);
          else current.Window.ClearFlags(WindowManagerFlags.KeepScreenOn);
        });
        try
        {
          var intent = new Intent(app, typeof(WorkService)).SetAction(busy ? "start" : "stop");
          app.StartForegroundService(intent);
        }
        catch (System.Exception e) { Android.Util.Log.Warn("PkgForge", e.ToString()); }
      }

      bool Allowed() => OperatingSystem.IsAndroidVersionAtLeast(30)
        ? Android.OS.Environment.IsExternalStorageManager
        : app.CheckSelfPermission(Android.Manifest.Permission.WriteExternalStorage) == Permission.Granted;

      JsonArray Roots()
      {
        var list = new JsonArray();
        var seen = new HashSet<string>();
        void Add(string name, string path)
        {
          if (path != null && seen.Add(path)) list.Add(new JsonObject { ["name"] = name, ["path"] = path });
        }
        var storage = (StorageManager)app.GetSystemService(Context.StorageService);
        if (OperatingSystem.IsAndroidVersionAtLeast(30))
          foreach (var v in storage.StorageVolumes) Add(v.GetDescription(app), v.Directory?.AbsolutePath);
        else
        {
          foreach (var dir in app.GetExternalFilesDirs(null))
          {
            var p = dir?.AbsolutePath;
            int cut = p?.IndexOf("/Android/") ?? -1;
            if (cut > 0) Add(cut > 0 && p.Contains("emulated") ? "Internal storage" : "SD / USB", p.Substring(0, cut));
          }
        }
        return list;
      }

      public Task<JsonNode> Platform(string method, JsonObject args)
      {
        JsonNode result = null;
        switch (method)
        {
          case "host.info": result = new JsonObject { ["platform"] = "android", ["permission"] = Allowed() }; break;
          case "host.roots": result = Roots(); break;
          case "host.theme":
            var dark = (bool)args["dark"];
            current?.RunOnUiThread(() => current.ApplyTheme(dark));
            break;
          case "host.requestPermission":
            current?.RunOnUiThread(() =>
            {
              if (OperatingSystem.IsAndroidVersionAtLeast(30))
              {
                try
                {
                  current.StartActivity(new Intent(Android.Provider.Settings.ActionManageAppAllFilesAccessPermission,
                    Android.Net.Uri.Parse("package:" + app.PackageName)));
                }
                catch (ActivityNotFoundException)
                {
                  current.StartActivity(new Intent(Android.Provider.Settings.ActionManageAllFilesAccessPermission));
                }
              }
              else current.RequestPermissions(new[] { Android.Manifest.Permission.WriteExternalStorage, Android.Manifest.Permission.ReadExternalStorage }, 1);
            });
            break;
        }
        return Task.FromResult(result);
      }
    }
  }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Foundation;
using ObjCRuntime;
using PkgForge.Engine;
using UIKit;
using UniformTypeIdentifiers;
using WebKit;

namespace PkgForge.Ios
{
  public static class Program
  {
    static void Main(string[] args) => UIApplication.Main(args, null, typeof(AppDelegate));
  }

  [Register("AppDelegate")]
  public class AppDelegate : UIApplicationDelegate
  {
    public override UIWindow Window { get; set; }

    public override bool FinishedLaunching(UIApplication application, NSDictionary launchOptions)
    {
      Window = new UIWindow(UIScreen.MainScreen.Bounds) { RootViewController = new MainController() };
      Window.MakeKeyAndVisible();
      return true;
    }
  }

  public class MainController : UIViewController, IWKScriptMessageHandler, IHost
  {
    const string Bookmarks = "folders";
    readonly Api api;
    readonly List<NSUrl> folders = new List<NSUrl>();
    WKWebView web;
    bool dark = true;

    public MainController()
    {
      api = new Api(this);
    }

    public override void ViewDidLoad()
    {
      base.ViewDidLoad();
      Restore();
      var config = new WKWebViewConfiguration();
      config.UserContentController.AddScriptMessageHandler(this, "forge");
      web = new WKWebView(View.Bounds, config)
      {
        AutoresizingMask = UIViewAutoresizing.FlexibleWidth | UIViewAutoresizing.FlexibleHeight,
        Opaque = false,
      };
      web.ScrollView.ContentInsetAdjustmentBehavior = UIScrollViewContentInsetAdjustmentBehavior.Never;
      web.ScrollView.ScrollEnabled = false;
      View.AddSubview(web);
      ApplyTheme(true);
      var index = Path.Combine(NSBundle.MainBundle.BundlePath, "ui", "index.html");
      web.LoadFileUrl(NSUrl.FromFilename(index), NSUrl.FromFilename(Path.GetDirectoryName(index)));
    }

    public override UIStatusBarStyle PreferredStatusBarStyle()
      => dark ? UIStatusBarStyle.LightContent : UIStatusBarStyle.DarkContent;

    void ApplyTheme(bool isDark)
    {
      dark = isDark;
      var color = isDark ? UIColor.FromRGB(16, 16, 19) : UIColor.FromRGB(244, 248, 248);
      View.BackgroundColor = color;
      web.BackgroundColor = color;
      OverrideUserInterfaceStyle = isDark ? UIUserInterfaceStyle.Dark : UIUserInterfaceStyle.Light;
      SetNeedsStatusBarAppearanceUpdate();
    }

    public void DidReceiveScriptMessage(WKUserContentController controller, WKScriptMessage message)
      => api.Receive(message.Body.ToString());

    public void Emit(string json)
      => BeginInvokeOnMainThread(() => web?.EvaluateJavaScript("window.onForge(" + json + ")", (WKJavascriptEvaluationResult)null));

    public void Busy(bool busy)
      => BeginInvokeOnMainThread(() => UIApplication.SharedApplication.IdleTimerDisabled = busy);

    static string Documents => System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);

    void Restore()
    {
      var saved = NSUserDefaults.StandardUserDefaults.ArrayForKey(Bookmarks);
      if (saved == null) return;
      foreach (var data in saved.OfType<NSData>())
      {
        var url = NSUrl.FromBookmarkData(data, NSUrlBookmarkResolutionOptions.WithoutUI, null, out _, out var error);
        if (url == null || error != null) continue;   // drive not connected
        url.StartAccessingSecurityScopedResource();
        folders.Add(url);
      }
    }

    void Remember(NSUrl url)
    {
      var data = url.CreateBookmarkData((NSUrlBookmarkCreationOptions)0, null, null, out var error);
      if (data == null || error != null) return;
      var list = NSUserDefaults.StandardUserDefaults.ArrayForKey(Bookmarks)?.ToList() ?? new List<NSObject>();
      list.Add(data);
      NSUserDefaults.StandardUserDefaults[Bookmarks] = NSArray.FromNSObjects(list.ToArray());
    }

    Task<JsonNode> PickFolder()
    {
      var done = new TaskCompletionSource<JsonNode>();
      BeginInvokeOnMainThread(() =>
      {
        var picker = new UIDocumentPickerViewController(new[] { UTTypes.Folder }, false);
        picker.DidPickDocumentAtUrls += (s, e) =>
        {
          foreach (var url in e.Urls)
          {
            url.StartAccessingSecurityScopedResource();
            if (folders.All(f => f.Path != url.Path)) { folders.Add(url); Remember(url); }
          }
          done.TrySetResult(true);
        };
        picker.WasCancelled += (s, e) => done.TrySetResult(false);
        PresentViewController(picker, true, null);
      });
      return done.Task;
    }

    public Task<JsonNode> Platform(string method, JsonObject args)
    {
      switch (method)
      {
        case "host.info":
          return Task.FromResult<JsonNode>(new JsonObject { ["platform"] = "ios", ["permission"] = true });
        case "host.roots":
          var list = new JsonArray(new JsonObject { ["name"] = "PKG Forge (iPhone)", ["path"] = Documents });
          foreach (var f in folders)
            if (Directory.Exists(f.Path)) list.Add(new JsonObject { ["name"] = f.LastPathComponent, ["path"] = f.Path });
          return Task.FromResult<JsonNode>(list);
        case "host.theme":
          var isDark = (bool)args["dark"];
          BeginInvokeOnMainThread(() => ApplyTheme(isDark));
          return Task.FromResult<JsonNode>(true);
        case "host.pickFolder":
          return PickFolder();
        default:
          return Task.FromResult<JsonNode>(null);
      }
    }
  }
}

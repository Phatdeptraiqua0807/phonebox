using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class FluentDepthWallpaperTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pb-depth-test-" + Guid.NewGuid().ToString("N")[..8]);

    private static readonly byte[] ValidPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    public FluentDepthWallpaperTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("relative/pic.png")]
    [InlineData(@"C:\Users\admin\..\secret\pic.png")]
    [InlineData(@"\\server\share\pic.png")]
    [InlineData(@"//server/share/pic.png")]
    [InlineData(@"C:\Users\admin\pic.txt")]
    [InlineData(@"C:\Users\admin\pic.png:ads")]
    public void ValidatePathRejectsUnsafeOrUnsupportedPaths(string raw)
    {
        Assert.Null(DepthWallpaperStore.ValidatePath(raw));
    }

    [Fact]
    public void DepthWallpaperReadsValidImagesAndRejectsFakeContent()
    {
        var baseFile = Path.Combine(_dir, "base.jpg");
        var fgFile = Path.Combine(_dir, "fg.png");
        var fakeFile = Path.Combine(_dir, "fake.png");
        File.WriteAllBytes(baseFile, ValidJpeg);
        File.WriteAllBytes(fgFile, ValidPng);
        File.WriteAllText(fakeFile, "not a png");

        var store = new DepthWallpaperStore();
        var cfg = new WallpaperConfig { WallpaperBasePath = baseFile, WallpaperForegroundPath = fgFile };

        var (baseRev, fgRev) = store.Revisions(cfg);
        Assert.False(string.IsNullOrEmpty(baseRev));
        Assert.False(string.IsNullOrEmpty(fgRev));

        var baseAsset = store.Read(cfg, "base");
        var fgAsset = store.Read(cfg, "fg");
        Assert.NotNull(baseAsset);
        Assert.NotNull(fgAsset);
        Assert.Equal("image/jpeg", baseAsset!.ContentType);
        Assert.Equal("image/png", fgAsset!.ContentType);
        Assert.Equal(baseRev, baseAsset.Revision);
        Assert.Equal(fgRev, fgAsset.Revision);
        Assert.Null(store.Read(cfg, "other"));

        var fakeCfg = new WallpaperConfig { WallpaperBasePath = fakeFile, WallpaperForegroundPath = "" };
        Assert.Null(store.Read(fakeCfg, "base"));
        Assert.Equal((null, null), store.Revisions(fakeCfg));
    }

    [Fact]
    public void NormalizeAndToPublicSupportFluentSettingsWithoutLeakingPaths()
    {
        var cfg = ConfigStore.Normalize(new AgentConfig
        {
            Display = new DisplayConfig
            {
                Theme = "fluent",
                PageBar = "rail",
                PageBarSide = "right",
                PageSwipeDirection = "vertical",
                Wallpaper = new WallpaperConfig
                {
                    WallpaperBasePath = @"  C:\Users\admin\Pictures\TranscodedWallpaper.jpg  ",
                    WallpaperForegroundPath = @"  C:\Users\admin\Pictures\TranscodedWallpaperfg.png  ",
                },
            },
        });

        Assert.Equal("fluent", cfg.Display.Theme);
        Assert.Equal("rail", cfg.Display.PageBar);
        Assert.Equal("right", cfg.Display.PageBarSide);
        Assert.Equal("vertical", cfg.Display.PageSwipeDirection);
        Assert.Equal(@"C:\Users\admin\Pictures\TranscodedWallpaper.jpg", cfg.Display.Wallpaper.WallpaperBasePath);
        Assert.Equal(@"C:\Users\admin\Pictures\TranscodedWallpaperfg.png", cfg.Display.Wallpaper.WallpaperForegroundPath);

        var pub = JsonSerializer.SerializeToElement(
            cfg.ToPublic(depthWallpaper: ("revbase1", "revfg2")),
            ConfigStore.WriteOpts);

        var wp = pub.GetProperty("display").GetProperty("wallpaper");
        Assert.Equal("", wp.GetProperty("wallpaperBasePath").GetString());
        Assert.Equal("", wp.GetProperty("wallpaperForegroundPath").GetString());
        Assert.Equal("revbase1", pub.GetProperty("depthWallpaper").GetProperty("baseRev").GetString());
        Assert.Equal("revfg2", pub.GetProperty("depthWallpaper").GetProperty("fgRev").GetString());
    }

    [Fact]
    public void LanAndBrowserAllowDepthWallpaperAndRunningAppsEndpoints()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/wallpaper/depth")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/controls/running-apps")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/controls/running-apps/icon")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/controls/running-apps/focus")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/controls/running-apps/hotkey")));

        Assert.True(BrowserPanel.AllowedForBrowser(new PathString("/api/wallpaper/depth")));
        Assert.True(BrowserPanel.AllowedForBrowser(new PathString("/api/controls/running-apps")));
        Assert.True(BrowserPanel.AllowedForBrowser(new PathString("/api/controls/running-apps/icon")));
        Assert.True(BrowserPanel.AllowedForBrowser(new PathString("/api/controls/running-apps/focus")));
        Assert.True(BrowserPanel.AllowedForBrowser(new PathString("/api/controls/running-apps/hotkey")));
    }

    [Fact]
    public void TaskbarHotkeysParseForWindowsAndAltSpace()
    {
        var win = KeySender.Parse("win");
        Assert.Single(win);
        Assert.Equal(["win"], win[0]);
        Assert.Equal((byte)0x5B, KeySender.WinVk("win"));

        var altSpace = KeySender.Parse("alt+space");
        Assert.Single(altSpace);
        Assert.Equal(["alt", "space"], altSpace[0]);
        Assert.Equal((byte)0xA4, KeySender.WinVk("alt"));
        Assert.Equal((byte)0x20, KeySender.WinVk("space"));
    }

    [Fact]
    public void RunningAppsOpaqueIdIsSanitized()
    {
        Assert.Equal("app:fluxcode", RunningAppsService.MakeOpaqueId("FluxCode"));
        Assert.Equal("app:windows-terminal", RunningAppsService.MakeOpaqueId("Windows Terminal"));
        Assert.Equal("app:unknown", RunningAppsService.MakeOpaqueId("!!!"));
    }
}

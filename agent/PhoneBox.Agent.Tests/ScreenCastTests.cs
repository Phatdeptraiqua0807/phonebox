using PhoneBox.Agent;
using Xunit;

/// <summary>Sunshine (PC) <-> Moonlight/Artemis (Android) screen cast helpers (ScreenCastService.cs).</summary>
public sealed class ScreenCastTests
{
    [Fact]
    public void PickMoonlightPackagePrefersConfiguredThenKnownPackages()
    {
        var pm = """
            package:net.oxog.phonebox.deskpanel
            package:com.limelight.noir
            package:com.limelight
            """;
        Assert.Equal("com.limelight", ScreenCastService.PickMoonlightPackage(pm));
        Assert.Equal("com.limelight.noir", ScreenCastService.PickMoonlightPackage(pm, preferred: "com.limelight.noir"));
        Assert.Equal("com.limelight.noir", ScreenCastService.PickMoonlightPackage("package:com.limelight.noir\npackage:com.example.foo"));
        Assert.Null(ScreenCastService.PickMoonlightPackage("package:net.oxog.phonebox.deskpanel\npackage:com.zing.zalo"));
    }

    [Fact]
    public void ParseSunshineUuidExtractsHostUniqueId()
    {
        var json = """{"root":{"uniqueid":"F11608D1-0D4A-CC07-6210-2317D1B3A249","named_devices":[{"name":"iphone"}]}}""";
        Assert.Equal("F11608D1-0D4A-CC07-6210-2317D1B3A249", ScreenCastService.ParseSunshineUuid(json));
        Assert.Null(ScreenCastService.ParseSunshineUuid("{}"));
        Assert.Null(ScreenCastService.ParseSunshineUuid("not-json"));
    }

    [Fact]
    public void ClassifyFocusDistinguishesMoonlightStreamMenuAndPhoneBox()
    {
        var game = ScreenCastService.ClassifyFocus("mCurrentFocus=Window{abc u0 com.limelight/com.limelight.Game}", "com.limelight");
        Assert.True(game.InMoonlight);
        Assert.True(game.InStream);
        Assert.False(game.InPhoneBox);

        var menu = ScreenCastService.ClassifyFocus("mCurrentFocus=Window{def u0 com.limelight/com.limelight.PcView}", "com.limelight");
        Assert.True(menu.InMoonlight);
        Assert.False(menu.InStream);
        Assert.False(menu.InPhoneBox);

        var pb = ScreenCastService.ClassifyFocus("mCurrentFocus=Window{999 u0 net.oxog.phonebox.deskpanel/net.oxog.phonebox.deskpanel.MainActivity}", "com.limelight");
        Assert.False(pb.InMoonlight);
        Assert.False(pb.InStream);
        Assert.True(pb.InPhoneBox);
    }
}

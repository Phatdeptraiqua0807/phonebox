using PhoneBox.Agent;
using Xunit;

/// <summary>Fluent Home Trackpad authorization & Windows multi-finger gesture mapping.</summary>
public sealed class TouchpadGestureTests
{
    [Fact]
    public void TrackpadIsAllowedWhenFluentHomeWidgetIsEnabled()
    {
        var cfg = new AgentConfig
        {
            Pages =
            [
                new PageConfig
                {
                    Id = "home",
                    Enabled = true,
                    Widgets = [new WidgetConfig { Id = "fh", Type = "fluent-home", X = 0, Y = 0, W = 12, H = 6 }],
                },
            ],
        };
        Assert.True(TrackpadHandler.IsAllowed(cfg, CameraRoute.Wifi));
        Assert.True(TrackpadHandler.IsAllowed(cfg, CameraRoute.Usb));

        cfg.Pages[0].Enabled = false;
        Assert.False(TrackpadHandler.IsAllowed(cfg, CameraRoute.Wifi));
    }

    [Fact]
    public void TrackpadGestureRegexMatchesAllMultiFingerGestures()
    {
        foreach (var g in new[] { "swipe3up", "swipe3down", "swipe3left", "swipe3right", "swipe4left", "swipe4right", "pinch", "spread" })
            Assert.Matches(TrackpadHandler.GestureName, g);
    }
}

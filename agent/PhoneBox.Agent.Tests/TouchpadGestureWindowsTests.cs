#if WINDOWS
using PhoneBox.Agent;
using Xunit;

public sealed class TouchpadGestureWindowsTests
{
    [Fact]
    public void WindowsThreeFingerHorizontalSwipeMapsRightToBackAndLeftToForward()
    {
        Assert.Equal(["alt", "left"], KeySender.WindowsGestureCombo("swipe3right"));
        Assert.Equal(["alt", "right"], KeySender.WindowsGestureCombo("swipe3left"));
    }
}
#endif

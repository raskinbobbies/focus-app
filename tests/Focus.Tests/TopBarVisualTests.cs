using Xunit;
using static Focus.Tests.SourceText;

namespace Focus.Tests;

/// Guards against the horizontal seam/caption line on TopRow (Windows 11 high-DPI):
/// - WM_NCACTIVATE with lParam = -1 when not iconic prevents DefWindowProc from repainting the legacy caption border.
/// - DwmExtendFrameIntoClientArea with Top = 1 (Left/Right/Bottom = 0) removes Windows 11's 1 px non-client seam.
/// - UseLayoutRounding + SnapsToDevicePixels on ViewWindow prevents fractional-DIP seam lines at 125%/150% DPI.
public class TopBarVisualTests
{
    [Fact]
    public void CaptionMessage_HandlesWmNcActivateWithMinusOne_WhenNotIconic()
    {
        var src = Read("ViewWindow.Caption.cs");
        Assert.Contains("WM_NCACTIVATE = 0x0086", src);
        var caption = Body(src, "bool CaptionMessage(");
        Assert.Contains("case WM_NCACTIVATE when !Native.IsIconic(_hwnd):", caption);
        Assert.Contains("result = DefWindowProc(_hwnd, WM_NCACTIVATE, wParam, new IntPtr(-1));", caption);
    }

    [Fact]
    public void RemoveCaption_ExtendsDwmFrameTopByOnePixelOnly()
    {
        var src = Read("ViewWindow.Caption.cs");
        var remove = Body(src, "void RemoveCaption()");
        Assert.Contains("new MARGINS { Left = 0, Right = 0, Top = 1, Bottom = 0 }", remove);
        Assert.Contains("DwmExtendFrameIntoClientArea(_hwnd, ref margins);", remove);
    }

    [Fact]
    public void ViewWindow_EnablesLayoutRoundingAndDevicePixelSnapping()
    {
        var xaml = Read("ViewWindow.xaml");
        var windowOpenTag = xaml[..xaml.IndexOf('>')];
        Assert.Contains("UseLayoutRounding=\"True\"", windowOpenTag);
        Assert.Contains("SnapsToDevicePixels=\"True\"", windowOpenTag);
    }
}

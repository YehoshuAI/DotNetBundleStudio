using System.Runtime.InteropServices;

namespace DotNetBundleStudio;

// A genuine borderless window: never add WS_THICKFRAME or WS_CAPTION.
// Resize is provided by BorderlessResize through the dark client-area padding.
internal static class BorderlessChrome
{
    internal const int NativeFrameStyles=0x00C00000|0x00040000; // WS_CAPTION (border + dialog frame), WS_THICKFRAME
    internal const int NativeExtendedEdges=0x00000001|0x00000100|0x00000200|0x00020000;
    internal static CreateParams RemoveFrame(CreateParams cp)
    {
        cp.Style &= ~NativeFrameStyles;
        cp.ExStyle &= ~NativeExtendedEdges;
        return cp;
    }
    internal static void Apply(IntPtr hwnd)
    {
        if(hwnd==IntPtr.Zero)return;
        try
        {
            // Use normal composition with the actual borderless style. Disabling
            // non-client rendering can cause a legacy light frame on Windows 10.
            int defaultPolicy=0;
            DwmSetWindowAttribute(hwnd,2,ref defaultPolicy,sizeof(int));
            int dark=1;
            if(DwmSetWindowAttribute(hwnd,20,ref dark,sizeof(int))!=0)
                DwmSetWindowAttribute(hwnd,19,ref dark,sizeof(int));
            int noBorder=unchecked((int)0xFFFFFFFE);
            DwmSetWindowAttribute(hwnd,34,ref noBorder,sizeof(int));
        }
        catch(DllNotFoundException){}
        catch(EntryPointNotFoundException){}
    }
    [DllImport("dwmapi.dll")]private static extern int DwmSetWindowAttribute(IntPtr hwnd,int attribute,ref int value,int size);
}

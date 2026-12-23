using System.Drawing;

namespace DotNetBundleStudio;

[Flags]
internal enum ResizeEdge { None=0, Left=1, Top=2, Right=4, Bottom=8 }

internal static class BorderlessResizeGeometry
{
    internal static ResizeEdge HitTest(Point p, Size size, int grip)
    {
        if (p.X<0 || p.Y<0 || p.X>=size.Width || p.Y>=size.Height || grip<=0)
            return ResizeEdge.None;
        var edge=ResizeEdge.None;
        if(p.X<grip) edge|=ResizeEdge.Left;
        else if(p.X>=size.Width-grip) edge|=ResizeEdge.Right;
        if(p.Y<grip) edge|=ResizeEdge.Top;
        else if(p.Y>=size.Height-grip) edge|=ResizeEdge.Bottom;
        return edge;
    }
    internal static Rectangle Resize(Rectangle start, ResizeEdge edge, Point delta, Size minimum, Size maximum)
    {
        int minW=Math.Max(1,minimum.Width),minH=Math.Max(1,minimum.Height);
        int maxW=maximum.Width>0?Math.Max(minW,maximum.Width):int.MaxValue;
        int maxH=maximum.Height>0?Math.Max(minH,maximum.Height):int.MaxValue;
        int x=start.X,y=start.Y,w=start.Width,h=start.Height;
        if((edge&ResizeEdge.Left)!=0){w=Math.Clamp(start.Width-delta.X,minW,maxW);x=start.Right-w;}
        else if((edge&ResizeEdge.Right)!=0)w=Math.Clamp(start.Width+delta.X,minW,maxW);
        if((edge&ResizeEdge.Top)!=0){h=Math.Clamp(start.Height-delta.Y,minH,maxH);y=start.Bottom-h;}
        else if((edge&ResizeEdge.Bottom)!=0)h=Math.Clamp(start.Height+delta.Y,minH,maxH);
        return new Rectangle(x,y,w,h);
    }
}

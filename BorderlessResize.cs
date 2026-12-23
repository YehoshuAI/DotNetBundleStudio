using System.Drawing;

namespace DotNetBundleStudio;

// Client-side edge resizing, independent of Windows' visible non-client frame.
// The host reserves a dark padding strip around its docked content.
internal sealed class BorderlessResize : IDisposable
{
    private readonly Form owner;
    private readonly int grip;
    private ResizeEdge dragging;
    private Rectangle startBounds;
    private Point startMouse;
    private bool disposed;
    internal BorderlessResize(Form owner,int grip=6)
    {
        this.owner=owner;this.grip=Math.Max(1,grip);
        owner.MouseDown+=Down;owner.MouseMove+=Move;owner.MouseUp+=Up;
        owner.MouseLeave+=Leave;owner.MouseCaptureChanged+=CaptureChanged;
        owner.Deactivate+=Deactivate;
    }
    private ResizeEdge Hit(Point p)=>owner.WindowState==FormWindowState.Normal
        ?BorderlessResizeGeometry.HitTest(p,owner.ClientSize,grip):ResizeEdge.None;
    private static Cursor CursorFor(ResizeEdge edge)=>edge switch
    {
        ResizeEdge.Left or ResizeEdge.Right=>Cursors.SizeWE,
        ResizeEdge.Top or ResizeEdge.Bottom=>Cursors.SizeNS,
        (ResizeEdge.Left|ResizeEdge.Top) or (ResizeEdge.Right|ResizeEdge.Bottom)=>Cursors.SizeNWSE,
        (ResizeEdge.Right|ResizeEdge.Top) or (ResizeEdge.Left|ResizeEdge.Bottom)=>Cursors.SizeNESW,
        _=>Cursors.Default
    };
    private void Down(object? sender,MouseEventArgs e)
    {
        if(e.Button!=MouseButtons.Left)return;
        var edge=Hit(e.Location);if(edge==ResizeEdge.None)return;
        dragging=edge;startBounds=owner.Bounds;startMouse=Cursor.Position;
        owner.Cursor=CursorFor(dragging);owner.Capture=true;
    }
    private void Move(object? sender,MouseEventArgs e)
    {
        if(dragging==ResizeEdge.None){owner.Cursor=CursorFor(Hit(e.Location));return;}
        if(owner.WindowState!=FormWindowState.Normal || (Control.MouseButtons&MouseButtons.Left)==0){End();return;}
        var p=Cursor.Position;
        var next=BorderlessResizeGeometry.Resize(startBounds,dragging,new Point(p.X-startMouse.X,p.Y-startMouse.Y),owner.MinimumSize,owner.MaximumSize);
        if(next!=owner.Bounds)owner.Bounds=next;
    }
    private void Up(object? sender,MouseEventArgs e){if(e.Button==MouseButtons.Left&&dragging!=ResizeEdge.None)End();}
    private void Leave(object? sender,EventArgs e){if(dragging==ResizeEdge.None)owner.Cursor=Cursors.Default;}
    private void CaptureChanged(object? sender,EventArgs e){if(dragging!=ResizeEdge.None&&!owner.Capture)End();}
    private void Deactivate(object? sender,EventArgs e){if(dragging!=ResizeEdge.None)End();}
    private void End()
    {
        dragging=ResizeEdge.None;
        if(owner.Capture)owner.Capture=false;
        owner.Cursor=Cursors.Default;
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;
        owner.MouseDown-=Down;owner.MouseMove-=Move;owner.MouseUp-=Up;
        owner.MouseLeave-=Leave;owner.MouseCaptureChanged-=CaptureChanged;
        owner.Deactivate-=Deactivate;
        if(dragging!=ResizeEdge.None)End();
    }
}

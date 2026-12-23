using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DotNetBundleStudio;

// Owned per-pixel-alpha popup. Never topmost globally, never takes activation or input.
internal sealed class YehoshuAIGuardian : IDisposable
{
    private readonly Form owner;
    private readonly Action<bool, bool> stateChanged;
    private readonly Func<Stream> openAnimation;
    private readonly Action<string>? log;
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private GuardianFramePack? pack;
    private byte[]? raw, scaled;
    private IntPtr hwnd, dc, dib, previous, pixels;
    private int width, height, cachedFrame = -1, lastFrame = -1, lastX = int.MinValue, lastY = int.MinValue;
    private readonly GuardianPlayback playback = new();
    private bool playbackReported;
    private bool enabled, disposed, shown, lastActive, lastMagic, effects, failed;
    public YehoshuAIGuardian(Form owner, Func<Stream> openAnimation, Action<bool,bool> stateChanged, Action<string>? log = null)
    {
        this.owner = owner; this.openAnimation = openAnimation; this.stateChanged = stateChanged; this.log = log;
        timer.Tick += Tick;
        owner.Activated += Changed; owner.Deactivate += Changed; owner.VisibleChanged += Changed;
        owner.LocationChanged += Changed; owner.SizeChanged += Changed;
        owner.HandleDestroyed += HandleDestroyed;
        owner.HandleCreated += Changed;
    }

    public void Configure(bool show, bool smoke)
    {
        if (disposed || failed) return;
        enabled = show; effects = smoke;
        if (enabled) { Draw(); if (enabled && !failed) timer.Start(); }
        else { timer.Stop(); Suspend(); playback.Reset(); playbackReported=false; ReleasePack(); }
    }
    private void Tick(object? s, EventArgs e) => Draw();
    private void Changed(object? s, EventArgs e) { if (enabled && !disposed) Draw(); }
    private void HandleDestroyed(object? s, EventArgs e) { Suspend(); DestroyOverlay(); }
    private void Publish(bool active, bool magic)
    {
        if (active == lastActive && magic == lastMagic) return;
        lastActive=active; lastMagic=magic;
        stateChanged(active,magic);
    }
    public void Sync() => stateChanged(lastActive,lastMagic);
    private void Suspend()
    {
        Hide(); playback.Pause();
        Publish(false,false);
        SetInterval(250);
    }
    private void Draw()
    {
        if (disposed || failed || !enabled || !owner.IsHandleCreated || !owner.Visible ||
            owner.WindowState == FormWindowState.Minimized || !IsOwnerForeground())
        { Suspend(); return; }
        try
        {
            playback.Advance(clock.Elapsed.TotalSeconds);
            double cycle = playback.Cycle;
            Publish(effects, effects && playback.Manifesting);
            SetInterval(30);
            var b = owner.Bounds; var area = Screen.FromRectangle(b).WorkingArea;
            // Keep the window within its current monitor rather than moving the host or covering its content.
            int maxH = Math.Min((int)Math.Round(202 * owner.DeviceDpi / 96.0), b.Top-area.Top-2);
            if (owner.WindowState != FormWindowState.Normal || maxH < 55 || area.Width<100)
            { Hide(); SetInterval(effects ? 100 : 250); return; }
            pack ??= new GuardianFramePack(openAnimation());
            int h=Math.Max(1,Math.Min(maxH,area.Width*pack.Height/pack.Width));
            int w=Math.Max(1,h*pack.Width/pack.Height);
            int x=Math.Clamp(b.Left+(b.Width-w)/2,area.Left,area.Right-w);
            int y=b.Top-h-1;
            if(cycle>=8) y-=Math.Min(Math.Max(0,y-area.Top), (int)(2+2*Math.Sin(cycle*Math.PI/2)));
            int index=playback.Frame(pack.Count,pack.Fps);
            if (raw is null) raw = new byte[pack.FrameSize];
            if (cachedFrame != index) { pack.Decode(index,raw); cachedFrame=index; }
            if (hwnd==IntPtr.Zero)
            {
                hwnd=CreateWindowEx(0x00080000|0x00000020|0x00000080|0x08000000,"STATIC","",
                    unchecked((int)0x80000000),x,y,w,h,owner.Handle,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero);
                if(hwnd==IntPtr.Zero) throw new InvalidOperationException("Guardian overlay creation failed.");
            }
            if (w!=width || h!=height || dib==IntPtr.Zero) Allocate(w,h);
            if (index!=lastFrame)
            {
                Scale(raw,pack.Width,pack.Height,scaled!,w,h);
                Marshal.Copy(scaled!,0,pixels,scaled!.Length);
            }
            if (!shown || index!=lastFrame || x!=lastX || y!=lastY)
            {
                IntPtr screen=GetDC(IntPtr.Zero);
                if(screen==IntPtr.Zero) throw new InvalidOperationException("Guardian screen DC unavailable.");
                try
                {
                    var dst=new PointNative(x,y); var src=new PointNative(0,0); var size=new SizeNative(w,h);
                    var blend=new Blend { SourceConstantAlpha=255, AlphaFormat=1 };
                    if(!UpdateLayeredWindow(hwnd,screen,ref dst,ref size,dc,ref src,0,ref blend,2))
                        throw new InvalidOperationException("Guardian present failed.");
                }
                finally { ReleaseDC(IntPtr.Zero,screen); }
                lastX=x;lastY=y;lastFrame=index;
                if(index>0 && !playbackReported)
                {
                    playbackReported=true;
                    log?.Invoke($"Guardian playback advancing: frame {index}/{pack.Count-1} at {pack.Fps} fps.");
                }
            }
            if(!shown){ShowWindow(hwnd,4);shown=true;}
        }
        catch(Exception ex)
        {
            // Decoration must fail closed, never affect bundle/assembly operations.
            log?.Invoke("Guardian disabled: "+ex);
            failed=true;enabled=false;timer.Stop();Suspend();DestroyOverlay();ReleasePack();
        }
    }

    private void SetInterval(int interval)
    {
        if(timer.Interval!=interval)timer.Interval=interval;
    }
    private bool IsOwnerForeground()
    {
        var foreground=GetForegroundWindow();
        return foreground!=IntPtr.Zero && (foreground==owner.Handle || IsChild(owner.Handle,foreground));
    }
    private static void Scale(byte[] src,int sw,int sh,byte[] dst,int dw,int dh)
    {
        for(int y=0;y<dh;y++)
        {
            int sy=y*sh/dh;
            for(int x=0;x<dw;x++)
            {
                int a=(sy*sw+x*sw/dw)*4,b=(y*dw+x)*4;
                dst[b]=src[a];dst[b+1]=src[a+1];dst[b+2]=src[a+2];dst[b+3]=src[a+3];
            }
        }
    }
    private void Allocate(int w,int h)
    {
        FreeDib();
        dc=CreateCompatibleDC(IntPtr.Zero);
        if(dc==IntPtr.Zero) throw new InvalidOperationException("Guardian memory DC unavailable.");
        var info=new BitmapInfo { Size=(uint)Marshal.SizeOf<BitmapInfo>(),Width=w,Height=-h,Planes=1,BitCount=32 };
        dib=CreateDIBSection(dc,ref info,0,out pixels,IntPtr.Zero,0);
        if(dib==IntPtr.Zero || pixels==IntPtr.Zero) throw new InvalidOperationException("Guardian bitmap unavailable.");
        previous=SelectObject(dc,dib);
        if(previous==IntPtr.Zero || previous==new IntPtr(-1)) throw new InvalidOperationException("Guardian bitmap selection failed.");
        width=w;height=h;scaled=new byte[checked(w*h*4)];lastFrame=-1;
    }
    private void Hide(){if(hwnd!=IntPtr.Zero&&shown)ShowWindow(hwnd,0);shown=false;}
    private void FreeDib()
    {
        if(dc!=IntPtr.Zero&&previous!=IntPtr.Zero&&previous!=new IntPtr(-1))SelectObject(dc,previous);
        if(dib!=IntPtr.Zero)DeleteObject(dib);
        if(dc!=IntPtr.Zero)DeleteDC(dc);
        dc=dib=previous=pixels=IntPtr.Zero;width=height=0;scaled=null;lastFrame=-1;
    }
    private void DestroyOverlay(){Hide();if(hwnd!=IntPtr.Zero)DestroyWindow(hwnd);hwnd=IntPtr.Zero;FreeDib();}
    private void ReleasePack(){pack?.Dispose();pack=null;raw=null;cachedFrame=-1;DestroyOverlay();}
    public void Dispose()
    {
        if(disposed)return;disposed=true;enabled=false;timer.Stop();timer.Tick-=Tick;timer.Dispose();
        owner.Activated-=Changed;owner.Deactivate-=Changed;owner.VisibleChanged-=Changed;owner.LocationChanged-=Changed;owner.SizeChanged-=Changed;
        owner.HandleDestroyed-=HandleDestroyed;owner.HandleCreated-=Changed;
        ReleasePack();
    }
    [StructLayout(LayoutKind.Sequential)]private struct PointNative{public int X,Y;public PointNative(int x,int y){X=x;Y=y;}}
    [StructLayout(LayoutKind.Sequential)]private struct SizeNative{public int W,H;public SizeNative(int w,int h){W=w;H=h;}}
    [StructLayout(LayoutKind.Sequential,Pack=1)]private struct Blend{public byte BlendOp,BlendFlags,SourceConstantAlpha,AlphaFormat;}
    [StructLayout(LayoutKind.Sequential)]private struct BitmapInfo{public uint Size;public int Width,Height;public ushort Planes,BitCount;public uint Compression,SizeImage;public int XPelsPerMeter,YPelsPerMeter;public uint ClrUsed,ClrImportant;}
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern IntPtr CreateWindowEx(int ex,string cls,string title,int style,int x,int y,int w,int h,IntPtr owner,IntPtr menu,IntPtr instance,IntPtr param);
    [DllImport("user32.dll")]private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]private static extern bool ShowWindow(IntPtr hwnd,int command);
    [DllImport("user32.dll")]private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")]private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]private static extern int ReleaseDC(IntPtr hwnd,IntPtr dc);
    [DllImport("user32.dll")]private static extern bool IsChild(IntPtr parent,IntPtr child);
    [DllImport("gdi32.dll")]private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]private static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")]private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")]private static extern IntPtr CreateDIBSection(IntPtr dc,ref BitmapInfo info,uint usage,out IntPtr bits,IntPtr section,uint offset);
    [DllImport("user32.dll",SetLastError=true)]private static extern bool UpdateLayeredWindow(IntPtr hwnd,IntPtr dc,ref PointNative dest,ref SizeNative size,IntPtr source,ref PointNative origin,uint key,ref Blend blend,uint flags);
}

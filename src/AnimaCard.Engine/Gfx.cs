using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Un unico dispositivo D3D11 + DirectComposition + pipeline 2D de sprites.
/// Cada monitor usa un unico IDXGISwapChain1 (CreateSwapChainForComposition): dwm.exe solo compone
/// 1 superficie por monitor en vez de N superficies gigantes independientes.
/// </summary>
internal sealed class GfxDevice : IDisposable
{
    private const string SpriteHlsl = """
        cbuffer SpriteCB : register(b0)
        {
            float4 rectNDC; // (x0, y0, x1, y1) en NDC
            float4 tint;    // (opacity, opacity, opacity, opacity) premultiplicado
        };
        struct VSOut { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };
        VSOut VS(uint id : SV_VertexID)
        {
            float2 uvs[4] = { float2(0,0), float2(1,0), float2(0,1), float2(1,1) };
            float2 uv = uvs[id];
            VSOut o;
            o.pos = float4(lerp(rectNDC.x, rectNDC.z, uv.x), lerp(rectNDC.y, rectNDC.w, uv.y), 0.0, 1.0);
            o.uv = uv;
            return o;
        }
        Texture2D tex : register(t0);
        SamplerState samp : register(s0);
        float4 PS(VSOut i) : SV_TARGET
        {
            return tex.Sample(samp, i.uv) * tint;
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpriteCB
    {
        public Vector4 RectNdc;
        public Vector4 Tint;
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
    private static extern int D3DCompile(
        IntPtr srcData, nuint srcDataSize, IntPtr sourceName, IntPtr defines, IntPtr include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out IntPtr code, out IntPtr errorMsgs);

    private readonly IDXGIDevice3? _dxgiDevice3;
    private readonly ID3D11VertexShader _vs;
    private readonly ID3D11PixelShader _ps;
    private readonly ID3D11BlendState _blend;
    private readonly ID3D11SamplerState _sampler;
    private readonly ID3D11RasterizerState _raster;
    private readonly ID3D11Buffer _cb;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDXGIFactory2 Factory { get; }
    public IDCompositionDevice Composition { get; }
    public FeatureLevel FeatureLevel { get; }

    public GfxDevice()
    {
        var levels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1 };
        Device = D3D11.D3D11CreateDevice(DriverType.Hardware, DeviceCreationFlags.BgraSupport, levels);
        Context = Device.ImmediateContext;
        FeatureLevel = Device.FeatureLevel;

        using var dxgiDevice = Device.QueryInterface<IDXGIDevice>();
        _dxgiDevice3 = Device.QueryInterfaceOrNull<IDXGIDevice3>();
        Factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        Composition = DComp.DCompositionCreateDevice2<IDCompositionDevice>(dxgiDevice);

        var vsBytecode = CompileShader(SpriteHlsl, "VS", "vs_4_0");
        var psBytecode = CompileShader(SpriteHlsl, "PS", "ps_4_0");
        _vs = Device.CreateVertexShader(vsBytecode);
        _ps = Device.CreatePixelShader(psBytecode);

        // Mezcla alfa premultiplicada (SourceOver): Out = Src + Dst * (1 - SrcA)
        var blendDesc = new BlendDescription();
        blendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        _blend = Device.CreateBlendState(blendDesc);

        _sampler = Device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxLOD = float.MaxValue,
        });

        _raster = Device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = false,
        });

        _cb = Device.CreateBuffer(new BufferDescription
        {
            ByteWidth = 32,
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write,
        });
    }

    private static unsafe byte[] CompileShader(string hlsl, string entry, string target)
    {
        var bytes = Encoding.UTF8.GetBytes(hlsl);
        fixed (byte* pSrc = bytes)
        {
            int hr = D3DCompile((IntPtr)pSrc, (nuint)bytes.Length, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                entry, target, 1 << 15 /* OptimizationLevel3 */, 0, out IntPtr blob, out IntPtr err);
            if (err != IntPtr.Zero) ReleaseCom(err);
            if (hr < 0 || blob == IntPtr.Zero)
                throw new InvalidOperationException($"D3DCompile({entry}) fallo: 0x{hr:X8}");

            try
            {
                var vtable = *(IntPtr**)blob;
                var getPtr = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr>)vtable[3];
                var getSize = (delegate* unmanaged[Stdcall]<IntPtr, nuint>)vtable[4];
                IntPtr ptr = getPtr(blob);
                int len = (int)getSize(blob);
                var result = new byte[len];
                Marshal.Copy(ptr, result, 0, len);
                return result;
            }
            finally
            {
                ReleaseCom(blob);
            }
        }
    }

    private static unsafe void ReleaseCom(IntPtr ptr)
    {
        var vtable = *(IntPtr**)ptr;
        var release = (delegate* unmanaged[Stdcall]<IntPtr, uint>)vtable[2];
        release(ptr);
    }

    /// <summary>Crea una textura dinamica + SRV del tamano exacto de los frames del asset.</summary>
    public (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateSpriteTexture(int width, int height)
    {
        var tex = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
        });
        var srv = Device.CreateShaderResourceView(tex);
        return (tex, srv);
    }

    /// <summary>Sube pixeles BGRA directo a la textura SRV (1 sola copia, sin BeginDraw/EndDraw de DComp).</summary>
    public unsafe void UploadToTexture(ID3D11Texture2D texture, byte[] pixels, int width, int height)
    {
        var mapped = Context.Map(texture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int srcRowBytes = width * 4;
            int dstPitch = (int)mapped.RowPitch;
            fixed (byte* pSrc = pixels)
            {
                byte* dstBase = (byte*)mapped.DataPointer;
                if (dstPitch == srcRowBytes)
                {
                    long total = (long)srcRowBytes * height;
                    Buffer.MemoryCopy(pSrc, dstBase, total, total);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                        Buffer.MemoryCopy(pSrc + (long)y * srcRowBytes, dstBase + (long)y * dstPitch, dstPitch, srcRowBytes);
                }
            }
        }
        finally
        {
            Context.Unmap(texture, 0);
        }
    }

    public void BeginFrame(ID3D11RenderTargetView rtv, int width, int height)
    {
        Context.OMSetRenderTargets(rtv);
        Context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 0f));
        Context.RSSetViewport(new Viewport(0, 0, width, height));
        Context.RSSetState(_raster);
        Context.OMSetBlendState(_blend);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        Context.IASetInputLayout(null);
        Context.VSSetShader(_vs);
        Context.PSSetShader(_ps);
        Context.VSSetConstantBuffer(0, _cb);
        Context.PSSetConstantBuffer(0, _cb);
        Context.PSSetSampler(0, _sampler);
    }

    public unsafe void DrawSprite(ID3D11ShaderResourceView srv, float x0, float y0, float x1, float y1, float opacity)
    {
        var mapped = Context.Map(_cb, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var data = (SpriteCB*)mapped.DataPointer;
            data->RectNdc = new Vector4(x0, y0, x1, y1);
            data->Tint = new Vector4(opacity, opacity, opacity, opacity);
        }
        finally
        {
            Context.Unmap(_cb, 0);
        }

        Context.PSSetShaderResource(0, srv);
        Context.Draw(4, 0);
    }

    /// <summary>Pide al driver DXGI liberar buffers temporales no usados (al pausar o quitar capas).</summary>
    public void Trim()
    {
        try
        {
            Context.Flush();
            _dxgiDevice3?.Trim();
        }
        catch { }
    }

    public void Dispose()
    {
        _cb.Dispose();
        _raster.Dispose();
        _sampler.Dispose();
        _blend.Dispose();
        _ps.Dispose();
        _vs.Dispose();
        Composition.Dispose();
        Factory.Dispose();
        _dxgiDevice3?.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}

/// <summary>Textura GPU compartida por todas las capas que muestran el mismo archivo en un monitor.</summary>
internal sealed class GpuTexture : IDisposable
{
    public ID3D11Texture2D Texture { get; set; }
    public ID3D11ShaderResourceView Srv { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int LastUploadedFrame { get; set; } = -1;
    public int Refs { get; set; }

    public GpuTexture(ID3D11Texture2D texture, ID3D11ShaderResourceView srv, int width, int height)
    {
        Texture = texture;
        Srv = srv;
        Width = width;
        Height = height;
    }

    public void Dispose()
    {
        Srv.Dispose();
        Texture.Dispose();
    }
}

/// <summary>
/// Ventana overlay por monitor con UN UNICO IDXGISwapChain1 conectado a DirectComposition:
/// dwm.exe solo compone 1 superficie por monitor en vez de N capas independientes.
/// </summary>
internal sealed class OverlayWindow : IDisposable
{
    private const int CmdLock = 1;
    private const int CmdThrough = 2;
    private const int CmdBigger = 3;
    private const int CmdSmaller = 4;
    private const int CmdFit = 5;
    private const int CmdFront = 6;
    private const int CmdRemove = 7;
    private const int CmdOpen = 8;
    private const int CmdExitEditor = 9;

    private static readonly Win32.WndProcDelegate ClassProc = StaticOverlayProc;
    private static readonly Dictionary<IntPtr, OverlayWindow> Live = new();

    private static IntPtr StaticOverlayProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        OverlayWindow? window;
        lock (Live) Live.TryGetValue(hWnd, out window);
        return window is null
            ? Win32.DefWindowProc(hWnd, msg, wParam, lParam)
            : window.OverlayWndProc(hWnd, msg, wParam, lParam);
    }

    private readonly GfxDevice _gfx;
    private readonly Dictionary<AssetPlayback, GpuTexture> _textures = new();
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _root;
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private int _width;
    private int _height;
    private int _activeLayerCount;
    private bool _hasPresentedOnce;
    private readonly List<Vortice.RawRect> _prevDirtyRects = new();
    private readonly List<Vortice.RawRect> _currDirtyRects = new();

    private LayerRuntime? _dragLayer;
    private bool _resizing;
    private Win32.POINT _dragStart;
    private double _dragStartX, _dragStartY, _dragStartScale;
    private bool _atBottom = false;
    private bool _gamePassthrough;
    private long _lastInteraction = Environment.TickCount64;
    private long _lastMenuOpenedTicks;

    public const uint WM_APP_SHOW_MENU = Win32.WM_APP + 20;
    public const uint WM_APP_GAME_PASSTHROUGH = Win32.WM_APP + 22;

    public IntPtr Hwnd { get; private set; }
    /// <summary>Area de trabajo del monitor (excluye la barra de tareas).</summary>
    public Win32.RECT Bounds { get; private set; }
    /// <summary>Area total del monitor (para asignar capas cercanas al borde inferior).</summary>
    public Win32.RECT MonitorBounds { get; private set; }
    public string DeviceName { get; private set; } = "";
    public bool EditorMode { get; private set; }
    public bool AtBottom => _atBottom;
    public bool HasActiveLayers => _activeLayerCount > 0;
    public long LastInteractionTicks => _lastInteraction;

    public SceneManager? Scene { get; set; }
    public Action? LayersEdited { get; set; }
    public Action? OpenInterface { get; set; }
    public Action? ExitEditorMode { get; set; }

    public OverlayWindow(GfxDevice gfx) => _gfx = gfx;

    public bool Contains(double screenX, double screenY) =>
        screenX >= MonitorBounds.Left && screenX < MonitorBounds.Right
        && screenY >= MonitorBounds.Top && screenY < MonitorBounds.Bottom;

    public static string ClassName = "AnimaCardOverlay";

    public void Create(IntPtr hInstance, Win32.RECT workBounds, Win32.RECT monitorBounds, string device)
    {
        Bounds = workBounds;
        MonitorBounds = monitorBounds;
        DeviceName = device;
        _width = Math.Max(1, workBounds.Right - workBounds.Left);
        _height = Math.Max(1, workBounds.Bottom - workBounds.Top);

        var wc = new Win32.WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<Win32.WNDCLASSEX>(),
            style = Win32.CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ClassProc),
            hInstance = hInstance,
            hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW),
            lpszClassName = ClassName,
        };
        Win32.RegisterClassEx(ref wc);

        int exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP | Win32.WS_EX_TRANSPARENT
                    | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW;

        Hwnd = Win32.CreateWindowEx(exStyle, ClassName, "AnimaCard Overlay", Win32.WS_POPUP,
            workBounds.Left, workBounds.Top, _width, _height,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (Hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx fallo (error {Marshal.GetLastWin32Error()})");

        lock (Live) Live[Hwnd] = this;

        // Un unico SwapChain de composicion para todo el monitor: dwm.exe solo compone 1 superficie.
        var scDesc = new SwapChainDescription1
        {
            Width = (uint)_width,
            Height = (uint)_height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
        };
        _swapChain = _gfx.Factory.CreateSwapChainForComposition(_gfx.Device, scDesc);
        using (var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0))
            _rtv = _gfx.Device.CreateRenderTargetView(backBuffer);

        _gfx.Composition.CreateTargetForHwnd(Hwnd, true, out IDCompositionTarget target).CheckError();
        _target = target;
        _gfx.Composition.CreateVisual(out IDCompositionVisual root).CheckError();
        _root = root;
        _root.SetContent(_swapChain);
        _target.SetRoot(_root);
        _gfx.Composition.Commit();

        Win32.ShowWindow(Hwnd, 4 /* SW_SHOWNOACTIVATE */);
        Win32.SetWindowPos(Hwnd, IntPtr.Zero, workBounds.Left, workBounds.Top, _width, _height,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    public void SetLevel(bool bottom)
    {
        _atBottom = bottom;
        ApplyZOrder();
    }

    /// <summary>
    /// Mantiene el overlay detras de las ventanas si _atBottom=true, o en la banda TOPMOST pero
    /// SIEMPRE justo detras de la barra de tareas (Shell_TrayWnd) para que nunca la tape.
    /// </summary>
    private void ApplyZOrder(uint extraFlags = 0)
    {
        if (Hwnd == IntPtr.Zero) return;

        if (_atBottom)
        {
            Win32.SetWindowPos(Hwnd, Win32.HWND_BOTTOM, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | extraFlags);
            return;
        }

        // 1) Asegurar que la ventana esta en la banda TOPMOST (encima de todas las ventanas normales)
        Win32.SetWindowPos(Hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | extraFlags);

        // 2) Colocarla justo DETRAS de la barra de tareas para que la barra siempre quede arriba
        IntPtr taskbar = Win32.FindWindow("Shell_TrayWnd", null);
        if (taskbar != IntPtr.Zero)
        {
            Win32.SetWindowPos(Hwnd, taskbar, 0, 0, 0, 0,
                Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
        }
    }

    public void SetEditorMode(bool enabled)
    {
        EditorMode = enabled;
        _lastInteraction = Environment.TickCount64;
        ApplyMouseInteractivity();
    }

    /// <summary>
    /// En juegos a pantalla completa (Valorant, CS:GO, etc.) fuerza click-through total para que el
    /// juego nunca detecte la ventana overlay ni pierda el cursor. Seguro de llamar desde TickLoop.
    /// </summary>
    public void SetGamePassthrough(bool active)
    {
        if (_gamePassthrough == active) return;
        _gamePassthrough = active;
        if (Hwnd != IntPtr.Zero)
            Win32.PostMessage(Hwnd, WM_APP_GAME_PASSTHROUGH, active ? (IntPtr)1 : IntPtr.Zero, IntPtr.Zero);
    }

    private void ApplyMouseInteractivity()
    {
        if (Hwnd == IntPtr.Zero) return;

        bool acceptMouse = EditorMode && !_gamePassthrough;
        long style = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
        // WS_EX_LAYERED | WS_EX_TRANSPARENT garantiza click-through real en todo el monitor sin
        // recortar las visuales de DirectComposition (a diferencia de SetWindowRgn(0,0,0,0)).
        long passthroughFlags = Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT;
        long updated = acceptMouse
            ? style & ~passthroughFlags
            : style | passthroughFlags;
        Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, (IntPtr)updated);

        // Reafirmar Z-order (debajo de la barra de tareas) al entrar o salir de pantalla completa
        ApplyZOrder(Win32.SWP_FRAMECHANGED);

        UpdateInputRegion();
        _hasPresentedOnce = false;
    }

    private void UpdateInputRegion()
    {
        if (Hwnd == IntPtr.Zero) return;

        if (!EditorMode || _gamePassthrough || Scene is null)
        {
            // Con WS_EX_LAYERED | WS_EX_TRANSPARENT activo, IntPtr.Zero deja todas las animaciones
            // 100% visibles y 100% click-through en toda la pantalla.
            Win32.SetWindowRgn(Hwnd, IntPtr.Zero, true);
            return;
        }

        const int pad = 14;
        // Solo las capas interactivas (sin ClickThrough ni Locked) reciben clics izquierdos;
        // el resto de la pantalla atraviesa los clics limpiamente a las ventanas de atras.
        var layers = Scene.Snapshot().Where(l => Scene.IsInteractive(l) && Contains(l.CenterX, l.CenterY)).ToList();

        // Si ninguna capa es interactiva (todas con Fijar o Atravesar clics), usar WS_EX_LAYERED | WS_EX_TRANSPARENT
        // con region nula para que sigan 100% visibles sin recortarse en Windows 11.
        if (layers.Count == 0)
        {
            long st = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
            long pt = st | Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT;
            if (pt != st)
                Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, (IntPtr)pt);
            Win32.SetWindowRgn(Hwnd, IntPtr.Zero, true);
            return;
        }

        IntPtr combined = Win32.CreateRectRgn(0, 0, 0, 0);
        foreach (var layer in layers)
        {
            var (left, top, right, bottom) = layer.RectOnScreen;
            var part = Win32.CreateRectRgn(
                (int)Math.Round(left - pad) - Bounds.Left,
                (int)Math.Round(top - pad) - Bounds.Top,
                (int)Math.Round(right + pad) - Bounds.Left,
                (int)Math.Round(bottom + pad) - Bounds.Top);
            Win32.CombineRgn(combined, combined, part, Win32.RGN_OR);
            Win32.DeleteObject(part);
        }

        Win32.SetWindowRgn(Hwnd, combined, true);
    }

    private IntPtr OverlayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_WINDOWPOSCHANGING:
                if (_atBottom) Win32.SetInsertAfter(lParam, Win32.HWND_BOTTOM);
                break;

            case Win32.WM_NCHITTEST:
                if (!EditorMode || _gamePassthrough || Scene is null) return new IntPtr(Win32.HTTRANSPARENT);
                Win32.GetCursorPos(out var hit);
                return Scene.HitTest(hit.X, hit.Y) is not null
                    ? new IntPtr(Win32.HTCLIENT)
                    : new IntPtr(Win32.HTTRANSPARENT);

            case Win32.WM_MOUSEACTIVATE:
                return new IntPtr(Win32.MA_NOACTIVATE);

            case Win32.WM_SETCURSOR:
                if (!EditorMode || _gamePassthrough || Scene is null) break;
                Win32.GetCursorPos(out var cursor);
                _lastInteraction = Environment.TickCount64;
                var hover = Scene.HitTest(cursor.X, cursor.Y);
                if (hover is not null)
                {
                    Win32.SetCursor(Win32.LoadCursor(IntPtr.Zero,
                        hover.HitCorner(cursor.X, cursor.Y) ? Win32.IDC_SIZENWSE : Win32.IDC_SIZEALL));
                    return new IntPtr(1);
                }
                break;

            case Win32.WM_LBUTTONDOWN:
                return BeginDrag();

            case Win32.WM_MOUSEMOVE:
                return DragMove();

            case Win32.WM_LBUTTONUP:
                if (_dragLayer is null) break;
                _dragLayer = null;
                Win32.ReleaseCapture();
                UpdateInputRegion();
                LayersEdited?.Invoke();
                return IntPtr.Zero;

            case Win32.WM_RBUTTONDBLCLK:
                if (_gamePassthrough || Scene is null) break;
                Win32.GetCursorPos(out var rclick);
                TryShowLayerMenu(rclick);
                return IntPtr.Zero;

            case WM_APP_SHOW_MENU:
                if (_gamePassthrough || Scene is null) return IntPtr.Zero;
                TryShowLayerMenu(new Win32.POINT { X = (int)wParam, Y = (int)lParam });
                return IntPtr.Zero;

            case WM_APP_GAME_PASSTHROUGH:
                _gamePassthrough = wParam != IntPtr.Zero;
                ApplyMouseInteractivity();
                return IntPtr.Zero;
        }

        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr BeginDrag()
    {
        if (!EditorMode || Scene is null) return IntPtr.Zero;
        Win32.GetCursorPos(out var point);
        _lastInteraction = Environment.TickCount64;
        var layer = Scene.HitTest(point.X, point.Y);
        if (layer is null) return IntPtr.Zero;

        _dragLayer = layer;
        _resizing = layer.HitCorner(point.X, point.Y);
        _dragStart = point;
        _dragStartX = layer.X;
        _dragStartY = layer.Y;
        _dragStartScale = layer.Scale;
        Win32.SetCapture(Hwnd);
        return IntPtr.Zero;
    }

    private IntPtr DragMove()
    {
        if (_dragLayer is null || Scene is null) return IntPtr.Zero;

        Win32.GetCursorPos(out var point);
        var layer = _dragLayer;

        if (_resizing)
        {
            double baseWidth = layer.Asset.Width * _dragStartScale;
            double delta = ((point.X - _dragStart.X) + (point.Y - _dragStart.Y)) / 2.0;
            layer.Scale = Math.Clamp((baseWidth + delta) / layer.Asset.Width, 0.05, 8.0);
        }
        else
        {
            layer.X = _dragStartX + (point.X - _dragStart.X);
            layer.Y = _dragStartY + (point.Y - _dragStart.Y);
        }

        _lastInteraction = Environment.TickCount64;
        Scene.NotifyChanged();
        UpdateInputRegion();
        return IntPtr.Zero;
    }

    private void TryShowLayerMenu(Win32.POINT point)
    {
        long now = Environment.TickCount64;
        if (now - _lastMenuOpenedTicks < 250) return;
        _lastMenuOpenedTicks = now;

        var layer = Scene?.HitTestAny(point.X, point.Y);
        if (layer is not null)
            ShowLayerMenu(layer, point);
    }

    private void ShowLayerMenu(LayerRuntime? layer, Win32.POINT point)
    {
        IntPtr menu = Win32.CreatePopupMenu();

        if (layer is not null)
        {
            Win32.AppendMenu(menu, Win32.MF_STRING | (layer.Locked ? Win32.MF_CHECKED : 0), (IntPtr)CmdLock,
                layer.Locked ? "Quitar fijación" : "Fijar (no mover)");
            Win32.AppendMenu(menu, Win32.MF_STRING | (layer.ClickThrough ? Win32.MF_CHECKED : 0), (IntPtr)CmdThrough,
                "Atravesar clics");
            Win32.AppendMenu(menu, Win32.MF_SEPARATOR, IntPtr.Zero, "");
            Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdBigger, "Más grande");
            Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdSmaller, "Más pequeño");
            Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdFit, "Ajustar al monitor");
            Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdFront, "Traer al frente");
            Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdRemove, "Quitar animación");
            Win32.AppendMenu(menu, Win32.MF_SEPARATOR, IntPtr.Zero, "");
        }

        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdOpen, "Abrir AnimaCard");
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdExitEditor, "Terminar edición en el escritorio");

        Win32.SetForegroundWindow(Hwnd);
        int command = Win32.TrackPopupMenu(menu,
            Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, point.X, point.Y, 0, Hwnd, IntPtr.Zero);
        Win32.DestroyMenu(menu);

        if (command <= 0) return;

        Log.Write(AppPaths.LogFile, $"menu escritorio: {MenuName(command)} capa={layer?.Name ?? "(ninguna)"}");

        if (command == CmdOpen) { OpenInterface?.Invoke(); return; }
        if (command == CmdExitEditor) { ExitEditorMode?.Invoke(); return; }
        if (layer is null || Scene is null) return;

        switch (command)
        {
            case CmdLock: layer.Locked = !layer.Locked; break;
            case CmdThrough: layer.ClickThrough = !layer.ClickThrough; break;
            case CmdBigger: layer.Scale = Math.Clamp(layer.Scale * 1.1, 0.05, 8.0); break;
            case CmdSmaller: layer.Scale = Math.Clamp(layer.Scale / 1.1, 0.05, 8.0); break;
            case CmdFit:
                Scene.FitToScreen(layer.Id, Bounds.Right - Bounds.Left, Bounds.Bottom - Bounds.Top);
                layer.X += Bounds.Left;
                layer.Y += Bounds.Top;
                break;
            case CmdFront: layer.Z = int.MaxValue / 2; break;
            case CmdRemove: Scene.Remove(layer.Id); break;
        }

        Scene.NotifyChanged();
        UpdateInputRegion();
        LayersEdited?.Invoke();
    }

    private static string MenuName(int command) => command switch
    {
        CmdLock => "fijar/desfijar",
        CmdThrough => "atravesar clics",
        CmdBigger => "mas grande",
        CmdSmaller => "mas pequeno",
        CmdFit => "ajustar al monitor",
        CmdFront => "traer al frente",
        CmdRemove => "quitar animacion",
        CmdOpen => "abrir interfaz",
        CmdExitEditor => "terminar edicion",
        _ => "desconocido",
    };

    /// <summary>Sincroniza las texturas GPU activas y la region de entrada del monitor.</summary>
    public void Sync(IReadOnlyList<LayerRuntime> layers)
    {
        var needed = new HashSet<AssetPlayback>();
        int activeCount = 0;

        foreach (var layer in layers)
        {
            if (!layer.Visible || !Contains(layer.CenterX, layer.CenterY)) continue;
            activeCount++;
            needed.Add(layer.Playback);
        }
        _activeLayerCount = activeCount;

        bool removedAny = false;
        foreach (var pb in _textures.Keys.ToList())
        {
            if (needed.Contains(pb)) continue;
            _textures[pb].Dispose();
            _textures.Remove(pb);
            removedAny = true;
        }

        foreach (var pb in needed)
        {
            if (_textures.ContainsKey(pb)) continue;
            int w = pb.FrameWidth, h = pb.FrameHeight;
            var (tex, srv) = _gfx.CreateSpriteTexture(w, h);
            _textures[pb] = new GpuTexture(tex, srv, w, h) { Refs = 1 };
        }

        if (removedAny) _gfx.Trim();
        _hasPresentedOnce = false; // forzar 1 Present completo tras cambios de capas para limpiar restos
        if (EditorMode) UpdateInputRegion();
    }

    /// <summary>Sube el frame del asset a su textura GPU (recreandola si cambio la resolucion del cache).</summary>
    public bool UploadPlaybackFrame(AssetPlayback playback, byte[]? pixels, int index, int frameW, int frameH)
    {
        if (!_textures.TryGetValue(playback, out var gpuTex)) return false;

        bool resized = gpuTex.Width != frameW || gpuTex.Height != frameH;
        if (!resized && gpuTex.LastUploadedFrame == index) return false;

        var frame = pixels ?? playback.Player.GetFrame(index);
        if (frame.Length < frameW * frameH * 4) return false;

        if (resized)
        {
            gpuTex.Srv.Dispose();
            gpuTex.Texture.Dispose();
            var (newTex, newSrv) = _gfx.CreateSpriteTexture(frameW, frameH);
            gpuTex.Texture = newTex;
            gpuTex.Srv = newSrv;
            gpuTex.Width = frameW;
            gpuTex.Height = frameH;
        }

        _gfx.UploadToTexture(gpuTex.Texture, frame, frameW, frameH);
        gpuTex.LastUploadedFrame = index;
        return true;
    }

    /// <summary>
    /// Compone todas las capas visibles del monitor en 1 sola pasada D3D11 y presenta el SwapChain
    /// indicando a dwm.exe solo los rectangulos sucios de las capas que realmente cambiaron (Present1).
    /// </summary>
    public void Render(IReadOnlyList<LayerRuntime> layers, HashSet<AssetPlayback>? changedPlaybacks = null)
    {
        if (_rtv is null || _swapChain is null) return;

        _gfx.BeginFrame(_rtv, _width, _height);

        float invW = 2.0f / _width;
        float invH = 2.0f / _height;
        _currDirtyRects.Clear();

        foreach (var layer in layers)
        {
            if (!layer.Visible || layer.Opacity <= 0.001) continue;
            if (!Contains(layer.CenterX, layer.CenterY)) continue;
            if (!_textures.TryGetValue(layer.Playback, out var gpuTex) || gpuTex.LastUploadedFrame < 0) continue;

            float lx = (float)(layer.X - Bounds.Left);
            float ly = (float)(layer.Y - Bounds.Top);
            float lw = (float)layer.WidthOnScreen;
            float lh = (float)layer.HeightOnScreen;

            float x0 = lx * invW - 1.0f;
            float x1 = (lx + lw) * invW - 1.0f;
            float y0 = 1.0f - ly * invH;
            float y1 = 1.0f - (ly + lh) * invH;

            _gfx.DrawSprite(gpuTex.Srv, x0, y0, x1, y1, (float)layer.Opacity);

            if (changedPlaybacks is null || changedPlaybacks.Contains(layer.Playback))
            {
                int rLeft = Math.Clamp((int)Math.Floor(lx) - 1, 0, _width);
                int rTop = Math.Clamp((int)Math.Floor(ly) - 1, 0, _height);
                int rRight = Math.Clamp((int)Math.Ceiling(lx + lw) + 1, 0, _width);
                int rBottom = Math.Clamp((int)Math.Ceiling(ly + lh) + 1, 0, _height);
                if (rRight > rLeft && rBottom > rTop)
                    _currDirtyRects.Add(new Vortice.RawRect(rLeft, rTop, rRight, rBottom));
            }
        }

        if (!_hasPresentedOnce || changedPlaybacks is null)
        {
            _swapChain.Present(0, PresentFlags.None);
            _hasPresentedOnce = true;
        }
        else if (_currDirtyRects.Count > 0 || _prevDirtyRects.Count > 0)
        {
            // Combinar rects actuales + previos (FlipSequential tiene 2 buffers) para evitar rastros
            var dirty = new Vortice.RawRect[_currDirtyRects.Count + _prevDirtyRects.Count];
            _currDirtyRects.CopyTo(dirty, 0);
            _prevDirtyRects.CopyTo(dirty, _currDirtyRects.Count);

            var pp = new PresentParameters { DirtyRectangles = dirty };
            _swapChain.Present1(0, PresentFlags.None, pp);
        }

        _prevDirtyRects.Clear();
        _prevDirtyRects.AddRange(_currDirtyRects);
    }

    public void Dispose()
    {
        foreach (var tex in _textures.Values) tex.Dispose();
        _textures.Clear();
        _rtv?.Dispose();
        _swapChain?.Dispose();
        _root?.Dispose();
        _target?.Dispose();
        if (Hwnd != IntPtr.Zero)
        {
            lock (Live) Live.Remove(Hwnd);
            Win32.DestroyWindow(Hwnd);
            Hwnd = IntPtr.Zero;
        }
    }

    public static OverlayWindow? FindFor(List<OverlayWindow> overlays, double x, double y) =>
        overlays.FirstOrDefault(o => o.Contains(x, y));
}

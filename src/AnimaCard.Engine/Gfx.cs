using System.Diagnostics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Un unico dispositivo D3D11 + un unico dispositivo DirectComposition para toda la app.
/// N dispositivos = N contextos = VRAM y CPU multiplicados (plan §1).
/// </summary>
internal sealed class GfxDevice : IDisposable
{
    private readonly IDXGIDevice3? _dxgiDevice3;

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
    }

    /// <summary>
    /// Envia los cambios a DWM y espera a que el commit anterior termine. Sin esta sincronizacion,
    /// UpdateSubresource acumula cientos de megas en buffers staging del driver D3D11.
    /// </summary>
    public void CommitAndWait()
    {
        Composition.Commit();
        Composition.WaitForCommitCompletion();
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
        Composition.Dispose();
        Factory.Dispose();
        _dxgiDevice3?.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}

/// <summary>Superficie DComp compartida entre todas las capas que muestran el mismo archivo.</summary>
internal sealed class SharedSurface : IDisposable
{
    public required IDCompositionSurface Surface { get; init; }
    public int LastUploadedFrame { get; set; } = -1;
    public int Refs { get; set; }

    public void Dispose() => Surface.Dispose();
}

/// <summary>Una capa viva: un visual DComp que apunta a la superficie compartida de su asset.</summary>
internal sealed class LayerView : IDisposable
{
    public required LayerRuntime Layer { get; init; }
    public required IDCompositionVisual Visual { get; init; }
    public required SharedSurface SharedSurface { get; init; }
    public required IDCompositionEffectGroup Effect { get; init; }
    public bool Attached { get; set; }
    public double AppliedScale { get; set; } = double.NaN;
    public double AppliedOpacity { get; set; } = double.NaN;
    public double AppliedX { get; set; } = double.NaN;
    public double AppliedY { get; set; } = double.NaN;

    public void Dispose()
    {
        Effect.Dispose();
        Visual.Dispose();
    }
}

/// <summary>
/// Ventana overlay por monitor (nunca una por capa) con arbol DirectComposition.
/// WS_EX_NOREDIRECTIONBITMAP: todo el contenido viene de visuales de composicion.
/// En modo edicion deja de ser transparente al raton sobre las capas manipulables.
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

    // La clase de ventana se registra una sola vez por proceso: su wndproc debe ser estatico y
    // vivir siempre, o al recrear los overlays Windows llama a un delegate recolectado (crash).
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
    private readonly Dictionary<string, LayerView> _views = new();
    private readonly Dictionary<AssetPlayback, SharedSurface> _surfaces = new();
    private IDCompositionTarget? _target;
    private IDCompositionVisual? _root;

    private LayerRuntime? _dragLayer;
    private bool _resizing;
    private Win32.POINT _dragStart;
    private double _dragStartX, _dragStartY, _dragStartScale;
    private bool _atBottom = true;
    private long _lastInteraction = Environment.TickCount64;

    public IntPtr Hwnd { get; private set; }
    /// <summary>Area de trabajo del monitor (excluye la barra de tareas).</summary>
    public Win32.RECT Bounds { get; private set; }
    /// <summary>Area total del monitor (incluye la barra de tareas, solo para asignar capas a este monitor).</summary>
    public Win32.RECT MonitorBounds { get; private set; }
    public string DeviceName { get; private set; } = "";
    public bool EditorMode { get; private set; }
    public bool AtBottom => _atBottom;

    /// <summary>Ultimo movimiento o clic sobre una capa; sirve para cerrar el modo edicion solo.</summary>
    public long LastInteractionTicks => _lastInteraction;

    /// <summary>Escena compartida: en modo edicion el raton mueve y redimensiona capas.</summary>
    public SceneManager? Scene { get; set; }

    /// <summary>Se llama al terminar una edicion con raton (guardar + avisar a la interfaz).</summary>
    public Action? LayersEdited { get; set; }

    /// <summary>Abrir la interfaz desde el menu de doble clic.</summary>
    public Action? OpenInterface { get; set; }

    /// <summary>Salir del modo edicion desde el menu de doble clic.</summary>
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

        var wc = new Win32.WNDCLASSEX
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.WNDCLASSEX>(),
            style = Win32.CS_DBLCLKS,
            lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(ClassProc),
            hInstance = hInstance,
            hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW),
            lpszClassName = ClassName,
        };
        Win32.RegisterClassEx(ref wc); // idempotente: falla si ya existe, es lo esperado

        int exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP | Win32.WS_EX_TRANSPARENT
                    | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOOLWINDOW;

        // La ventana ocupa solo rcWork (sin la barra de tareas): asi Windows nunca la trata como
        // pantalla completa ni baja la barra de tareas, y cualquier animacion queda recortada antes de taparla.
        Hwnd = Win32.CreateWindowEx(exStyle, ClassName, "AnimaCard Overlay", Win32.WS_POPUP,
            workBounds.Left, workBounds.Top, workBounds.Right - workBounds.Left, workBounds.Bottom - workBounds.Top,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (Hwnd == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx fallo (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()})");

        lock (Live) Live[Hwnd] = this;

        _gfx.Composition.CreateTargetForHwnd(Hwnd, true, out IDCompositionTarget target).CheckError();
        _target = target;
        _gfx.Composition.CreateVisual(out IDCompositionVisual root).CheckError();
        _root = root;
        _target.SetRoot(_root);

        Win32.ShowWindow(Hwnd, 4 /* SW_SHOWNOACTIVATE */);
        Win32.SetWindowPos(Hwnd, IntPtr.Zero, workBounds.Left, workBounds.Top,
            workBounds.Right - workBounds.Left, workBounds.Bottom - workBounds.Top,
            Win32.SWP_NOACTIVATE | Win32.SWP_SHOWWINDOW);
    }

    /// <summary>
    /// Nivel de las animaciones: "fondo" las deja por debajo de las demas ventanas
    /// (no tapan nada) y "encima" las pone delante de todo.
    /// </summary>
    public void SetLevel(bool bottom)
    {
        _atBottom = bottom;
        if (Hwnd == IntPtr.Zero) return;

        Win32.SetWindowPos(Hwnd, bottom ? Win32.HWND_BOTTOM : Win32.HWND_TOPMOST, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    /// <summary>
    /// Modo edicion: el overlay acepta clics SOLO dentro de los rectangulos de las capas.
    /// La region de ventana recorta literalmente esas zonas, asi que los clics de fuera
    /// van a la ventana que haya debajo y nada se queda bloqueado.
    /// </summary>
    public void SetEditorMode(bool enabled)
    {
        EditorMode = enabled;
        _lastInteraction = Environment.TickCount64;
        if (Hwnd == IntPtr.Zero) return;

        long style = Win32.GetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE).ToInt64();
        long updated = enabled
            ? style & ~(long)Win32.WS_EX_TRANSPARENT
            : style | Win32.WS_EX_TRANSPARENT;
        Win32.SetWindowLongPtr(Hwnd, Win32.GWL_EXSTYLE, (IntPtr)updated);
        Win32.SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 0, 0,
            Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE | Win32.SWP_FRAMECHANGED);

        UpdateInputRegion();
    }

    /// <summary>Region de entrada = union de las capas editables (con un margen para agarrar).</summary>
    private void UpdateInputRegion()
    {
        if (Hwnd == IntPtr.Zero) return;

        if (!EditorMode || Scene is null)
        {
            Win32.SetWindowRgn(Hwnd, IntPtr.Zero, true);
            return;
        }

        const int pad = 14;
        var layers = Scene.Snapshot().Where(l => l.Visible && Contains(l.CenterX, l.CenterY)).ToList();

        IntPtr combined = Win32.CreateRectRgn(0, 0, 0, 0); // region vacia: nada recibe clics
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

        // SetWindowRgn toma posesion de la region: no se libera aqui.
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
                if (!EditorMode || Scene is null) return new IntPtr(Win32.HTTRANSPARENT);
                Win32.GetCursorPos(out var hit);
                return Scene.HitTest(hit.X, hit.Y) is not null
                    ? new IntPtr(Win32.HTCLIENT)
                    : new IntPtr(Win32.HTTRANSPARENT);

            case Win32.WM_MOUSEACTIVATE:
                return new IntPtr(Win32.MA_NOACTIVATE);

            case Win32.WM_SETCURSOR:
                if (!EditorMode || Scene is null) break;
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

            case Win32.WM_LBUTTONDBLCLK:
                if (!EditorMode || Scene is null) break;
                Win32.GetCursorPos(out var click);
                ShowLayerMenu(Scene.HitTest(click.X, click.Y), click);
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
            // La esquina inferior derecha escala de forma proporcional, sin deformar.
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

    /// <summary>Menu del doble clic: fijar, atravesar clics, tamano, orden y salida.</summary>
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

    /// <summary>Sincroniza los visuales con la escena: altas, bajas, orden Z y transformaciones.</summary>
    public void Sync(IReadOnlyList<LayerRuntime> layers)
    {
        if (_root is null) return;

        var wanted = new Dictionary<string, LayerRuntime>();
        foreach (var layer in layers)
        {
            if (!layer.Visible) continue;
            if (!Contains(layer.CenterX, layer.CenterY)) continue;
            wanted[layer.Id] = layer;
        }

        // Bajas
        bool removedAny = false;
        foreach (var id in _views.Keys.ToList())
        {
            if (wanted.ContainsKey(id)) continue;
            var view = _views[id];
            if (view.Attached) _root.RemoveVisual(view.Visual);
            ReleaseSurface(view.Layer.Playback);
            view.Dispose();
            _views.Remove(id);
            removedAny = true;
        }

        // Altas
        foreach (var (id, layer) in wanted)
        {
            if (_views.ContainsKey(id)) continue;
            var shared = AcquireSurface(layer.Playback);
            _gfx.Composition.CreateVisual(out IDCompositionVisual visual).CheckError();
            _gfx.Composition.CreateEffectGroup(out IDCompositionEffectGroup effect).CheckError();
            visual.SetContent(shared.Surface);
            visual.SetEffect(effect);
            visual.SetBitmapInterpolationMode(Vortice.DirectComposition.BitmapInterpolationMode.Linear);
            _views[id] = new LayerView { Layer = layer, Visual = visual, SharedSurface = shared, Effect = effect };
        }

        // Orden Z: se re-enganchan todos los visuales en orden
        foreach (var view in _views.Values)
        {
            if (view.Attached) { _root.RemoveVisual(view.Visual); view.Attached = false; }
        }
        foreach (var layer in layers)
        {
            if (!layer.Visible || !wanted.ContainsKey(layer.Id)) continue;
            var view = _views[layer.Id];
            _root.AddVisual(view.Visual, true, null);
            view.Attached = true;
        }

        // Transformaciones, opacidad y posicion (sin re-render de la textura)
        foreach (var view in _views.Values)
        {
            if (view.AppliedX != view.Layer.X || view.AppliedY != view.Layer.Y)
            {
                view.Visual.SetOffsetX((float)(view.Layer.X - Bounds.Left));
                view.Visual.SetOffsetY((float)(view.Layer.Y - Bounds.Top));
                view.AppliedX = view.Layer.X;
                view.AppliedY = view.Layer.Y;
            }
            if (!view.AppliedScale.Equals(view.Layer.Scale))
            {
                view.Visual.SetTransform(System.Numerics.Matrix3x2.CreateScale((float)view.Layer.Scale));
                view.AppliedScale = view.Layer.Scale;
            }
            if (!view.AppliedOpacity.Equals(view.Layer.Opacity))
            {
                view.Effect.SetOpacity((float)view.Layer.Opacity);
                view.AppliedOpacity = view.Layer.Opacity;
            }
        }

        if (removedAny) _gfx.Trim();

        // Cambios hechos desde los botones de la interfaz: la zona que acepta raton debe seguirlos.
        if (EditorMode) UpdateInputRegion();
    }

    private SharedSurface AcquireSurface(AssetPlayback playback)
    {
        if (_surfaces.TryGetValue(playback, out var existing))
        {
            existing.Refs++;
            return existing;
        }

        _gfx.Composition.CreateSurface((uint)playback.Asset.Width, (uint)playback.Asset.Height,
            Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied, out IDCompositionSurface surface).CheckError();
        var created = new SharedSurface { Surface = surface, Refs = 1 };
        _surfaces[playback] = created;
        return created;
    }

    private void ReleaseSurface(AssetPlayback playback)
    {
        if (!_surfaces.TryGetValue(playback, out var shared)) return;
        shared.Refs--;
        if (shared.Refs > 0) return;
        _surfaces.Remove(playback);
        shared.Dispose();
    }

    /// <summary>
    /// Sube a la superficie compartida del asset el frame indicado si cambio.
    /// Si varias capas usan el mismo archivo, se sube una sola vez.
    /// </summary>
    public bool UploadPlaybackFrame(AssetPlayback playback, byte[]? pixels, int index)
    {
        if (!_surfaces.TryGetValue(playback, out var shared)) return false;
        if (shared.LastUploadedFrame == index) return false;

        var frame = pixels ?? playback.Player.GetFrame(index);
        int w = playback.Asset.Width, h = playback.Asset.Height;

        using var tex = shared.Surface.BeginDraw<ID3D11Texture2D>(null, out var offset);
        _gfx.Context.UpdateSubresource<byte>(frame, tex, 0, (uint)(w * 4), (uint)(w * 4 * h),
            new Box(offset.X, offset.Y, 0, offset.X + w, offset.Y + h, 1));
        shared.Surface.EndDraw();
        shared.LastUploadedFrame = index;
        return true;
    }

    public bool HasActiveLayers => _views.Count > 0;

    public void Dispose()
    {
        foreach (var view in _views.Values) view.Dispose();
        _views.Clear();
        foreach (var surface in _surfaces.Values) surface.Dispose();
        _surfaces.Clear();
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

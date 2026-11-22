using System.Diagnostics;
using System.Text.Json;
using AnimaCard.Shared;
using Vortice.Direct3D11;

namespace AnimaCard.Engine;

/// <summary>
/// Aplicador: overlay siempre vivo, sin UI. Mantiene las capas, el scheduler y la bandeja.
/// </summary>
internal sealed class EngineApp : IDisposable
{
    private readonly GfxDevice _gfx;
    private readonly List<OverlayWindow> _overlays = new();
    private readonly SceneManager _scene = new();
    private readonly PipeServer _pipe;
    private readonly ManualResetEvent _wake = new(false);
    private readonly CancellationTokenSource _cts = new();

    private IntPtr _trayHwnd;
    private IntPtr _hInstance;
    private Win32.WndProcDelegate? _trayProc;
    private Thread? _tickThread;
    private volatile bool _syncNeeded = true;
    private long _framesUploaded;
    private long _commits;
    private bool _layersVisible = true;
    private volatile bool _editorMode = true; // edicion sobre el escritorio siempre activa
    private bool _overlayAtBottom = true;
    private long _lastSummaryTicks;
    private bool _trayAdded;
    private double _uploadMs;
    private long _workTicks;
    private readonly List<AssetPlayback> _toUpload = new();
    private readonly HashSet<AssetPlayback> _activePlaybacks = new();
    private readonly HashSet<OverlayWindow> _occludedOverlays = new();
    private long _windowStart = Stopwatch.GetTimestamp();
    private long _lastOcclusionCheck;
    private bool _wasPausedAll;

    private const int TargetFrameMs = 33; // ~30 fps max: reduce drasticamente CPU/GPU y commits DWM
    private const int OcclusionCheckMs = 250;

    private const int TrayMessage = Win32.WM_APP + 1;
    private const int CmdOpenStudio = 1001;
    private const int CmdToggleLayers = 1002;
    private const int CmdExit = 1003;
    private const int CmdReload = 1004;
    private const int CmdEditorMode = 1005;

    public EngineApp()
    {
        _gfx = new GfxDevice();
        _pipe = new PipeServer(HandleRequestAsync);
        _scene.Changed += () => { _syncNeeded = true; _wake.Set(); };
    }

    public void Run(bool startHidden)
    {
        Log.Write(AppPaths.LogFile, $"engine arranca (D3D feature level {_gfx.FeatureLevel}) · edicion sobre el escritorio activa");

        _scene.Load();
        CreateOverlays();
        CreateTray(startHidden);

        _pipe.Start();
        _tickThread = new Thread(TickLoop) { IsBackground = true, Name = "animacard-tick" };
        _tickThread.Start();

        Win32.MSG msg;
        while (Win32.GetMessage(out msg, IntPtr.Zero, 0, 0))
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }

        Shutdown();
    }

    private void Shutdown()
    {
        _cts.Cancel();
        _wake.Set();
        _tickThread?.Join(1000);
        _scene.Save();
        _pipe.Dispose();
        foreach (var overlay in _overlays) overlay.Dispose();
        if (_trayHwnd != IntPtr.Zero) RemoveTray();
        _gfx.Dispose();
        Log.Write(AppPaths.LogFile, "engine termina");
    }

    // ---------- Overlay / GPU ----------

    private void CreateOverlays()
    {
        _hInstance = Win32.GetModuleHandle(null);
        var monitors = new List<(Win32.RECT work, Win32.RECT monitor, string device)>();

        Win32.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMonitor, IntPtr hdc, ref Win32.RECT rect, IntPtr data) =>
        {
            var info = new Win32.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.MONITORINFO>() };
            if (Win32.GetMonitorInfo(hMonitor, ref info))
            {
                var work = TrimTaskbarFromWorkArea(info.rcWork, info.rcMonitor);
                monitors.Add((work, info.rcMonitor, info.szDevice ?? ""));
            }
            else
                Log.Write(AppPaths.LogFile, $"GetMonitorInfo fallo: {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
            return true;
        }, IntPtr.Zero);

        Log.Write(AppPaths.LogFile, $"monitores detectados: {monitors.Count}");

        foreach (var (work, monitor, device) in monitors)
        {
            var overlay = new OverlayWindow(_gfx)
            {
                Scene = _scene,
                LayersEdited = () => { _scene.Save(); PushState(); },
                OpenInterface = OpenStudio,
                ExitEditorMode = () => SetEditorMode(false),
            };
            overlay.Create(_hInstance, work, monitor, device);
            _overlays.Add(overlay);
            overlay.SetLevel(_overlayAtBottom);
            overlay.SetEditorMode(_editorMode);
            Log.Write(AppPaths.LogFile,
                $"overlay {device} trabajo={work.Left},{work.Top} {work.Right - work.Left}x{work.Bottom - work.Top} " +
                $"(monitor {monitor.Right - monitor.Left}x{monitor.Bottom - monitor.Top})");
        }

        _syncNeeded = true;
    }

    /// <summary>true = las animaciones van detras de las ventanas (fondo); false = encima de todo.</summary>
    private void SetOverlayLevel(bool bottom)
    {
        _overlayAtBottom = bottom;
        foreach (var overlay in _overlays) overlay.SetLevel(bottom);
        _pipe.Push(IpcContract.EditorModeChanged, new { enabled = _editorMode, bottom });
        Log.Write(AppPaths.LogFile, $"nivel de animaciones: {(bottom ? "fondo (detras de las ventanas)" : "encima de todo")}");
    }

    private void SetEditorMode(bool enabled)
    {
        _editorMode = enabled;
        foreach (var overlay in _overlays) overlay.SetEditorMode(enabled);
        _pipe.Push(IpcContract.EditorModeChanged, new { enabled });
        Log.Write(AppPaths.LogFile, $"modo edicion {(enabled ? "activo" : "inactivo")}");
    }

    private OverlayWindow? OverlayFor(LayerRuntime layer) =>
        _overlays.FirstOrDefault(o => o.Contains(layer.CenterX, layer.CenterY));

    /// <summary>
    /// Asegura que el overlay nunca tape la barra de tareas ni iguale el tamano exacto de rcMonitor
    /// (una ventana WS_POPUP del tamano exacto del monitor hace que Windows baje la barra de tareas).
    /// </summary>
    private static Win32.RECT TrimTaskbarFromWorkArea(Win32.RECT work, Win32.RECT monitor)
    {
        var classBuf = new System.Text.StringBuilder(64);
        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd)) return true;
            classBuf.Clear();
            Win32.GetClassName(hWnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();
            if (cls is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return true;
            if (!Win32.GetWindowRect(hWnd, out var t)) return true;

            // Comprobar si esta barra pertenece a este monitor
            int cx = (t.Left + t.Right) / 2;
            int cy = (t.Top + t.Bottom) / 2;
            if (cx < monitor.Left || cx >= monitor.Right || cy < monitor.Top || cy >= monitor.Bottom)
                return true;

            int tw = t.Right - t.Left;
            int th = t.Bottom - t.Top;
            int mw = monitor.Right - monitor.Left;
            int mh = monitor.Bottom - monitor.Top;

            if (tw >= mw / 2 && th >= 20 && th <= 240)
            {
                if (t.Top >= monitor.Top + mh / 2)
                    work.Bottom = Math.Min(work.Bottom, t.Top); // barra abajo
                else
                    work.Top = Math.Max(work.Top, t.Bottom);    // barra arriba
            }
            else if (th >= mh / 2 && tw >= 20 && tw <= 320)
            {
                if (t.Left >= monitor.Left + mw / 2)
                    work.Right = Math.Min(work.Right, t.Left);  // barra derecha
                else
                    work.Left = Math.Max(work.Left, t.Right);   // barra izquierda
            }

            return true;
        }, IntPtr.Zero);

        // Si la barra esta en ocultacion automatica y rcWork == rcMonitor, reducir 1 px evita que
        // DWM considere la ventana WS_POPUP como pantalla completa y esconda la barra al aparecer.
        if (work.Left == monitor.Left && work.Top == monitor.Top
            && work.Right == monitor.Right && work.Bottom == monitor.Bottom)
        {
            work.Bottom -= 1;
        }

        return work;
    }

    /// <summary>
    /// Comprueba si un monitor esta completamente tapado por una ventana maximizada o en pantalla
    /// completa. Cuando las animaciones estan en el fondo, pausarlas ahorra ~100% de CPU y GPU.
    /// </summary>
    private bool IsMonitorOccluded(Win32.RECT work)
    {
        int workW = work.Right - work.Left;
        int workH = work.Bottom - work.Top;
        if (workW <= 0 || workH <= 0) return false;

        bool occluded = false;
        var classBuf = new System.Text.StringBuilder(64);

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd)) return true;

            // Ignorar nuestros propios overlays
            for (int i = 0; i < _overlays.Count; i++)
                if (_overlays[i].Hwnd == hWnd) return true;

            long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TRANSPARENT)) != 0) return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (!Win32.GetWindowRect(hWnd, out var r)) return true;

            // Comprobar si la ventana cubre practicamente toda el area de trabajo de este monitor
            int ix1 = Math.Max(r.Left, work.Left);
            int iy1 = Math.Max(r.Top, work.Top);
            int ix2 = Math.Min(r.Right, work.Right);
            int iy2 = Math.Min(r.Bottom, work.Bottom);
            if (ix2 - ix1 < workW - 16 || iy2 - iy1 < workH - 16) return true;

            classBuf.Clear();
            Win32.GetClassName(hWnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return true;

            occluded = true;
            return false; // ya sabemos que este monitor esta tapado
        }, IntPtr.Zero);

        return occluded;
    }

    private void TickLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            var layers = _scene.Snapshot();
            var playbacks = _scene.Playbacks();

            if (_syncNeeded)
            {
                foreach (var overlay in _overlays)
                    overlay.Sync(_layersVisible ? layers : Array.Empty<LayerRuntime>());
                _gfx.CommitAndWait();
                _syncNeeded = false;
            }

            long now = Environment.TickCount64;

            if (now - _lastSummaryTicks > 60000)
            {
                double windowSeconds = _workTicks == 0
                    ? 0
                    : Math.Max(0.001, Stopwatch.GetElapsedTime(_windowStart).TotalSeconds);
                _lastSummaryTicks = now;
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                Log.Write(AppPaths.LogFile,
                    $"estado capas={layers.Count} subidas={Interlocked.Read(ref _framesUploaded)} " +
                    $"commits={Interlocked.Read(ref _commits)} visibles={_layersVisible} edicion={_editorMode} " +
                    $"pausado={_wasPausedAll} overlays={_overlays.Count} ram={self.WorkingSet64 / 1024 / 1024}MB " +
                    $"priv={self.PrivateMemorySize64 / 1024 / 1024}MB " +
                    $"heap={GC.GetTotalMemory(false) / 1024 / 1024}MB " +
                    $"commit={GC.GetGCMemoryInfo().TotalCommittedBytes / 1024 / 1024}MB " +
                    $"assets={_scene.AssetBytes / 1024 / 1024}MB " +
                    $"composems={(playbacks.Count == 0 ? 0 : playbacks.Max(p => p.ComposeMs)):0.0} " +
                    $"subidams={(_workTicks == 0 ? 0 : _uploadMs / _workTicks):0.0} " +
                    $"fps={(windowSeconds == 0 ? 0 : _workTicks / windowSeconds):0.0}");
                _uploadMs = 0; _workTicks = 0;
                _windowStart = Stopwatch.GetTimestamp();
            }

            // Detectar si los monitores estan tapados por una ventana maximizada/pantalla completa
            if (_overlayAtBottom && _layersVisible && now - _lastOcclusionCheck >= OcclusionCheckMs)
            {
                _lastOcclusionCheck = now;
                _occludedOverlays.Clear();
                foreach (var overlay in _overlays)
                {
                    if (overlay.HasActiveLayers && IsMonitorOccluded(overlay.Bounds))
                        _occludedOverlays.Add(overlay);
                }
            }
            else if (!_overlayAtBottom)
            {
                _occludedOverlays.Clear();
            }

            // Determinar que playbacks tienen al menos una capa realmente visible en un monitor no tapado
            _activePlaybacks.Clear();
            if (_layersVisible)
            {
                foreach (var layer in layers)
                {
                    if (!layer.Visible || layer.Opacity <= 0.001) continue;
                    var overlay = OverlayFor(layer);
                    if (overlay is null || _occludedOverlays.Contains(overlay)) continue;
                    _activePlaybacks.Add(layer.Playback);
                }
            }

            bool allPaused = _activePlaybacks.Count == 0;
            foreach (var playback in playbacks)
                playback.SetPaused(!_activePlaybacks.Contains(playback));

            if (allPaused)
            {
                if (!_wasPausedAll)
                {
                    _wasPausedAll = true;
                    _gfx.Trim();
                }
                _wake.WaitOne(OcclusionCheckMs);
                _wake.Reset();
                continue;
            }
            _wasPausedAll = false;

            // Coalescencia a ~30 fps max (33 ms): todos los frames vencidos se suben en un unico
            // Commit + WaitForCommitCompletion para que el driver D3D11 no acumule cientos de MB.
            long nextDue = long.MaxValue;
            _toUpload.Clear();

            foreach (var playback in playbacks)
            {
                if (!_activePlaybacks.Contains(playback)) continue;

                if (!playback.Asset.Animated)
                {
                    _toUpload.Add(playback);
                    continue;
                }

                if (now < playback.NextDueTicks)
                {
                    nextDue = Math.Min(nextDue, playback.NextDueTicks);
                    continue;
                }

                if (!playback.HasReadyFrame)
                {
                    playback.NextDueTicks = now + 16;
                    nextDue = Math.Min(nextDue, playback.NextDueTicks);
                    continue;
                }

                _toUpload.Add(playback);
            }

            long uploadStart = Stopwatch.GetTimestamp();
            bool uploaded = false;

            foreach (var playback in _toUpload)
            {
                bool animated = playback.Asset.Animated;
                byte[]? pixels = animated ? playback.ReadyFrame : null;
                int index = animated ? playback.ReadyIndex : 0;

                foreach (var overlay in _overlays)
                {
                    if (_occludedOverlays.Contains(overlay)) continue;
                    if (overlay.UploadPlaybackFrame(playback, pixels, index))
                    {
                        uploaded = true;
                        _framesUploaded++;
                    }
                }

                if (animated)
                {
                    // Avanzar el reloj al menos TargetFrameMs (33 ms): en animaciones de 50 fps
                    // salta 1 frame intermedio manteniendo la velocidad real y ahorrando CPU/GPU.
                    int frameCount = playback.Asset.FrameCount;
                    int nextIdx = index;
                    long stepMs = 0;
                    do
                    {
                        stepMs += playback.DelayMs(nextIdx);
                        nextIdx = (nextIdx + 1) % frameCount;
                    }
                    while (stepMs < TargetFrameMs && frameCount > 1);

                    long due = playback.NextDueTicks + stepMs;
                    playback.NextDueTicks = Math.Max(due, now + TargetFrameMs);
                    playback.ReleaseFrame(nextIdx);
                    nextDue = Math.Min(nextDue, playback.NextDueTicks);
                }
            }

            if (uploaded)
            {
                _gfx.CommitAndWait();
                _commits++;
                _uploadMs += Stopwatch.GetElapsedTime(uploadStart).TotalMilliseconds;
                _workTicks++;
            }

            long wait = nextDue == long.MaxValue
                ? OcclusionCheckMs
                : Math.Clamp(nextDue - Environment.TickCount64, 8, OcclusionCheckMs);
            _wake.WaitOne((int)wait);
            _wake.Reset();
        }
    }

    // ---------- IPC ----------

    private async Task<IpcResponse> HandleRequestAsync(IpcRequest request)
    {
        long started = Environment.TickCount64;
        IpcResponse response;

        try
        {
            response = await HandleCoreAsync(request);
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.LogFile, $"ipc {request.Type}: excepcion no controlada", ex);
            response = new IpcResponse { Ok = false, Error = ex.Message };
        }

        long elapsed = Environment.TickCount64 - started;
        if (response.Ok)
            Log.Write(AppPaths.LogFile, $"ipc {request.Type} correcto ({elapsed} ms)");
        else
            Log.Error(AppPaths.LogFile, $"ipc {request.Type} fallo ({elapsed} ms): {response.Error}");

        return response;
    }

    private Task<IpcResponse> HandleCoreAsync(IpcRequest request)
    {
        switch (request.Type)
        {
            case IpcContract.Ping:
                return Task.FromResult(new IpcResponse
                {
                    Ok = true,
                    Payload = new
                    {
                        version = IpcContract.Version,
                        layers = _scene.Info().Count,
                        monitors = _overlays.Count,
                        framesUploaded = Interlocked.Read(ref _framesUploaded),
                        commits = Interlocked.Read(ref _commits),
                        layersVisible = _layersVisible,
                        editorMode = _editorMode,
                        overlayAtBottom = _overlayAtBottom,
                    },
                });

            case IpcContract.ListLayers:
                return Task.FromResult(new IpcResponse { Ok = true, Payload = _scene.Info() });

            case IpcContract.ApplyAsset:
                // Decodificar un APNG puede tardar segundos: fuera del hilo del pipe.
                return Task.Run(() => ApplyAsset(request));

            case IpcContract.UpdateLayer:
            {
                var payload = request.Payload?.Deserialize<UpdateLayerPayload>(IpcJson.Options);
                if (payload is null) return Task.FromResult(new IpcResponse { Ok = false, Error = "payload requerido" });

                if (payload.FitToMonitor == true)
                {
                    var target = _scene.Find(payload.Id);
                    var monitor = target is null ? null : OverlayFor(target);
                    if (target is null || monitor is null)
                        return Task.FromResult(new IpcResponse { Ok = false, Error = "capa no encontrada" });

                    _scene.FitToScreen(target.Id, monitor.Bounds.Right - monitor.Bounds.Left, monitor.Bounds.Bottom - monitor.Bounds.Top);
                    target.X += monitor.Bounds.Left;
                    target.Y += monitor.Bounds.Top;
                }

                if (!_scene.Update(payload)) return Task.FromResult(new IpcResponse { Ok = false, Error = "capa no encontrada" });
                _scene.Save();
                _syncNeeded = true; _wake.Set();
                PushState();
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            case IpcContract.RemoveLayer:
            {
                var payload = request.Payload?.Deserialize<UpdateLayerPayload>(IpcJson.Options);
                if (payload is null || !_scene.Remove(payload.Id))
                    return Task.FromResult(new IpcResponse { Ok = false, Error = "capa no encontrada" });
                _scene.Save();
                _syncNeeded = true; _wake.Set();
                PushState();
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            case IpcContract.SetEngineVisible:
            {
                bool visible = true;
                try { visible = request.Payload?.GetProperty("visible").GetBoolean() ?? true; } catch { }
                _layersVisible = visible;
                _syncNeeded = true; _wake.Set();
                Log.Write(AppPaths.LogFile, $"animaciones {(_layersVisible ? "visibles" : "ocultas")}");
                PushState();
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            case IpcContract.SetEditorMode:
            {
                bool enabled = false;
                try { enabled = request.Payload?.GetProperty("enabled").GetBoolean() ?? false; } catch { }
                SetEditorMode(enabled);
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            case IpcContract.SetOverlayLevel:
            {
                bool bottom = true;
                try { bottom = request.Payload?.GetProperty("bottom").GetBoolean() ?? true; } catch { }
                SetOverlayLevel(bottom);
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            default:
                return Task.FromResult(new IpcResponse { Ok = false, Error = $"comando desconocido: {request.Type}" });
        }
    }

    private IpcResponse ApplyAsset(IpcRequest request)
    {
        var payload = request.Payload?.Deserialize<ApplyAssetPayload>(IpcJson.Options);
        if (payload is null || string.IsNullOrWhiteSpace(payload.Path))
            return new IpcResponse { Ok = false, Error = "path requerido" };

        var path = System.IO.Path.GetFullPath(payload.Path);
        if (!AssetLoader.IsSupported(path))
            return new IpcResponse { Ok = false, Error = $"formato no soportado: {System.IO.Path.GetExtension(path)}" };

        try
        {
            // Aplicar es querer verla: si las animaciones estaban ocultas, se muestran otra vez
            // (antes se aplicaba sin efecto visible y parecia que no cargaba nada).
            if (!_layersVisible)
            {
                _layersVisible = true;
                Log.Write(AppPaths.LogFile, "applyAsset: las animaciones estaban ocultas, se vuelven a mostrar");
            }

            var layer = _scene.Add(path);

            // Colocacion automatica: primer hueco libre del monitor principal.
            var monitor = _overlays.FirstOrDefault();
            if (monitor is not null)
            {
                var spot = _scene.FindFreeSpot(layer.Id, layer.Asset.Width, layer.Asset.Height,
                    monitor.Bounds.Left, monitor.Bounds.Top, monitor.Bounds.Right, monitor.Bounds.Bottom);
                layer.X = spot.X;
                layer.Y = spot.Y;
                Log.Write(AppPaths.LogFile, $"capa nueva en {spot.X:0}x{spot.Y:0} (hueco libre)");
            }

            _scene.Save();
            _syncNeeded = true; _wake.Set();
            PushState();
            return new IpcResponse { Ok = true, Payload = layer.ToInfo() };
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.LogFile, $"applyAsset fallo para {path}", ex);
            return new IpcResponse { Ok = false, Error = ex.Message };
        }
    }

    private void PushState() => _pipe.Push(IpcContract.StateChanged, _scene.Info());

    // ---------- Bandeja ----------

    private void CreateTray(bool startHidden)
    {
        _trayProc = TrayWndProc;
        var wc = new Win32.WNDCLASSEX
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.WNDCLASSEX>(),
            lpfnWndProc = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_trayProc),
            hInstance = _hInstance,
            lpszClassName = "AnimaCardTray",
        };
        Win32.RegisterClassEx(ref wc);

        _trayHwnd = Win32.CreateWindowEx(0, "AnimaCardTray", "AnimaCard", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);

        var data = new Win32.NOTIFYICONDATA
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
            hWnd = _trayHwnd,
            uID = 1,
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
            uCallbackMessage = TrayMessage,
            hIcon = Win32.LoadIcon(IntPtr.Zero, Win32.IDI_APPLICATION),
            szTip = "AnimaCard - animaciones sobre el escritorio",
            szInfo = "",
            szInfoTitle = "",
        };
        _trayAdded = Win32.Shell_NotifyIcon(Win32.NIM_ADD, ref data);
        Log.Write(AppPaths.LogFile, $"bandeja {( _trayAdded ? "ok" : "fallo")}");

        if (!startHidden) OpenStudio();
    }

    private void RemoveTray()
    {
        if (!_trayAdded) return;
        var data = new Win32.NOTIFYICONDATA
        {
            cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
            hWnd = _trayHwnd, uID = 1, szTip = "", szInfo = "", szInfoTitle = "",
        };
        Win32.Shell_NotifyIcon(Win32.NIM_DELETE, ref data);
        _trayAdded = false;
    }

    private IntPtr TrayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == TrayMessage)
        {
            int evt = (int)lParam & 0xFFFF;
            if (evt is Win32.WM_RBUTTONUP or Win32.WM_LBUTTONUP) ShowTrayMenu();
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_COMMAND)
        {
            switch ((int)wParam & 0xFFFF)
            {
                case CmdOpenStudio: OpenStudio(); break;
                case CmdToggleLayers:
                    _layersVisible = !_layersVisible;
                    _syncNeeded = true; _wake.Set();
                    Log.Write(AppPaths.LogFile, $"animaciones {(_layersVisible ? "visibles" : "ocultas")}");
                    break;
                case CmdEditorMode: SetEditorMode(!_editorMode); break;
                case CmdReload:
                    Log.Write(AppPaths.LogFile, "reajustando overlays a los monitores actuales");
                    foreach (var overlay in _overlays) overlay.Dispose();
                    _overlays.Clear();
                    CreateOverlays();
                    break;
                case CmdExit: Win32.PostQuitMessage(0); break;
            }
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_DISPLAYCHANGE || (msg == Win32.WM_SETTINGCHANGE && (int)wParam == Win32.SPI_SETWORKAREA))
        {
            foreach (var overlay in _overlays) overlay.Dispose();
            _overlays.Clear();
            CreateOverlays();
            return IntPtr.Zero;
        }
        if (msg == Win32.WM_DESTROY) return IntPtr.Zero;
        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void ShowTrayMenu()
    {
        IntPtr menu = Win32.CreatePopupMenu();
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdOpenStudio, "Abrir AnimaCard");
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdEditorMode,
            _editorMode ? "Terminar edición en el escritorio" : "Editar capas en el escritorio");
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdToggleLayers, _layersVisible ? "Ocultar animaciones" : "Mostrar animaciones");
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdReload, "Reajustar a monitores");
        Win32.AppendMenu(menu, Win32.MF_SEPARATOR, IntPtr.Zero, "");
        Win32.AppendMenu(menu, Win32.MF_STRING, (IntPtr)CmdExit, "Salir");

        Win32.GetCursorPos(out var pt);
        Win32.SetForegroundWindow(_trayHwnd);
        int cmd = Win32.TrackPopupMenu(menu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, pt.X, pt.Y, 0, _trayHwnd, IntPtr.Zero);
        Win32.DestroyMenu(menu);
        if (cmd > 0) TrayWndProc(_trayHwnd, Win32.WM_COMMAND, (IntPtr)cmd, IntPtr.Zero);
    }

    private void OpenStudio()
    {
        try
        {
            var exe = System.IO.Path.Combine(AppContext.BaseDirectory, AppPaths.StudioExe);
            if (File.Exists(exe))
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            else
                Log.Write(AppPaths.LogFile, $"interfaz no encontrada en {exe}");
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"no se pudo abrir la interfaz: {ex.Message}");
        }
    }

    public void Dispose()
    {
        _wake.Dispose();
        _cts.Dispose();
        _scene.Dispose();
    }
}

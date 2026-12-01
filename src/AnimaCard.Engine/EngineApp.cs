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
    private IntPtr _mouseHook;
    private Win32.LowLevelMouseProc? _mouseHookProc;
    private long _lastRightDownTicks;
    private Win32.POINT _lastRightDownPt;
    private volatile bool _fullscreenGameActive;
    private Thread? _tickThread;
    private volatile bool _syncNeeded = true;
    // C3: guardado de layers.json coalescado: los sliders mandan muchos
    // UpdateLayer por segundo; guardar como mucho cada 500 ms, y siempre el
    // último estado pendiente (TickLoop lo vacía, y salir/quitar lo fuerza).
    private volatile bool _savePending;
    private long _lastSaveTicks;
    private long _framesUploaded;
    private long _commits;
    private bool _layersVisible = true;
    private volatile bool _editorMode = true; // edicion sobre el escritorio siempre activa
    private bool _overlayAtBottom = false;    // por enfrente por defecto; se persiste en settings.json
    private long _lastSummaryTicks;
    private bool _trayAdded;
    private double _uploadMs;
    private long _workTicks;
    private readonly List<AssetPlayback> _toUpload = new();
    private readonly HashSet<AssetPlayback> _uploadedThisTick = new();
    private readonly HashSet<AssetPlayback> _activePlaybacks = new();
    private readonly HashSet<OverlayWindow> _occludedOverlays = new();
    // C2: rectángulos de ventanas que tapan capas, cacheados: solo se
    // recalculan cada 250 ms (gate de oclusión) y se reutilizan entre ticks.
    private List<Win32.RECT>? _coveringWindowsCache;
    private long _windowStart = Stopwatch.GetTimestamp();
    private long _lastOcclusionCheck;
    private bool _wasPausedAll;
    private volatile int _targetFps = 30; // 24 / 30 / 60 fps configurable y persistido

    private int TargetFrameMs => _targetFps switch { <= 24 => 41, >= 60 => 16, _ => 33 };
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

        LoadSettings();
        _scene.Load();
        CreateOverlays();
        CreateTray(startHidden);
        InstallMouseHook();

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
        UninstallMouseHook();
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
        SaveSettings();
        foreach (var overlay in _overlays) overlay.SetLevel(bottom);
        _pipe.Push(IpcContract.EditorModeChanged, new { enabled = _editorMode, bottom });
        Log.Write(AppPaths.LogFile, $"nivel de animaciones: {(bottom ? "fondo (detras de las ventanas)" : "encima de todo")}");
    }

    private void SetTargetFps(int fps)
    {
        _targetFps = fps <= 24 ? 24 : fps >= 60 ? 60 : 30;
        SaveSettings();
        _wake.Set();
        Log.Write(AppPaths.LogFile, $"fps objetivo: {_targetFps} fps (cadencia {TargetFrameMs} ms)");
    }

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(AppPaths.SettingsFile));
            if (doc.RootElement.TryGetProperty("overlayAtBottom", out var val))
                _overlayAtBottom = val.GetBoolean();
            if (doc.RootElement.TryGetProperty("targetFps", out var fpsVal))
            {
                int fps = fpsVal.GetInt32();
                _targetFps = fps <= 24 ? 24 : fps >= 60 ? 60 : 30;
            }
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"no se pudo leer settings.json: {ex.Message}");
        }
    }

    private void SaveSettings()
    {
        try
        {
            File.WriteAllText(AppPaths.SettingsFile,
                JsonSerializer.Serialize(new { overlayAtBottom = _overlayAtBottom, targetFps = _targetFps }, IpcJson.Options));
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"no se pudo guardar settings.json: {ex.Message}");
        }
    }

    private void SetEditorMode(bool enabled)
    {
        _editorMode = enabled;
        foreach (var overlay in _overlays) overlay.SetEditorMode(enabled);
        _pipe.Push(IpcContract.EditorModeChanged, new { enabled });
        Log.Write(AppPaths.LogFile, $"modo edicion {(enabled ? "activo" : "inactivo")}");
    }

    /// <summary>
    /// Adapta la resolucion del cache en disco de cada animacion grande al tamano maximo con el que se muestra
    /// en pantalla. Si se agranda despues, sube de bucket o vuelve al nativo automaticamente.
    /// </summary>
    private void UpdateAdaptiveCaches(IReadOnlyList<LayerRuntime> layers)
    {
        var maxDisplay = new Dictionary<AssetPlayback, double>();
        foreach (var layer in layers)
        {
            if (!layer.Visible || !layer.Asset.Animated) continue;
            double dim = Math.Max(layer.WidthOnScreen, layer.HeightOnScreen);
            if (!maxDisplay.TryGetValue(layer.Playback, out var cur) || dim > cur)
                maxDisplay[layer.Playback] = dim;
        }

        foreach (var (playback, displayPx) in maxDisplay)
        {
            int bucket = FrameCacheManager.SelectBucket(playback.Asset.Width, playback.Asset.Height, displayPx);
            if (bucket == playback.ActiveCacheBucket) continue;

            if (bucket == 0)
            {
                playback.RestoreNative();
            }
            else
            {
                var existing = FrameCacheManager.TryOpen(playback.Asset.Path, bucket);
                if (existing is not null)
                {
                    playback.SwapToCache(existing, bucket);
                    Log.Write(AppPaths.LogFile,
                        $"cache cargado al instante: {Path.GetFileName(playback.Asset.Path)} ({existing.Width}x{existing.Height})");
                }
                else
                {
                    var pb = playback;
                    int b = bucket;
                    FrameCacheManager.RequestBuild(pb.Asset, b, cached =>
                    {
                        pb.SwapToCache(cached, b);
                        _wake.Set();
                    }, _cts.Token);
                }
            }
        }
    }

    private OverlayWindow? OverlayFor(LayerRuntime layer) =>
        _overlays.FirstOrDefault(o => o.Contains(layer.CenterX, layer.CenterY));

    /// <summary>
    /// Asegura que el overlay nunca tape una barra de tareas fija ni iguale el tamano exacto de rcMonitor
    /// (una ventana WS_POPUP del tamano exacto del monitor hace que Windows bloquee la barra auto-ocultable).
    /// </summary>
    private static Win32.RECT TrimTaskbarFromWorkArea(Win32.RECT work, Win32.RECT monitor)
    {
        // Si rcWork == rcMonitor, la barra de tareas esta en modo auto-ocultar:
        // NO recortar 48 px (cortaria las animaciones abajo); solo reducir 1 px para que la barra
        // pueda desplegarse al acercar el raton al borde inferior.
        if (work.Left == monitor.Left && work.Top == monitor.Top
            && work.Right == monitor.Right && work.Bottom == monitor.Bottom)
        {
            work.Bottom -= 1;
            return work;
        }

        // Barra fija: respetar info.rcWork y verificar Shell_TrayWnd por si Windows reporto un rcWork desactualizado.
        var classBuf = new System.Text.StringBuilder(64);
        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd)) return true;
            classBuf.Clear();
            Win32.GetClassName(hWnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();
            if (cls is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return true;
            if (!Win32.GetWindowRect(hWnd, out var t)) return true;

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
                    work.Bottom = Math.Min(work.Bottom, t.Top);
                else
                    work.Top = Math.Max(work.Top, t.Bottom);
            }
            else if (th >= mh / 2 && tw >= 20 && tw <= 320)
            {
                if (t.Left >= monitor.Left + mw / 2)
                    work.Right = Math.Min(work.Right, t.Left);
                else
                    work.Left = Math.Max(work.Left, t.Right);
            }

            return true;
        }, IntPtr.Zero);

        return work;
    }

    /// <summary>
    /// Hook de raton de bajo nivel (no bloqueante): detecta doble clic derecho sobre cualquier capa
    /// visible (incluso con "Atravesar clics" o "Fijar") para abrir el menu contextual.
    /// Se ignora automaticamente si hay un juego a pantalla completa activo.
    /// </summary>
    private void InstallMouseHook()
    {
        _mouseHookProc = MouseHookCallback;
        _mouseHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _mouseHookProc, _hInstance, 0);
    }

    private void UninstallMouseHook()
    {
        if (_mouseHook != IntPtr.Zero)
        {
            Win32.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = IntPtr.Zero;
        }
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (int)wParam == Win32.WM_RBUTTONDOWN && _layersVisible && !_fullscreenGameActive)
        {
            var info = System.Runtime.InteropServices.Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
            long now = Environment.TickCount64;
            uint dblMs = Win32.GetDoubleClickTime();
            if (now - _lastRightDownTicks <= dblMs
                && Math.Abs(info.pt.X - _lastRightDownPt.X) <= 10
                && Math.Abs(info.pt.Y - _lastRightDownPt.Y) <= 10)
            {
                _lastRightDownTicks = 0;
                var hit = _scene.HitTestAny(info.pt.X, info.pt.Y);
                if (hit is not null)
                {
                    var overlay = OverlayFor(hit);
                    if (overlay is not null && overlay.Hwnd != IntPtr.Zero)
                        Win32.PostMessage(overlay.Hwnd, OverlayWindow.WM_APP_SHOW_MENU, (IntPtr)info.pt.X, (IntPtr)info.pt.Y);
                }
            }
            else
            {
                _lastRightDownTicks = now;
                _lastRightDownPt = info.pt;
            }
        }
        return Win32.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    /// <summary>
    /// Detecta juegos en pantalla completa exclusiva o sin bordes (Valorant, CS:GO, etc.)
    /// diferenciandolos de ventanas maximizadas normales (navegador, VS Code, etc.).
    /// </summary>
    private bool IsFullscreenGameOnMonitor(Win32.RECT monitor)
    {
        // 1) Windows reporta directamente D3D fullscreen exclusivo (Valorant, CS2, etc.)
        if (Win32.SHQueryUserNotificationState(out int state) == 0 && state == Win32.QUNS_RUNNING_D3D_FULL_SCREEN)
            return true;

        IntPtr fg = Win32.GetForegroundWindow();
        if (fg == IntPtr.Zero || !Win32.IsWindowVisible(fg) || Win32.IsIconic(fg)) return false;

        for (int i = 0; i < _overlays.Count; i++)
            if (_overlays[i].Hwnd == fg) return false;

        if (!Win32.GetWindowRect(fg, out var r)) return false;

        int mw = monitor.Right - monitor.Left;
        int mh = monitor.Bottom - monitor.Top;
        bool coversFullMonitor = r.Left <= monitor.Left + 2 && r.Top <= monitor.Top + 2
                              && r.Right >= monitor.Right - 2 && r.Bottom >= monitor.Bottom - 2;

        if (!coversFullMonitor) return false;

        // Ignorar escritorio/barra de tareas
        var classBuf = new System.Text.StringBuilder(64);
        Win32.GetClassName(fg, classBuf, classBuf.Capacity);
        var cls = classBuf.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;

        // 2) Ventana sin barra de titulo ni borde redimensionable cubriendo TODO el monitor (borderless fullscreen game)
        long style = Win32.GetWindowLongPtr(fg, Win32.GWL_STYLE).ToInt64();
        bool hasCaption = (style & Win32.WS_CAPTION) == Win32.WS_CAPTION;
        bool hasFrame = (style & Win32.WS_THICKFRAME) != 0;
        if (!hasCaption && !hasFrame) return true;

        // 3) Cursor confinado dentro del monitor/ventana (tipico de shooters FPS como Valorant / CS:GO)
        if (Win32.GetClipCursor(out var clip))
        {
            int cw = clip.Right - clip.Left;
            int ch = clip.Bottom - clip.Top;
            if (cw > 0 && ch > 0 && (cw < mw || ch < mh)) return true;
        }

        return false;
    }

    /// <summary>
    /// Recolecta rectangulos de ventanas visibles sobre el escritorio para detectar si el monitor o
    /// capas individuales estan cubiertas cuando las animaciones estan en el fondo.
    /// </summary>
    private List<Win32.RECT> CollectCoveringWindows(Win32.RECT work)
    {
        var rects = new List<Win32.RECT>();
        var classBuf = new System.Text.StringBuilder(64);

        Win32.EnumWindows((hWnd, _) =>
        {
            if (!Win32.IsWindowVisible(hWnd) || Win32.IsIconic(hWnd)) return true;
            for (int i = 0; i < _overlays.Count; i++)
                if (_overlays[i].Hwnd == hWnd) return true;

            long ex = Win32.GetWindowLongPtr(hWnd, Win32.GWL_EXSTYLE).ToInt64();
            if ((ex & (Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_TRANSPARENT)) != 0) return true;

            if (Win32.DwmGetWindowAttribute(hWnd, Win32.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            if (!Win32.GetWindowRect(hWnd, out var r)) return true;
            if (r.Right <= work.Left || r.Left >= work.Right || r.Bottom <= work.Top || r.Top >= work.Bottom)
                return true;

            classBuf.Clear();
            Win32.GetClassName(hWnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
                return true;

            rects.Add(r);
            return true;
        }, IntPtr.Zero);

        return rects;
    }

    private static bool IsRectCovered(double left, double top, double right, double bottom, List<Win32.RECT> windows)
    {
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (w.Left <= left + 4 && w.Top <= top + 4 && w.Right >= right - 4 && w.Bottom >= bottom - 4)
                return true;
        }
        return false;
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

            bool needsRender = false;
            if (_syncNeeded)
            {
                UpdateAdaptiveCaches(layers);
                foreach (var overlay in _overlays)
                    overlay.Sync(_layersVisible ? layers : Array.Empty<LayerRuntime>());
                needsRender = true;
                _syncNeeded = false;
            }

            long now = Environment.TickCount64;

            // C3: guardar el estado pendiente de los sliders (como mucho cada 500 ms).
            if (_savePending && now - _lastSaveTicks >= 500)
                FlushSave();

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

            // Comprobacion periodica (cada 250 ms):
            // 1) Juegos en pantalla completa -> activa passthrough total de raton (Valorant/CS:GO nunca ven el overlay).
            // 2) En modo fondo -> detecta ventanas que tapan el monitor o capas individuales para pausarlas (0% CPU).
            // C2: la lista de ventanas que tapan capas se recalcula solo cada
            // 250 ms (dentro del gate de oclusión) y se reutiliza entre ticks.
            // Antes CollectCoveringWindows() corría en CADA tick (~30/s) en modo fondo.
            List<Win32.RECT>? coveringWindows = _coveringWindowsCache;
            if (_layersVisible && now - _lastOcclusionCheck >= OcclusionCheckMs)
            {
                _lastOcclusionCheck = now;
                _occludedOverlays.Clear();
                bool anyGame = false;

                foreach (var overlay in _overlays)
                {
                    bool gameFs = IsFullscreenGameOnMonitor(overlay.MonitorBounds);
                    if (gameFs) anyGame = true;
                    overlay.SetGamePassthrough(!_overlayAtBottom && gameFs);

                    if (_overlayAtBottom && overlay.HasActiveLayers && (gameFs || IsMonitorOccluded(overlay.Bounds)))
                        _occludedOverlays.Add(overlay);
                }
                _fullscreenGameActive = anyGame;

                if (_overlayAtBottom && _layersVisible && _overlays.Count > 0 && _occludedOverlays.Count < _overlays.Count)
                    _coveringWindowsCache = CollectCoveringWindows(_overlays[0].Bounds);
                else
                    _coveringWindowsCache = null;
                coveringWindows = _coveringWindowsCache;
            }
            else if (!_overlayAtBottom)
            {
                _occludedOverlays.Clear();
                _coveringWindowsCache = null;
                coveringWindows = null;
            }

            // Determinar que playbacks tienen al menos una capa realmente visible y no tapada por otra ventana
            _activePlaybacks.Clear();
            if (_layersVisible)
            {
                foreach (var layer in layers)
                {
                    if (!layer.Visible || layer.Opacity <= 0.001) continue;
                    var overlay = OverlayFor(layer);
                    if (overlay is null || _occludedOverlays.Contains(overlay)) continue;
                    if (coveringWindows is not null)
                    {
                        var (l, t, r, b) = layer.RectOnScreen;
                        if (IsRectCovered(l, t, r, b, coveringWindows)) continue;
                    }
                    _activePlaybacks.Add(layer.Playback);
                }
            }

            bool allPaused = _activePlaybacks.Count == 0;
            foreach (var playback in playbacks)
                playback.SetPaused(!_activePlaybacks.Contains(playback));

            if (allPaused)
            {
                if (needsRender)
                {
                    foreach (var overlay in _overlays)
                        overlay.Render(_layersVisible ? layers : Array.Empty<LayerRuntime>());
                }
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
            _uploadedThisTick.Clear();

            int frameMs = TargetFrameMs;
            foreach (var playback in _toUpload)
            {
                bool animated = playback.Asset.Animated;
                byte[]? pixels;
                int index, fw, fh;
                if (animated)
                {
                    (pixels, index, fw, fh) = playback.GetReadySnapshot();
                    if (pixels is null || fw <= 0 || fh <= 0) continue;
                }
                else
                {
                    pixels = null;
                    index = 0;
                    fw = playback.FrameWidth;
                    fh = playback.FrameHeight;
                }

                foreach (var overlay in _overlays)
                {
                    if (_occludedOverlays.Contains(overlay)) continue;
                    if (overlay.UploadPlaybackFrame(playback, pixels, index, fw, fh))
                    {
                        uploaded = true;
                        _uploadedThisTick.Add(playback);
                        _framesUploaded++;
                    }
                }

                if (animated)
                {
                    int frameCount = playback.Asset.FrameCount;
                    int nextIdx = index;
                    long stepMs = 0;
                    int steps = 0;
                    // Nunca saltar >= la mitad del ciclo (evita congelar animaciones cortas de 2-4 frames
                    // cuando stepMs cae en un multiplo de frameCount, o invertir su sentido).
                    int maxSteps = Math.Max(1, (frameCount - 1) / 2);
                    do
                    {
                        stepMs += playback.DelayMs(nextIdx);
                        nextIdx = (nextIdx + 1) % frameCount;
                        steps++;
                    }
                    while (stepMs < frameMs && steps < maxSteps);

                    long due = playback.NextDueTicks + stepMs;
                    playback.NextDueTicks = Math.Max(due, now + frameMs);
                    playback.ReleaseFrame(nextIdx);
                    nextDue = Math.Min(nextDue, playback.NextDueTicks);
                }
            }

            if (uploaded || needsRender)
            {
                var drawLayers = _layersVisible ? layers : Array.Empty<LayerRuntime>();
                var changed = needsRender ? null : _uploadedThisTick;
                foreach (var overlay in _overlays)
                {
                    if (_occludedOverlays.Contains(overlay)) continue;
                    overlay.Render(drawLayers, changed);
                }
                _commits++;
                _uploadMs += Stopwatch.GetElapsedTime(uploadStart).TotalMilliseconds;
                _workTicks++;
            }

            // Respetar la cadencia exacta de targetFps (24/30/60) para no despertar a dwm.exe el doble de veces.
            long minWait = Math.Max(8, frameMs);
            long wait = nextDue == long.MaxValue
                ? OcclusionCheckMs
                : Math.Clamp(nextDue - Environment.TickCount64, minWait, OcclusionCheckMs);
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
                        targetFps = _targetFps,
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
                RequestSave();
                _syncNeeded = true; _wake.Set();
                PushState();
                return Task.FromResult(new IpcResponse { Ok = true });
            }

            case IpcContract.RemoveLayer:
            {
                var payload = request.Payload?.Deserialize<UpdateLayerPayload>(IpcJson.Options);
                if (payload is null || !_scene.Remove(payload.Id))
                    return Task.FromResult(new IpcResponse { Ok = false, Error = "capa no encontrada" });
                FlushSave();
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

            case IpcContract.SetTargetFps:
            {
                int fps = 30;
                try { fps = request.Payload?.GetProperty("fps").GetInt32() ?? 30; } catch { }
                SetTargetFps(fps);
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

            // Auto-escala inicial: las animaciones grandes (p. ej. 1500x1500 o 800x1422) se
            // ajustan a un tamaño comodo de escritorio (~320 px en su lado mayor) en vez de tapar todo.
            int maxDim = Math.Max(layer.Asset.Width, layer.Asset.Height);
            if (maxDim > 320)
                layer.Scale = Math.Clamp(320.0 / maxDim, 0.05, 1.0);

            // Colocacion automatica: primer hueco libre del monitor principal usando el tamaño escalado.
            var monitor = _overlays.FirstOrDefault();
            if (monitor is not null)
            {
                int w = Math.Max(1, (int)Math.Round(layer.WidthOnScreen));
                int h = Math.Max(1, (int)Math.Round(layer.HeightOnScreen));
                var spot = _scene.FindFreeSpot(layer.Id, w, h,
                    monitor.Bounds.Left, monitor.Bounds.Top, monitor.Bounds.Right, monitor.Bounds.Bottom);
                layer.X = spot.X;
                layer.Y = spot.Y;
                Log.Write(AppPaths.LogFile, $"capa nueva en {spot.X:0}x{spot.Y:0} escala={layer.Scale * 100:0}% ({w}x{h}px)");
            }

            // Despertar inmediatamente el decodificador para que el frame 0 aparezca al instante.
            layer.Playback.NextDueTicks = Environment.TickCount64;
            layer.Playback.SetPaused(false);

            FlushSave();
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

    /// <summary>C3: pide guardar layers.json, coalescando: guarda ya si pasaron
    /// 500 ms desde el último guardado; si no, deja el guardado pendiente para
    /// el TickLoop, que lo vacía en cuanto pasen 500 ms.</summary>
    private void RequestSave()
    {
        _savePending = true;
        long now = Environment.TickCount64;
        if (now - _lastSaveTicks >= 500)
        {
            _scene.Save();
            _lastSaveTicks = now;
            _savePending = false;
        }
    }

    /// <summary>C3: guarda layers.json ya mismo (quitar capa, aplicar asset, salir).</summary>
    private void FlushSave()
    {
        _scene.Save();
        _lastSaveTicks = Environment.TickCount64;
        _savePending = false;
    }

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

        _trayHwnd = Win32.CreateWindowEx(0, "AnimaCardTray", "AnimaCardTrayWindow", 0, 0, 0, 0, 0,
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

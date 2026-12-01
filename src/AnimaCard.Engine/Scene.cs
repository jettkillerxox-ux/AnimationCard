using System.Diagnostics;
using System.Text.Json;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>Capa en ejecucion: asset, transformaciones y reloj propio.</summary>
internal sealed class LayerRuntime : IDisposable
{
    public required string Id { get; init; }
    public required AssetPlayback Playback { get; init; }
    public DecodedAsset Asset => Playback.Asset;
    public double X { get; set; }
    public double Y { get; set; }
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }

    /// <summary>Velocidad de reproduccion (1 = la del archivo).</summary>
    public double Speed { get; set; } = 1.0;
    public int Z { get; set; }

    /// <summary>Reloj y decodificador compartidos con las demas capas del mismo archivo.</summary>
    public int FrameIndex => Playback.FrameIndex;

    public string Name => System.IO.Path.GetFileNameWithoutExtension(Asset.Path);
    public double WidthOnScreen => Asset.Width * Scale;
    public double HeightOnScreen => Asset.Height * Scale;
    public double CenterX => X + WidthOnScreen / 2.0;
    public double CenterY => Y + HeightOnScreen / 2.0;

    /// <summary>Rectangulo de la capa en pixeles de pantalla.</summary>
    public (double Left, double Top, double Right, double Bottom) RectOnScreen =>
        (X, Y, X + WidthOnScreen, Y + HeightOnScreen);

    public bool HitTest(double screenX, double screenY)
    {
        var (left, top, right, bottom) = RectOnScreen;
        return screenX >= left && screenX < right && screenY >= top && screenY < bottom;
    }

    /// <summary>Punto dentro de la esquina inferior derecha (para redimensionar).</summary>
    public bool HitCorner(double screenX, double screenY, double tolerance = 18)
    {
        var (_, _, right, bottom) = RectOnScreen;
        return screenX >= right - tolerance && screenX <= right + 4
            && screenY >= bottom - tolerance && screenY <= bottom + 4;
    }

    // Los frames los libera SceneManager (cache compartida por ruta), no la capa.
    public void Dispose() { }

    public LayerInfo ToInfo() => new()
    {
        Id = Id,
        Name = Name,
        Path = Asset.Path,
        X = X,
        Y = Y,
        Width = Asset.Width,
        Height = Asset.Height,
        Scale = Scale,
        Opacity = Opacity,
        Speed = Math.Round(Speed, 2),
        FrameCount = Asset.FrameCount,
        Fps = Math.Round(Asset.Fps, 1),
        Visible = Visible,
        Locked = Locked,
        ClickThrough = ClickThrough,
        Z = Z,
        Format = Asset.Format,
    };
}

/// <summary>
/// Un archivo en reproduccion: un solo decodificador y un solo reloj para todas las capas que lo
/// usan. Antes cada capa pedia frames a un cursor compartido y, si iban desfasadas, el decodificador
/// rebobinaba al frame 0 y volvia a componer toda la animacion en cada frame (de ahi la lentitud).
/// </summary>
internal sealed class AssetPlayback : IDisposable
{
    public required string Key { get; init; }
    public required DecodedAsset Asset { get; init; }
    public IFrameSource Player { get; private set; }
    public long NextDueTicks { get; set; }
    public int Refs { get; set; }

    /// <summary>Dimensiones actuales de los frames entregados (pueden ser de cache escalado o nativo).</summary>
    public int FrameWidth { get; private set; }
    public int FrameHeight { get; private set; }
    public int ActiveCacheBucket { get; private set; }

    private readonly object _playerGate = new();
    private IFrameSource? _nativePlayer;

    public AssetPlayback(IFrameSource initialPlayer, int width, int height)
    {
        Player = initialPlayer;
        _nativePlayer = initialPlayer;
        FrameWidth = width;
        FrameHeight = height;
    }

    /// <summary>Cambia en caliente al cache escalado (mucho menor CPU/RAM/GPU sin perdida visual).</summary>
    public void SwapToCache(CachedFrameSource cached, int bucket)
    {
        lock (_playerGate)
        {
            if (_stop.IsCancellationRequested) { cached.Dispose(); return; }
            if (ActiveCacheBucket == bucket) { cached.Dispose(); return; }

            var old = Player;
            Player = cached;
            FrameWidth = cached.Width;
            FrameHeight = cached.Height;
            ActiveCacheBucket = bucket;
            _published = null;
            ResetRamCache(cached.Width, cached.Height);

            if (!ReferenceEquals(old, _nativePlayer)) old.Dispose();
            // Liberar tambien el player nativo para recuperar su _canvas de varios MB inmediatamente
            if (_nativePlayer is not null && !ReferenceEquals(_nativePlayer, cached))
            {
                _nativePlayer.Dispose();
                _nativePlayer = null;
            }
        }
        _ready.Reset();
        if (_running) _bufferFree.Set();
    }

    /// <summary>Vuelve a la resolucion nativa si el usuario agrando mucho la animacion.</summary>
    public void RestoreNative()
    {
        lock (_playerGate)
        {
            if (ActiveCacheBucket == 0 || _stop.IsCancellationRequested) return;
            var old = Player;
            _nativePlayer ??= Asset.CreatePlayer();
            Player = _nativePlayer;
            FrameWidth = Asset.Width;
            FrameHeight = Asset.Height;
            ActiveCacheBucket = 0;
            _published = null;
            ResetRamCache(Asset.Width, Asset.Height);
            if (!ReferenceEquals(old, _nativePlayer)) old.Dispose();
        }
        _ready.Reset();
        if (_running) _bufferFree.Set();
    }

    private void ResetRamCache(int w, int h)
    {
        long totalBytes = (long)w * h * 4 * Asset.FrameCount;
        _fullyCached = false;
        _cachedCount = 0;
        _frameCache = totalBytes > 0 && totalBytes <= MaxCacheBytes ? new byte[Asset.FrameCount][] : null;
    }

    /// <summary>
    /// Velocidad del archivo. El reloj es uno por archivo, asi que la velocidad va con el: cambiar
    /// la velocidad de una capa la cambia en todas las que usan el mismo archivo.
    /// </summary>
    public double Speed { get; set; } = 1.0;

    /// <summary>Duracion del frame indicado en milisegundos, ya escalada por la velocidad actual.</summary>
    public int DelayMs(int index)
    {
        var delays = Asset.Delays;
        if (delays.Count == 0) return 100;
        int ms = delays[Math.Min(index, delays.Count - 1)];
        double speed = Speed <= 0 ? 1.0 : Speed;
        return Math.Max(1, (int)Math.Round(ms / speed));
    }

    /// <summary>Frame compuesto listo para subir a la GPU (lo deja el hilo de decodificacion).</summary>
    public byte[]? ReadyFrame { get; private set; }
    public int ReadyIndex { get; private set; }
    public int FrameIndex => ReadyIndex;

    // Cache en RAM solo para animaciones pequenas (<= 12 MB totales): tras la primera vuelta
    // el hilo decodificador se detiene y pasan a consumir 0% CPU para siempre.
    private const long MaxCacheBytes = 12L * 1024 * 1024;
    private byte[]?[]? _frameCache;
    private int _cachedCount;
    private volatile bool _fullyCached;

    /// <summary>Hay un frame compuesto que el bucle de pintado aun no ha subido.</summary>
    public bool HasReadyFrame => _fullyCached || _ready.IsSet;

    /// <summary>Devuelve el frame listo (desde cache en RAM si ya esta completo, o del hilo decodificador).</summary>
    public (byte[]? Pixels, int Index, int Width, int Height) GetReadySnapshot()
    {
        lock (_playerGate)
        {
            if (_fullyCached && _frameCache is not null)
                return (_frameCache[_nextIndex], _nextIndex, FrameWidth, FrameHeight);
            return (ReadyFrame, ReadyIndex, ReadyWidth, ReadyHeight);
        }
    }

    private int ReadyWidth;
    private int ReadyHeight;

    /// <summary>Lo que tardo en componerse el ultimo frame (solo para el resumen del log).</summary>
    public double ComposeMs { get; private set; }

    // El hilo de decodificacion compone el frame siguiente mientras el bucle duerme hasta el proximo
    // tick; el buffer publicado no se reescribe hasta que el bucle lo suelta con ReleaseFrame(next).
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _active = new(true);
    private readonly AutoResetEvent _bufferFree = new(true);
    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;
    private byte[]? _published;
    private volatile int _nextIndex;
    private volatile bool _running;
    private volatile bool _paused;

    /// <summary>Pausa o reanuda la decodificacion en segundo plano (0% CPU cuando esta pausada).</summary>
    public void SetPaused(bool paused)
    {
        if (_paused == paused) return;
        _paused = paused;
        if (paused) _active.Reset();
        else _active.Set();
    }

    /// <summary>Arranca la composicion en segundo plano (solo animaciones).</summary>
    public void Start()
    {
        if (!Asset.Animated || _thread is not null || Asset.FrameCount == 0) return;

        long totalBytes = (long)Asset.Width * Asset.Height * 4 * Asset.FrameCount;
        if (totalBytes > 0 && totalBytes <= MaxCacheBytes)
            _frameCache = new byte[Asset.FrameCount][];

        _running = true;
        _thread = new Thread(DecodeLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "animacard-decode-" + System.IO.Path.GetFileNameWithoutExtension(Key),
        };
        _thread.Start();
    }

    private void DecodeLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (_fullyCached)
            {
                // C6: caché RAM completa, no hay nada que decodificar. Esperar
                // indefinidamente hasta que algo cambie: SwapToCache() /
                // RestoreNative() ponen _fullyCached=false y hacen
                // _bufferFree.Set(), y Dispose() hace _stop.Cancel() +
                // _bufferFree.Set(). El hilo sigue vivo, asi que Start() no
                // necesita reanudarlo. Antes despertaba cada 500 ms.
                _bufferFree.WaitOne();
                if (_stop.IsCancellationRequested) return;
                continue;
            }
            if (!_bufferFree.WaitOne(500)) continue;
            if (_stop.IsCancellationRequested) return;
            if (_fullyCached) continue; // cambio de caché en vuelo: no decodificar

            if (_paused)
            {
                try { _active.Wait(_stop.Token); }
                catch (OperationCanceledException) { return; }
            }
            if (_stop.IsCancellationRequested) return;

            int index = _nextIndex;
            byte[] frame;
            int fw, fh;
            try
            {
                long started = Stopwatch.GetTimestamp();
                lock (_playerGate)
                {
                    frame = Player.GetFrame(index);
                    fw = FrameWidth;
                    fh = FrameHeight;
                }
                ComposeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            catch (Exception ex)
            {
                Log.Error(AppPaths.LogFile, $"decodificacion detenida en {System.IO.Path.GetFileName(Key)}", ex);
                return;
            }

            if (_stop.IsCancellationRequested) return;

            lock (_playerGate)
            {
                if (fw != FrameWidth || fh != FrameHeight) continue; // cambio de cache en vuelo

                if (_frameCache is not null)
                {
                    if (_frameCache[index] is null)
                    {
                        var copy = new byte[frame.Length];
                        Buffer.BlockCopy(frame, 0, copy, 0, frame.Length);
                        _frameCache[index] = copy;
                        _cachedCount++;
                    }
                    ReadyFrame = _frameCache[index];
                    ReadyIndex = index;
                    ReadyWidth = fw;
                    ReadyHeight = fh;
                    _ready.Set();

                    if (_cachedCount >= _frameCache.Length)
                    {
                        _fullyCached = true;
                        ComposeMs = 0;
                        Log.Write(AppPaths.LogFile, $"cache RAM completa (0% CPU): {System.IO.Path.GetFileName(Key)} ({_cachedCount} frames {fw}x{fh})");
                    }
                    continue;
                }

                if (_published is null || _published.Length != frame.Length) _published = new byte[frame.Length];
                Buffer.BlockCopy(frame, 0, _published, 0, frame.Length);

                ReadyFrame = _published;
                ReadyIndex = index;
                ReadyWidth = fw;
                ReadyHeight = fh;
                _ready.Set();
            }
        }
    }

    /// <summary>El bucle ya subio el frame publicado: solicita componer el frame <paramref name="nextIndex"/>.</summary>
    public void ReleaseFrame(int nextIndex)
    {
        _nextIndex = Asset.FrameCount > 0 ? ((nextIndex % Asset.FrameCount) + Asset.FrameCount) % Asset.FrameCount : 0;
        if (_fullyCached) return;
        _ready.Reset();
        if (_running) _bufferFree.Set();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _active.Set();
        _bufferFree.Set();
        _thread?.Join(500);
        _thread = null;
        _running = false;
        _ready.Dispose();
        _active.Dispose();
        _bufferFree.Dispose();
        _stop.Dispose();
        Player.Dispose();
        Asset.Dispose();
    }
}

internal sealed class LayerRecord
{
    public string Id { get; set; } = "";
    public string Path { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }
    public double Speed { get; set; } = 1.0;
    public int Z { get; set; }
}

/// <summary>
/// Estado de las capas. Un solo escritor por archivo: el aplicador es dueno de layers.json (plan §3.1).
/// </summary>
internal sealed class SceneManager
{
    /// <summary>Assets ya decodificados, compartidos por ruta: aplicar dos veces el mismo archivo no duplica frames.</summary>
    private readonly Dictionary<string, AssetPlayback> _assets = new(StringComparer.OrdinalIgnoreCase);

    public long AssetBytes
    {
        get { lock (_gate) return _assets.Values.Sum(a => a.Player.RamBytes); }
    }

    /// <summary>Relojes de reproduccion, uno por archivo (ver AssetPlayback).</summary>
    public IReadOnlyList<AssetPlayback> Playbacks() => _cachedPlaybacks;

    private AssetPlayback AcquireAsset(string path)
    {
        var key = System.IO.Path.GetFullPath(path);
        if (_assets.TryGetValue(key, out var cached))
        {
            cached.Refs++;
            Log.Write(AppPaths.LogFile,
                $"asset compartido {System.IO.Path.GetFileName(key)} (usado {cached.Refs} veces, 0 KB extra)");
            return cached;
        }

        // Los frames no se guardan: la animacion ocupa su lienzo y se decodifica al mostrarla.
        var asset = AssetLoader.Load(key);
        var player = asset.CreatePlayer();
        var playback = new AssetPlayback(player, asset.Width, asset.Height)
        {
            Key = key,
            Asset = asset,
            Refs = 1,
            NextDueTicks = Environment.TickCount64,
        };
        playback.Start();
        _assets[key] = playback;
        _cachedPlaybacks = _assets.Values.ToArray();

        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Log.Write(AppPaths.LogFile,
            $"memoria tras {System.IO.Path.GetFileName(key)}: " +
            $"priv={self.PrivateMemorySize64 / 1024 / 1024}MB ws={self.WorkingSet64 / 1024 / 1024}MB");
        return playback;
    }

    private void ReleaseAsset(AssetPlayback playback)
    {
        if (!_assets.TryGetValue(playback.Key, out var cached))
        {
            playback.Dispose();
            return;
        }

        cached.Refs--;
        if (cached.Refs > 0) return;

        _assets.Remove(playback.Key);
        _cachedPlaybacks = _assets.Values.ToArray();
        playback.Dispose();
    }

    private readonly List<LayerRuntime> _layers = new();
    private readonly object _gate = new();
    private volatile LayerRuntime[] _cachedSnapshot = Array.Empty<LayerRuntime>();
    private volatile AssetPlayback[] _cachedPlaybacks = Array.Empty<AssetPlayback>();
    private int _nextZ;

    public event Action? Changed;

    private void RebuildSnapshotLocked()
    {
        _cachedSnapshot = _layers.OrderBy(l => l.Z).ToArray();
    }

    public IReadOnlyList<LayerRuntime> Snapshot() => _cachedSnapshot;

    public IReadOnlyList<LayerInfo> Info()
    {
        lock (_gate) return _layers.OrderBy(l => l.Z).Select(l => l.ToInfo()).ToList();
    }

    public LayerRuntime? Find(string id)
    {
        lock (_gate) return _layers.FirstOrDefault(l => l.Id == id);
    }

    /// <summary>Capas que aceptan raton: visibles, sin fijar y sin atravesar clics.</summary>
    public bool IsInteractive(LayerRuntime layer) =>
        layer.Visible && !layer.Locked && !layer.ClickThrough;

    /// <summary>Capa superior bajo el punto que puede recibir clics (excluye fijadas y click-through).</summary>
    public LayerRuntime? HitTest(double x, double y)
    {
        var snap = _cachedSnapshot;
        for (int i = snap.Length - 1; i >= 0; i--)
        {
            var layer = snap[i];
            if (!IsInteractive(layer)) continue;
            if (layer.HitTest(x, y)) return layer;
        }
        return null;
    }

    /// <summary>Capa superior visible bajo el punto, incluyendo fijadas y click-through (para doble clic derecho).</summary>
    public LayerRuntime? HitTestAny(double x, double y)
    {
        var snap = _cachedSnapshot;
        for (int i = snap.Length - 1; i >= 0; i--)
        {
            var layer = snap[i];
            if (!layer.Visible) continue;
            if (layer.HitTest(x, y)) return layer;
        }
        return null;
    }

    public void NotifyChanged() => Changed?.Invoke();

    public LayerRuntime Add(string path, double? x = null, double? y = null)
    {
        var playback = AcquireAsset(path);
        var id = Guid.NewGuid().ToString("n");

        // Cada animacion nueva aparece escalonada: apilarlas todas en el mismo punto hacia
        // imposible seleccionar la de abajo.
        int offset = (_layers.Count % 8) * 56;
        var layer = new LayerRuntime
        {
            Id = id,
            Playback = playback,
            X = x ?? 120 + offset,
            Y = y ?? 110 + offset,
            Speed = playback.Speed,
            Z = _nextZ++,
        };

        lock (_gate)
        {
            _layers.Add(layer);
            RebuildSnapshotLocked();
        }

        Log.Write(AppPaths.LogFile, $"applyAsset {id} {System.IO.Path.GetFileName(path)}");
        Changed?.Invoke();
        return layer;
    }

    public bool Update(UpdateLayerPayload payload)
    {
        var layer = Find(payload.Id);
        if (layer is null) return false;

        lock (_gate)
        {
            if (payload.X is not null) layer.X = payload.X.Value;
            if (payload.Y is not null) layer.Y = payload.Y.Value;
            if (payload.Scale is not null) layer.Scale = Math.Clamp(payload.Scale.Value, 0.05, 8.0);
            if (payload.Opacity is not null) layer.Opacity = Math.Clamp(payload.Opacity.Value, 0.0, 1.0);
            if (payload.Speed is not null)
            {
                // El reloj es compartido por archivo: la velocidad se aplica a todas sus capas.
                var speed = Math.Clamp(payload.Speed.Value, 0.1, 8.0);
                layer.Playback.Speed = speed;
                foreach (var sibling in _layers.Where(other => ReferenceEquals(other.Playback, layer.Playback)))
                    sibling.Speed = speed;
            }
            if (payload.Visible is not null) layer.Visible = payload.Visible.Value;
            if (payload.Locked is not null) layer.Locked = payload.Locked.Value;
            if (payload.ClickThrough is not null) layer.ClickThrough = payload.ClickThrough.Value;
            if (payload.ZDelta is not null && payload.ZDelta.Value != 0)
            {
                layer.Z += payload.ZDelta.Value;
                NormalizeZ();
            }
            if (payload.Remove == true)
            {
                _layers.Remove(layer);
                NormalizeZ();
            }
            RebuildSnapshotLocked();
        }

        if (payload.Remove == true)
        {
            ReleaseAsset(layer.Playback);
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Busca un hueco libre en el monitor para una capa nueva: asi no aparecen varias
    /// animaciones encimadas en el mismo punto.
    /// </summary>
    public (double X, double Y) FindFreeSpot(string exceptId, int width, int height,
        double left, double top, double right, double bottom)
    {
        lock (_gate)
        {
            var taken = _layers.Where(l => l.Id != exceptId && l.Visible)
                .Select(l => l.RectOnScreen).ToList();

            const int step = 40;
            for (double y = top + 40; y + height <= bottom; y += step)
            {
                for (double x = left + 40; x + width <= right; x += step)
                {
                    bool clash = taken.Any(t =>
                        x < t.Right && x + width > t.Left && y < t.Bottom && y + height > t.Top);
                    if (!clash) return (x, y);
                }
            }

            int index = _layers.Count % 8;
            return (left + 80 + index * 48, top + 80 + index * 48);
        }
    }

    /// <summary>Ajusta la capa al ancho del monitor indicado (sin deformarla).</summary>
    public bool FitToScreen(string id, double screenWidth, double screenHeight)
    {
        var layer = Find(id);
        if (layer is null) return false;

        var scale = Math.Min(screenWidth / layer.Asset.Width, screenHeight / layer.Asset.Height) * 0.9;
        layer.Scale = Math.Clamp(scale, 0.05, 8.0);
        layer.X = (screenWidth - layer.Asset.Width * layer.Scale) / 2;
        layer.Y = (screenHeight - layer.Asset.Height * layer.Scale) / 2;
        Changed?.Invoke();
        return true;
    }

    public bool Remove(string id)
    {
        LayerRuntime? layer;
        lock (_gate)
        {
            layer = _layers.FirstOrDefault(l => l.Id == id);
            if (layer is null) return false;
            _layers.Remove(layer);
            NormalizeZ();
            RebuildSnapshotLocked();
        }
        ReleaseAsset(layer.Playback);
        Changed?.Invoke();
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var layer in _layers) ReleaseAsset(layer.Playback);
            _layers.Clear();
            _assets.Clear();
            _cachedSnapshot = Array.Empty<LayerRuntime>();
            _cachedPlaybacks = Array.Empty<AssetPlayback>();
        }
    }

    /// <summary>Recoge y compacta tambien el monton grande, para que el sistema recupere la RAM de los frames.</summary>
    private static void CompactMemory()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private void NormalizeZ()
    {
        int z = 0;
        foreach (var layer in _layers.OrderBy(l => l.Z)) layer.Z = z++;
        _nextZ = z;
    }

    public void Save()
    {
        try
        {
            List<LayerRecord> records;
            lock (_gate)
            {
                records = _layers.OrderBy(l => l.Z).Select(l => new LayerRecord
                {
                    Id = l.Id, Path = l.Asset.Path, X = l.X, Y = l.Y,
                    Scale = l.Scale, Opacity = l.Opacity, Visible = l.Visible,
                    Locked = l.Locked, ClickThrough = l.ClickThrough,
                    Speed = l.Speed, Z = l.Z,
                }).ToList();
            }
            File.WriteAllText(AppPaths.LayersFile, JsonSerializer.Serialize(records, IpcJson.Options));
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"no se pudo guardar layers.json: {ex.Message}");
        }
    }

    public void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.LayersFile)) return;
            var text = File.ReadAllText(AppPaths.LayersFile);
            var records = JsonSerializer.Deserialize<List<LayerRecord>>(text, IpcJson.Options);
            if (records is null) return;

            foreach (var record in records)
            {
                if (!File.Exists(record.Path))
                {
                    Log.Write(AppPaths.LogFile, $"assetMissing {record.Path}");
                    continue;
                }
                AssetPlayback? playback = null;
                try
                {
                    playback = AcquireAsset(record.Path);
                    var speed = record.Speed <= 0 ? 1.0 : Math.Clamp(record.Speed, 0.1, 8.0);
                    playback.Speed = speed;
                    var layer = new LayerRuntime
                    {
                        Id = record.Id,
                        Playback = playback,
                        X = record.X, Y = record.Y,
                        Scale = record.Scale, Opacity = record.Opacity,
                        Visible = record.Visible,
                        Locked = record.Locked, ClickThrough = record.ClickThrough,
                        Speed = speed,
                        Z = record.Z,
                    };
                    _layers.Add(layer);
                }
                catch (Exception ex)
                {
                    if (playback is not null) ReleaseAsset(playback);
                    Log.Write(AppPaths.LogFile, $"no se pudo restaurar {record.Path}: {ex.Message}");
                }
            }
            NormalizeZ();
            RebuildSnapshotLocked();
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"no se pudo leer layers.json: {ex.Message}");
        }
        finally
        {
            // La carga inicial no pasa por Add: sin esto la basura del decodificador se quedaba en el monton.
            CompactMemory();
        }
    }
}

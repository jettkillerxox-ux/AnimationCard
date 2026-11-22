using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Caché en disco de frames ya escalados al tamaño real de pantalla (%LOCALAPPDATA%\AnimaCard\cache).
/// Un APNG de 1492x2158 mostrado a 300px pasa de 12.9 MB/frame a ~0.4 MB/frame (~30x menos CPU, RAM y GPU)
/// sin pérdida visual perceptible en el monitor. Si el usuario agranda la capa, se usa un bucket mayor o nativo.
/// </summary>
internal static class FrameCacheManager
{
    private const uint Magic = 0x48434341; // "ACCH"
    private const int FormatVersion = 1;

    private static readonly SemaphoreSlim BuildGate = new(1, 1);
    private static readonly HashSet<string> InProgress = new(StringComparer.OrdinalIgnoreCase);
    private static long _lowDiskRetryAtTicks;
    private static bool _loggedLowDisk;

    /// <summary>
    /// Elige el bucket de caché adecuado para el tamaño mostrado en pantalla (con margen 1.25x de nitidez).
    /// Devuelve 0 si conviene usar la resolución nativa (asset pequeño o capa mostrada muy grande).
    /// </summary>
    public static int SelectBucket(int nativeW, int nativeH, double displayMaxPx)
    {
        int nativeMax = Math.Max(nativeW, nativeH);
        if (nativeMax <= 512) return 0; // ya es compacto en nativo

        int needed = (int)Math.Ceiling(displayMaxPx * 1.25);
        int bucket = needed <= 384 ? 384
                   : needed <= 512 ? 512
                   : needed <= 768 ? 768
                   : 0;

        // Solo cachear si realmente reduce al menos ~25% el lado mayor
        if (bucket == 0 || bucket >= nativeMax * 0.8) return 0;
        return bucket;
    }

    public static string GetCachePath(string sourcePath, int bucket)
    {
        var fi = new FileInfo(sourcePath);
        string sig = $"{Path.GetFullPath(sourcePath).ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{bucket}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sig)))[..16];
        return Path.Combine(AppPaths.AnimCacheDir, $"{hash}_{bucket}.acache");
    }

    /// <summary>Intenta abrir un archivo .acache existente y válido.</summary>
    public static CachedFrameSource? TryOpen(string sourcePath, int bucket)
    {
        try
        {
            var cachePath = GetCachePath(sourcePath, bucket);
            if (!File.Exists(cachePath)) return null;
            return CachedFrameSource.Open(cachePath);
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"cache ilegible para {Path.GetFileName(sourcePath)}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Construye el .acache en segundo plano (de uno en uno, prioridad baja) y avisa al terminar
    /// para que el playback cambie en caliente al caché sin cortes.
    /// </summary>
    public static void RequestBuild(DecodedAsset asset, int bucket, Action<CachedFrameSource> onReady, CancellationToken ct)
    {
        if (bucket <= 0 || !asset.Animated || asset.FrameCount < 2) return;

        string cachePath;
        try { cachePath = GetCachePath(asset.Path, bucket); }
        catch { return; }

        if (File.Exists(cachePath))
        {
            var existing = TryOpen(asset.Path, bucket);
            if (existing is not null) { onReady(existing); return; }
        }

        if (Environment.TickCount64 < Interlocked.Read(ref _lowDiskRetryAtTicks)) return;

        if (!HasEnoughDiskSpace())
        {
            Interlocked.Exchange(ref _lowDiskRetryAtTicks, Environment.TickCount64 + 60_000);
            if (!_loggedLowDisk)
            {
                _loggedLowDisk = true;
                Log.Write(AppPaths.LogFile, "cache en disco pausado: menos de 512 MB libres en C: (se reintentara cuando haya espacio)");
            }
            return;
        }
        _loggedLowDisk = false;

        lock (InProgress)
        {
            if (!InProgress.Add(cachePath)) return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await BuildGate.WaitAsync(ct);
                try
                {
                    if (ct.IsCancellationRequested) return;
                    if (!File.Exists(cachePath))
                    {
                        if (!BuildCacheFile(asset, bucket, cachePath, ct))
                            return;
                    }
                    if (ct.IsCancellationRequested || !File.Exists(cachePath)) return;

                    var opened = CachedFrameSource.Open(cachePath);
                    if (opened is not null)
                    {
                        Log.Write(AppPaths.LogFile,
                            $"cache listo {Path.GetFileName(asset.Path)}: {asset.Width}x{asset.Height} -> {opened.Width}x{opened.Height} ({opened.FrameCount} frames)");
                        onReady(opened);
                    }
                }
                finally
                {
                    BuildGate.Release();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Write(AppPaths.LogFile, $"cache fallo para {Path.GetFileName(asset.Path)}: {ex.Message}");
            }
            finally
            {
                lock (InProgress) InProgress.Remove(cachePath);
            }
        }, ct);
    }

    private const long MinFreeDiskBytes = 512L * 1024 * 1024; // no llenar el disco si quedan < 512 MB libres

    private static bool HasEnoughDiskSpace()
    {
        try
        {
            var root = Path.GetPathRoot(AppPaths.AnimCacheDir);
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).AvailableFreeSpace >= MinFreeDiskBytes;
        }
        catch
        {
            return true;
        }
    }

    private static bool BuildCacheFile(DecodedAsset asset, int bucket, string cachePath, CancellationToken ct)
    {
        if (!HasEnoughDiskSpace())
        {
            Interlocked.Exchange(ref _lowDiskRetryAtTicks, Environment.TickCount64 + 60_000);
            return false;
        }

        double scale = (double)bucket / Math.Max(asset.Width, asset.Height);
        int dstW = Math.Max(2, (int)Math.Round(asset.Width * scale));
        int dstH = Math.Max(2, (int)Math.Round(asset.Height * scale));
        int frameCount = asset.FrameCount;

        string tmpPath = cachePath + ".tmp";
        var offsets = new long[frameCount];
        var compLengths = new int[frameCount];
        byte[] scaled = ArrayPool<byte>.Shared.Rent(dstW * dstH * 4);

        try
        {
            using var player = asset.CreatePlayer();
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var bw = new BinaryWriter(fs))
            {
                // Header: Magic(4) + Version(4) + W(4) + H(4) + Count(4)
                bw.Write(Magic);
                bw.Write(FormatVersion);
                bw.Write(dstW);
                bw.Write(dstH);
                bw.Write(frameCount);

                // Placeholder tabla de índices (se rellena al final)
                long tablePos = fs.Position;
                for (int i = 0; i < frameCount; i++) { bw.Write(0L); bw.Write(0); }

                using var compStream = new MemoryStream(dstW * dstH);
                for (int i = 0; i < frameCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    byte[] nativeFrame = player.GetFrame(i);
                    DownscaleBilinear(nativeFrame, asset.Width, asset.Height, scaled, dstW, dstH);

                    compStream.SetLength(0);
                    using (var deflate = new DeflateStream(compStream, CompressionLevel.Fastest, leaveOpen: true))
                        deflate.Write(scaled, 0, dstW * dstH * 4);

                    offsets[i] = fs.Position;
                    compLengths[i] = (int)compStream.Length;
                    fs.Write(compStream.GetBuffer(), 0, compLengths[i]);
                }

                // Escribir tabla real
                fs.Position = tablePos;
                for (int i = 0; i < frameCount; i++)
                {
                    bw.Write(offsets[i]);
                    bw.Write(compLengths[i]);
                }
            }

            File.Move(tmpPath, cachePath, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scaled);
        }
    }

    /// <summary>Reescalado bilineal rápido en BGRA premultiplicado (sin dependencias externas).</summary>
    private static unsafe void DownscaleBilinear(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
    {
        fixed (byte* pSrc = src, pDst = dst)
        {
            double xRatio = (double)sw / dw;
            double yRatio = (double)sh / dh;

            for (int y = 0; y < dh; y++)
            {
                double sy = (y + 0.5) * yRatio - 0.5;
                int y0 = Math.Clamp((int)Math.Floor(sy), 0, sh - 1);
                int y1 = Math.Min(y0 + 1, sh - 1);
                int fy = (int)Math.Round(Math.Clamp(sy - y0, 0, 1) * 256);
                int iy = 256 - fy;

                byte* row0 = pSrc + (long)y0 * sw * 4;
                byte* row1 = pSrc + (long)y1 * sw * 4;
                byte* outRow = pDst + (long)y * dw * 4;

                for (int x = 0; x < dw; x++)
                {
                    double sx = (x + 0.5) * xRatio - 0.5;
                    int x0 = Math.Clamp((int)Math.Floor(sx), 0, sw - 1);
                    int x1 = Math.Min(x0 + 1, sw - 1);
                    int fx = (int)Math.Round(Math.Clamp(sx - x0, 0, 1) * 256);
                    int ix = 256 - fx;

                    byte* c00 = row0 + x0 * 4;
                    byte* c10 = row0 + x1 * 4;
                    byte* c01 = row1 + x0 * 4;
                    byte* c11 = row1 + x1 * 4;

                    int w00 = ix * iy;
                    int w10 = fx * iy;
                    int w01 = ix * fy;
                    int w11 = fx * fy;

                    byte* o = outRow + x * 4;
                    o[0] = (byte)((c00[0] * w00 + c10[0] * w10 + c01[0] * w01 + c11[0] * w11 + 32768) >> 16);
                    o[1] = (byte)((c00[1] * w00 + c10[1] * w10 + c01[1] * w01 + c11[1] * w11 + 32768) >> 16);
                    o[2] = (byte)((c00[2] * w00 + c10[2] * w10 + c01[2] * w01 + c11[2] * w11 + 32768) >> 16);
                    o[3] = (byte)((c00[3] * w00 + c10[3] * w10 + c01[3] * w01 + c11[3] * w11 + 32768) >> 16);
                }
            }
        }
    }
}

/// <summary>
/// Lector ultrarrápido de archivos .acache: acceso aleatorio O(1) a cualquier frame ya escalado
/// y en BGRA premultiplicado (listo para subir directo a la GPU sin unfilter ni blend).
/// </summary>
internal sealed class CachedFrameSource : IFrameSource
{
    private readonly FileStream _stream;
    private readonly long[] _offsets;
    private readonly int[] _lengths;
    private readonly byte[] _output;
    private readonly object _gate = new();
    private int _lastIndex = -1;

    public int Width { get; }
    public int Height { get; }
    public int FrameCount => _offsets.Length;
    public bool CanSeek => true;
    public long RamBytes => _output.Length;

    private CachedFrameSource(FileStream stream, int width, int height, long[] offsets, int[] lengths)
    {
        _stream = stream;
        Width = width;
        Height = height;
        _offsets = offsets;
        _lengths = lengths;
        _output = new byte[width * height * 4];
    }

    public static CachedFrameSource? Open(string path)
    {
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);
            if (br.ReadUInt32() != 0x48434341) { fs.Dispose(); return null; }
            if (br.ReadInt32() != 1) { fs.Dispose(); return null; }
            int w = br.ReadInt32();
            int h = br.ReadInt32();
            int count = br.ReadInt32();
            if (w <= 0 || h <= 0 || count <= 0 || count > 20000) { fs.Dispose(); return null; }

            var offsets = new long[count];
            var lengths = new int[count];
            for (int i = 0; i < count; i++)
            {
                offsets[i] = br.ReadInt64();
                lengths[i] = br.ReadInt32();
            }
            return new CachedFrameSource(fs, w, h, offsets, lengths);
        }
        catch
        {
            fs.Dispose();
            return null;
        }
    }

    public bool HasFrame(int index) => index == _lastIndex;

    public byte[] GetFrame(int index)
    {
        lock (_gate)
        {
            if (_offsets.Length == 0) return _output;
            if (index < 0 || index >= _offsets.Length) index = 0;
            if (index == _lastIndex) return _output;

            int compLen = _lengths[index];
            byte[] comp = ArrayPool<byte>.Shared.Rent(compLen);
            try
            {
                _stream.Position = _offsets[index];
                int read = 0;
                while (read < compLen)
                {
                    int n = _stream.Read(comp, read, compLen - read);
                    if (n <= 0) break;
                    read += n;
                }

                using var ms = new MemoryStream(comp, 0, read, false);
                using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
                int produced = 0;
                while (produced < _output.Length)
                {
                    int n = deflate.Read(_output, produced, _output.Length - produced);
                    if (n <= 0) break;
                    produced += n;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(comp);
            }

            _lastIndex = index;
            return _output;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stream.Dispose();
            _lastIndex = -1;
        }
    }
}


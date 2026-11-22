using System.Drawing;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Decodificador APNG propio: GDI+ solo entrega el primer frame de un .apng, que es justo
/// el formato de casi toda la Workshop. Al importar se indexan los frames (solo posiciones en el
/// archivo); cada frame se compone cuando se va a mostrar, asi la RAM no crece con la duracion.
/// </summary>
internal static class ApngDecoder
{
    private const uint ChunkIHDR = 0x49484452;
    private const uint ChunkacTL = 0x6163544C;
    private const uint ChunkPLTE = 0x504C5445;
    private const uint ChunktRNS = 0x74524E53;
    private const uint ChunkfcTL = 0x6663544C;
    private const uint ChunkIDAT = 0x49444154;
    private const uint ChunkfdAT = 0x66644154;
    private const uint ChunkIEND = 0x49454E44;

    /// <summary>Un frame del indice: donde estan sus datos comprimidos y como se compone.</summary>
    private sealed class ApngFrame
    {
        public int Width, Height, X, Y;
        public int DelayMs = 100;
        public byte DisposeOp;
        public byte BlendOp;
        public readonly List<(long Offset, int Length)> Chunks = new();

        public int TotalLength
        {
            get
            {
                int total = 0;
                foreach (var chunk in Chunks) total += chunk.Length;
                return total;
            }
        }
    }

    /// <summary>Devuelve null si el archivo no es un APNG animado (se usa entonces la ruta GDI+).</summary>
    public static DecodedAsset? TryLoad(string path, string format)
    {
        try
        {
            return Parse(path, format);
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"apng no se pudo leer {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static DecodedAsset? Parse(string path, string format)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);

        var signature = new byte[8];
        if (ReadExactly(stream, signature, 0, 8) != 8) return null;
        if (signature[0] != 0x89 || signature[1] != 0x50 || signature[2] != 0x4E || signature[3] != 0x47)
            return null;

        int width = 0, height = 0, bitDepth = 8, colorType = 6;
        bool interlaced = false;
        bool sawActl = false, seenIdat = false, idatBelongsToFrame = false;
        var frames = new List<ApngFrame>();
        ApngFrame? current = null;
        byte[]? palette = null, paletteAlpha = null;

        var header = new byte[8];
        var buffer = new byte[32];

        while (true)
        {
            if (ReadExactly(stream, header, 0, 8) != 8) break;
            int length = ReadInt32BE(header, 0);
            if (length < 0) break;
            uint type = ReadUInt32BE(header, 4);
            long dataPos = stream.Position;
            bool end = false;

            switch (type)
            {
                case ChunkIHDR:
                    if (length < 13 || ReadExactly(stream, buffer, 0, 13) != 13) return null;
                    width = ReadInt32BE(buffer, 0);
                    height = ReadInt32BE(buffer, 4);
                    bitDepth = buffer[8];
                    colorType = buffer[9];
                    interlaced = buffer[12] != 0;
                    break;

                case ChunkacTL:
                    sawActl = true;
                    break;

                case ChunkPLTE:
                    palette = new byte[length];
                    if (ReadExactly(stream, palette, 0, length) != length) return null;
                    break;

                case ChunktRNS:
                    if (colorType == 3)
                    {
                        paletteAlpha = new byte[length];
                        if (ReadExactly(stream, paletteAlpha, 0, length) != length) return null;
                    }
                    break;

                case ChunkfcTL:
                    if (length < 26 || ReadExactly(stream, buffer, 0, 26) != 26) return null;
                    if (current is not null) frames.Add(current);
                    current = new ApngFrame
                    {
                        Width = ReadInt32BE(buffer, 4),
                        Height = ReadInt32BE(buffer, 8),
                        X = ReadInt32BE(buffer, 12),
                        Y = ReadInt32BE(buffer, 16),
                        DelayMs = Delay(ReadUInt16BE(buffer, 20), ReadUInt16BE(buffer, 22)),
                        DisposeOp = buffer[24],
                        BlendOp = buffer[25],
                    };
                    if (!seenIdat) idatBelongsToFrame = true;
                    break;

                case ChunkIDAT:
                    seenIdat = true;
                    if (idatBelongsToFrame && current is not null) current.Chunks.Add((dataPos, length));
                    break;

                case ChunkfdAT:
                    if (current is not null && length >= 4) current.Chunks.Add((dataPos + 4, length - 4));
                    break;

                case ChunkIEND:
                    end = true;
                    break;
            }

            if (end) break;
            stream.Position = dataPos + length + 4;
        }

        if (current is not null) frames.Add(current);

        if (!sawActl || frames.Count < 2 || width <= 0 || height <= 0) return null;
        if (interlaced)
        {
            Log.Write(AppPaths.LogFile, $"apng entrelazado no soportado: {path}");
            return null;
        }
        if (bitDepth is not (8 or 16) || colorType is not (0 or 2 or 3 or 4 or 6))
        {
            Log.Write(AppPaths.LogFile, $"apng {bitDepth}bpp tipo {colorType} no soportado: {path}");
            return null;
        }
        if ((long)width * height > 64_000_000)
        {
            Log.Write(AppPaths.LogFile, $"apng demasiado grande ({width}x{height}): {path}");
            return null;
        }

        int channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, _ => 4 };

        var asset = new DecodedAsset
        {
            Path = path,
            Format = format,
            Width = width,
            Height = height,
            FrameCount = frames.Count,
        };
        foreach (var frame in frames) asset.Delays.Add(frame.DelayMs);

        asset.SourceFactory = () =>
            new ApngSource(path, frames, width, height, channels, bitDepth, palette, paletteAlpha);

        Log.Write(AppPaths.LogFile,
            $"asset {Path.GetFileName(path)} {width}x{height} nativo frames={frames.Count} apng " +
            $"fps={asset.Fps:0.0} ram={asset.RamBytes / 1024}KB (al mostrar)");
        return asset;
    }

    private static int Delay(ushort num, ushort den)
    {
        if (num == 0) return 100;
        double seconds = den == 0 ? num / 100.0 : (double)num / den;
        return Math.Clamp((int)Math.Round(seconds * 1000), 20, 10000);
    }

    /// <summary>
    /// Compone los frames al vuelo: mantiene el lienzo y un frame de salida reutilizado.
    /// La reproduccion es secuencial, asi que cada frame nuevo cuesta un frame de trabajo.
    /// </summary>
    private sealed class ApngSource : IFrameSource
    {
        private readonly string _path;
        private readonly List<ApngFrame> _frames;
        private readonly int _width, _height, _channels, _bitDepth;
        private readonly byte[]? _palette, _paletteAlpha;
        /// <summary>Lienzo compuesto, ya en BGRA premultiplicado: es tambien el frame que se sube.</summary>
        private readonly byte[] _canvas;
        private readonly Buffers _buffers = new();
        private readonly object _gate = new();

        /// <summary>Todos los frames pintan el lienzo entero reemplazando: cada uno se pinta solo.</summary>
        private readonly bool _seekable;

        private FileStream? _stream;
        private byte[]? _chunk;
        private byte[]? _snapshot;
        private bool _snapshotValid;
        private int _cursor = -1;
        private int _outputIndex = -1;
        private bool _broken;

        public ApngSource(string path, List<ApngFrame> frames, int width, int height,
            int channels, int bitDepth, byte[]? palette, byte[]? paletteAlpha)
        {
            _path = path;
            _frames = frames;
            _width = width;
            _height = height;
            _channels = channels;
            _bitDepth = bitDepth;
            _palette = palette;
            _paletteAlpha = paletteAlpha;
            _canvas = new byte[width * height * 4];
            _seekable = frames.Count > 0 && frames.All(f =>
                f.X == 0 && f.Y == 0 && f.Width == width && f.Height == height && f.BlendOp == 0);
        }

        public bool CanSeek => _seekable;

        public long RamBytes => _canvas.Length + (_snapshot?.Length ?? 0)
            + (_chunk?.Length ?? 0) + _buffers.Filtered.Length + _buffers.Raw.Length + _buffers.Rgba.Length;

        public bool HasFrame(int index) =>
            _frames.Count == 0 || _broken || index == _outputIndex;

        public byte[] GetFrame(int index)
        {
            lock (_gate)
            {
                if (_frames.Count == 0) return _canvas;
                if (index < 0 || index >= _frames.Count) index = 0;
                if (index == _outputIndex) return _canvas;
                if (_broken) return _canvas;

                // Pintar solo el frame pedido: no hace falta componer la cadena entera.
                if (_seekable)
                {
                    if (!DecodeSingle(_frames[index]))
                    {
                        _broken = true;
                        Log.Write(AppPaths.LogFile,
                            $"apng frame {index} ilegible en {Path.GetFileName(_path)}");
                        return _canvas;
                    }
                    _cursor = index;
                    _outputIndex = index;
                    return _canvas;
                }

                // Volver atras (p. ej. al reiniciar el bucle) se recompone desde el principio.
                if (index < _cursor) Reset();

                while (_cursor < index)
                {
                    _cursor++;
                    if (!Compose(_frames[_cursor]))
                    {
                        _broken = true;
                        Log.Write(AppPaths.LogFile,
                            $"apng frame {_cursor} ilegible en {Path.GetFileName(_path)}");
                        return _canvas;
                    }
                }

                _outputIndex = index;
                return _canvas;
            }
        }

        private void Reset()
        {
            Array.Clear(_canvas);
            _snapshotValid = false;
            _cursor = -1;
            _outputIndex = -1;
        }

        private bool Compose(ApngFrame frame)
        {
            if (_cursor > 0)
            {
                var previous = _frames[_cursor - 1];
                if (previous.DisposeOp == 1) ClearRect(_canvas, _width, previous.X, previous.Y, previous.Width, previous.Height);
                else if (previous.DisposeOp == 2 && _snapshotValid) Buffer.BlockCopy(_snapshot!, 0, _canvas, 0, _canvas.Length);
            }

            // Un unico buffer de instantanea: clonar el lienzo por frame dejaba megas de basura por segundo.
            if (frame.DisposeOp == 2)
            {
                _snapshot ??= new byte[_canvas.Length];
                Buffer.BlockCopy(_canvas, 0, _snapshot, 0, _canvas.Length);
                _snapshotValid = true;
            }
            else
            {
                _snapshotValid = false;
            }

            return DecodeSingle(frame);
        }

        /// <summary>Decodifica un frame y lo pinta sobre el lienzo, sin mirar los anteriores.</summary>
        private bool DecodeSingle(ApngFrame frame)
        {
            int length = ReadChunks(frame);
            if (length <= 0) return false;

            // Si el frame reemplaza todo el lienzo, se escribe directo en _canvas (ahorra 1 copia de varios MB).
            bool directToCanvas = frame.BlendOp == 0 && frame.X == 0 && frame.Y == 0
                && frame.Width == _width && frame.Height == _height;

            if (!DecodeFrame(_chunk!, length, frame, _channels, _bitDepth, _palette, _paletteAlpha, _buffers,
                    directToCanvas ? _canvas : null))
                return false;

            if (!directToCanvas)
                Blend(_canvas, _width, _height, frame, _buffers.Rgba);
            return true;
        }

        /// <summary>Trae del archivo solo los bytes comprimidos de este frame.</summary>
        private int ReadChunks(ApngFrame frame)
        {
            int total = frame.TotalLength;
            if (total <= 0) return 0;

            if (_chunk is null || _chunk.Length < total) _chunk = new byte[total];

            try
            {
                _stream ??= new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
                int written = 0;
                foreach (var (offset, length) in frame.Chunks)
                {
                    _stream.Position = offset;
                    if (ReadExactly(_stream, _chunk, written, length) != length) return 0;
                    written += length;
                }
                return written;
            }
            catch (Exception ex)
            {
                Log.Write(AppPaths.LogFile, $"apng no se pudo leer el frame: {ex.Message}");
                return 0;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _stream?.Dispose();
                _stream = null;
                _chunk = null;
                _snapshot = null;
                _snapshotValid = false;
                _cursor = -1;
            }
        }
    }

    /// <summary>Buffers reutilizados durante la decodificacion: nada de reservar arrays por frame.
    /// <c>Rgba</c> guarda el frame ya en BGRA premultiplicado.</summary>
    private sealed class Buffers
    {
        public byte[] Filtered = Array.Empty<byte>();
        public byte[] Raw = Array.Empty<byte>();
        public byte[] Rgba = Array.Empty<byte>();

        public void Ensure(int filtered, int raw, int rgba)
        {
            if (Filtered.Length < filtered) Filtered = new byte[filtered];
            if (Raw.Length < raw) Raw = new byte[raw];
            if (Rgba.Length < rgba) Rgba = new byte[rgba];
        }
    }

    /// <summary>Descomprime, desfiltra y pasa el frame a BGRA premultiplicado en buffers reutilizados.</summary>
    private static unsafe bool DecodeFrame(byte[] data, int length, ApngFrame frame, int channels, int bitDepth,
        byte[]? palette, byte[]? paletteAlpha, Buffers buffers, byte[]? directTarget)
    {
        int bpp = channels * (bitDepth == 16 ? 2 : 1);
        int stride = frame.Width * bpp;
        int expected = stride * frame.Height + frame.Height;
        if (length == 0) return false;

        int rgbaNeeded = directTarget is null ? frame.Width * frame.Height * 4 : 0;
        buffers.Ensure(expected, stride * frame.Height, rgbaNeeded);
        var filtered = buffers.Filtered;

        int produced = 0;
        try
        {
            using var memory = new MemoryStream(data, 0, length, false);
            using var zlib = new ZLibStream(memory, CompressionMode.Decompress);
            while (produced < expected)
            {
                int read = zlib.Read(filtered, produced, expected - produced);
                if (read <= 0) break;
                produced += read;
            }
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"apng frame corrupto: {ex.Message}");
            return false;
        }

        if (produced < expected) return false;

        var raw = buffers.Raw;
        Unfilter(filtered, frame.Width, frame.Height, bpp, raw);
        var rgba = directTarget ?? buffers.Rgba;
        int total = frame.Width * frame.Height;
        int step = bitDepth == 16 ? 2 : 1; // en 16 bits se queda el byte alto

        if (palette is not null)
        {
            int palLen = palette.Length;
            int alphaLen = paletteAlpha?.Length ?? 0;
            fixed (byte* pRaw = raw, pDst = rgba, pPal = palette, pPalA = paletteAlpha)
            {
                uint* dst32 = (uint*)pDst;
                for (int i = 0; i < total; i++)
                {
                    int index = pRaw[i];
                    int entry = index * 3;
                    int alpha = pPalA != null && index < alphaLen ? pPalA[index] : 255;
                    if (entry + 2 >= palLen || alpha == 0)
                    {
                        dst32[i] = 0;
                        continue;
                    }
                    if (alpha == 255)
                    {
                        dst32[i] = (uint)(pPal[entry + 2] | (pPal[entry + 1] << 8) | (pPal[entry] << 16) | (255 << 24));
                    }
                    else
                    {
                        uint b = (uint)(((pPal[entry + 2] * alpha + 128) * 257) >> 16);
                        uint g = (uint)(((pPal[entry + 1] * alpha + 128) * 257) >> 16);
                        uint r = (uint)(((pPal[entry] * alpha + 128) * 257) >> 16);
                        dst32[i] = b | (g << 8) | (r << 16) | ((uint)alpha << 24);
                    }
                }
            }
            return true;
        }

        if (bitDepth == 8 && channels == 3)
        {
            fixed (byte* pRaw = raw, pDst = rgba)
            {
                byte* src = pRaw;
                uint* dst = (uint*)pDst;
                for (int i = 0; i < total; i++, src += 3)
                {
                    dst[i] = (uint)(src[2] | (src[1] << 8) | (src[0] << 16) | (255 << 24));
                }
            }
            return true;
        }

        if (bitDepth == 8 && channels == 4)
        {
            fixed (byte* pRaw = raw, pDst = rgba)
            {
                uint* src = (uint*)pRaw;
                uint* dst = (uint*)pDst;
                for (int i = 0; i < total; i++)
                {
                    uint px = src[i];
                    uint alpha = px >> 24;
                    if (alpha == 0)
                    {
                        dst[i] = 0;
                    }
                    else if (alpha == 255)
                    {
                        // RGBA -> BGRA en una operacion
                        dst[i] = (px & 0xFF00FF00u) | ((px & 0xFFu) << 16) | ((px >> 16) & 0xFFu);
                    }
                    else
                    {
                        uint r = px & 0xFFu;
                        uint g = (px >> 8) & 0xFFu;
                        uint b = (px >> 16) & 0xFFu;
                        b = ((b * alpha + 128) * 257) >> 16;
                        g = ((g * alpha + 128) * 257) >> 16;
                        r = ((r * alpha + 128) * 257) >> 16;
                        dst[i] = b | (g << 8) | (r << 16) | (alpha << 24);
                    }
                }
            }
            return true;
        }

        for (int i = 0, p = 0, o = 0; i < total; i++, p += bpp, o += 4)
        {
            switch (channels)
            {
                case 1:
                {
                    byte gray = raw[p];
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = gray;
                    rgba[o + 3] = 255;
                    break;
                }
                case 2:
                {
                    int alpha = raw[p + step];
                    byte gray = raw[p];
                    rgba[o] = rgba[o + 1] = rgba[o + 2] = Premultiplied.Of(alpha, gray);
                    rgba[o + 3] = (byte)alpha;
                    break;
                }
                case 3:
                    rgba[o] = raw[p + 2 * step];
                    rgba[o + 1] = raw[p + step];
                    rgba[o + 2] = raw[p];
                    rgba[o + 3] = 255;
                    break;
                default:
                {
                    int alpha = raw[p + 3 * step];
                    rgba[o] = Premultiplied.Of(alpha, raw[p + 2 * step]);
                    rgba[o + 1] = Premultiplied.Of(alpha, raw[p + step]);
                    rgba[o + 2] = Premultiplied.Of(alpha, raw[p]);
                    rgba[o + 3] = (byte)alpha;
                    break;
                }
            }
        }

        return true;
    }

    private static unsafe void Unfilter(byte[] filtered, int width, int height, int bpp, byte[] output)
    {
        int stride = width * bpp;

        fixed (byte* pFiltered = filtered, pOutput = output)
        {
            byte* src = pFiltered;
            for (int y = 0; y < height; y++)
            {
                int filter = *src++;
                byte* dst = pOutput + y * stride;
                byte* prev = dst - stride;
                bool hasUp = y > 0;

                switch (filter)
                {
                    case 1: // Sub
                    {
                        int first = Math.Min(bpp, stride);
                        for (int x = 0; x < first; x++) dst[x] = src[x];
                        for (int x = first; x < stride; x++) dst[x] = (byte)(src[x] + dst[x - bpp]);
                        src += stride;
                        break;
                    }

                    case 2: // Up (vectorizado AVX2 / SSE2)
                        if (hasUp)
                        {
                            int x = 0;
                            if (Avx2.IsSupported)
                            {
                                for (; x <= stride - 32; x += 32)
                                {
                                    var v = Avx2.Add(Avx.LoadVector256(src + x), Avx.LoadVector256(prev + x));
                                    Avx.Store(dst + x, v);
                                }
                            }
                            if (Sse2.IsSupported)
                            {
                                for (; x <= stride - 16; x += 16)
                                {
                                    var v = Sse2.Add(Sse2.LoadVector128(src + x), Sse2.LoadVector128(prev + x));
                                    Sse2.Store(dst + x, v);
                                }
                            }
                            for (; x < stride; x++) dst[x] = (byte)(src[x] + prev[x]);
                        }
                        else
                        {
                            Buffer.MemoryCopy(src, dst, stride, stride);
                        }
                        src += stride;
                        break;

                    case 3: // Average
                    {
                        int first = Math.Min(bpp, stride);
                        if (hasUp)
                        {
                            for (int x = 0; x < first; x++) dst[x] = (byte)(src[x] + (prev[x] >> 1));
                            for (int x = first; x < stride; x++) dst[x] = (byte)(src[x] + ((dst[x - bpp] + prev[x]) >> 1));
                        }
                        else
                        {
                            for (int x = 0; x < first; x++) dst[x] = src[x];
                            for (int x = first; x < stride; x++) dst[x] = (byte)(src[x] + (dst[x - bpp] >> 1));
                        }
                        src += stride;
                        break;
                    }

                    case 4: // Paeth
                    {
                        int first = Math.Min(bpp, stride);
                        if (hasUp)
                        {
                            for (int x = 0; x < first; x++) dst[x] = (byte)(src[x] + prev[x]);
                            for (int x = first; x < stride; x++)
                                dst[x] = (byte)(src[x] + Paeth(dst[x - bpp], prev[x], prev[x - bpp]));
                        }
                        else
                        {
                            for (int x = 0; x < first; x++) dst[x] = src[x];
                            for (int x = first; x < stride; x++) dst[x] = (byte)(src[x] + dst[x - bpp]);
                        }
                        src += stride;
                        break;
                    }

                    default: // None
                        Buffer.MemoryCopy(src, dst, stride, stride);
                        src += stride;
                        break;
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Paeth(int a, int b, int c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }

    private static void ClearRect(byte[] canvas, int canvasWidth, int x, int y, int w, int h)
    {
        for (int row = y; row < y + h; row++)
        {
            int start = (row * canvasWidth + x) * 4;
            Array.Clear(canvas, start, w * 4);
        }
    }

    private static unsafe void Blend(byte[] canvas, int canvasWidth, int canvasHeight, ApngFrame frame, byte[] pixels)
    {
        int firstColumn = Math.Max(0, -frame.X);
        int lastColumn = Math.Min(frame.Width, canvasWidth - frame.X);
        if (firstColumn >= lastColumn) return;

        bool replace = frame.BlendOp == 0;
        int count = lastColumn - firstColumn;
        int bytes = count * 4;

        fixed (byte* pCanvas = canvas, pPixels = pixels)
        {
            for (int row = 0; row < frame.Height; row++)
            {
                int y = frame.Y + row;
                if (y < 0 || y >= canvasHeight) continue;

                byte* src = pPixels + (row * frame.Width + firstColumn) * 4;
                byte* dst = pCanvas + (y * canvasWidth + frame.X + firstColumn) * 4;

                if (replace)
                {
                    Buffer.MemoryCopy(src, dst, bytes, bytes);
                    continue;
                }

                for (int i = 0; i < count; i++, src += 4, dst += 4)
                {
                    int alpha = src[3];
                    if (alpha == 0) continue;

                    if (alpha == 255)
                    {
                        *(uint*)dst = *(uint*)src;
                        continue;
                    }

                    int inverse = 255 - alpha;
                    dst[0] = (byte)(src[0] + (((dst[0] * inverse + 128) * 257) >> 16));
                    dst[1] = (byte)(src[1] + (((dst[1] * inverse + 128) * 257) >> 16));
                    dst[2] = (byte)(src[2] + (((dst[2] * inverse + 128) * 257) >> 16));
                    int outA = alpha + (((dst[3] * inverse + 128) * 257) >> 16);
                    dst[3] = (byte)(outA > 255 ? 255 : outA);
                }
            }
        }
    }

    private static int ReadExactly(Stream stream, byte[] buffer, int offset, int count)
    {
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, offset + total, count - total);
            if (read <= 0) break;
            total += read;
        }
        return total;
    }

    private static int ReadInt32BE(byte[] buffer, int offset) =>
        (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];

    private static ushort ReadUInt16BE(byte[] buffer, int offset) =>
        (ushort)((buffer[offset] << 8) | buffer[offset + 1]);

    private static uint ReadUInt32BE(byte[] buffer, int offset) =>
        ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16) | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
}

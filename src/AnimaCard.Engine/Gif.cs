using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Decodificador GIF propio. GDI+ reserva el GIF entero al abrirlo (un 1500x1500 de 438 frames
/// costaba 137 MB antes de pintar nada); aqui solo se indexan los bloques y cada frame se
/// decodifica al mostrarlo, asi la RAM no depende de cuantos frames tenga el archivo.
/// </summary>
internal static class GifDecoder
{
    private sealed class GifFrame
    {
        public int X, Y, Width, Height;
        public int DelayMs = 100;
        public int MinCodeSize;
        public byte DisposeOp;
        public bool Interlaced;
        public int TransparentIndex = -1;
        public byte[]? Palette;
        public uint[]? BgraPalette;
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

    public static DecodedAsset? TryLoad(string path, string format)
    {
        try
        {
            var asset = Parse(path, format, out var reason);
            if (asset is null)
                Log.Write(AppPaths.LogFile, $"gif sin decodificador propio ({reason}): {Path.GetFileName(path)}");
            return asset;
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.LogFile, $"gif no se pudo leer {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static DecodedAsset? Parse(string path, string format, out string reason)
    {
        reason = "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);

        var signature = new byte[6];
        if (ReadExactly(stream, signature, 0, 6) != 6) return null;
        if (signature[0] != (byte)'G' || signature[1] != (byte)'I' || signature[2] != (byte)'F') return null;

        var header = new byte[7];
        if (ReadExactly(stream, header, 0, 7) != 7) return null;

        int width = header[0] | (header[1] << 8);
        int height = header[2] | (header[3] << 8);
        int packed = header[4];
        if (width <= 0 || height <= 0) return null;

        byte[]? globalPalette = null;
        if ((packed & 0x80) != 0)
        {
            int entries = 2 << (packed & 7);
            globalPalette = new byte[entries * 3];
            if (ReadExactly(stream, globalPalette, 0, globalPalette.Length) != globalPalette.Length) return null;
        }

        var frames = new List<GifFrame>();
        int disposal = 0, delayCs = 0, transparent = -1;

        while (true)
        {
            int block = stream.ReadByte();
            if (block < 0 || block == 0x3B) break;

            if (block == 0x21)
            {
                int label = stream.ReadByte();
                if (label < 0) break;

                if (label == 0xF9)
                {
                    int size = stream.ReadByte();
                    if (size < 0) break;
                    var gce = new byte[Math.Max(0, size)];
                    if (size > 0 && ReadExactly(stream, gce, 0, size) != size) break;
                    if (size >= 4)
                    {
                        disposal = (gce[0] >> 2) & 7;
                        delayCs = gce[1] | (gce[2] << 8);
                        transparent = (gce[0] & 1) != 0 ? gce[3] : -1;
                    }
                }

                // Cualquier extension termina en una cadena de sub-bloques.
                SkipSubBlocks(stream);
                continue;
            }

            if (block != 0x2C) break;

            var descriptor = new byte[9];
            if (ReadExactly(stream, descriptor, 0, 9) != 9) break;

            var frame = new GifFrame
            {
                X = descriptor[0] | (descriptor[1] << 8),
                Y = descriptor[2] | (descriptor[3] << 8),
                Width = descriptor[4] | (descriptor[5] << 8),
                Height = descriptor[6] | (descriptor[7] << 8),
                DelayMs = DelayFromCentiseconds(delayCs),
                DisposeOp = (byte)disposal,
                TransparentIndex = transparent,
                Interlaced = (descriptor[8] & 0x40) != 0,
            };

            if (frame.Width <= 0 || frame.Height <= 0) break;

            if ((descriptor[8] & 0x80) != 0)
            {
                int entries = 2 << (descriptor[8] & 7);
                frame.Palette = new byte[entries * 3];
                if (ReadExactly(stream, frame.Palette, 0, frame.Palette.Length) != frame.Palette.Length) break;
            }

            int minCodeSize = stream.ReadByte();
            if (minCodeSize < 0) break;
            frame.MinCodeSize = minCodeSize;

            while (true)
            {
                int size = stream.ReadByte();
                if (size <= 0) break;
                frame.Chunks.Add((stream.Position, size));
                stream.Position += size;
            }

            frames.Add(frame);

            disposal = 0;
            delayCs = 0;
            transparent = -1;
        }

        if (frames.Count == 0)
        {
            reason = "sin frames";
            return null;
        }
        if (globalPalette is null && frames.All(f => f.Palette is null))
        {
            reason = "sin paleta";
            return null;
        }

        var asset = new DecodedAsset
        {
            Path = path,
            Format = format,
            Width = width,
            Height = height,
            FrameCount = frames.Count,
        };
        foreach (var frame in frames) asset.Delays.Add(frame.DelayMs);

        asset.SourceFactory = () => new GifSource(path, frames, width, height, globalPalette);

        Log.Write(AppPaths.LogFile,
            $"asset {Path.GetFileName(path)} {width}x{height} nativo frames={frames.Count} gif " +
            $"fps={asset.Fps:0.0} ram={asset.RamBytes / 1024}KB (al mostrar)");
        return asset;
    }

    /// <summary>
    /// Los GIF salidos de video traen 1 centisegundo por frame (10 ms). Igual que los navegadores,
    /// 0 o 1 cs se tratan como 10 cs (100 ms): a 10 ms por frame el archivo solo se ve a tirones.
    /// </summary>
    private static int DelayFromCentiseconds(int centiseconds)
    {
        if (centiseconds <= 1) centiseconds = 10;
        return Math.Clamp(centiseconds * 10, 20, 10000);
    }

    private static void SkipSubBlocks(Stream stream)
    {
        while (true)
        {
            int size = stream.ReadByte();
            if (size <= 0) return;
            stream.Position += size;
        }
    }

    /// <summary>
    /// Compone los frames al vuelo sobre un lienzo BGRA premultiplicado reutilizado: el lienzo es
    /// tambien el frame que se sube, asi cada frame cuesta un solo pase (antes eran dos).
    /// </summary>
    private sealed class GifSource : IFrameSource
    {
        private readonly string _path;
        private readonly List<GifFrame> _frames;
        private readonly int _width, _height;
        private readonly uint[]? _globalBgraPalette;
        private readonly byte[] _canvas;
        private readonly object _gate = new();

        // Tablas del LZW reutilizadas: antes se reservaban de nuevo en cada frame.
        private readonly int[] _prefix = new int[4096];
        private readonly byte[] _suffix = new byte[4096];
        private readonly byte[] _stack = new byte[4096];

        /// <summary>Todos los frames pintan el lienzo entero sin transparencia: cada uno se pinta solo.</summary>
        private readonly bool _seekable;

        private FileStream? _stream;
        private byte[]? _chunk;
        private byte[] _indices = Array.Empty<byte>();
        private byte[]? _snapshot;
        private bool _snapshotValid;
        private int _cursor = -1;
        private int _outputIndex = -1;
        private bool _broken;

        public GifSource(string path, List<GifFrame> frames, int width, int height, byte[]? globalPalette)
        {
            _path = path;
            _frames = frames;
            _width = width;
            _height = height;
            _globalBgraPalette = BuildBgraPalette(globalPalette);
            foreach (var f in frames)
            {
                if (f.Palette is not null && f.BgraPalette is null)
                    f.BgraPalette = BuildBgraPalette(f.Palette);
            }
            _canvas = new byte[width * height * 4];
            _seekable = frames.Count > 0 && frames.All(f =>
                f.X == 0 && f.Y == 0 && f.Width == width && f.Height == height && f.TransparentIndex < 0);
        }

        private static uint[]? BuildBgraPalette(byte[]? rgb)
        {
            if (rgb is null) return null;
            int entries = rgb.Length / 3;
            var result = new uint[entries];
            for (int i = 0, p = 0; i < entries; i++, p += 3)
                result[i] = (uint)(rgb[p + 2] | (rgb[p + 1] << 8) | (rgb[p] << 16) | (255 << 24));
            return result;
        }

        public bool CanSeek => _seekable;

        public long RamBytes => _canvas.Length + (_snapshot?.Length ?? 0)
            + (_chunk?.Length ?? 0) + _indices.Length;

        public bool HasFrame(int index) => _frames.Count == 0 || _broken || index == _outputIndex;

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
                            $"gif frame {index} ilegible en {Path.GetFileName(_path)}");
                        return _canvas;
                    }
                    _cursor = index;
                    _outputIndex = index;
                    return _canvas;
                }

                if (index < _cursor) Reset();

                while (_cursor < index)
                {
                    _cursor++;
                    if (!Compose(_frames[_cursor]))
                    {
                        _broken = true;
                        Log.Write(AppPaths.LogFile,
                            $"gif frame {_cursor} ilegible en {Path.GetFileName(_path)}");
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

        private bool Compose(GifFrame frame)
        {
            if (_cursor > 0)
            {
                var previous = _frames[_cursor - 1];
                if (previous.DisposeOp == 2) ClearRect(previous);
                else if (previous.DisposeOp == 3 && _snapshotValid) Buffer.BlockCopy(_snapshot!, 0, _canvas, 0, _canvas.Length);
            }

            if (frame.DisposeOp == 3)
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

        /// <summary>Decodifica y pinta un frame sobre el lienzo actual, sin mirar los anteriores.</summary>
        private bool DecodeSingle(GifFrame frame)
        {
            int length = ReadChunks(frame);
            if (length <= 0) return false;

            int pixels = frame.Width * frame.Height;
            if (_indices.Length < pixels + 4096) _indices = new byte[pixels + 4096];
            if (!DecodeLzw(_chunk!, length, frame.MinCodeSize, _indices, pixels, _prefix, _suffix, _stack))
                return false;

            Draw(frame);
            return true;
        }

        private void ClearRect(GifFrame frame)
        {
            for (int row = 0; row < frame.Height; row++)
            {
                int y = frame.Y + row;
                if (y < 0 || y >= _height) continue;
                int start = (y * _width + Math.Max(0, frame.X)) * 4;
                int count = Math.Min(frame.Width, _width - Math.Max(0, frame.X)) * 4;
                if (count > 0) Array.Clear(_canvas, start, count);
            }
        }

        private unsafe void Draw(GifFrame frame)
        {
            var palette = frame.BgraPalette ?? _globalBgraPalette;
            if (palette is null) return;
            int transparent = frame.TransparentIndex;
            int entries = palette.Length;

            int firstColumn = Math.Max(0, -frame.X);
            int lastColumn = Math.Min(frame.Width, _width - frame.X);
            if (firstColumn >= lastColumn) return;
            int count = lastColumn - firstColumn;

            fixed (byte* pCanvas = _canvas, pIndices = _indices)
            fixed (uint* pPalette = palette)
            {
                uint* canvas32 = (uint*)pCanvas;

                if (!frame.Interlaced)
                {
                    for (int row = 0; row < frame.Height; row++)
                    {
                        int y = frame.Y + row;
                        if (y < 0 || y >= _height) continue;
                        DrawRow(pIndices + row * frame.Width + firstColumn,
                            canvas32 + y * _width + frame.X + firstColumn,
                            count, transparent, entries, pPalette);
                    }
                    return;
                }

                ReadOnlySpan<int> starts = stackalloc int[] { 0, 4, 2, 1 };
                ReadOnlySpan<int> steps = stackalloc int[] { 8, 8, 4, 2 };
                int srcRow = 0;
                for (int pass = 0; pass < 4; pass++)
                {
                    for (int row = starts[pass]; row < frame.Height; row += steps[pass], srcRow++)
                    {
                        int y = frame.Y + row;
                        if (y < 0 || y >= _height) continue;
                        DrawRow(pIndices + srcRow * frame.Width + firstColumn,
                            canvas32 + y * _width + frame.X + firstColumn,
                            count, transparent, entries, pPalette);
                    }
                }
            }
        }

        private static unsafe void DrawRow(byte* src, uint* dst, int count, int transparent, int entries, uint* palette)
        {
            if (transparent < 0)
            {
                for (int i = 0; i < count; i++)
                {
                    int color = src[i];
                    if (color < entries) dst[i] = palette[color];
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int color = src[i];
                    if (color != transparent && color < entries) dst[i] = palette[color];
                }
            }
        }

        private int ReadChunks(GifFrame frame)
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
                Log.Write(AppPaths.LogFile, $"gif no se pudo leer el frame: {ex.Message}");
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

    /// <summary>
    /// LZW de GIF: los sub-bloques son un flujo continuo de codigos de tamano variable.
    /// Escribe sin comprobar el limite en cada pixel (el buffer lleva 4096 bytes de sobra).
    /// </summary>
    private static unsafe bool DecodeLzw(byte[] data, int length, int minCodeSize, byte[] indices, int pixelCount,
        int[] prefix, byte[] suffix, byte[] stack)
    {
        if (minCodeSize < 1 || minCodeSize > 11) return false;

        int clear = 1 << minCodeSize;
        int end = clear + 1;
        int codeSize = minCodeSize + 1;
        int next = end + 1;
        int stackLen = stack.Length;

        fixed (byte* pData = data, pIndices = indices, pSuffix = suffix, pStack = stack)
        fixed (int* pPrefix = prefix)
        {
            for (int i = 0; i < clear; i++) pSuffix[i] = (byte)i;

            int bitBuffer = 0, bitCount = 0, position = 0;
            int output = 0;
            int old = -1;
            int first = 0;

            while (output < pixelCount)
            {
                while (bitCount < codeSize)
                {
                    if (position >= length) return output > 0;
                    bitBuffer |= pData[position++] << bitCount;
                    bitCount += 8;
                }

                int code = bitBuffer & ((1 << codeSize) - 1);
                bitBuffer >>= codeSize;
                bitCount -= codeSize;

                if (code == clear)
                {
                    codeSize = minCodeSize + 1;
                    next = end + 1;
                    old = -1;
                    continue;
                }
                if (code == end) break;

                if (old < 0)
                {
                    if (code >= clear) return false;
                    pIndices[output++] = pSuffix[code];
                    old = code;
                    first = code;
                    continue;
                }

                int inCode = code;
                int depth = 0;

                if (code >= next)
                {
                    pStack[depth++] = (byte)first;
                    code = old;
                }

                while (code >= clear)
                {
                    if (depth >= stackLen) return false;
                    pStack[depth++] = pSuffix[code];
                    code = pPrefix[code];
                }

                first = pSuffix[code];
                pStack[depth++] = (byte)first;

                while (depth > 0)
                    pIndices[output++] = pStack[--depth];

                if (next < 4096)
                {
                    pPrefix[next] = old;
                    pSuffix[next] = (byte)first;
                    next++;
                    if (next == (1 << codeSize) && codeSize < 12) codeSize++;
                }

                old = inCode;
            }

            return output > 0;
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
}

using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Fuente de frames bajo demanda: los pixeles se producen justo al dibujarlos y se reutilizan,
/// asi una animacion de 438 frames no ocupa mas RAM que la de 10 (plan §4.1, enfoque de motor de fondo).
/// </summary>
internal interface IFrameSource : IDisposable
{
    /// <summary>Frame listo para subir a la GPU. El array se reutiliza: hay que consumirlo antes de pedir otro.</summary>
    byte[] GetFrame(int index);

    /// <summary>true si GetFrame(index) ya lo tiene decodificado y no cuesta trabajo.</summary>
    bool HasFrame(int index);

    /// <summary>
    /// true si cualquier frame se puede decodificar por separado, sin componer los anteriores.
    /// Solo pasa cuando todos los frames pintan el lienzo entero: entonces el motor puede saltar
    /// frames para mantener la velocidad real cuando la maquina no llega a decodificar todos.
    /// </summary>
    bool CanSeek { get; }

    long RamBytes { get; }
}

internal sealed class DecodedAsset : IDisposable
{
    public required string Path { get; init; }
    public required string Format { get; init; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int FrameCount { get; set; }
    public List<int> Delays { get; } = new();

    /// <summary>
    /// Fabrica de decodificadores. Cada asset tiene uno solo (compartido por sus capas) porque los
    /// frames se componen en secuencia: dos cursores distintos obligaban a rebobinar en cada frame.
    /// </summary>
    internal Func<IFrameSource>? SourceFactory { get; set; }

    public bool Animated => FrameCount > 1;

    public double Fps
    {
        get
        {
            if (!Animated) return 0;
            var avg = Delays.Average();
            return avg <= 0 ? 10 : 1000.0 / avg;
        }
    }

    /// <summary>Coste de un decodificador de este asset: lienzo + frame de salida.</summary>
    public long RamBytes => (long)Width * Height * 4 * 2;

    public IFrameSource CreatePlayer() =>
        SourceFactory?.Invoke() ?? throw new InvalidOperationException("asset sin decodificador");

    public void Dispose()
    {
        SourceFactory = null;
        Delays.Clear();
    }
}

/// <summary>Tabla de premultiplicado (alfa, valor) -> valor premultiplicado: evita una multiplicacion por canal.</summary>
internal static class Premultiplied
{
    private static readonly byte[] Table = Build();

    private static byte[] Build()
    {
        var table = new byte[65536];
        for (int alpha = 0; alpha < 256; alpha++)
            for (int value = 0; value < 256; value++)
                table[(alpha << 8) | value] = (byte)((value * alpha + 127) / 255);
        return table;
    }

    public static byte Of(int alpha, int value) => Table[(alpha << 8) | value];
}

internal static class AssetLoader
{
    public static readonly string[] SupportedExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".apng" };

    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    public static DecodedAsset Load(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("No existe el archivo", path);

        var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var format = ext.TrimStart('.').ToUpperInvariant();

        // GDI+ entrega solo el primer frame de un .apng: ahi hace falta el decodificador propio.
        if (ext is ".png" or ".apng")
        {
            var apng = ApngDecoder.TryLoad(path, format);
            if (apng is not null) return apng;
        }

        // GDI+ reserva el GIF completo al abrirlo: con el decodificador propio solo se indexa.
        if (ext == ".gif")
        {
            var gif = GifDecoder.TryLoad(path, format);
            if (gif is not null) return gif;
        }

        return LoadWithGdi(path, format);
    }

    private static DecodedAsset LoadWithGdi(string path, string format)
    {
        var image = Image.FromFile(path);
        FrameDimension? dimension = null;
        int frameCount = 1;
        try
        {
            if (image.FrameDimensionsList.Length > 0)
            {
                dimension = new FrameDimension(image.FrameDimensionsList[0]);
                frameCount = image.GetFrameCount(dimension);
            }
        }
        catch
        {
            frameCount = 1;
        }

        var asset = new DecodedAsset
        {
            Path = path,
            Format = format,
            Width = image.Width,
            Height = image.Height,
            FrameCount = Math.Max(1, frameCount),
        };

        var delays = ReadDelays(image, asset.FrameCount);
        asset.Delays.AddRange(delays);
        image.Dispose();
        asset.SourceFactory = () => new GdiSource(Image.FromFile(path), dimension, asset.Width, asset.Height);

        Log.Write(AppPaths.LogFile,
            $"asset {System.IO.Path.GetFileName(path)} {asset.Width}x{asset.Height} nativo " +
            $"frames={asset.FrameCount} ram={asset.RamBytes / 1024}KB (al mostrar)");
        return asset;
    }

    /// <summary>Delays reales por frame (GIF puede tener delays irregulares: plan §4.1 punto 5).</summary>
    private static List<int> ReadDelays(Image image, int frameCount)
    {
        var result = new List<int>(frameCount);
        uint[]? centiseconds = null;
        try
        {
            const int FrameDelayTag = 0x5100;
            var item = image.GetPropertyItem(FrameDelayTag);
            if (item?.Value is not null && item.Value.Length >= 4)
            {
                int count = item.Value.Length / 4;
                centiseconds = new uint[count];
                Buffer.BlockCopy(item.Value, 0, centiseconds, 0, count * 4);
            }
        }
        catch
        {
            // PNG/JPG sin metadatos de delay: capa estatica
        }

        for (int i = 0; i < frameCount; i++)
        {
            int ms = 100;
            if (centiseconds is not null && centiseconds.Length > 0)
            {
                var cs = centiseconds[Math.Min(i, centiseconds.Length - 1)];
                ms = cs == 0 ? 100 : (int)(cs * 10);
            }
            result.Add(Math.Clamp(ms, 20, 10000));
        }
        return result;
    }

    /// <summary>GIF/JPG/PNG estatico: GDI+ compone el frame pedido y lo entrega premultiplicado (BGRA).</summary>
    private sealed class GdiSource : IFrameSource
    {
        private readonly Image _image;
        private readonly FrameDimension? _dimension;
        private readonly Bitmap _canvas;
        private readonly Graphics _graphics;
        private readonly byte[] _output;
        private readonly byte[] _row;
        private readonly object _gate = new();
        private readonly bool _animated;

        private int _lastIndex = -1;

        public GdiSource(Image image, FrameDimension? dimension, int width, int height)
        {
            _image = image;
            _dimension = dimension;
            _animated = dimension is not null && image.GetFrameCount(dimension) > 1;

            _canvas = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
            _graphics = Graphics.FromImage(_canvas);
            _graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceOver;
            _graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;

            _output = new byte[width * height * 4];
            _row = new byte[width * 4];
        }

        public long RamBytes => _output.LongLength + (long)_canvas.Width * _canvas.Height * 4 + _row.Length;

        public bool HasFrame(int index) => index == _lastIndex;

        // GDI+ compone cada frame por su cuenta al seleccionarlo.
        public bool CanSeek => true;

        public byte[] GetFrame(int index)
        {
            lock (_gate)
            {
                if (index == _lastIndex) return _output;

                if (_animated) _image.SelectActiveFrame(_dimension!, index);

                // GDI+ entrega cada frame ya compuesto: sin borrar el anterior se queda la estela.
                _graphics.Clear(Color.Transparent);
                _graphics.DrawImage(_image, new Rectangle(0, 0, _canvas.Width, _canvas.Height),
                    0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel);

                Extract();
                _lastIndex = index;
                return _output;
            }
        }

        private void Extract()
        {
            int width = _canvas.Width, height = _canvas.Height;
            var data = _canvas.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly,
                PixelFormat.Format32bppPArgb);
            try
            {
                for (int y = 0; y < height; y++)
                {
                    IntPtr row = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(row, _row, 0, _row.Length);
                    Buffer.BlockCopy(_row, 0, _output, y * width * 4, width * 4);
                }
            }
            finally
            {
                _canvas.UnlockBits(data);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _graphics.Dispose();
                _canvas.Dispose();
                _image.Dispose();
                _lastIndex = -1;
            }
        }
    }
}

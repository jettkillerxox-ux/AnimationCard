namespace AnimaCard.Shared;

/// <summary>Estado de una capa tal como lo publica el aplicador.</summary>
public sealed class LayerInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double Scale { get; set; } = 1.0;
    public double Opacity { get; set; } = 1.0;

    /// <summary>Multiplicador de velocidad: 1 = ritmo original del archivo.</summary>
    public double Speed { get; set; } = 1.0;
    public int FrameCount { get; set; }
    public double Fps { get; set; }
    public bool Visible { get; set; } = true;
    public bool Locked { get; set; }
    public bool ClickThrough { get; set; }
    public int Z { get; set; }
    public string Format { get; set; } = "";
}

public static class AppPaths
{
    public const string EngineExe = "AnimaCard.Engine.exe";
    public const string StudioExe = "AnimaCard.Studio.exe";

    public static string DataDir
    {
        get
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AnimaCard");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LayersFile => System.IO.Path.Combine(DataDir, "layers.json");
    public static string SettingsFile => System.IO.Path.Combine(DataDir, "settings.json");
    public static string LibraryFile => System.IO.Path.Combine(DataDir, "library.json");
    public static string LogFile => System.IO.Path.Combine(DataDir, "engine.log");
    public static string StudioLogFile => System.IO.Path.Combine(DataDir, "studio.log");

    public static string PreviewCacheDir
    {
        get
        {
            var dir = System.IO.Path.Combine(DataDir, "preview-cache");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Datos grandes (SteamCMD y contenido descargado): %LOCALAPPDATA%, nunca roaming.</summary>
    private static string LocalDir
    {
        get
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnimaCard");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SteamCmdDir
    {
        get
        {
            var dir = System.IO.Path.Combine(LocalDir, "steamcmd");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string WorkshopRootDir
    {
        get
        {
            var dir = System.IO.Path.Combine(LocalDir, "workshop");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string AnimCacheDir
    {
        get
        {
            var dir = System.IO.Path.Combine(LocalDir, "cache");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string WorkshopItemDir(string appId, string itemId) =>
        System.IO.Path.Combine(WorkshopRootDir, "steamapps", "workshop", "content", appId, itemId);
}

/// <summary>
/// Registro de diagnostico de una sola sesion: el archivo se limpia al iniciar y se recorta
/// solo si supera el limite, de modo que siempre contiene lo que acaba de ocurrir.
/// Nunca lanza: un fallo escribiendo el log no puede tumbar la aplicacion.
/// </summary>
public static class Log
{
    public const long MaxBytes = 1024 * 1024; // 1 MB por archivo

    private static readonly object Gate = new();

    /// <summary>Empieza un archivo limpio: descarta los errores de ejecuciones anteriores.</summary>
    public static void StartSession(string file, string app)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [INFO ] === {app} inicia sesion " +
                    $"(PID {Environment.ProcessId}, {Environment.OSVersion}) ==={Environment.NewLine}");
            }
            catch
            {
                // sin log no se puede hacer nada mas
            }
        }
    }

    public static void Write(string file, string message) => Append(file, "INFO ", message);

    public static void Warn(string file, string message) => Append(file, "WARN ", message);

    public static void Error(string file, string message, Exception? exception = null) =>
        Append(file, "ERROR", exception is null
            ? message
            : $"{message} :: {exception.GetType().Name}: {exception.Message}{Environment.NewLine}{exception.StackTrace}");

    private static void Append(string file, string level, string message)
    {
        lock (Gate)
        {
            try
            {
                string line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
                TrimIfNeeded(file, line.Length);
                File.AppendAllText(file, line);
            }
            catch
            {
                // el log nunca debe tumbar el proceso
            }
        }
    }

    private static void TrimIfNeeded(string file, int incomingBytes)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length + incomingBytes <= MaxBytes) return;

        File.WriteAllText(file,
            $"{DateTime.Now:HH:mm:ss.fff} [WARN ] registro recortado: supero {MaxBytes / 1024} KB, " +
            $"solo se conserva lo mas reciente{Environment.NewLine}");
    }
}

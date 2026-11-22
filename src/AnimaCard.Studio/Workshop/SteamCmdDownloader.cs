using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

internal sealed record DownloadProgress(double? Percent, string Message, long BytesOnDisk);

internal sealed record DownloadOutcome(bool Ok, string? AssetPath, string? Folder, string? Error);

/// <summary>
/// Descarga de la Workshop con SteamCMD anonimo (plan §13.2): bootstrap automatico del ZIP oficial,
/// cola serial de una sola instancia, progreso por stdout y cancelacion matando el PID registrado.
/// </summary>
internal sealed class SteamCmdDownloader
{
    private const string ZipUrl = "https://steamcdn-a.akamaihd.net/client/installer/steamcmd.zip";

    private static readonly Regex PercentTag = new(@"\[\s*(\d{1,3})%\s*\]", RegexOptions.Compiled);
    private static readonly Regex PercentProgress = new(@"progress:\s*([0-9]+(?:\.[0-9]+)?)", RegexOptions.Compiled);
    private static readonly Regex ItemIdRegex = new(@"^\d{1,20}$", RegexOptions.Compiled);

    private static readonly string[] AssetExtensions =
        { ".gif", ".apng", ".webp", ".png", ".jpg", ".jpeg", ".bmp" };

    private readonly SemaphoreSlim _queue = new(1, 1);
    private string? _steamCmd;

    public string? SteamCmdPath => _steamCmd;

    public async Task<DownloadOutcome> DownloadAsync(
        string appId, string itemId, IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        if (!ItemIdRegex.IsMatch(itemId))
            return new DownloadOutcome(false, null, null, "id de Workshop inválido");

        if (appId != WorkshopClient.AppId)
            return new DownloadOutcome(false, null, null,
                $"La Workshop {appId} exige una cuenta con licencia del juego. Solo la Workshop " +
                $"{WorkshopClient.AppId} permite descarga anónima; usa +login <usuario> en SteamCMD.");

        await _queue.WaitAsync(ct);
        try
        {
            var exe = await EnsureSteamCmdAsync(progress, ct);
            if (exe is null)
                return new DownloadOutcome(false, null, null, "no se pudo preparar SteamCMD");

            var target = AppPaths.WorkshopItemDir(appId, itemId);
            TryDeleteDirectory(target); // la cola es serial: refetch limpio sin residuos

            progress?.Report(new DownloadProgress(null, "Descargando de la Workshop…", 0));

            int lastPercent = -1;
            var outcome = await RunAsync(
                exe,
                new[]
                {
                    "+force_install_dir", AppPaths.WorkshopRootDir,
                    "+login", "anonymous",
                    "+workshop_download_item", appId, itemId,
                    "+quit",
                },
                TimeSpan.FromMinutes(30),
                TimeSpan.FromSeconds(120),
                line =>
                {
                    var match = PercentTag.Match(line);
                    if (!match.Success) match = PercentProgress.Match(line);
                    if (!match.Success) return;

                    var text = match.Groups[1].Value;
                    if (!double.TryParse(text, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var value)) return;

                    var percent = (int)Math.Clamp(value, 0, 100);
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    progress?.Report(new DownloadProgress(percent, $"Descargando… {percent}%", DirSize(target)));
                },
                ct);

            if (outcome.Cancelled)
                return new DownloadOutcome(false, null, null, "descarga cancelada");
            if (outcome.ExitCode is -3 or -4 || (outcome.ExitCode != 0 && outcome.Error is not null))
                return new DownloadOutcome(false, null, null, outcome.Error ?? "SteamCMD no respondió");

            var fatalLine = ExtractFatalError(outcome.Output);
            if (fatalLine is not null)
            {
                Log.Write(AppPaths.StudioLogFile, $"descarga {itemId} error fatal SteamCMD (exit={outcome.ExitCode}): {fatalLine}");
                return new DownloadOutcome(false, null, null, fatalLine);
            }

            var asset = FindAsset(target);
            if (asset is null)
            {
                var hint = outcome.Output.Contains("No match", StringComparison.OrdinalIgnoreCase)
                    ? "Steam rechazó la descarga: la app exige licencia o el item no existe."
                    : outcome.Output.Contains("Password Required", StringComparison.OrdinalIgnoreCase)
                        ? "Este item requiere cuenta de Steam con licencia del juego."
                        : "SteamCMD terminó sin dejar un archivo de animación.";
                Log.Write(AppPaths.StudioLogFile, $"descarga {itemId} sin asset. salida: {Tail(outcome.Output, 600)}");
                return new DownloadOutcome(false, null, null, hint);
            }

            Log.Write(AppPaths.StudioLogFile, $"descarga {itemId} ok: {asset} ({new FileInfo(asset).Length} bytes)");
            progress?.Report(new DownloadProgress(100, "Descarga completada", DirSize(target)));
            return new DownloadOutcome(true, asset, target, null);
        }
        catch (OperationCanceledException)
        {
            return new DownloadOutcome(false, null, null, "descarga cancelada");
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"descarga {itemId}: {ex}");
            return new DownloadOutcome(false, null, null, ex.Message);
        }
        finally
        {
            _queue.Release();
        }
    }

    // ---------- SteamCMD: localizar o instalar ----------

    private async Task<string?> EnsureSteamCmdAsync(IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        if (_steamCmd is not null && File.Exists(_steamCmd)) return _steamCmd;

        foreach (var candidate in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "steamcmd.exe"),
                     Path.Combine(AppPaths.SteamCmdDir, "steamcmd.exe"),
                 })
        {
            if (File.Exists(candidate))
            {
                _steamCmd = candidate;
                return candidate;
            }
        }

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                 .Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var onPath = Path.Combine(dir.Trim('"'), "steamcmd.exe");
                if (File.Exists(onPath))
                {
                    _steamCmd = onPath;
                    return onPath;
                }
            }
            catch
            {
                // rutas de PATH invalidas se ignoran
            }
        }

        progress?.Report(new DownloadProgress(null, "Descargando SteamCMD (solo la primera vez)…", 0));
        Directory.CreateDirectory(AppPaths.SteamCmdDir);

        var zip = Path.Combine(Path.GetTempPath(), "animacard-steamcmd.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        {
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "AnimaCard/0.1");
            var bytes = await http.GetByteArrayAsync(ZipUrl, ct);
            await File.WriteAllBytesAsync(zip, bytes, ct);
        }

        ZipFile.ExtractToDirectory(zip, AppPaths.SteamCmdDir, true);
        try { File.Delete(zip); } catch { }

        var exe = Path.Combine(AppPaths.SteamCmdDir, "steamcmd.exe");
        if (!File.Exists(exe))
        {
            Log.Write(AppPaths.StudioLogFile, "steamcmd.zip no contiene steamcmd.exe");
            return null;
        }

        progress?.Report(new DownloadProgress(null, "Preparando SteamCMD (la primera vez tarda un poco)…", 0));
        await RunAsync(exe, new[] { "+login", "anonymous", "+quit" },
            TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(4), null, ct);

        Log.Write(AppPaths.StudioLogFile, $"steamcmd listo en {exe}");
        _steamCmd = exe;
        return exe;
    }

    // ---------- ejecucion ----------

    private sealed record RunOutcome(int ExitCode, string Output, string? Error, bool Cancelled = false);

    private static async Task<RunOutcome> RunAsync(
        string exe, IReadOnlyList<string> arguments, TimeSpan maxDuration, TimeSpan idleTimeout,
        Action<string>? onLine, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppPaths.SteamCmdDir,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        var output = new StringBuilder();
        using var process = new Process { StartInfo = psi };
        long lastOutput = Environment.TickCount64;

        void Handle(string? line)
        {
            if (line is null) return;
            lastOutput = Environment.TickCount64;
            lock (output)
            {
                if (output.Length < 200_000) output.AppendLine(line);
            }
            onLine?.Invoke(line);
        }

        process.OutputDataReceived += (_, e) => Handle(e.Data);
        process.ErrorDataReceived += (_, e) => Handle(e.Data);

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new RunOutcome(-1, "", $"no se pudo iniciar SteamCMD: {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { process.StandardInput.Close(); } catch { }

        var started = Environment.TickCount64;
        while (!process.HasExited)
        {
            try
            {
                await Task.Delay(400, ct);
            }
            catch (OperationCanceledException)
            {
                KillTree(process);
                return new RunOutcome(-2, output.ToString(), "cancelado", Cancelled: true);
            }

            if (Environment.TickCount64 - lastOutput > (long)idleTimeout.TotalMilliseconds)
            {
                KillTree(process);
                return new RunOutcome(-3, output.ToString(), $"SteamCMD sin actividad ({idleTimeout.TotalSeconds:0} s)");
            }

            if (Environment.TickCount64 - started > (long)maxDuration.TotalMilliseconds)
            {
                KillTree(process);
                return new RunOutcome(-4, output.ToString(), "tiempo máximo de descarga excedido");
            }
        }

        try { process.WaitForExit(3000); } catch { }
        return new RunOutcome(process.ExitCode, output.ToString(), null);
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            // el proceso ya murio
        }
    }

    // ---------- post-descarga ----------

    private static string? FindAsset(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return null;

            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(path => AssetExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                .Select(path => (Path: path, Size: new FileInfo(path).Length))
                .Where(candidate => candidate.Size > 0)
                .OrderByDescending(candidate => FormatRank(candidate.Path))
                .ThenByDescending(candidate => candidate.Size)
                .Select(candidate => candidate.Path)
                .FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static int FormatRank(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gif" or ".apng" => 3,
        ".webp" or ".png" => 2,
        _ => 1,
    };

    private static long DirSize(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return 0;
            long total = 0;
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
            return total;
        }
        catch
        {
            return 0;
        }
    }

    private static void TryDeleteDirectory(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"no se pudo limpiar {folder}: {ex.Message}");
        }
    }

    private static string? ExtractFatalError(string output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            int idx = line.IndexOf("Fatal Error:", StringComparison.OrdinalIgnoreCase);
            if (idx >= 0) return line[(idx + "Fatal Error:".Length)..].Trim();
        }
        return null;
    }

    private static string Tail(string text, int length) =>
        text.Length <= length ? text : text[^length..];
}

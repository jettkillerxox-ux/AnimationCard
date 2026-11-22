using System.Text.Json;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

/// <summary>Item descargado y registrado en la biblioteca local (plan §13.2 post-descarga).</summary>
internal sealed class LibraryEntry
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string AppId { get; set; } = WorkshopClient.AppId;
    public string AssetPath { get; set; } = "";
    public string Folder { get; set; } = "";
    public string PreviewUrl { get; set; } = "";
    public long FileSize { get; set; }
    public long AddedAt { get; set; }
    public bool Hidden { get; set; }

    public string SizeText => FileSize <= 0
        ? "?"
        : FileSize >= 1024 * 1024 ? $"{FileSize / 1048576.0:0.#} MB" : $"{FileSize / 1024.0:0} KB";

    public string AddedText => AddedAt <= 0
        ? ""
        : DateTimeOffset.FromUnixTimeSeconds(AddedAt).LocalDateTime.ToString("yyyy-MM-dd");
}

/// <summary>Biblioteca local persistida en %APPDATA%\AnimaCard\library.json.</summary>
internal sealed class LocalLibrary
{
    private static readonly string[] AssetExtensions =
        { ".gif", ".apng", ".webp", ".png", ".jpg", ".jpeg", ".bmp" };

    /// <summary>
    /// Lista todas las animaciones/imágenes contenidas en la carpeta de un paquete descargado
    /// (por ejemplo paquetes como ZZZ1 que incluyen múltiples animaciones), ordenadas por formato y tamaño.
    /// </summary>
    public static IReadOnlyList<string> ListAssets(string? folder, string? fallbackAsset = null)
    {
        var results = new List<string>();
        try
        {
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
            {
                results.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Where(path => AssetExtensions.Contains(Path.GetExtension(path).ToLowerInvariant()))
                    .Select(path => (Path: path, Size: SafeFileSize(path)))
                    .Where(item => item.Size > 0)
                    .OrderByDescending(item => FormatRank(item.Path))
                    .ThenByDescending(item => item.Size)
                    .Select(item => item.Path));
            }
        }
        catch { }

        if (results.Count == 0 && !string.IsNullOrWhiteSpace(fallbackAsset) && File.Exists(fallbackAsset))
            results.Add(fallbackAsset);

        return results;
    }

    private static long SafeFileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static int FormatRank(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".apng" or ".gif" => 3,
        ".webp" or ".png" => 2,
        _ => 1,
    };

    private readonly List<LibraryEntry> _entries = new();
    private readonly object _gate = new();

    public LocalLibrary() => Load();

    public IReadOnlyList<LibraryEntry> All()
    {
        lock (_gate) return _entries.OrderByDescending(entry => entry.AddedAt).ToList();
    }

    public bool Contains(string id)
    {
        lock (_gate) return _entries.Any(entry => entry.Id == id);
    }

    public LibraryEntry? Find(string id)
    {
        lock (_gate) return _entries.FirstOrDefault(entry => entry.Id == id);
    }

    public void Upsert(LibraryEntry entry)
    {
        lock (_gate)
        {
            var existing = _entries.FirstOrDefault(e => e.Id == entry.Id);
            if (existing is not null)
            {
                entry.Hidden = existing.Hidden;
                _entries.Remove(existing);
            }
            _entries.Add(entry);
            Save();
        }
    }

    public bool SetHidden(string id, bool hidden, string? newFolder = null, string? newAssetPath = null)
    {
        lock (_gate)
        {
            var entry = _entries.FirstOrDefault(e => e.Id == id);
            if (entry is null) return false;
            entry.Hidden = hidden;
            if (newFolder is not null) entry.Folder = newFolder;
            if (newAssetPath is not null) entry.AssetPath = newAssetPath;
            Save();
            return true;
        }
    }

    public int HiddenCount()
    {
        lock (_gate) return _entries.Count(e => e.Hidden);
    }

    /// <summary>Quita de la biblioteca y, si se pide, borra la carpeta descargada.</summary>
    public bool Remove(string id, bool deleteFiles)
    {
        LibraryEntry? entry;
        lock (_gate)
        {
            entry = _entries.FirstOrDefault(existing => existing.Id == id);
            if (entry is null) return false;
            _entries.Remove(entry);
            Save();
        }

        if (!deleteFiles || string.IsNullOrWhiteSpace(entry.Folder)) return true;

        var root = AppPaths.WorkshopRootDir;
        if (!entry.Folder.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            Log.Write(AppPaths.StudioLogFile, $"no se borra fuera de la raiz de workshop: {entry.Folder}");
            return true;
        }

        try
        {
            if (Directory.Exists(entry.Folder)) Directory.Delete(entry.Folder, true);
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"no se pudo borrar {entry.Folder}: {ex.Message}");
        }
        return true;
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(AppPaths.LibraryFile)) return;
            var text = File.ReadAllText(AppPaths.LibraryFile);
            var entries = JsonSerializer.Deserialize<List<LibraryEntry>>(text, IpcJson.Options);
            if (entries is null) return;
            _entries.AddRange(entries.Where(entry => !string.IsNullOrWhiteSpace(entry.Id)));
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"library.json ilegible: {ex.Message}");
        }
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(AppPaths.LibraryFile,
                JsonSerializer.Serialize(_entries, IpcJson.Options));
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"no se pudo guardar library.json: {ex.Message}");
        }
    }
}

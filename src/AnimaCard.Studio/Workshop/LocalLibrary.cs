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
            _entries.RemoveAll(existing => existing.Id == entry.Id);
            _entries.Add(entry);
            Save();
        }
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

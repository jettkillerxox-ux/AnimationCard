using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnimaCard.Shared;

namespace AnimaCard.Studio.Workshop;

/// <summary>
/// Catalogo de la Workshop 3474900 sin API key ni cuenta (plan §13.1):
/// IDs desde el HTML de browse + metadatos por lotes con GetPublishedFileDetails.
/// </summary>
internal sealed class WorkshopClient : IDisposable
{
    public const string AppId = "3474900";

    private const string BrowseBase = "https://steamcommunity.com/workshop/browse/";
    private const string DetailsUrl = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36 AnimaCard/0.1";

    private static readonly Regex IdRegex =
        new(@"sharedfiles/filedetails/\?id=(\d{1,20})", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly TimeSpan PageCacheTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DetailCacheTtl = TimeSpan.FromHours(24);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(25) };
    private readonly SemaphoreSlim _throttle = new(1, 1);
    private readonly Dictionary<string, (DateTime At, List<string> Ids)> _pageCache = new();
    private readonly Dictionary<string, (DateTime At, WorkshopItem Item)> _detailCache = new();
    private readonly object _cacheLock = new();
    private DateTime _lastRequest = DateTime.MinValue;

    public WorkshopClient()
    {
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
    }

    /// <summary>Un item de la pagina de catalogo, con sus metadatos ya resueltos.</summary>
    public async Task<List<WorkshopItem>> BrowseAsync(string sort, int page, string? search, CancellationToken ct)
    {
        var cacheKey = $"{sort}|{page}|{search}";
        List<string>? ids = null;

        lock (_cacheLock)
        {
            if (_pageCache.TryGetValue(cacheKey, out var hit) && DateTime.UtcNow - hit.At < PageCacheTtl)
                ids = hit.Ids;
        }

        if (ids is null)
        {
            ids = await FetchIdsAsync(sort, page, search, ct);
            lock (_cacheLock) _pageCache[cacheKey] = (DateTime.UtcNow, ids);
        }

        return await GetDetailsAsync(ids, ct);
    }

    private async Task<List<string>> FetchIdsAsync(string sort, int page, string? search, CancellationToken ct)
    {
        var url = $"{BrowseBase}?appid={AppId}&browsesort={Uri.EscapeDataString(sort)}" +
                  $"&p={Math.Max(1, page)}&section=readytouseitems";
        if (!string.IsNullOrWhiteSpace(search))
            url += "&searchtext=" + Uri.EscapeDataString(search.Trim());

        await ThrottleAsync(ct);
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(ct);

        var seen = new HashSet<string>();
        var ids = new List<string>();
        foreach (Match match in IdRegex.Matches(html))
        {
            var id = match.Groups[1].Value;
            if (seen.Add(id)) ids.Add(id);
        }

        Log.Write(AppPaths.StudioLogFile, $"tienda browse sort={sort} p={page} ids={ids.Count}");
        return ids;
    }

    /// <summary>Metadatos en lotes de 50, con cache de 24 h.</summary>
    public async Task<List<WorkshopItem>> GetDetailsAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var resolved = new Dictionary<string, WorkshopItem>();
        var missing = new List<string>();

        lock (_cacheLock)
        {
            foreach (var id in ids)
            {
                if (_detailCache.TryGetValue(id, out var hit) && DateTime.UtcNow - hit.At < DetailCacheTtl)
                    resolved[id] = hit.Item;
                else
                    missing.Add(id);
            }
        }

        for (int offset = 0; offset < missing.Count; offset += 50)
        {
            var batch = missing.Skip(offset).Take(50).ToList();
            var fetched = await FetchDetailsAsync(batch, ct);
            lock (_cacheLock)
            {
                foreach (var item in fetched)
                {
                    _detailCache[item.Id] = (DateTime.UtcNow, item);
                    resolved[item.Id] = item;
                }
            }
        }

        var ordered = new List<WorkshopItem>(ids.Count);
        foreach (var id in ids)
            if (resolved.TryGetValue(id, out var item) && item.IsThisApp && !item.Banned)
                ordered.Add(item);
        return ordered;
    }

    private async Task<List<WorkshopItem>> FetchDetailsAsync(List<string> ids, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("itemcount", ids.Count.ToString()),
        };
        for (int i = 0; i < ids.Count; i++)
            form.Add(new($"publishedfileids[{i}]", ids[i]));

        await ThrottleAsync(ct);
        using var content = new FormUrlEncodedContent(form);
        using var response = await _http.PostAsync(DetailsUrl, content, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(ct);

        var items = new List<WorkshopItem>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("response", out var root) ||
            !root.TryGetProperty("publishedfiledetails", out var details))
            return items;

        foreach (var element in details.EnumerateArray())
        {
            var id = Str(element, "publishedfileid");
            if (string.IsNullOrEmpty(id)) continue;

            var consumerApp = Num(element, "consumer_app_id");
            var item = new WorkshopItem
            {
                Id = id,
                Title = Str(element, "title"),
                Description = Str(element, "description"),
                PreviewUrl = Str(element, "preview_url"),
                Tags = ReadTags(element),
                FileSize = Num(element, "file_size"),
                TimeCreated = Num(element, "time_created"),
                TimeUpdated = Num(element, "time_updated"),
                Views = (int)Num(element, "views"),
                Subscriptions = (int)Num(element, "subscriptions"),
                Banned = Num(element, "banned") == 1,
                IsThisApp = consumerApp == 0 || consumerApp.ToString() == AppId,
            };
            if (item.Title.Length == 0) item.Title = $"Item {id}";
            items.Add(item);
        }
        return items;
    }

    /// <summary>Descarga la miniatura a disco y devuelve la ruta local (cache en %APPDATA%).</summary>
    public async Task<string?> GetPreviewAsync(WorkshopItem item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.PreviewUrl)) return null;

        var local = Path.Combine(AppPaths.PreviewCacheDir, item.Id + ".img");
        if (File.Exists(local) && new FileInfo(local).Length > 0) return local;

        try
        {
            using var response = await _http.GetAsync(item.PreviewUrl, ct);
            if (!response.IsSuccessStatusCode) return null;

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0) return null;

            var temp = local + ".part";
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, local, true);
            return local;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write(AppPaths.StudioLogFile, $"preview {item.Id}: {ex.Message}");
            return null;
        }
    }

    private async Task ThrottleAsync(CancellationToken ct)
    {
        await _throttle.WaitAsync(ct);
        try
        {
            var wait = 400 - (int)(DateTime.UtcNow - _lastRequest).TotalMilliseconds;
            if (wait > 0) await Task.Delay(wait, ct);
            _lastRequest = DateTime.UtcNow;
        }
        finally
        {
            _throttle.Release();
        }
    }

    private static string Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long Num(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)) return number;
        if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var parsed)) return parsed;
        return 0;
    }

    private static string ReadTags(JsonElement element)
    {
        if (!element.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array) return "";
        var names = new List<string>();
        foreach (var tag in tags.EnumerateArray())
            if (tag.TryGetProperty("tag", out var name) && name.ValueKind == JsonValueKind.String)
                names.Add(name.GetString() ?? "");
        return string.Join(", ", names.Where(n => n.Length > 0));
    }

    public void Dispose()
    {
        _http.Dispose();
        _throttle.Dispose();
    }
}

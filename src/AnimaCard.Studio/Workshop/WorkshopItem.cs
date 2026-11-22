namespace AnimaCard.Studio.Workshop;

/// <summary>Un item de la Workshop tal como lo devuelve GetPublishedFileDetails (plan §13.1).</summary>
internal sealed class WorkshopItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string PreviewUrl { get; set; } = "";
    public string Tags { get; set; } = "";
    public long FileSize { get; set; }
    public long TimeCreated { get; set; }
    public long TimeUpdated { get; set; }
    public int Views { get; set; }
    public int Subscriptions { get; set; }
    public bool Banned { get; set; }

    /// <summary>Falso cuando el HTML de la pagina mezcla items de otras apps.</summary>
    public bool IsThisApp { get; set; } = true;

    public string SizeText => FileSize <= 0
        ? "tamaño desconocido"
        : FileSize >= 1024 * 1024 ? $"{FileSize / 1048576.0:0.#} MB" : $"{FileSize / 1024.0:0} KB";

    public string UpdatedText => TimeUpdated <= 0
        ? ""
        : DateTimeOffset.FromUnixTimeSeconds(TimeUpdated).LocalDateTime.ToString("yyyy-MM-dd");
}

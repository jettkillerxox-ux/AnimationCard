using System.Text.Json;
using System.Text.Json.Serialization;

namespace AnimaCard.Shared;

/// <summary>
/// Contrato IPC entre estudio (UI) y aplicador (overlay).
/// NDJSON: una linea = un mensaje. {v, requestId, type, payload}
/// </summary>
public static class IpcContract
{
    public const string PipeName = "animacard.v1";
    public const int Version = 1;

    // Estudio -> Aplicador
    public const string Ping = "ping";
    public const string ListLayers = "listLayers";
    public const string ApplyAsset = "applyAsset";
    public const string UpdateLayer = "updateLayer";
    public const string RemoveLayer = "removeLayer";
    public const string SetEngineVisible = "setEngineVisible";
    public const string SetEditorMode = "setEditorMode";
    public const string SetOverlayLevel = "setOverlayLevel";
    public const string SetTargetFps = "setTargetFps";

    // Aplicador -> Estudio (eventos, sin respuesta)
    public const string StateChanged = "stateChanged";
    public const string EditorModeChanged = "editorModeChanged";
    public const string LayerRemoved = "layerRemoved";
    public const string AssetMissing = "assetMissing";
}

public sealed class IpcRequest
{
    public int V { get; set; } = IpcContract.Version;
    public string RequestId { get; set; } = Guid.NewGuid().ToString("n");
    public string Type { get; set; } = "";
    public JsonElement? Payload { get; set; }
}

public sealed class IpcResponse
{
    public string RequestId { get; set; } = "";
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public object? Payload { get; set; }
}

public sealed class IpcEvent
{
    public string Type { get; set; } = "";
    public object? Payload { get; set; }
}

public sealed class ApplyAssetPayload
{
    public string Path { get; set; } = "";
}

public sealed class UpdateLayerPayload
{
    public string Id { get; set; } = "";
    public double? X { get; set; }
    public double? Y { get; set; }
    public double? Scale { get; set; }
    public double? Opacity { get; set; }

    /// <summary>Velocidad de reproduccion (1 = original). Se aplica a todas las capas del mismo archivo.</summary>
    public double? Speed { get; set; }
    public bool? Visible { get; set; }
    public bool? Locked { get; set; }
    public bool? ClickThrough { get; set; }
    public int? ZDelta { get; set; }
    public bool? FitToMonitor { get; set; }
    public bool? Remove { get; set; }
}

public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T? Deserialize<T>(string line) => JsonSerializer.Deserialize<T>(line, Options);
}

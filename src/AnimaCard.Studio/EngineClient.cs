using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AnimaCard.Shared;

namespace AnimaCard.Studio;

/// <summary>
/// Cliente del pipe del aplicador. Un unico hilo lee la conexion y reparte las respuestas
/// por requestId: dos lectores simultaneos (antes uno en segundo plano y otro en SendAsync)
/// dejaban la conexion muerta y por eso "no se aplicaba nada".
/// </summary>
internal sealed class EngineClient : IDisposable
{
    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcResponse>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private long _lastStartTicks;

    public event Action<IReadOnlyList<LayerInfo>>? LayersChanged;
    public event Action<string>? EngineMessage;
    public event Action<bool>? EditorModeChanged;

    public bool IsConnected { get; private set; }

    public async Task<bool> EnsureConnectedAsync()
    {
        if (IsConnected) return true;

        await _connectLock.WaitAsync();
        try
        {
            if (IsConnected) return true;
            if (await TryConnectAsync()) return true;

            StartEngine();
            for (int attempt = 0; attempt < 16; attempt++)
            {
                await Task.Delay(250);
                if (await TryConnectAsync()) return true;
            }
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task<bool> TryConnectAsync()
    {
        DropConnection();
        try
        {
            var pipe = new NamedPipeClientStream(".", IpcContract.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(1200, _cts.Token);

            var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };

            _pipe = pipe;
            _reader = reader;
            _writer = writer;
            IsConnected = true;
            _ = Task.Run(() => ReadLoopAsync(reader));
            Log.Write(AppPaths.StudioLogFile, "conectado al aplicador");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn(AppPaths.StudioLogFile, $"conexion fallida ({ex.GetType().Name}): {ex.Message}");
            DropConnection();
            return false;
        }
    }

    private void StartEngine()
    {
        // Evita lanzar un proceso por cada reintento de la interfaz.
        if (Environment.TickCount64 - Interlocked.Read(ref _lastStartTicks) < 3000) return;
        Interlocked.Exchange(ref _lastStartTicks, Environment.TickCount64);

        try
        {
            var exe = Path.Combine(AppContext.BaseDirectory, AppPaths.EngineExe);
            if (!File.Exists(exe))
            {
                Log.Error(AppPaths.StudioLogFile, $"aplicador no encontrado en {exe}");
                return;
            }
            Log.Write(AppPaths.StudioLogFile, $"lanzando el aplicador: {exe}");
            Process.Start(new ProcessStartInfo(exe, "--minimized") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.StudioLogFile, "no se pudo lanzar el aplicador", ex);
        }
    }

    private async Task ReadLoopAsync(StreamReader reader)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync(_cts.Token)) is not null)
            {
                HandleLine(line);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(AppPaths.StudioLogFile, "la conexion con el aplicador se corto mientras se leia", ex);
        }
        finally
        {
            if (ReferenceEquals(_reader, reader))
            {
                IsConnected = false;
                FailPending();
            }
        }
    }

    private void FailPending()
    {
        foreach (var id in _pending.Keys.ToList())
        {
            if (_pending.TryRemove(id, out var tcs))
                tcs.TrySetResult(new IpcResponse { Ok = false, Error = "conexion cerrada" });
        }
    }

    private void DropConnection()
    {
        IsConnected = false;
        lock (_gate)
        {
            _pipe?.Dispose();
            _pipe = null;
            _reader = null;
            _writer = null;
        }
    }

    private void HandleLine(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;

            if (root.TryGetProperty("requestId", out var requestId))
            {
                var id = requestId.GetString();
                if (id is not null && _pending.TryRemove(id, out var pending))
                {
                    pending.TrySetResult(root.Deserialize<IpcResponse>(IpcJson.Options) ?? new IpcResponse { Ok = false });
                    return;
                }
            }

            if (!root.TryGetProperty("type", out var typeElement)) return;
            var type = typeElement.GetString();

            if (type == IpcContract.StateChanged && root.TryGetProperty("payload", out var payload))
            {
                var layers = payload.Deserialize<List<LayerInfo>>(IpcJson.Options);
                if (layers is not null) LayersChanged?.Invoke(layers);
            }
            else if (type == IpcContract.EditorModeChanged && root.TryGetProperty("payload", out var editor))
            {
                bool enabled = editor.TryGetProperty("enabled", out var flag) && flag.GetBoolean();
                EditorModeChanged?.Invoke(enabled);
            }
            else if (type == IpcContract.AssetMissing)
            {
                EngineMessage?.Invoke("Un asset de la sesión anterior ya no existe en disco.");
            }
        }
        catch (Exception ex)
        {
            Log.Write(AppPaths.StudioLogFile, $"evento invalido: {ex.Message}");
        }
    }

    public async Task<IpcResponse> SendAsync(string type, object? payload = null, int timeoutMs = 5000)
    {
        if (!await EnsureConnectedAsync())
            return new IpcResponse { Ok = false, Error = "aplicador no disponible" };

        var request = new IpcRequest
        {
            Type = type,
            Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcJson.Options),
        };

        var pending = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.RequestId] = pending;

        try
        {
            lock (_gate)
            {
                if (_writer is null) return new IpcResponse { Ok = false, Error = "conexión cerrada" };
                _writer.WriteLine(IpcJson.Serialize(request));
            }

            var finished = await Task.WhenAny(pending.Task, Task.Delay(timeoutMs));
            if (finished == pending.Task) return await pending.Task;

            Log.Warn(AppPaths.StudioLogFile, $"{type}: sin respuesta del aplicador en {timeoutMs} ms");
            return new IpcResponse { Ok = false, Error = "tiempo de espera agotado" };
        }
        catch (Exception ex)
        {
            Log.Error(AppPaths.StudioLogFile, $"{type}: envio fallido", ex);
            IsConnected = false;
            return new IpcResponse { Ok = false, Error = ex.Message };
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        DropConnection();
        _cts.Dispose();
    }
}

using System.IO.Pipes;
using System.Text;
using AnimaCard.Shared;

namespace AnimaCard.Engine;

/// <summary>
/// Servidor del named pipe \\.\pipe\animacard.v1 (NDJSON). Varias instancias para que la
/// interfaz pueda reconectar aunque quede una conexion vieja a medio cerrar.
/// </summary>
internal sealed class PipeServer : IDisposable
{
    private readonly Func<IpcRequest, Task<IpcResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _writerGate = new();
    private readonly List<StreamWriter> _writers = new();

    public PipeServer(Func<IpcRequest, Task<IpcResponse>> handler) => _handler = handler;

    public void Start() => _ = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new NamedPipeServerStream(IpcContract.PipeName, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await pipe.WaitForConnectionAsync(_cts.Token);
                _ = Task.Run(() => HandleClientAsync(pipe));
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                Log.Write(AppPaths.LogFile, $"pipe accept: {ex.Message}");
                pipe?.Dispose();
                try { await Task.Delay(300, _cts.Token); } catch { break; }
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        var writer = new StreamWriter(pipe, new UTF8Encoding(false), 8192, leaveOpen: true) { AutoFlush = true };
        try
        {
            using (pipe)
            using (var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 8192, leaveOpen: true))
            {
                lock (_writerGate) _writers.Add(writer);
                Log.Write(AppPaths.LogFile, "interfaz conectada");

                string? line;
                while (!_cts.IsCancellationRequested && (line = await reader.ReadLineAsync(_cts.Token)) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    IpcResponse response;
                    try
                    {
                        var request = IpcJson.Deserialize<IpcRequest>(line);
                        if (request is null || string.IsNullOrEmpty(request.Type))
                        {
                            response = new IpcResponse { Ok = false, Error = "mensaje invalido" };
                        }
                        else
                        {
                            response = await _handler(request);
                            response.RequestId = request.RequestId;
                        }
                    }
                    catch (Exception ex)
                    {
                        response = new IpcResponse { Ok = false, Error = ex.Message };
                    }

                    await writer.WriteLineAsync(IpcJson.Serialize(response));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write(AppPaths.LogFile, $"pipe client: {ex.Message}");
        }
        finally
        {
            lock (_writerGate) _writers.Remove(writer);
            try { writer.Dispose(); } catch { /* la conexion ya estaba cerrada */ }
            Log.Write(AppPaths.LogFile, "interfaz desconectada");
        }
    }

    public void Push(string type, object? payload)
    {
        lock (_writerGate)
        {
            if (_writers.Count == 0) return;
            var line = IpcJson.Serialize(new IpcEvent { Type = type, Payload = payload });
            foreach (var writer in _writers.ToList())
            {
                try
                {
                    writer.WriteLine(line);
                }
                catch (Exception ex)
                {
                    Log.Write(AppPaths.LogFile, $"pipe push: {ex.Message}");
                    _writers.Remove(writer);
                }
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_writerGate)
        {
            foreach (var writer in _writers)
            {
                try { writer.Dispose(); } catch { /* nada que liberar */ }
            }
            _writers.Clear();
        }
        _cts.Dispose();
    }
}

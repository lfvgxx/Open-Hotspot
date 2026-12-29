// Servidor IPC sobre named pipe (lado servicio). Ver IpcProtocol para el
// formato y la lista de métodos; este archivo es el transporte seguro:
//
//  - ACL del pipe: SYSTEM y Administradores con control total, y el usuario
//    interactivo local (SID S-1-5-4, "Interactive") con lectura/escritura.
//    Nadie más puede conectar: ni otros usuarios sin sesión interactiva, ni
//    procesos de red (el pipe es local). En un PC de un solo usuario, que es
//    el caso de Open Hotspot, esto significa "Leo en su sesión puede
//    controlar su hotspot sin elevar; el resto no". Matiz honesto: si hay
//    varias sesiones interactivas a la vez (cambio rápido de usuario),
//    cualquiera de ellas puede controlar el hotspot; es el compromiso para
//    que la ACL no quede atada a un usuario concreto que puede no haber
//    iniciado sesión aún cuando el servicio arranca con Windows.
//  - Líneas acotadas: petición > 64 KiB -> error MessageTooLarge y cierre.
//    Sin esto, un cliente local podría hacer crecer la memoria sin límite
//    mandando una "línea" infinita.
//  - Método desconocido / JSON inválido / params inválidos -> error con
//    código estable, sin tumbar la conexión ni el servidor.
//  - Logs sin secretos: se registra método, duración y código de error,
//    NUNCA parámetros ni resultados (getSettings/saveSettings llevan la
//    clave Wi-Fi). El éxito solo se registra en métodos que cambian
//    estado (IpcProtocol.ShouldLogSuccess) y no hay líneas de
//    conectado/desconectado: el refresco de la app cada 1 s generaba
//    8-12 líneas IPC por segundo que tapaban el log (2026-12-28).
//  - Concurrencia: varias conexiones a la vez (status responde mientras un
//    start tarda en otra conexión); el motor serializa start/stop.

using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenHotspot.Core;

/// <summary>
/// Quien implementa los métodos IPC (el servicio). Devuelve el objeto que se
/// serializará como "result", o lanza HotspotException con código y mensaje
/// en español para responder ok=false.
/// </summary>
public interface IHotspotIpcHandler
{
    Task<object?> HandleAsync(
        string method, JsonElement? parameters, CancellationToken cancellationToken);
}

public sealed class HotspotIpcServer : IDisposable
{
    private const int MaxServerInstances = 8;

    private readonly IHotspotIpcHandler _handler;
    private readonly HotspotLogger _log;
    private readonly string _pipeName;
    private CancellationTokenSource? _shutdownCts;
    private Task? _acceptLoop;
    // Conexiones en curso, para esperarlas (acotado) al parar: sin
    // esto un saveSettings en vuelo podía aplicar tras el Dispose
    // del motor.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Task, byte>
        _connections = new();
    private long _lastAcceptWarnTicks;
    private bool _disposed;

    public HotspotIpcServer(IHotspotIpcHandler handler, HotspotLogger? logger = null)
        : this(handler, IpcProtocol.PipeName, logger)
    {
    }

    internal HotspotIpcServer(
        IHotspotIpcHandler handler, string pipeName, HotspotLogger? logger)
    {
        _handler = handler;
        _pipeName = pipeName;
        _log = logger ?? new HotspotLogger();
    }

    /// <summary>Empieza a aceptar conexiones en segundo plano.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_acceptLoop is not null)
            return;

        _shutdownCts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
        _log.Info(
            $"Servidor IPC escuchando en \\\\.\\pipe\\{_pipeName} " +
            $"(protocolo v{IpcProtocol.ProtocolVersion}, ACL: SYSTEM + " +
            "Administradores + usuario interactivo local).");
    }

    /// <summary>Deja de aceptar conexiones y espera a que el bucle salga.</summary>
    public async Task StopAsync()
    {
        if (_shutdownCts is null)
            return;

        _shutdownCts.Cancel();
        Task[] connections = _connections.Keys.ToArray();
        if (connections.Length > 0)
        {
            try
            {
                await Task.WhenAll(connections)
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is TimeoutException or OperationCanceledException)
            {
                _log.Warn(
                    "IPC: conexiones en curso no terminaron en 5 s; se sigue.");
            }
        }
        if (_acceptLoop is not null)
        {
            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                _log.Warn("El servidor IPC no terminó de parar en 5 s; se sigue.");
            }
        }
        _acceptLoop = null;
        _shutdownCts.Dispose();
        _shutdownCts = null;
        _log.Info("Servidor IPC detenido.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { StopAsync().Wait(TimeSpan.FromSeconds(6)); }
        catch { /* best-effort en Dispose */ }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = CreatePipeInstance();
                await pipe.WaitForConnectionAsync(cancellationToken)
                    .ConfigureAwait(false);

                NamedPipeServerStream connected = pipe;
                pipe = null;
                Task handler = Task.Run(
                    () => HandleConnectionAsync(connected, cancellationToken),
                    CancellationToken.None);
                _connections[handler] = 0;
                _ = handler.ContinueWith(
                    t => _connections.TryRemove(t, out _),
                    TaskScheduler.Default);
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (IOException ex)
            {
                // Todas las instancias ocupadas u otro proceso tiene el
                // nombre: esperar un poco y reintentar, sin matar el servicio.
                pipe?.Dispose();
                long nowTicks = DateTimeOffset.UtcNow.Ticks;
                long last = Interlocked.Read(ref _lastAcceptWarnTicks);
                if (nowTicks - last > TimeSpan.FromMinutes(1).Ticks
                    && Interlocked.CompareExchange(
                        ref _lastAcceptWarnTicks, nowTicks, last) == last)
                {
                    _log.Warn(
                        $"IPC: no se pudo crear instancia del pipe: {ex.Message} " +
                        "(aviso limitado a uno por minuto).");
                }
                try { await Task.Delay(500, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _log.Error("IPC: fallo inesperado aceptando conexiones.", ex);
                try { await Task.Delay(500, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private NamedPipeServerStream CreatePipeInstance()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // Usuario con sesión interactiva local (quien está delante del PC).
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            _pipeName,
            PipeDirection.InOut,
            MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 16 * 1024,
            outBufferSize: 16 * 1024,
            pipeSecurity: security);
    }

    private async Task HandleConnectionAsync(
        NamedPipeServerStream pipe, CancellationToken shutdownToken)
    {
        int clientPid = TryGetClientProcessId(pipe);
        var reader = new BoundedLineReader(pipe);
        // Sin línea de conectado/desconectado: una conexión por llamada
        // y refresco de la app cada 1 s = ruido que tapa el log. El PID
        // sigue saliendo en los avisos/errores de esta conexión.
        try
        {
            while (pipe.IsConnected && !shutdownToken.IsCancellationRequested)
            {
                // Timeout de lectura por línea: 8 clientes ociosos que
                // conectan y no envían agotaban las instancias del
                // pipe y bloqueaban el control indefinidamente.
                using var readCts = CancellationTokenSource
                    .CreateLinkedTokenSource(shutdownToken);
                readCts.CancelAfter(TimeSpan.FromSeconds(30));
                BoundedLineReader.Result line;
                try
                {
                    line = await reader.ReadLineAsync(
                        IpcProtocol.MaxRequestBytes, readCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (!shutdownToken.IsCancellationRequested)
                {
                    _log.Warn(
                        $"IPC: cliente PID {clientPid} sin enviar una " +
                        "petición completa en 30 s; se cierra su conexión.");
                    break;
                }

                if (line.Status == BoundedLineReader.Status.EndOfStream)
                    break;

                if (line.Status == BoundedLineReader.Status.TooLarge)
                {
                    await WriteResponseAsync(pipe, ErrorResponse(
                        id: null,
                        "MessageTooLarge",
                        $"La petición supera el tamaño máximo de " +
                        $"{IpcProtocol.MaxRequestBytes / 1024} KiB y se ha rechazado."),
                        shutdownToken).ConfigureAwait(false);
                    break; // tras un mensaje gigante no se sigue en esta conexión
                }

                string response = await DispatchAsync(line.Text!, shutdownToken)
                    .ConfigureAwait(false);
                await WriteResponseAsync(pipe, response, shutdownToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Parada del servicio.
        }
        catch (IOException)
        {
            // El cliente se desconectó a mitad; normal si la app se cierra.
        }
        catch (Exception ex)
        {
            _log.Error($"IPC: fallo atendiendo al cliente PID {clientPid}.", ex);
        }
        finally
        {
            pipe.Dispose();
        }
    }

    private async Task<string> DispatchAsync(string requestJson, CancellationToken ct)
    {
        JsonNode? id = null;
        string method = "(sin método)";
        var stopwatch = Stopwatch.StartNew();
        try
        {
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(requestJson);
            }
            catch (JsonException)
            {
                return ErrorResponse(null, "InvalidRequest",
                    "La petición no es JSON válido. Envía una línea JSON con " +
                    "{\"id\":...,\"method\":\"status\",\"params\":{...}}.");
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    return ErrorResponse(null, "InvalidRequest",
                        "La petición debe ser un objeto JSON con \"method\".");
                }

                if (root.TryGetProperty("id", out JsonElement idElement)
                    && idElement.ValueKind is JsonValueKind.String
                        or JsonValueKind.Number)
                {
                    id = JsonNode.Parse(idElement.GetRawText());
                }

                if (!root.TryGetProperty("method", out JsonElement methodElement)
                    || methodElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(methodElement.GetString()))
                {
                    return ErrorResponse(id, "InvalidRequest",
                        "Falta el campo \"method\" (texto) en la petición IPC.");
                }

                method = methodElement.GetString()!;
                if (!IpcProtocol.Methods.Contains(method))
                {
                    return ErrorResponse(id, "UnknownMethod",
                        $"Método IPC desconocido: «{method}». Métodos de la " +
                        $"versión {IpcProtocol.ProtocolVersion}: " +
                        string.Join(", ", IpcProtocol.Methods.Order()) + ".");
                }

                JsonElement? parameters = null;
                if (root.TryGetProperty("params", out JsonElement paramsElement)
                    && paramsElement.ValueKind != JsonValueKind.Null)
                {
                    if (paramsElement.ValueKind != JsonValueKind.Object)
                    {
                        return ErrorResponse(id, "InvalidParams",
                            "El campo \"params\" debe ser un objeto JSON.");
                    }
                    // Clonar: el JsonDocument se libera al salir.
                    parameters = paramsElement.Clone();
                }

                object? result = await _handler
                    .HandleAsync(method, parameters, ct)
                    .ConfigureAwait(false);

                var response = new JsonObject
                {
                    ["id"] = id?.DeepClone(),
                    ["ok"] = true,
                    ["result"] = result is null
                        ? null
                        : JsonSerializer.SerializeToNode(
                            result, result.GetType(), IpcProtocol.JsonOptions),
                };
                string json = response.ToJsonString(IpcProtocol.JsonOptions);
                if (Encoding.UTF8.GetByteCount(json) > IpcProtocol.MaxResponseBytes)
                {
                    _log.Warn(
                        $"IPC {method}: respuesta de más de " +
                        $"{IpcProtocol.MaxResponseBytes / 1024} KiB rechazada.");
                    return ErrorResponse(id, "ResponseTooLarge",
                        "La respuesta es demasiado grande para el protocolo IPC.");
                }

                if (IpcProtocol.ShouldLogSuccess(method))
                {
                    _log.Info(
                        $"IPC {method}: ok en {stopwatch.ElapsedMilliseconds} ms.");
                }
                return json;
            }
        }
        catch (HotspotException ex)
        {
            _log.Warn(
                $"IPC {method}: error [{ex.Code}] en " +
                $"{stopwatch.ElapsedMilliseconds} ms.");
            return ErrorResponse(id, ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Detalle al log del servicio, mensaje genérico al cliente.
            _log.Error($"IPC {method}: error interno.", ex);
            return ErrorResponse(id, "InternalError",
                "El servicio Open Hotspot tuvo un error interno atendiendo la " +
                "petición. Revisa el registro en " +
                "%ProgramData%\\OpenHotspot\\logs y vuelve a intentarlo.");
        }
    }

    private static string ErrorResponse(JsonNode? id, string code, string message)
    {
        var response = new JsonObject
        {
            ["id"] = id?.DeepClone(),
            ["ok"] = false,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };
        return response.ToJsonString(IpcProtocol.JsonOptions);
    }

    private static async Task WriteResponseAsync(
        NamedPipeServerStream pipe, string json, CancellationToken ct)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json + "\n");
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
        await pipe.FlushAsync(ct).ConfigureAwait(false);
    }

    private static int TryGetClientProcessId(NamedPipeServerStream pipe)
    {
        try
        {
            if (OperatingSystem.IsWindows()
                && GetNamedPipeClientProcessId(
                    pipe.SafePipeHandle.DangerousGetHandle(), out uint pid))
            {
                return (int)pid;
            }
        }
        catch
        {
            // Solo es para el log.
        }
        return -1;
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);
}

/// <summary>
/// Lector de líneas con límite duro de bytes, compartido por servidor y
/// cliente IPC. Lee en bloques con búfer propio (una instancia por
/// conexión, para no perder bytes tras el salto de línea) y aplica el
/// límite antes de asignar memoria sin control.
/// </summary>
internal sealed class BoundedLineReader
{
    public enum Status
    {
        Line,
        EndOfStream,
        TooLarge,
    }

    public readonly record struct Result(Status Status, string? Text);

    private readonly Stream _stream;
    private readonly byte[] _chunk = new byte[8192];
    private int _chunkPos;
    private int _chunkLength;

    public BoundedLineReader(Stream stream)
    {
        _stream = stream;
    }

    public async Task<Result> ReadLineAsync(
        int maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>(256);
        while (true)
        {
            if (_chunkPos >= _chunkLength)
            {
                _chunkLength = await _stream
                    .ReadAsync(_chunk.AsMemory(), cancellationToken)
                    .ConfigureAwait(false);
                _chunkPos = 0;
                if (_chunkLength == 0)
                {
                    return buffer.Count == 0
                        ? new Result(Status.EndOfStream, null)
                        : new Result(Status.Line, Decode(buffer));
                }
            }

            int newline = Array.IndexOf(
                _chunk, (byte)'\n', _chunkPos, _chunkLength - _chunkPos);
            int takeUntil = newline >= 0 ? newline : _chunkLength;
            int count = takeUntil - _chunkPos;
            if (buffer.Count + count > maxBytes)
                return new Result(Status.TooLarge, null);

            for (int i = 0; i < count; i++)
                buffer.Add(_chunk[_chunkPos + i]);
            _chunkPos = takeUntil;

            if (newline >= 0)
            {
                _chunkPos++; // consumir el '\n'
                return new Result(Status.Line, Decode(buffer));
            }
        }
    }

    private static string Decode(List<byte> buffer)
    {
        // Tolerar CRLF.
        if (buffer.Count > 0 && buffer[^1] == (byte)'\r')
            buffer.RemoveAt(buffer.Count - 1);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

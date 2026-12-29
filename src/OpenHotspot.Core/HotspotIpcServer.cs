// Servidor IPC sobre named pipe (lado servicio). Ver IpcProtocol para el
// formato y la lista de métodos; este archivo es el transporte seguro:
//
//  - ACL del pipe: SYSTEM y Administradores con control total, y el usuario
//    interactivo local (SID S-1-5-4, "Interactive") con lectura/escritura
//    para poder conectar. Conectar no es autorizar (A-02): cada conexión
//    se autentica impersonando al cliente (SID + sesión + elevación) y
//    cada método se autoriza con SecurityPolicy: solo el propietario
//    registrado (OwnerSidStore), un administrador elevado o SYSTEM pueden
//    (el cliente debe conceder TokenImpersonationLevel.Impersonation al
//    conectar; con el None por defecto de .NET el token impersonado es
//    anonimo y ni propietario ni administrador se reconocen)
//    controlar el hotspot o ver la clave Wi-Fi; otro usuario interactivo
//    solo puede hacer ping. Así el cambio rápido de usuario ya no da el
//    control a cualquier sesión.
//  - La primera instancia se crea con FILE_FLAG_FIRST_PIPE_INSTANCE: si
//    otro proceso ya ocupó el nombre del pipe, el servicio no se suma a
//    su pipe (fail-closed) y lo registra; el cliente además verifica que
//    quien atiende es el PID del servicio (A-03/M-03).
//  - Límites anti-DoS: 8 instancias, máximo 4 conexiones por SID, 30 s
//    por línea, 10 s por escritura, 15 min y 1000 peticiones por conexión.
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
        string method, JsonElement? parameters, IpcCallerContext caller,
        CancellationToken cancellationToken);
}

public sealed class HotspotIpcServer : IDisposable, IAsyncDisposable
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
    // Handler -> su pipe, para poder cerrar los pipes si un handler
    // no termina dentro del deadline de parada (M-09). El registro
    // y la foto de parada se sincronizan con _connectionsGate: el
    // accept loop no puede registrar tras la foto.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<
        Task, NamedPipeServerStream> _connections = new();
    private readonly object _connectionsGate = new();
    private readonly object _stopGate = new();
    private Task? _stopTask;
    private volatile bool _stopping;
    private long _lastAcceptWarnTicks;
    // Fallos seguidos creando/aceptando instancias del pipe, para
    // backoff creciente y log sin spam (regresion fase 2: el mismo
    // EntryPointNotFoundException cada 0,5 s inundaba el log).
    private int _acceptFailures;
    private bool _disposed;
    private bool _firstInstanceCreated;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int>
        _connectionsBySid = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxConnectionsPerSid = 4;
    private const int MaxRequestsPerConnection = 1000;
    private static readonly TimeSpan MaxConnectionDuration =
        TimeSpan.FromMinutes(15);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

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
        if (_stopping)
            throw new InvalidOperationException(
                "El servidor IPC ya se está parando; no se puede reiniciar.");
        if (_acceptLoop is not null)
            return;

        _shutdownCts = new CancellationTokenSource();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token));
        _log.Info(
            $"Servidor IPC escuchando en \\\\.\\pipe\\{_pipeName} " +
            $"(protocolo v{IpcProtocol.ProtocolVersion}, ACL: SYSTEM + " +
            "Administradores + usuario interactivo local).");
    }

    /// <summary>
    /// Parada single-flight (M-09): deja de aceptar al instante,
    /// cancela los handlers (su token enlaza el de apagado), los
    /// espera hasta el deadline global y, si alguno sigue, cierra
    /// su pipe para desbloquearlo y espera un margen final. El CTS
    /// de apagado se dispone solo cuando accept loop y handlers
    /// terminaron. El token del llamante acota su espera sin
    /// cancelar la parada compartida.
    /// </summary>
    public async Task StopAsync(
        CancellationToken cancellationToken = default,
        TimeSpan? deadline = null)
    {
        Task stopTask;
        lock (_stopGate)
        {
            if (_stopTask is { } pending)
            {
                stopTask = pending;
            }
            else
            {
                _stopping = true;
                stopTask = StopCoreAsync(
                    deadline ?? TimeSpan.FromSeconds(20));
                _stopTask = stopTask;
            }
        }
        await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopCoreAsync(TimeSpan deadline)
    {
        using var budget = new CancellationTokenSource(deadline);
        CancellationTokenSource? shutdownCts = _shutdownCts;
        bool allFinished = true;
        // 1) Dejar de aceptar y cancelar handlers en vuelo.
        try { shutdownCts?.Cancel(); } catch { /* best-effort */ }

        // 2) Accept loop fuera antes de la foto de conexiones: con
        // _stopping ya puesto no registra handlers nuevos.
        if (_acceptLoop is { } acceptLoop)
        {
            try
            {
                await acceptLoop.WaitAsync(budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                allFinished = false;
                _log.Warn(
                    "IPC: el bucle de aceptación no salió dentro del " +
                    "deadline de parada; se sigue con los handlers.");
            }
            catch (Exception ex)
            {
                _log.Error("IPC: falló el bucle de aceptación al parar.", ex);
            }
            _acceptLoop = null;
        }

        // 3) Esperar handlers hasta agotar el presupuesto; después
        // cerrar sus pipes (desbloquea lecturas/escrituras) y dar un
        // margen final corto. Un handler start cancelado revierte el
        // arranque del motor antes de retornar.
        Task[] handlers;
        lock (_connectionsGate)
            handlers = _connections.Keys.ToArray();
        if (handlers.Length > 0)
        {
            try
            {
                await Task.WhenAll(handlers).WaitAsync(budget.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _log.Warn(
                    $"IPC: {handlers.Count(h => !h.IsCompleted)} " +
                    "handler(s) no terminaron dentro del deadline de " +
                    "parada; se cierran sus pipes.");
                foreach (NamedPipeServerStream pipe in
                         _connections.Values.ToArray())
                {
                    try { pipe.Dispose(); } catch { /* best-effort */ }
                }
                try
                {
                    await Task.WhenAll(handlers)
                        .WaitAsync(TimeSpan.FromSeconds(5))
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (
                    ex is TimeoutException or OperationCanceledException)
                {
                    allFinished = false;
                    _log.Warn(
                        "IPC: algún handler sigue vivo tras cerrar su " +
                        "pipe; el proceso sale igualmente y su trabajo " +
                        "queda registrado en el log del motor.");
                }
            }
            catch (Exception ex)
            {
                _log.Error("IPC: falló un handler durante la parada.", ex);
            }
        }

        // 4) Solo ahora se dispone el CTS, y solo si accept loop y
        // handlers terminaron: si alguno sigue vivo puede registrar
        // en su token enlazado y disponerlo lanzaría
        // ObjectDisposedException dentro del handler (M-09). En ese
        // caso se deja al GC, ya cancelado.
        if (allFinished)
            shutdownCts?.Dispose();
        if (ReferenceEquals(_shutdownCts, shutdownCts))
            _shutdownCts = null;
        _log.Info("Servidor IPC detenido.");
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            if (!StopAsync().Wait(TimeSpan.FromSeconds(25)))
                _log.Warn(
                    "IPC Dispose: la parada no terminó en 25 s; sigue " +
                    "en segundo plano.");
        }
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
                _acceptFailures = 0;

                NamedPipeServerStream connected = pipe;
                pipe = null;
                lock (_connectionsGate)
                {
                    if (_stopping)
                    {
                        // Parada en curso: no registrar handlers tras
                        // la foto de StopCoreAsync (M-09).
                        connected.Dispose();
                        break;
                    }
                    Task handler = Task.Run(
                        () => HandleConnectionAsync(
                            connected, cancellationToken),
                        CancellationToken.None);
                    _connections[handler] = connected;
                    _ = handler.ContinueWith(
                        t => _connections.TryRemove(t, out _),
                        TaskScheduler.Default);
                }
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                // Todas las instancias ocupadas, otro proceso tiene el
                // nombre o un fallo permanente (p. ej. P/Invoke mal
                // declarado): reintentar sin matar el servicio, pero
                // con backoff creciente y sin inundar el log con el
                // mismo error cada 0,5 s. El primer fallo se registra
                // completo; los siguientes, un resumen por minuto.
                pipe?.Dispose();
                _acceptFailures++;
                long nowTicks = DateTimeOffset.UtcNow.Ticks;
                long last = Interlocked.Read(ref _lastAcceptWarnTicks);
                if (_acceptFailures == 1)
                {
                    Interlocked.Exchange(ref _lastAcceptWarnTicks, nowTicks);
                    _log.Error(
                        "IPC: fallo aceptando conexiones; el canal de " +
                        "control no responde hasta que se resuelva. Se " +
                        "reintenta con espera creciente.", ex);
                }
                else if (nowTicks - last > TimeSpan.FromMinutes(1).Ticks
                    && Interlocked.CompareExchange(
                        ref _lastAcceptWarnTicks, nowTicks, last) == last)
                {
                    _log.Warn(
                        $"IPC: sigue sin poder aceptar conexiones " +
                        $"({_acceptFailures} fallos seguidos, ultimo: " +
                        $"{ex.GetType().Name}: {ex.Message}). Resumen " +
                        "limitado a uno por minuto.");
                }
                // IOException (instancias ocupadas/nombre en uso) suele
                // ser transitorio: tope corto. El resto puede ser
                // permanente: tope de 30 s para no quemar CPU ni log.
                int capMs = ex is IOException ? 2_000 : 30_000;
                int delayMs = (int)Math.Min(
                    capMs, 500d * Math.Pow(2, Math.Min(_acceptFailures - 1, 6)));
                try { await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false); }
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
        // Usuario con sesión interactiva local: puede conectar, pero la
        // autorización por método decide qué puede hacer (ver cabecera).
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        if (!_firstInstanceCreated && OperatingSystem.IsWindows())
        {
            NamedPipeServerStream first = CreateFirstPipeInstance(security);
            _firstInstanceCreated = true;
            return first;
        }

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

    /// <summary>
    /// Primera instancia con FILE_FLAG_FIRST_PIPE_INSTANCE vía
    /// CreateNamedPipeW: si el nombre ya lo ocupó otro proceso, falla
    /// (ERROR_ACCESS_DENIED) en vez de sumarse a un pipe ajeno que
    /// podría cosechar la clave Wi-Fi de un saveSettings.
    /// </summary>
    private NamedPipeServerStream CreateFirstPipeInstance(PipeSecurity security)
    {
        byte[] descriptor = security.GetSecurityDescriptorBinaryForm();
        IntPtr descriptorPtr = Marshal.AllocHGlobal(descriptor.Length);
        try
        {
            Marshal.Copy(descriptor, 0, descriptorPtr, descriptor.Length);
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptorPtr,
                InheritHandle = false,
            };
            const uint pipeAccessDuplex = 0x00000003;
            const uint fileFlagFirstPipeInstance = 0x00080000;
            const uint fileFlagOverlapped = 0x40000000;
            const uint pipeTypeByte = 0x00000000;
            const uint pipeReadModeByte = 0x00000000;
            const uint pipeWait = 0x00000000;
            const uint pipeRejectRemoteClients = 0x00000008;
            Microsoft.Win32.SafeHandles.SafePipeHandle handle = CreateNamedPipe(
                @"\\.\pipe\" + _pipeName,
                pipeAccessDuplex | fileFlagFirstPipeInstance | fileFlagOverlapped,
                pipeTypeByte | pipeReadModeByte | pipeWait
                    | pipeRejectRemoteClients,
                MaxServerInstances,
                16 * 1024, 16 * 1024, 0, ref attributes);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(
                    $"No se pudo crear la primera instancia del pipe IPC " +
                    $"(error {error}). Si es ERROR_ACCESS_DENIED (5), otro " +
                    "proceso ya ocupó el nombre del pipe: el servicio no " +
                    "se suma a un pipe ajeno. Revisa qué programa lo usa " +
                    "y reinicia el servicio Open Hotspot.");
            }
            return new NamedPipeServerStream(
                PipeDirection.InOut, isAsync: true, isConnected: false, handle);
        }
        finally
        {
            Marshal.FreeHGlobal(descriptorPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    // OJO: el export real es CreateNamedPipeW. Con ExactSpelling=true
    // y sin EntryPoint, el runtime busca "CreateNamedPipe" a secas y
    // lanza EntryPointNotFoundException (regresion fase 2, 2026-12-28:
    // servicio RUNNING pero IPC muerto). Mismo patron que
    // timeBeginPeriod. EntryPoint + ExactSpelling fijan el nombre real.
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW",
        SetLastError = true, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern Microsoft.Win32.SafeHandles.SafePipeHandle CreateNamedPipe(
        string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint defaultTimeout,
        ref SecurityAttributes securityAttributes);

    private async Task HandleConnectionAsync(
        NamedPipeServerStream pipe, CancellationToken shutdownToken)
    {
        int clientPid = TryGetClientProcessId(pipe);
        IpcCallerContext caller = AuthenticateClient(pipe, clientPid);
        string sidKey = caller.UserSid ?? $"pid:{clientPid}";
        int sidConnections = _connectionsBySid.AddOrUpdate(
            sidKey, 1, (_, count) => count + 1);
        if (sidConnections > MaxConnectionsPerSid)
        {
            _connectionsBySid.AddOrUpdate(sidKey, 0, (_, count) => count - 1);
            _log.Warn(
                $"IPC: cliente PID {clientPid} supera el máximo de " +
                $"{MaxConnectionsPerSid} conexiones simultáneas por " +
                "usuario; se cierra.");
            pipe.Dispose();
            return;
        }
        var reader = new BoundedLineReader(pipe);
        // Sin línea de conectado/desconectado: una conexión por llamada
        // y refresco de la app cada 1 s = ruido que tapa el log. El PID
        // sigue saliendo en los avisos/errores de esta conexión.
        using var connectionCts = CancellationTokenSource
            .CreateLinkedTokenSource(shutdownToken);
        connectionCts.CancelAfter(MaxConnectionDuration);
        CancellationToken connectionToken = connectionCts.Token;
        int requestCount = 0;
        try
        {
            while (pipe.IsConnected && !connectionToken.IsCancellationRequested)
            {
                if (++requestCount > MaxRequestsPerConnection)
                {
                    _log.Warn(
                        $"IPC: cliente PID {clientPid} supera el máximo de " +
                        $"{MaxRequestsPerConnection} peticiones por " +
                        "conexión; se cierra.");
                    break;
                }
                // Timeout de lectura por línea: 8 clientes ociosos que
                // conectan y no envían agotaban las instancias del
                // pipe y bloqueaban el control indefinidamente.
                using var readCts = CancellationTokenSource
                    .CreateLinkedTokenSource(connectionToken);
                readCts.CancelAfter(TimeSpan.FromSeconds(30));
                BoundedLineReader.Result line;
                try
                {
                    line = await reader.ReadLineAsync(
                        IpcProtocol.MaxRequestBytes, readCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                    when (!connectionToken.IsCancellationRequested)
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
                        connectionToken).ConfigureAwait(false);
                    break; // tras un mensaje gigante no se sigue en esta conexión
                }

                string response = await DispatchAsync(
                        line.Text!, caller, connectionToken)
                    .ConfigureAwait(false);
                await WriteResponseAsync(pipe, response, connectionToken)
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
            _connectionsBySid.AddOrUpdate(sidKey, 0, (_, count) => count - 1);
            pipe.Dispose();
        }
    }

    /// <summary>
    /// Autentica al cliente impersonándolo en el pipe: SID, sesión y si
    /// es SYSTEM o administrador elevado. Sin SID legible queda Unknown
    /// y la autorización le niega todo (fail-closed).
    /// </summary>
    private IpcCallerContext AuthenticateClient(
        NamedPipeServerStream pipe, int clientPid)
    {
        string? userSid = null;
        int? sessionId = null;
        bool isSystem = false;
        bool isElevatedAdmin = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                pipe.RunAsClient(() =>
                {
                    using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                    userSid = identity.User?.Value;
                    isSystem = identity.IsSystem;
                    var principal = new WindowsPrincipal(identity);
                    isElevatedAdmin = IsTokenElevated(identity)
                        && principal.IsInRole(
                            WindowsBuiltInRole.Administrator);
                    sessionId = TryGetTokenSessionId(identity);
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warn(
                $"IPC: no se pudo autenticar al cliente PID {clientPid} " +
                $"({ex.GetType().Name}: {ex.Message}); se le niega todo.");
            return IpcCallerContext.Unknown with { ProcessId = clientPid };
        }

        IReadOnlyList<string> ownerSids = OwnerSidStore.ReadOwnerSids(_log);
        IpcCallerKind kind = SecurityPolicy.ClassifyIpcCaller(
            userSid, isSystem, isElevatedAdmin, ownerSids);
        return new IpcCallerContext(
            kind, userSid, sessionId, clientPid, isElevatedAdmin, ownerSids);
    }

    private static bool IsTokenElevated(WindowsIdentity identity)
    {
        // TokenElevation (20): TOKEN_ELEVATION { DWORD TokenIsElevated }.
        return TryGetTokenUInt32(identity, 20, out uint elevated)
            && elevated != 0;
    }

    private static int? TryGetTokenSessionId(WindowsIdentity identity) =>
        TryGetTokenUInt32(identity, 12, out uint session)
            ? (int)session
            : null;

    private static bool TryGetTokenUInt32(
        WindowsIdentity identity, int infoClass, out uint value)
    {
        value = 0;
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (!GetTokenInformation(
                    identity.Token, infoClass, buffer, sizeof(uint), out _))
            {
                return false;
            }
            value = (uint)Marshal.ReadInt32(buffer);
            return true;
        }
        catch (Exception ex) when (
            ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
        int tokenInformationLength, out int returnLength);

    private async Task<string> DispatchAsync(
        string requestJson, IpcCallerContext caller, CancellationToken ct)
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

                // Autorización por método (A-02). Migración: si aún no
                // hay propietario registrado, el primer usuario
                // interactivo que pide ajustes/arranca lo reclama.
                IpcCallerContext effectiveCaller = caller;
                if (caller.Kind == IpcCallerKind.OtherInteractive
                    && method is "getSettings" or "saveSettings" or "start"
                    && OwnerSidStore.TryClaimOwner(caller.UserSid, _log))
                {
                    effectiveCaller = caller with { Kind = IpcCallerKind.Owner };
                }
                if (!SecurityPolicy.AuthorizeIpcMethod(
                        method, effectiveCaller.Kind))
                {
                    // Diagnostico completo del rechazo (sin secretos):
                    // SID cliente, sesion, elevacion, propietario
                    // registrado y motivo exacto. La segunda regresion
                    // de la fase 2 (propietario elevado rechazado) no se
                    // pudo diagnosticar desde el log porque solo salia
                    // el tipo de cliente.
                    _log.Warn(
                        $"IPC {method}: denegado a cliente " +
                        $"{effectiveCaller.Kind} PID {caller.ProcessId} " +
                        $"sesión {caller.SessionId?.ToString() ?? "?"}; " +
                        SecurityPolicy.DescribeIpcDenial(
                            effectiveCaller.Kind, caller.UserSid,
                            caller.IsElevatedAdministrator,
                            caller.OwnerSids) + ".");
                    return ErrorResponse(id, "AccessDenied",
                        "Tu sesión no es la propietaria de Open Hotspot en " +
                        "este PC, así que no puede controlar el hotspot ni " +
                        "ver su clave. Usa la sesión del usuario que lo " +
                        "instaló o ejecuta la app como administrador.");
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
                    .HandleAsync(method, parameters, effectiveCaller, ct)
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
        // Un cliente que no lee no puede ocupar la instancia para
        // siempre: escritura con timeout propio (M-03).
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(WriteTimeout);
        await pipe.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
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

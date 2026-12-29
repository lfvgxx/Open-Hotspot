// Cliente IPC para App/CLI (fase 2 bloque 1): habla con el servicio
// OpenHotspot por el named pipe de IpcProtocol sin necesitar elevación.
//
// - Una conexión por llamada: simple, sin estado que se pudra si el
//   servicio reinicia, y cada llamada tiene su timeout.
// - Timeouts por método (start tarda; ping no). Configurables en el ctor.
// - Errores accionables en español distinguiendo: servicio no instalado,
//   instalado pero detenido, no responde, acceso denegado por la ACL del
//   pipe, y servidor del pipe sospechoso (ver abajo). Los errores que
//   devuelve el servicio conservan su código (SubnetConflict, ...).
// - Verificación del servidor del pipe: .NET no expone
//   FILE_FLAG_FIRST_PIPE_INSTANCE, así que otro proceso local podría crear
//   antes un pipe con el mismo nombre y hacerse pasar por el servicio para
//   cosechar la clave en un saveSettings. Para cerrarlo, tras conectar se
//   comprueba el PID servidor (GetNamedPipeServerProcessId): si el SCM dice
//   que el servicio OpenHotspot está corriendo, el PID debe ser exactamente
//   el del servicio; si no, ServiceImpersonation antes de enviar nada. Si
//   el servicio no consta corriendo (modo --console de depuración), solo
//   se acepta un servidor del mismo usuario que el cliente. Todo lo que
//   no se pueda verificar FALLA CERRADO (A-03): antes, si no se obtenía
//   el PID/SID del servidor, se dejaba pasar y se enviaba la petición
//   (con la clave en un saveSettings) a un posible impostor.
//
// Uso típico (bloque 2):
//   var client = new HotspotIpcClient();
//   HotspotStatusSnapshot status = await client.GetStatusAsync();
//   await client.StartAsync();
// Si el servicio no está, StartAsync lanza HotspotException
// ServiceNotInstalled/ServiceNotRunning y la app puede ofrecer el modo
// directo elevado de la fase 1 como fallback.

using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenHotspot.Core;

/// <summary>Timeouts del cliente IPC. Null en el ctor = valores por defecto.</summary>
public sealed class HotspotIpcClientOptions
{
    /// <summary>Espera para conectar con el pipe.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Timeout de métodos rápidos (ping/status/settings/clients...).</summary>
    public TimeSpan DefaultTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Timeout de start (AP + ICS, o AP + WinNAT/DHCP/DNS, pueden tardar).</summary>
    public TimeSpan StartTimeout { get; set; } = TimeSpan.FromSeconds(180);

    /// <summary>Timeout de stop.</summary>
    public TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Timeout de diagnostics (COM/WMI pueden tardar).</summary>
    public TimeSpan DiagnosticsTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

public sealed class HotspotIpcClient
{
    private readonly string _pipeName;
    private readonly HotspotIpcClientOptions _options;

    public HotspotIpcClient(HotspotIpcClientOptions? options = null)
        : this(IpcProtocol.PipeName, options)
    {
    }

    internal HotspotIpcClient(string pipeName, HotspotIpcClientOptions? options)
    {
        _pipeName = pipeName;
        _options = options ?? new HotspotIpcClientOptions();
    }

    public Task<IpcPingResult> PingAsync(CancellationToken cancellationToken = default) =>
        CallAsync<IpcPingResult>("ping", null, _options.DefaultTimeout, cancellationToken);

    public Task<HotspotStatusSnapshot> GetStatusAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<HotspotStatusSnapshot>("status", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>Ajustes completos, incluida la clave (solo por el pipe con ACL).</summary>
    public async Task<HotspotSettings> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        IpcSettingsResult result = await CallAsync<IpcSettingsResult>(
            "getSettings", null, _options.DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        return result.Settings;
    }

    public async Task<HotspotSettings> SaveSettingsAsync(
        HotspotSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        IpcSettingsResult result = await CallAsync<IpcSettingsResult>(
            "saveSettings", settings, _options.DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        return result.Settings;
    }

    public async Task<IReadOnlyList<ConnectionInfo>> ListConnectionsAsync(
        CancellationToken cancellationToken = default)
    {
        IpcConnectionsResult result = await CallAsync<IpcConnectionsResult>(
            "listConnections", null, _options.DefaultTimeout, cancellationToken)
            .ConfigureAwait(false);
        return result.Connections;
    }

    /// <summary>
    /// Arranca el hotspot en el servicio. Sin parámetros usa los ajustes
    /// guardados; con <paramref name="parameters"/> pisa y persiste los
    /// campos indicados antes de arrancar.
    /// </summary>
    public Task<HotspotStatusSnapshot> StartAsync(
        IpcStartParams? parameters = null, CancellationToken cancellationToken = default) =>
        CallAsync<HotspotStatusSnapshot>(
            "start", parameters, _options.StartTimeout, cancellationToken);

    public Task<HotspotStatusSnapshot> StopAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<HotspotStatusSnapshot>("stop", null, _options.StopTimeout, cancellationToken);

    public async Task<IpcClientsResult> GetClientsAsync(
        bool includeHistory = false, CancellationToken cancellationToken = default) =>
        await CallAsync<IpcClientsResult>(
            "clients",
            new IpcClientsParams { IncludeHistory = includeHistory },
            _options.DefaultTimeout, cancellationToken).ConfigureAwait(false);

    public Task<IpcDiagnosticsResult> GetDiagnosticsAsync(
        string? upstreamConnectionName = null,
        CancellationToken cancellationToken = default,
        NetworkMode? networkMode = null) =>
        CallAsync<IpcDiagnosticsResult>(
            "diagnostics",
            new IpcDiagnosticsParams
            {
                UpstreamConnectionName = upstreamConnectionName,
                NetworkMode = networkMode,
            },
            _options.DiagnosticsTimeout, cancellationToken);

    public async Task<HotspotClient> RenameClientAsync(
        string macAddress, string? name, CancellationToken cancellationToken = default)
    {
        IpcClientResult result = await CallAsync<IpcClientResult>(
            "renameClient",
            new IpcRenameClientParams { MacAddress = macAddress, Name = name },
            _options.DefaultTimeout, cancellationToken).ConfigureAwait(false);
        return result.Client;
    }

    /// <summary>Estadísticas del DNS propio (red propia).</summary>
    public Task<OwnNetworkDnsStatus> GetDnsStatsAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<OwnNetworkDnsStatus>(
            "dnsStats", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>Concesiones DHCP vigentes y reservas configuradas.</summary>
    public Task<IpcLeasesResult> GetLeasesAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<IpcLeasesResult>(
            "leases", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>
    /// Crea/actualiza una reserva DHCP MAC→IP. Sin
    /// <paramref name="ipAddress"/> se reserva la IP actual del cliente.
    /// Se aplica en el próximo arranque en modo red propia.
    /// </summary>
    public Task<IpcReservationsResult> ReserveClientAsync(
        string macAddress, string? ipAddress = null, string? name = null,
        CancellationToken cancellationToken = default) =>
        CallAsync<IpcReservationsResult>(
            "reserveClient",
            new IpcReserveClientParams
            {
                MacAddress = macAddress,
                IpAddress = ipAddress,
                Name = name,
            },
            _options.DefaultTimeout, cancellationToken);

    /// <summary>Quita la reserva DHCP de una MAC.</summary>
    public Task<IpcReservationsResult> UnreserveClientAsync(
        string macAddress, CancellationToken cancellationToken = default) =>
        CallAsync<IpcReservationsResult>(
            "unreserveClient",
            new IpcUnreserveClientParams { MacAddress = macAddress },
            _options.DefaultTimeout, cancellationToken);

    /// <summary>Estadísticas del NAT propio vía driver (red propia).</summary>
    public Task<OwnNetworkNatStatus> GetNatStatsAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<OwnNetworkNatStatus>(
            "natStats", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>Estado del UPnP IGD y sus mapeos (red propia).</summary>
    public Task<OwnNetworkUpnpStatus> GetUpnpStatsAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<OwnNetworkUpnpStatus>(
            "upnpStats", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>
    /// Interruptor UPnP persistente, aplicado en caliente si la red
    /// propia esta activa (off para el IGD y borra sus mapeos; on lo
    /// arranca sobre la misma sesion). Devuelve el estado resultante.
    /// </summary>
    public Task<OwnNetworkUpnpStatus> SetUpnpEnabledAsync(
        bool enabled, CancellationToken cancellationToken = default) =>
        CallAsync<OwnNetworkUpnpStatus>(
            "setUpnpEnabled",
            new IpcSetUpnpEnabledParams { Enabled = enabled },
            _options.DefaultTimeout, cancellationToken);

    /// <summary>Recarga la lista de bloqueo DNS en caliente.</summary>
    public Task<OwnNetworkDnsStatus> ReloadDnsBlocklistAsync(
        CancellationToken cancellationToken = default) =>
        CallAsync<OwnNetworkDnsStatus>(
            "reloadDnsBlocklist", null, _options.DefaultTimeout, cancellationToken);

    /// <summary>
    /// True si el servicio responde a ping. False si no está instalado, está
    /// detenido o no responde; para el motivo concreto, llama a PingAsync y
    /// mira el código de la HotspotException.
    /// </summary>
    public async Task<bool> IsServiceAvailableAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await PingAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HotspotException)
        {
            return false;
        }
    }

    // ---- Transporte ----

    private async Task<T> CallAsync<T>(
        string method, object? parameters, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        timeoutCts.CancelAfter(timeout);
        CancellationToken ct = timeoutCts.Token;

        // OJO (segunda regresion fase 2, 2026-12-28): sin nivel de
        // impersonacion explicito, .NET usa TokenImpersonationLevel.None
        // (SECURITY_ANONYMOUS) y el servidor, al impersonar al cliente
        // para autenticarlo (A-02), solo ve un token anonimo: ni el SID
        // propietario ni la elevacion de administrador llegan, y todo
        // cliente -incluido el propietario elevado- era rechazado como
        // "no propietario". Impersonation (no Delegation) permite al
        // servicio local leer SID/sesion/elevacion del cliente; la
        // identidad del servidor se verifica antes de enviar la
        // peticion (VerifyServerIdentity) y la primera instancia del
        // pipe impide que otro proceso ocupe el nombre con el servicio
        // en marcha.
        using var pipe = new NamedPipeClientStream(
            ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Impersonation);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(_options.ConnectTimeout);
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ServiceUnavailableException();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ServiceUnavailableException(ex);
        }

        VerifyServerIdentity(pipe);

        var request = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N"),
            ["method"] = method,
            ["params"] = parameters is null
                ? null
                : JsonSerializer.SerializeToNode(
                    parameters, parameters.GetType(), IpcProtocol.JsonOptions),
        };
        byte[] requestBytes = Encoding.UTF8.GetBytes(
            request.ToJsonString(IpcProtocol.JsonOptions) + "\n");

        try
        {
            await pipe.WriteAsync(requestBytes, ct).ConfigureAwait(false);
            await pipe.FlushAsync(ct).ConfigureAwait(false);

            var reader = new BoundedLineReader(pipe);
            BoundedLineReader.Result line = await reader.ReadLineAsync(
                IpcProtocol.MaxResponseBytes, ct).ConfigureAwait(false);

            if (line.Status != BoundedLineReader.Status.Line || line.Text is null)
            {
                throw new HotspotException(
                    "ServiceNotResponding",
                    "El servicio Open Hotspot cerró la conexión sin responder. " +
                    "Puede que se esté reiniciando: espera unos segundos y " +
                    "vuelve a intentarlo. Si se repite, revisa el registro en " +
                    "%ProgramData%\\OpenHotspot\\logs.");
            }

            return ParseResponse<T>(method, line.Text);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HotspotException(
                "ServiceNotResponding",
                $"El servicio Open Hotspot no respondió a «{method}» en " +
                $"{timeout.TotalSeconds:0} segundos. Puede estar ocupado o " +
                "bloqueado: espera un poco y vuelve a intentarlo; si se " +
                "repita, reinicia el servicio desde services.msc y revisa el " +
                "registro en %ProgramData%\\OpenHotspot\\logs.");
        }
        catch (IOException ex)
        {
            throw new HotspotException(
                "ServiceNotResponding",
                "Se perdió la conexión con el servicio Open Hotspot a mitad " +
                $"de «{method}»: {ex.Message} Vuelve a intentarlo; si el " +
                "servicio se cayó, inícialo desde services.msc.",
                ex);
        }
    }

    private static T ParseResponse<T>(string method, string responseJson)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(responseJson);
        }
        catch (JsonException ex)
        {
            throw new HotspotException(
                "ServiceNotResponding",
                "El servicio Open Hotspot respondió algo que no es JSON válido. " +
                "Comprueba que el servicio instalado es de la misma versión " +
                "que esta app.",
                ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            bool ok = root.ValueKind == JsonValueKind.Object
                      && root.TryGetProperty("ok", out JsonElement okElement)
                      && okElement.ValueKind == JsonValueKind.True;

            if (!ok)
            {
                string code = "InternalError";
                string message =
                    "El servicio Open Hotspot devolvió un error sin detalle.";
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("error", out JsonElement error)
                    && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out JsonElement codeElement)
                        && codeElement.ValueKind == JsonValueKind.String)
                    {
                        code = codeElement.GetString() ?? code;
                    }
                    if (error.TryGetProperty("message", out JsonElement messageElement)
                        && messageElement.ValueKind == JsonValueKind.String)
                    {
                        message = messageElement.GetString() ?? message;
                    }
                }
                throw new HotspotException(code, message);
            }

            if (!root.TryGetProperty("result", out JsonElement result)
                || result.ValueKind == JsonValueKind.Null)
            {
                throw new HotspotException(
                    "ServiceNotResponding",
                    $"El servicio Open Hotspot no devolvió resultado para «{method}».");
            }

            T? value = result.Deserialize<T>(IpcProtocol.JsonOptions);
            return value ?? throw new HotspotException(
                "ServiceNotResponding",
                $"El servicio Open Hotspot devolvió un resultado vacío para «{method}».");
        }
    }

    /// <summary>
    /// Error accionable cuando ni siquiera se pudo conectar con el pipe,
    /// distinguiendo no instalado / detenido / no responde / sin acceso
    /// según el SCM y el error de conexión.
    /// </summary>
    private HotspotException ServiceUnavailableException(Exception? inner = null)
    {
        if (inner is UnauthorizedAccessException)
        {
            return new HotspotException(
                "ServiceAccessDenied",
                "El servicio Open Hotspot está en marcha pero tu sesión no " +
                "tiene acceso a su canal de control. El pipe solo acepta al " +
                "usuario con sesión interactiva local y a administradores: " +
                "ejecuta la app desde tu sesión de escritorio (no por red ni " +
                "como otro usuario) o como administrador.",
                inner);
        }

        WindowsServiceStatus status = WindowsServiceInfo.Query();
        return status.State switch
        {
            WindowsServiceState.NoInstalado => new HotspotException(
                "ServiceNotInstalled",
                "El servicio Open Hotspot no está instalado, así que la app " +
                "no puede controlar el hotspot sin permisos de administrador. " +
                "Instala el servicio (o usa el modo directo ejecutando la app " +
                "como administrador, como en la fase 1).",
                inner),
            WindowsServiceState.Detenido => new HotspotException(
                "ServiceNotRunning",
                "El servicio Open Hotspot está instalado pero detenido. " +
                "Inícialo desde services.msc o con «sc start OpenHotspot» en " +
                "una consola de administrador, y vuelve a intentarlo. " +
                "Mientras tanto, el modo directo elevado sigue disponible.",
                inner),
            WindowsServiceState.Corriendo or WindowsServiceState.Arrancando =>
                new HotspotException(
                    "ServiceNotResponding",
                    "El servicio Open Hotspot consta como en marcha pero no " +
                    "responde en su canal de control. Puede estar arrancando " +
                    "o bloqueado: espera unos segundos y reintenta; si sigue " +
                    "igual, reinícialo desde services.msc y revisa el registro " +
                    "en %ProgramData%\\OpenHotspot\\logs.",
                    inner),
            _ => new HotspotException(
                "ServiceNotResponding",
                "No se pudo conectar con el servicio Open Hotspot. Comprueba " +
                "en services.msc que el servicio «Open Hotspot» existe y está " +
                "en marcha, y revisa el registro en " +
                "%ProgramData%\\OpenHotspot\\logs.",
                inner),
        };
    }

    // ---- Verificación de identidad del servidor del pipe ----

    private static void VerifyServerIdentity(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Fail-closed: sin PID del servidor no hay nada que verificar y
        // no se envía ni un byte.
        int? serverPid = TryGetServerProcessId(pipe);
        if (serverPid is null)
            throw ImpersonationException();

        WindowsServiceStatus service = WindowsServiceInfo.Query();
        if (service.IsRunning || service.State == WindowsServiceState.Arrancando)
        {
            // El SCM dice que el servicio corre/arranca: quien atiende
            // tiene que ser exactamente ese proceso. Si el SCM no da el
            // PID, tampoco se puede verificar: fail-closed.
            if (service.ProcessId is not int servicePid
                || servicePid != serverPid.Value)
            {
                throw ImpersonationException();
            }
            return; // es el servicio de verdad
        }

        // Servicio detenido/no instalado: solo puede ser el modo
        // --console de depuración del propio usuario. SYSTEM u otro
        // usuario atendiendo el pipe con el servicio parado es un
        // impostor (o un resto que no debe recibir la clave).
        string? serverSid = TryGetServerUserSid(pipe);
        if (serverSid is null)
            throw ImpersonationException();

        string? currentSid = null;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            currentSid = identity.User?.Value;
        }
        catch
        {
            // Sin SID propio no se puede comparar: fail-closed.
        }

        if (currentSid is null
            || !string.Equals(serverSid, currentSid, StringComparison.OrdinalIgnoreCase))
        {
            throw ImpersonationException();
        }
    }

    private static HotspotException ImpersonationException() => new(
        "ServiceImpersonation",
        "El canal de control de Open Hotspot lo está atendiendo un " +
        "proceso que no es el servicio Open Hotspot ni tu propia sesión. " +
        "Por seguridad no se le ha enviado nada. Reinicia el servicio " +
        "Open Hotspot desde services.msc y, si se repite, revisa qué " +
        "programa está usando ese canal.");

    private static int? TryGetServerProcessId(NamedPipeClientStream pipe)
    {
        try
        {
            return GetNamedPipeServerProcessId(
                       pipe.SafePipeHandle.DangerousGetHandle(), out uint pid)
                   && pid != 0
                ? (int)pid
                : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException)
        {
            return null;
        }
    }

    private static string? TryGetServerUserSid(NamedPipeClientStream pipe)
    {
        IntPtr process = IntPtr.Zero;
        IntPtr token = IntPtr.Zero;
        IntPtr tokenInfo = IntPtr.Zero;
        IntPtr sidString = IntPtr.Zero;
        try
        {
            if (!GetNamedPipeServerProcessId(
                    pipe.SafePipeHandle.DangerousGetHandle(), out uint serverPid)
                || serverPid == 0)
            {
                return null;
            }

            const uint processQueryLimitedInformation = 0x1000;
            process = OpenProcess(processQueryLimitedInformation, false, serverPid);
            if (process == IntPtr.Zero)
                return null;

            const uint tokenQuery = 0x0008;
            if (!OpenProcessToken(process, tokenQuery, out token))
                return null;

            // TOKEN_USER: primer campo es SID_AND_ATTRIBUTES { PSID, DWORD }.
            const int tokenUser = 1;
            GetTokenInformation(token, tokenUser, IntPtr.Zero, 0, out int needed);
            if (needed <= 0)
                return null;

            tokenInfo = Marshal.AllocHGlobal(needed);
            if (!GetTokenInformation(token, tokenUser, tokenInfo, needed, out _))
                return null;

            IntPtr sid = Marshal.ReadIntPtr(tokenInfo);
            if (sid == IntPtr.Zero
                || !ConvertSidToStringSid(sid, out sidString))
            {
                return null;
            }

            return Marshal.PtrToStringUni(sidString);
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            if (sidString != IntPtr.Zero)
                LocalFree(sidString);
            if (tokenInfo != IntPtr.Zero)
                Marshal.FreeHGlobal(tokenInfo);
            if (token != IntPtr.Zero)
                CloseHandle(token);
            if (process != IntPtr.Zero)
                CloseHandle(process);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetNamedPipeServerProcessId(
        IntPtr pipe, out uint serverProcessId);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool OpenProcessToken(
        IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation,
        int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll", EntryPoint = "ConvertSidToStringSidW",
        SetLastError = true, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr stringSid);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

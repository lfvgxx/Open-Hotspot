// Anfitrión del servicio: aloja HotspotEngine, atiende el IPC y aplica la
// política de arranque/parada. Lo comparten el modo servicio Windows y el
// modo --console de depuración; solo cambia quién lo arranca y lo para.
//
// - Al iniciar: carga ajustes, levanta el pipe IPC y, solo si el ajuste
//   AutoStartOnServiceStart está activado (apagado por defecto), arranca el
//   hotspot en segundo plano. Un fallo de autoarranque se registra y el
//   servicio sigue vivo atendiendo IPC (la app puede ver el estado Error y
//   reintentar), no se cae el servicio entero por un upstream ausente.
// - Al parar: deja de aceptar IPC y detiene el hotspot limpiamente (ICS
//   off, AP off, historial guardado) antes de salir.
// - Logs en %ProgramData%\OpenHotspot\logs (HotspotLogger), sin clave Wi-Fi
//   jamás: los métodos IPC se registran por nombre y resultado, no por
//   parámetros.

using System.Reflection;
using System.Text.Json;
using OpenHotspot.Core;

namespace OpenHotspot.Service;

internal sealed class ServiceHost : IHotspotIpcHandler
{
    private readonly HotspotLogger _log = new();
    private readonly HotspotEngine _engine;
    private readonly HotspotIpcServer _ipcServer;
    private readonly bool _isWindowsService;
    private readonly Action<string>? _consoleMirror;

    private HotspotSettings _settings = new();
    private readonly object _settingsGate = new();
    // Serializa persistir+aplicar el interruptor UPnP: dos toggles
    // concurrentes no deben aplicar en orden inverso al guardado.
    private readonly SemaphoreSlim _upnpGate = new(1, 1);
    // A-14: serializa guardar+arrancar (y stop/saveSettings) como
    // una sola operación: dos start concurrentes con overrides no
    // pueden persistir uno y arrancar otro.
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly object _stopGate = new();
    private Task? _stopTask;
    private volatile bool _stopped;
    private readonly CancellationTokenSource _startupCts = new();
    // Reconciliación + autoarranque en segundo plano, en ese orden y
    // en una sola tarea observable: StopAsync la espera (acotado)
    // antes de parar/disponer el motor.
    private Task? _startupTask;

    public ServiceHost(bool isWindowsService, Action<string>? consoleMirror = null)
    {
        _isWindowsService = isWindowsService;
        _consoleMirror = consoleMirror;
        _engine = new HotspotEngine(_log);
        _ipcServer = new HotspotIpcServer(this, _log);

        _engine.StateChanged += (_, state) =>
            Mirror($"Estado del hotspot: {state}.");
        _engine.WarningRaised += (_, warning) =>
            Mirror($"Aviso [{warning.Code}]: {warning.Message}");
        _engine.ClientSeen += (_, client) =>
            Mirror(
                $"Cliente conectado: {client.MacAddress} ({client.IpAddress})" +
                (client.Name is not null ? $" «{client.Name}»" : "") + ".");
    }

    public static string ServiceVersion =>
        typeof(ServiceHost).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion
        ?? typeof(ServiceHost).Assembly.GetName().Version?.ToString()
        ?? "0.0.0";

    public HotspotState State => _engine.State;

    public string LogFilePath => _log.LogFilePath;

    /// <summary>
    /// Arranca IPC y, si el ajuste lo pide, el hotspot en segundo plano.
    /// No bloquea esperando al hotspot: el SCM y la consola no deben esperar.
    /// </summary>
    public void Start()
    {
        // Carpeta de datos con DACL restrictiva concediendo al
        // propietario registrado, para no dejarlo fuera al crearla
        // como SYSTEM (A-05).
        try { AppPaths.EnsureBaseDirectory(); }
        catch (Exception ex)
        {
            _log.Error(
                "No se pudo asegurar la carpeta de datos con ACL " +
                "restrictiva; se sigue y las escrituras restringidas " +
                "fallarán cerradas si no es segura.", ex);
        }
        lock (_settingsGate)
            _settings = SettingsStore.Load();
        _engine.NoteUpnpEnabledSetting(_settings.UpnpEnabled);

        _log.Info(
            $"Open Hotspot servicio v{ServiceVersion} iniciando " +
            $"({(_isWindowsService ? "servicio Windows" : "modo consola")}, " +
            $"PID {Environment.ProcessId}). SSID configurado: " +
            $"«{_settings.Ssid}», autoarranque del hotspot: " +
            $"{(_settings.AutoStartOnServiceStart ? "sí" : "no")}.");
        Mirror(
            $"Open Hotspot v{ServiceVersion} " +
            $"({(_isWindowsService ? "servicio" : "consola")}). " +
            $"Pipe IPC: \\\\.\\pipe\\{IpcProtocol.PipeName}. " +
            $"Registro: {_log.LogFilePath}");

        _ipcServer.Start();

        // Red propia huérfana de un apagado brusco: deshacerla antes de
        // cualquier autoarranque (NAT/firewall/SharedAccess parado no
        // deben sobrevivir a un reinicio del servicio sin hotspot).
        // Una sola tarea secuencial: antes reconciliación y
        // autoarranque corrían en paralelo y el orden lo decidía el
        // gate del motor; además StopAsync no podía esperarlas.
        bool autoStart = _settings.AutoStartOnServiceStart;
        if (autoStart)
            Mirror("Autoarranque activado: iniciando el hotspot...");
        _startupTask = Task.Run(async () =>
        {
            try
            {
                await _engine.ReconcileOwnNetworkStateAsync(_startupCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return; // parada del servicio durante el arranque
            }
            catch (Exception ex)
            {
                _log.Error(
                    "Falló la reconciliación de la red propia al iniciar el servicio.",
                    ex);
            }

            if (!autoStart || _stopped)
                return;
            try
            {
                // Misma serialización que un start IPC (A-14): el
                // autoarranque no compite con overrides concurrentes.
                await _operationGate.WaitAsync(_startupCts.Token)
                    .ConfigureAwait(false);
                try
                {
                    if (_stopped)
                        return;
                    HotspotSettings settings;
                    lock (_settingsGate)
                        settings = Clone(_settings);
                    await _engine.StartAsync(
                        settings, cancellationToken: _startupCts.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _operationGate.Release();
                }
                _log.Info("Autoarranque del hotspot completado.");
                Mirror("Hotspot activo por autoarranque.");
            }
            catch (OperationCanceledException)
            {
                _log.Info("Autoarranque cancelado por la parada del servicio.");
            }
            catch (Exception ex)
            {
                _log.Error(
                    "El autoarranque del hotspot al iniciar el servicio falló; " +
                    "el servicio sigue atendiendo IPC para poder diagnosticarlo.",
                    ex);
                Mirror($"Autoarranque fallido: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Parada limpia single-flight con deadline global (A-16/M-09):
    /// primero se cierra el IPC (nadie manda órdenes nuevas, los
    /// handlers en vuelo se cancelan y se esperan), se cancela el
    /// autoarranque y después se detiene y dispone el motor, todo
    /// dentro de un presupuesto explícito de 110 s. El token del
    /// llamante acota su espera sin cancelar la parada compartida.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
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
                _stopped = true;
                stopTask = StopCoreAsync();
                _stopTask = stopTask;
            }
        }
        await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task StopCoreAsync()
    {
        _log.Info("Parando el servicio Open Hotspot...");
        Mirror("Parando...");

        DateTimeOffset deadlineUtc =
            DateTimeOffset.UtcNow + TimeSpan.FromSeconds(110);
        using var budget = new CancellationTokenSource(
            TimeSpan.FromSeconds(110));
        // Cancelar reconciliación/autoarranque en vuelo: su token
        // llega al motor y revierte en vez de competir con la parada.
        try { _startupCts.Cancel(); } catch { /* best-effort */ }

        try
        {
            await _ipcServer.StopAsync(
                deadline: Remaining(deadlineUtc, TimeSpan.FromSeconds(25)))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("Falló la parada del servidor IPC.", ex);
        }

        if (_startupTask is { } startupTask)
        {
            try
            {
                await startupTask.WaitAsync(budget.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _log.Warn(
                    "La reconciliación/autoarranque no terminó dentro " +
                    "del presupuesto de parada; se sigue con el motor.");
            }
            catch (Exception ex)
            {
                _log.Error("Falló la tarea de arranque del servicio.", ex);
            }
        }

        try
        {
            await _engine.StopAndDisposeAsync(budget.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _log.Warn(
                "La parada del hotspot no terminó dentro del " +
                "presupuesto global de 110 s; el servicio sale " +
                "igualmente. Revisa si quedó ICS/NAT activo.");
        }
        catch (Exception ex)
        {
            _log.Error("Falló la parada limpia del hotspot.", ex);
        }

        try { await _ipcServer.DisposeAsync().ConfigureAwait(false); }
        catch { /* ya parado arriba */ }
        // Solo disponer si la tarea de arranque terminó: si sigue
        // viva tras el presupuesto puede consultar su token.
        if (_startupTask is null or { IsCompleted: true })
            _startupCts.Dispose();
        _log.Info("Servicio Open Hotspot detenido.");
        Mirror("Detenido.");
    }

    private static TimeSpan Remaining(DateTimeOffset deadlineUtc, TimeSpan cap)
    {
        TimeSpan left = deadlineUtc - DateTimeOffset.UtcNow;
        if (left < TimeSpan.FromSeconds(5))
            left = TimeSpan.FromSeconds(5);
        return left < cap ? left : cap;
    }

    // ---- Métodos IPC ----

    public async Task<object?> HandleAsync(
        string method, JsonElement? parameters, IpcCallerContext caller,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "ping":
                return new IpcPingResult(
                    IpcProtocol.ProtocolVersion, ServiceVersion,
                    Environment.ProcessId, _engine.State);

            case "status":
                return BuildStatus();

            case "getSettings":
            {
                HotspotSettings settings = Clone(ReloadSettings());
                // Defensa en profundidad (A-02): la autorización por
                // método ya exige propietario/admin/SYSTEM, pero la
                // clave no sale en claro a nadie más aunque eso cambie.
                if (!SecurityPolicy.CanSeeWifiPassword(caller.Kind))
                    settings.Password = "";
                return new IpcSettingsResult(settings);
            }

            case "saveSettings":
            {
                HotspotSettings incoming = DeserializeParams<HotspotSettings>(
                    parameters, method);
                // Serializado con start/stop (A-14): un guardado no
                // puede intercalarse entre persistir y arrancar.
                await _operationGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    HotspotSettings saved = SaveSettings(incoming);
                    return new IpcSettingsResult(Clone(saved));
                }
                finally
                {
                    _operationGate.Release();
                }
            }

            case "listConnections":
                return new IpcConnectionsResult(
                    await Task.Run(() => _engine.ListConnections(), cancellationToken)
                        .ConfigureAwait(false));

            case "start":
            {
                IpcStartParams startParams = parameters is null
                    ? new IpcStartParams()
                    : DeserializeParams<IpcStartParams>(parameters, method);
                return await StartHotspotAsync(startParams, cancellationToken)
                    .ConfigureAwait(false);
            }

            case "stop":
            {
                // Serializado con start y con cancelación propagada
                // (A-14): si un start va delante, el stop espera su
                // turno o se cancela con la conexión/parada IPC.
                await _operationGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    await _engine.StopAsync(cancellationToken)
                        .ConfigureAwait(false);
                    return BuildStatus();
                }
                finally
                {
                    _operationGate.Release();
                }
            }

            case "clients":
            {
                IpcClientsParams clientsParams = parameters is null
                    ? new IpcClientsParams()
                    : DeserializeParams<IpcClientsParams>(parameters, method);
                IReadOnlyList<HotspotClient> clients = clientsParams.IncludeHistory
                    ? _engine.GetClientHistory()
                    : _engine.GetClients();
                return new IpcClientsResult(
                    _engine.State == HotspotState.Activo, clients);
            }

            case "diagnostics":
            {
                IpcDiagnosticsParams diagParams = parameters is null
                    ? new IpcDiagnosticsParams()
                    : DeserializeParams<IpcDiagnosticsParams>(parameters, method);
                HotspotSettings diagSettings = CurrentSettings();
                if (diagParams.NetworkMode is { } diagMode)
                    diagSettings.NetworkMode = diagMode;
                string? upstream = diagParams.UpstreamConnectionName
                                   ?? diagSettings.UpstreamConnectionName;
                IReadOnlyList<DiagnosticCheck> checks = await Task.Run(
                    () => _engine.RunDiagnostics(
                        upstream, runningInsideService: _isWindowsService,
                        settings: diagSettings),
                    cancellationToken).ConfigureAwait(false);
                return new IpcDiagnosticsResult(
                    checks, HotspotDiagnostics.ToWarnings(checks));
            }

            case "renameClient":
            {
                IpcRenameClientParams renameParams =
                    DeserializeParams<IpcRenameClientParams>(parameters, method);
                if (string.IsNullOrWhiteSpace(renameParams.MacAddress))
                {
                    throw new HotspotException(
                        "InvalidParams",
                        "Falta la dirección MAC del cliente a renombrar " +
                        "(params.macAddress).");
                }
                HotspotClient client = _engine.RenameClient(
                    renameParams.MacAddress, renameParams.Name);
                return new IpcClientResult(client);
            }

            case "dnsStats":
                return _engine.GetDnsStatus();

            case "leases":
            {
                HotspotSettings settings = CurrentSettings();
                return new IpcLeasesResult(
                    _engine.State == HotspotState.Activo,
                    _engine.State == HotspotState.Activo
                        ? _engine.CurrentNetworkMode
                        : settings.NetworkMode,
                    _engine.GetDhcpLeases(),
                    settings.DhcpReservations);
            }

            case "reserveClient":
            {
                IpcReserveClientParams reserveParams =
                    DeserializeParams<IpcReserveClientParams>(parameters, method);
                // Bajo el gate de operación: su persistencia no puede
                // pisarla un start/saveSettings concurrente (A-14).
                await _operationGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try { return ReserveClient(reserveParams); }
                finally { _operationGate.Release(); }
            }

            case "unreserveClient":
            {
                IpcUnreserveClientParams unreserveParams =
                    DeserializeParams<IpcUnreserveClientParams>(parameters, method);
                await _operationGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try { return UnreserveClient(unreserveParams.MacAddress); }
                finally { _operationGate.Release(); }
            }

            case "natStats":
                return _engine.GetNatStatus();

            case "upnpStats":
                return _engine.GetUpnpStatus();

            case "setUpnpEnabled":
            {
                IpcSetUpnpEnabledParams upnpParams =
                    DeserializeParams<IpcSetUpnpEnabledParams>(
                        parameters, method);
                await _operationGate.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
                try
                {
                    return await SetUpnpEnabledAsync(upnpParams.Enabled)
                        .ConfigureAwait(false);
                }
                finally { _operationGate.Release(); }
            }

            case "reloadDnsBlocklist":
                _engine.ReloadDnsBlocklist();
                return _engine.GetDnsStatus();

            default:
                // HotspotIpcServer ya filtra métodos desconocidos; esto es
                // defensa por si el handler se usa sin el servidor.
                throw new HotspotException(
                    "UnknownMethod", $"Método IPC desconocido: «{method}».");
        }
    }

    private async Task<HotspotStatusSnapshot> StartHotspotAsync(
        IpcStartParams startParams, CancellationToken cancellationToken)
    {
        // Single-flight guardar+arrancar (A-14): todo el ciclo
        // leer ajustes -> aplicar overrides -> persistir -> arrancar
        // va bajo el mismo gate, así dos start concurrentes se
        // ordenan y lo persistido es lo que corre.
        await _operationGate.WaitAsync(cancellationToken)
            .ConfigureAwait(false);
        try
        {
            HotspotSettings settings = ReloadSettings();
            bool hasOverrides = startParams.Ssid is not null
                                || startParams.Password is not null
                                || startParams.UpstreamConnectionName is not null
                                || startParams.NetworkMode is not null;

            if (hasOverrides)
            {
                if (startParams.Ssid is not null)
                    settings.Ssid = startParams.Ssid;
                if (startParams.Password is not null)
                    settings.Password = startParams.Password;
                if (startParams.UpstreamConnectionName is not null)
                {
                    settings.UpstreamConnectionName =
                        string.IsNullOrWhiteSpace(
                            startParams.UpstreamConnectionName)
                            ? null
                            : startParams.UpstreamConnectionName;
                }
                if (startParams.NetworkMode is { } mode)
                    settings.NetworkMode = mode;
            }

            bool busy = _engine.State is HotspotState.Activo
                or HotspotState.Arrancando or HotspotState.Deteniendo;
            if (busy)
            {
                // Ya hay red (o va a haberla): solo es éxito si lo
                // pedido coincide con lo configurado/en marcha. Si
                // difiere, error claro SIN persistir los overrides,
                // para que settings.json no discrepe de la red real.
                // El motor repite la comprobación contra su
                // configuración aplicada al salir de su gate.
                HotspotSettings current = CurrentSettings();
                if (!LiveConfigEqual(settings, current))
                {
                    throw new HotspotException(
                        "HotspotActive",
                        "El hotspot ya está activo (o arrancando) con " +
                        $"la red «{current.Ssid}» y la configuración " +
                        "pedida es distinta; no se ha guardado nada. " +
                        "Detenlo antes de arrancar con otro SSID, " +
                        "clave, conexión a compartir o modo de red.");
                }
                if (_engine.State == HotspotState.Activo)
                    return BuildStatus();
                // Arrancando con la misma configuración: esperar a
                // que el motor termine y devolver lo aplicado.
                await _engine.StartAsync(
                    Clone(settings),
                    new StartOptions
                    {
                        ForceSubnetConflict = startParams.ForceSubnetConflict,
                    },
                    cancellationToken).ConfigureAwait(false);
                return BuildStatus();
            }

            if (hasOverrides)
            {
                // Los overrides se persisten (SaveSettings valida y
                // protege la clave con DPAPI) solo cuando van a ser
                // la configuración que arranca.
                settings = SaveSettings(settings);
            }

            await _engine.StartAsync(
                Clone(settings),
                new StartOptions
                {
                    ForceSubnetConflict = startParams.ForceSubnetConflict,
                },
                cancellationToken).ConfigureAwait(false);
            // Estado con la configuración aplicada (SSID/modo del
            // motor, no de los ajustes).
            return BuildStatus();
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <summary>Igualdad de la configuración viva (la que no puede
    /// diferir de la red en marcha).</summary>
    private static bool LiveConfigEqual(
        HotspotSettings a, HotspotSettings b) =>
        string.Equals(a.Ssid, b.Ssid, StringComparison.Ordinal)
        && string.Equals(a.Password, b.Password, StringComparison.Ordinal)
        && string.Equals(
            a.UpstreamConnectionName ?? "", b.UpstreamConnectionName ?? "",
            StringComparison.OrdinalIgnoreCase)
        && OwnNetworkSettingsEqual(a, b);

    private HotspotSettings SaveSettings(HotspotSettings incoming)
    {
        if (HotspotValidation.ValidateSsid(incoming.Ssid) is { } ssidError)
            throw new HotspotException("InvalidSsid", ssidError);
        if (HotspotValidation.ValidatePassword(incoming.Password) is { } passwordError)
            throw new HotspotException("InvalidPassword", passwordError);
        HotspotValidation.NormalizeOwnNetwork(incoming);
        if (incoming.NetworkMode == NetworkMode.OwnNetwork
            && HotspotValidation.ValidateOwnNetwork(incoming) is { } ownError)
        {
            throw new HotspotException("InvalidOwnNetworkSettings", ownError);
        }

        lock (_settingsGate)
        {
            bool hotspotBusy = _engine.State is HotspotState.Activo
                or HotspotState.Arrancando or HotspotState.Deteniendo;
            bool changesLiveConfig =
                !string.Equals(incoming.Ssid, _settings.Ssid, StringComparison.Ordinal)
                || !string.Equals(incoming.Password, _settings.Password, StringComparison.Ordinal)
                || !string.Equals(
                    incoming.UpstreamConnectionName ?? "",
                    _settings.UpstreamConnectionName ?? "",
                    StringComparison.OrdinalIgnoreCase)
                || !OwnNetworkSettingsEqual(incoming, _settings);

            if (hotspotBusy && changesLiveConfig)
            {
                throw new HotspotException(
                    "HotspotActive",
                    "El hotspot está en marcha con la configuración actual. " +
                    "Detenlo antes de cambiar el nombre de la red (SSID), la " +
                    "clave, la conexión a compartir o los ajustes de red " +
                    "propia, para que lo que muestra la app (y el QR) coincida " +
                    "con la red real. Los autoarranques y las reservas DHCP " +
                    "(reserveClient) sí se pueden cambiar en caliente; las " +
                    "reservas se aplican en el próximo arranque.");
            }

            bool upnpChanged = incoming.UpnpEnabled != _settings.UpnpEnabled;
            SettingsStore.Save(incoming);
            _settings = Clone(incoming);
            if (upnpChanged && !hotspotBusy)
            {
                // Sin sesión activa basta anotarlo; en caliente la vía
                // es setUpnpEnabled (aplica SSDP/mapeos al instante).
                _engine.NoteUpnpEnabledSetting(incoming.UpnpEnabled);
            }
            else if (upnpChanged)
            {
                _log.Warn(
                    "El interruptor UPnP cambió vía saveSettings con el " +
                    "hotspot activo: queda persistido para el próximo " +
                    "arranque; para aplicarlo ya usa «ohctl upnp on|off».");
            }
            _log.Info(
                $"Ajustes guardados vía IPC: SSID «{_settings.Ssid}», upstream " +
                (string.IsNullOrWhiteSpace(_settings.UpstreamConnectionName)
                    ? "(automático)"
                    : $"«{_settings.UpstreamConnectionName}»") +
                $", modo de red: {_settings.NetworkMode}, autoarranque " +
                $"servicio: {_settings.AutoStartOnServiceStart}.");
            return Clone(_settings);
        }
    }

    /// <summary>
    /// Interruptor UPnP (ohctl upnp on|off): persiste en ajustes y lo
    /// aplica en caliente en el motor. Persistir primero: si el disco
    /// falla, no se aplica un cambio que no sobreviviria al reinicio.
    /// </summary>
    private async Task<OwnNetworkUpnpStatus> SetUpnpEnabledAsync(bool enabled)
    {
        await _upnpGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_settingsGate)
            {
                HotspotSettings settings = ReloadSettingsLocked();
                settings.UpnpEnabled = enabled;
                SettingsStore.Save(settings);
                _settings = Clone(settings);
            }
            _log.Info(
                $"Interruptor UPnP {(enabled ? "activado" : "desactivado")} " +
                "via IPC (persistente).");
            return await _engine.SetUpnpEnabledAsync(enabled)
                .ConfigureAwait(false);
        }
        finally
        {
            _upnpGate.Release();
        }
    }

    private HotspotSettings ReloadSettings()
    {
        // Cargar y asignar dentro del gate: fuera, una foto anterior
        // podía pisar un SaveSettings concurrente (lost-update).
        lock (_settingsGate)
        {
            HotspotSettings loaded = SettingsStore.Load();
            _settings = Clone(loaded);
            return loaded;
        }
    }

    private HotspotSettings CurrentSettings()
    {
        lock (_settingsGate)
            return Clone(_settings);
    }

    private HotspotStatusSnapshot BuildStatus()
    {
        HotspotSettings settings = CurrentSettings();
        bool active = _engine.State == HotspotState.Activo;
        return new HotspotStatusSnapshot(
            State: _engine.State,
            Ssid: _engine.CurrentSsid ?? settings.Ssid,
            UpstreamConnectionName: _engine.UpstreamConnectionName
                                    ?? settings.UpstreamConnectionName,
            DownstreamConnectionName: _engine.DownstreamConnectionName,
            StartedAt: _engine.StartedAt,
            ClientCount: active ? _engine.GetClients().Count : 0,
            ServiceVersion: ServiceVersion,
            ProcessId: Environment.ProcessId,
            IsService: _isWindowsService,
            NetworkMode: active ? _engine.CurrentNetworkMode : settings.NetworkMode,
            GatewayAddress: _engine.GatewayAddress,
            DhcpServerRunning: _engine.DhcpServerRunning,
            DnsServerRunning: _engine.DnsServerRunning,
            OwnNetworkBackend: _engine.OwnNetworkBackend,
            NatActiveMappings: _engine.GetNatStatus().ActiveMappings);
    }

    private static T DeserializeParams<T>(JsonElement? parameters, string method)
        where T : class, new()
    {
        if (parameters is null)
        {
            throw new HotspotException(
                "InvalidParams",
                $"El método «{method}» necesita parámetros (campo \"params\").");
        }

        try
        {
            return parameters.Value.Deserialize<T>(IpcProtocol.JsonOptions)
                   ?? throw new HotspotException(
                       "InvalidParams",
                       $"Los parámetros de «{method}» están vacíos.");
        }
        catch (JsonException ex)
        {
            throw new HotspotException(
                "InvalidParams",
                $"Los parámetros de «{method}» no tienen el formato esperado: " +
                ex.Message,
                ex);
        }
    }

    private IpcReservationsResult ReserveClient(IpcReserveClientParams parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters.MacAddress))
        {
            throw new HotspotException(
                "InvalidParams",
                "Falta la dirección MAC del cliente a reservar (params.macAddress).");
        }

        string? ipAddress = string.IsNullOrWhiteSpace(parameters.IpAddress)
            ? null
            : parameters.IpAddress.Trim();
        if (ipAddress is null)
        {
            // Reservar la IP que el cliente tiene ahora: primero la
            // concesión DHCP propia, si no la tabla de clientes/historial.
            string mac = MacAddressInfo.Normalize(parameters.MacAddress)
                ?? throw new HotspotException(
                    "InvalidReservation",
                    $"«{parameters.MacAddress}» no es una dirección MAC válida.");
            ipAddress = _engine.GetDhcpLeases()
                .FirstOrDefault(l => string.Equals(
                    l.MacAddress, mac, StringComparison.OrdinalIgnoreCase))
                ?.IpAddress
                ?? _engine.GetClientHistory()
                    .FirstOrDefault(c => string.Equals(
                        c.MacAddress, mac, StringComparison.OrdinalIgnoreCase))
                    ?.IpAddress;
            if (string.IsNullOrWhiteSpace(ipAddress))
            {
                throw new HotspotException(
                    "InvalidReservation",
                    $"No se conoce la IP actual de {mac}, así que no se puede " +
                    "reservar automáticamente. Indica la IP a reservar o " +
                    "espera a que el dispositivo se conecte al hotspot.");
            }
        }

        lock (_settingsGate)
        {
            HotspotSettings settings = ReloadSettingsLocked();
            DhcpReservationSetting reservation = DhcpReservations.AddOrUpdate(
                settings, parameters.MacAddress, ipAddress, parameters.Name);
            SettingsStore.Save(settings);
            _settings = Clone(settings);
            bool active = _engine.State == HotspotState.Activo;
            _log.Info(
                $"Reserva DHCP guardada vía IPC: {reservation.MacAddress} -> " +
                $"{reservation.IpAddress}" +
                (active ? " (se aplicará en el próximo arranque)." : "."));
            return new IpcReservationsResult(
                Clone(settings).DhcpReservations,
                AppliesOnNextStart: active,
                Message: active
                    ? $"Reserva guardada: {reservation.MacAddress} tendrá la IP " +
                      $"{reservation.IpAddress} en el próximo arranque en modo " +
                      "red propia."
                    : $"Reserva guardada: {reservation.MacAddress} tendrá la IP " +
                      $"{reservation.IpAddress} al arrancar en modo red propia.");
        }
    }

    private IpcReservationsResult UnreserveClient(string macAddress)
    {
        if (string.IsNullOrWhiteSpace(macAddress))
        {
            throw new HotspotException(
                "InvalidParams",
                "Falta la dirección MAC de la reserva a quitar (params.macAddress).");
        }
        lock (_settingsGate)
        {
            HotspotSettings settings = ReloadSettingsLocked();
            bool removed = DhcpReservations.Remove(settings, macAddress);
            if (removed)
            {
                SettingsStore.Save(settings);
                _settings = Clone(settings);
            }
            bool active = _engine.State == HotspotState.Activo;
            _log.Info(removed
                ? $"Reserva DHCP retirada vía IPC para {macAddress}."
                : $"Se pidió retirar una reserva inexistente para {macAddress}.");
            return new IpcReservationsResult(
                Clone(settings).DhcpReservations,
                AppliesOnNextStart: active,
                Message: removed
                    ? "Reserva retirada; se aplicará en el próximo arranque en " +
                      "modo red propia."
                    : "Ese dispositivo no tenía reserva; no se ha cambiado nada.");
        }
    }

    /// <summary>Recarga ajustes asumiendo _settingsGate adquirido.</summary>
    private HotspotSettings ReloadSettingsLocked()
    {
        HotspotSettings loaded = SettingsStore.Load();
        _settings = Clone(loaded);
        return loaded;
    }

    /// <summary>
    /// Igualdad de los ajustes que solo pueden cambiar con el hotspot
    /// detenido (modo de red y todo lo de la red propia).
    /// </summary>
    private static bool OwnNetworkSettingsEqual(
        HotspotSettings a, HotspotSettings b) =>
        a.NetworkMode == b.NetworkMode
        && string.Equals(a.OwnNetworkGatewayAddress, b.OwnNetworkGatewayAddress,
                         StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.DhcpPoolStart ?? "", b.DhcpPoolStart ?? "",
                         StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.DhcpPoolEnd ?? "", b.DhcpPoolEnd ?? "",
                         StringComparison.OrdinalIgnoreCase)
        && a.DnsUpstreamAuto == b.DnsUpstreamAuto
        && a.DnsUpstreamServers.SequenceEqual(
            b.DnsUpstreamServers, StringComparer.OrdinalIgnoreCase)
        && a.DnsBlockingEnabled == b.DnsBlockingEnabled
        && a.DnsBlockResponse == b.DnsBlockResponse
        && string.Equals(a.DnsBlocklistPath ?? "", b.DnsBlocklistPath ?? "",
                         StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.LocalDomain ?? "", b.LocalDomain ?? "",
                         StringComparison.OrdinalIgnoreCase);
        // Las reservas quedan fuera a propósito: se aplican en el próximo
        // arranque, así que cambiarlas en caliente (reserveClient o un
        // saveSettings) es seguro y no debe chocar con HotspotActive.
        // El interruptor UPnP tambien: su via en caliente es
        // setUpnpEnabled; por saveSettings solo persiste para el
        // proximo arranque.

    private static HotspotSettings Clone(HotspotSettings settings) =>
        settings.Clone();

    private void Mirror(string message)
    {
        try { _consoleMirror?.Invoke(message); }
        catch { /* la consola no debe tumbar el servicio */ }
    }
}

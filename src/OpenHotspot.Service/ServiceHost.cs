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
    private bool _stopped;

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
        lock (_settingsGate)
            _settings = SettingsStore.Load();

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

        if (_settings.AutoStartOnServiceStart)
        {
            Mirror("Autoarranque activado: iniciando el hotspot...");
            _ = Task.Run(async () =>
            {
                try
                {
                    HotspotSettings settings;
                    lock (_settingsGate)
                        settings = Clone(_settings);
                    await _engine.StartAsync(settings).ConfigureAwait(false);
                    _log.Info("Autoarranque del hotspot completado.");
                    Mirror("Hotspot activo por autoarranque.");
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
    }

    /// <summary>
    /// Parada limpia: primero se cierra el IPC (nadie manda órdenes nuevas)
    /// y después se detiene el hotspot con espera acotada.
    /// </summary>
    public async Task StopAsync()
    {
        if (_stopped)
            return;
        _stopped = true;

        _log.Info("Parando el servicio Open Hotspot...");
        Mirror("Parando...");

        await _ipcServer.StopAsync().ConfigureAwait(false);

        try
        {
            await _engine.StopAsync()
                .WaitAsync(TimeSpan.FromSeconds(25))
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.Warn(
                "La parada del hotspot no terminó en 25 s; el servicio sale " +
                "igualmente. Revisa si quedó ICS activo en alguna conexión.");
        }
        catch (Exception ex)
        {
            _log.Error("Falló la parada limpia del hotspot.", ex);
        }

        _engine.Dispose();
        _ipcServer.Dispose();
        _log.Info("Servicio Open Hotspot detenido.");
        Mirror("Detenido.");
    }

    // ---- Métodos IPC ----

    public async Task<object?> HandleAsync(
        string method, JsonElement? parameters, CancellationToken cancellationToken)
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
                HotspotSettings settings = ReloadSettings();
                return new IpcSettingsResult(Clone(settings));
            }

            case "saveSettings":
            {
                HotspotSettings incoming = DeserializeParams<HotspotSettings>(
                    parameters, method);
                HotspotSettings saved = SaveSettings(incoming);
                return new IpcSettingsResult(Clone(saved));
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
                await _engine.StopAsync().ConfigureAwait(false);
                return BuildStatus();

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
                string? upstream = diagParams.UpstreamConnectionName
                                   ?? CurrentSettings().UpstreamConnectionName;
                IReadOnlyList<DiagnosticCheck> checks = await Task.Run(
                    () => _engine.RunDiagnostics(
                        upstream, runningInsideService: _isWindowsService),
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
        HotspotSettings settings = ReloadSettings();
        bool hasOverrides = startParams.Ssid is not null
                            || startParams.Password is not null
                            || startParams.UpstreamConnectionName is not null;

        if (hasOverrides)
        {
            if (startParams.Ssid is not null)
                settings.Ssid = startParams.Ssid;
            if (startParams.Password is not null)
                settings.Password = startParams.Password;
            if (startParams.UpstreamConnectionName is not null)
            {
                settings.UpstreamConnectionName =
                    string.IsNullOrWhiteSpace(startParams.UpstreamConnectionName)
                        ? null
                        : startParams.UpstreamConnectionName;
            }
            // Los overrides se persisten (SaveSettings valida y protege la
            // clave con DPAPI, y rechaza cambios con el hotspot activo).
            settings = SaveSettings(settings);
        }

        if (_engine.State == HotspotState.Activo)
            return BuildStatus();

        await _engine.StartAsync(
            Clone(settings),
            new StartOptions { ForceSubnetConflict = startParams.ForceSubnetConflict },
            cancellationToken).ConfigureAwait(false);
        return BuildStatus();
    }

    private HotspotSettings SaveSettings(HotspotSettings incoming)
    {
        if (HotspotValidation.ValidateSsid(incoming.Ssid) is { } ssidError)
            throw new HotspotException("InvalidSsid", ssidError);
        if (HotspotValidation.ValidatePassword(incoming.Password) is { } passwordError)
            throw new HotspotException("InvalidPassword", passwordError);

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
                    StringComparison.OrdinalIgnoreCase);

            if (hotspotBusy && changesLiveConfig)
            {
                throw new HotspotException(
                    "HotspotActive",
                    "El hotspot está en marcha con la configuración actual. " +
                    "Detenlo antes de cambiar el nombre de la red (SSID), la " +
                    "clave o la conexión a compartir, para que lo que muestra " +
                    "la app (y el QR) coincida con la red real. Los ajustes de " +
                    "autoarranque sí se pueden cambiar en caliente.");
            }

            SettingsStore.Save(incoming);
            _settings = Clone(incoming);
            _log.Info(
                $"Ajustes guardados vía IPC: SSID «{_settings.Ssid}», upstream " +
                (string.IsNullOrWhiteSpace(_settings.UpstreamConnectionName)
                    ? "(automático)"
                    : $"«{_settings.UpstreamConnectionName}»") +
                $", autoarranque servicio: {_settings.AutoStartOnServiceStart}.");
            return Clone(_settings);
        }
    }

    private HotspotSettings ReloadSettings()
    {
        HotspotSettings loaded = SettingsStore.Load();
        lock (_settingsGate)
            _settings = Clone(loaded);
        return loaded;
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
            IsService: _isWindowsService);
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

    private static HotspotSettings Clone(HotspotSettings settings) => new()
    {
        Ssid = settings.Ssid,
        Password = settings.Password,
        UpstreamConnectionName = settings.UpstreamConnectionName,
        AutoStartHotspot = settings.AutoStartHotspot,
        AutoStartOnServiceStart = settings.AutoStartOnServiceStart,
    };

    private void Mirror(string message)
    {
        try { _consoleMirror?.Invoke(message); }
        catch { /* la consola no debe tumbar el servicio */ }
    }
}

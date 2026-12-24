// Backend de control del hotspot para la ventana principal (fase 2,
// bloque 2): una sola interfaz con dos implementaciones.
//
// - Servicio: habla por IPC (HotspotIpcClient) con el servicio Windows
//   OpenHotspot. La app corre sin administrador y cerrar la ventana NO
//   apaga el hotspot: sigue en marcha en el servicio.
// - Directo: aloja HotspotEngine en el propio proceso, como la fase 1.
//   Exige administrador y cerrar la ventana detiene el hotspot.
//
// La ventana decide al abrir: servicio si responde; si no está instalado o
// está detenido y la app ya corre elevada, directo sin relanzar; si no hay
// servicio ni elevación, aviso con las dos salidas (instalar el servicio o
// relanzar elevada en modo directo). Ver MainWindow.InitializeAsync.

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using OpenHotspot.Core;

namespace OpenHotspot.App;

internal enum BackendMode
{
    Servicio,
    Directo,
}

internal interface IHotspotBackend : IDisposable
{
    BackendMode Mode { get; }

    /// <summary>Etiqueta corta para la cabecera («Modo servicio»...).</summary>
    string ModeLabel { get; }

    /// <summary>True en modo directo: cerrar la app apaga el hotspot.</summary>
    bool ClosingAppStopsHotspot { get; }

    /// <summary>Avisos del motor durante el arranque (solo modo directo;
    /// en modo servicio los cubre la sección de diagnóstico).</summary>
    event EventHandler<DiagnosticWarning>? WarningRaised;

    Task<HotspotSettings> LoadSettingsAsync();
    Task<HotspotSettings> SaveSettingsAsync(HotspotSettings settings);
    Task<IReadOnlyList<ConnectionInfo>> ListConnectionsAsync();
    Task<HotspotStatusSnapshot> GetStatusAsync();

    /// <summary>
    /// Guarda los ajustes y arranca. Si el hotspot ya está activo con otra
    /// configuración, el servicio rechaza el guardado con HotspotActive.
    /// </summary>
    Task<HotspotStatusSnapshot> StartAsync(
        HotspotSettings settings, bool forceSubnetConflict);

    Task<HotspotStatusSnapshot> StopAsync();
    Task<IpcClientsResult> GetClientsAsync(bool includeHistory);
    Task<IReadOnlyList<DiagnosticCheck>> GetDiagnosticsAsync(
        string? upstreamConnectionName, HotspotSettings? settings = null);
    Task<HotspotClient> RenameClientAsync(string macAddress, string? name);

    // Red propia (experimental): estadísticas DNS, concesiones y reservas.
    Task<OwnNetworkDnsStatus> GetDnsStatsAsync();
    Task<IpcLeasesResult> GetLeasesAsync();
    Task<IpcReservationsResult> ReserveClientAsync(
        string macAddress, string? ipAddress, string? name);
    Task<IpcReservationsResult> UnreserveClientAsync(string macAddress);
    Task<OwnNetworkDnsStatus> ReloadDnsBlocklistAsync();
}

/// <summary>Resultado de sondear el servicio al abrir la app.</summary>
internal sealed record ServiceProbe(
    HotspotIpcClient? Client, IpcPingResult? Ping, HotspotException? Error)
{
    public bool IsAvailable => Client is not null;
}

internal static class ServiceDetection
{
    /// <summary>
    /// Ping al servicio con timeouts cortos (abrir la app no debe tardar):
    /// si responde, devuelve un cliente con los timeouts normales para
    /// operar; si no, el error accionable de Core (ServiceNotInstalled,
    /// ServiceNotRunning, ServiceNotResponding, ServiceAccessDenied o
    /// ServiceImpersonation).
    /// </summary>
    public static async Task<ServiceProbe> ProbeAsync()
    {
        var probeClient = new HotspotIpcClient(new HotspotIpcClientOptions
        {
            ConnectTimeout = TimeSpan.FromSeconds(2),
            DefaultTimeout = TimeSpan.FromSeconds(5),
        });
        try
        {
            IpcPingResult ping = await probeClient.PingAsync();
            return new ServiceProbe(new HotspotIpcClient(), ping, null);
        }
        catch (HotspotException ex)
        {
            return new ServiceProbe(null, null, ex);
        }
    }
}

/// <summary>Backend por IPC contra el servicio Windows (sin elevar).</summary>
internal sealed class ServiceBackend : IHotspotBackend
{
    private readonly HotspotIpcClient _client;

    public ServiceBackend(HotspotIpcClient client) => _client = client;

    public BackendMode Mode => BackendMode.Servicio;
    public string ModeLabel => "Modo servicio · sin administrador";
    public bool ClosingAppStopsHotspot => false;

    // El IPC no empuja avisos; la ventana sondea estado/clientes y el
    // diagnóstico cubre los avisos. Evento presente por la interfaz.
#pragma warning disable CS0067 // nunca se dispara a propósito
    public event EventHandler<DiagnosticWarning>? WarningRaised;
#pragma warning restore CS0067

    public Task<HotspotSettings> LoadSettingsAsync() => _client.GetSettingsAsync();

    public Task<HotspotSettings> SaveSettingsAsync(HotspotSettings settings) =>
        _client.SaveSettingsAsync(settings);

    public Task<IReadOnlyList<ConnectionInfo>> ListConnectionsAsync() =>
        _client.ListConnectionsAsync();

    public Task<HotspotStatusSnapshot> GetStatusAsync() => _client.GetStatusAsync();

    public async Task<HotspotStatusSnapshot> StartAsync(
        HotspotSettings settings, bool forceSubnetConflict)
    {
        // Guardar primero (persiste también los autoarranques, que el método
        // start no acepta como override) y arrancar con lo guardado.
        await _client.SaveSettingsAsync(settings);
        return await _client.StartAsync(new IpcStartParams
        {
            ForceSubnetConflict = forceSubnetConflict,
        });
    }

    public Task<HotspotStatusSnapshot> StopAsync() => _client.StopAsync();

    public Task<IpcClientsResult> GetClientsAsync(bool includeHistory) =>
        _client.GetClientsAsync(includeHistory);

    public async Task<IReadOnlyList<DiagnosticCheck>> GetDiagnosticsAsync(
        string? upstreamConnectionName, HotspotSettings? settings = null)
    {
        IpcDiagnosticsResult result = await _client.GetDiagnosticsAsync(
            upstreamConnectionName, networkMode: settings?.NetworkMode);
        return result.Checks;
    }

    public Task<HotspotClient> RenameClientAsync(string macAddress, string? name) =>
        _client.RenameClientAsync(macAddress, name);

    public Task<OwnNetworkDnsStatus> GetDnsStatsAsync() =>
        _client.GetDnsStatsAsync();

    public Task<IpcLeasesResult> GetLeasesAsync() => _client.GetLeasesAsync();

    public Task<IpcReservationsResult> ReserveClientAsync(
        string macAddress, string? ipAddress, string? name) =>
        _client.ReserveClientAsync(macAddress, ipAddress, name);

    public Task<IpcReservationsResult> UnreserveClientAsync(string macAddress) =>
        _client.UnreserveClientAsync(macAddress);

    public Task<OwnNetworkDnsStatus> ReloadDnsBlocklistAsync() =>
        _client.ReloadDnsBlocklistAsync();

    public void Dispose()
    {
        // El cliente IPC no mantiene conexión ni estado: nada que liberar,
        // y desde luego nada que apague el hotspot del servicio.
    }
}

/// <summary>
/// Backend directo de la fase 1: motor en este proceso (elevado). Las
/// llamadas síncronas de Core que hacen COM/WMI o disco van a un hilo de
/// fondo para no congelar la ventana.
/// </summary>
internal sealed class DirectBackend : IHotspotBackend
{
    private readonly HotspotEngine _engine;
    private HotspotSettings? _lastSettings;

    public DirectBackend(HotspotLogger logger)
    {
        _engine = new HotspotEngine(logger);
        _engine.WarningRaised += (sender, warning) =>
            WarningRaised?.Invoke(sender, warning);
    }

    public BackendMode Mode => BackendMode.Directo;
    public string ModeLabel => "Modo directo · administrador";
    public bool ClosingAppStopsHotspot => true;

    public event EventHandler<DiagnosticWarning>? WarningRaised;

    public async Task<HotspotSettings> LoadSettingsAsync()
    {
        _lastSettings = await Task.Run(SettingsStore.Load);
        return _lastSettings;
    }

    public Task<HotspotSettings> SaveSettingsAsync(HotspotSettings settings) =>
        Task.Run(() =>
        {
            HotspotValidation.NormalizeOwnNetwork(settings);
            if (settings.NetworkMode == NetworkMode.OwnNetwork
                && HotspotValidation.ValidateOwnNetwork(settings) is { } ownError)
            {
                throw new HotspotException("InvalidOwnNetworkSettings", ownError);
            }
            SettingsStore.Save(settings);
            _lastSettings = settings;
            return settings;
        });

    public Task<IReadOnlyList<ConnectionInfo>> ListConnectionsAsync() =>
        Task.Run(_engine.ListConnections);

    public Task<HotspotStatusSnapshot> GetStatusAsync() =>
        Task.FromResult(Snapshot());

    public async Task<HotspotStatusSnapshot> StartAsync(
        HotspotSettings settings, bool forceSubnetConflict)
    {
        await SaveSettingsAsync(settings);
        await _engine.StartAsync(
            settings, new StartOptions { ForceSubnetConflict = forceSubnetConflict });
        return Snapshot();
    }

    public async Task<HotspotStatusSnapshot> StopAsync()
    {
        await _engine.StopAsync();
        return Snapshot();
    }

    public Task<IpcClientsResult> GetClientsAsync(bool includeHistory) =>
        Task.Run(() => new IpcClientsResult(
            _engine.State == HotspotState.Activo,
            includeHistory ? _engine.GetClientHistory() : _engine.GetClients()));

    public Task<IReadOnlyList<DiagnosticCheck>> GetDiagnosticsAsync(
        string? upstreamConnectionName, HotspotSettings? settings = null) =>
        Task.Run(() => _engine.RunDiagnostics(
            upstreamConnectionName, settings: settings ?? _lastSettings));

    public Task<HotspotClient> RenameClientAsync(string macAddress, string? name) =>
        Task.Run(() => _engine.RenameClient(macAddress, name));

    // En modo directo elevado la red propia funciona igual que en el
    // servicio (el motor es el mismo y ya corre como administrador);
    // cerrar la app detiene el hotspot y deshace WinNAT/firewall.
    public Task<OwnNetworkDnsStatus> GetDnsStatsAsync() =>
        Task.FromResult(_engine.GetDnsStatus());

    public Task<IpcLeasesResult> GetLeasesAsync() => Task.Run(() =>
    {
        HotspotSettings settings = _lastSettings ?? SettingsStore.Load();
        bool active = _engine.State == HotspotState.Activo;
        return new IpcLeasesResult(
            active,
            active ? _engine.CurrentNetworkMode : settings.NetworkMode,
            _engine.GetDhcpLeases(),
            settings.DhcpReservations);
    });

    public Task<IpcReservationsResult> ReserveClientAsync(
        string macAddress, string? ipAddress, string? name) => Task.Run(() =>
    {
        HotspotSettings settings = SettingsStore.Load();
        string ip = ipAddress
            ?? _engine.GetDhcpLeases()
                .FirstOrDefault(l => string.Equals(
                    l.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
                ?.IpAddress
            ?? _engine.GetClientHistory()
                .FirstOrDefault(c => string.Equals(
                    c.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
                ?.IpAddress
            ?? throw new HotspotException(
                "InvalidReservation",
                "No se conoce la IP actual de ese dispositivo; indica la IP " +
                "a reservar o espera a que se conecte al hotspot.");
        DhcpReservationSetting reservation =
            DhcpReservations.AddOrUpdate(settings, macAddress, ip, name);
        SettingsStore.Save(settings);
        _lastSettings = settings;
        bool active = _engine.State == HotspotState.Activo;
        return new IpcReservationsResult(
            settings.Clone().DhcpReservations,
            AppliesOnNextStart: active,
            Message: $"Reserva guardada: {reservation.MacAddress} tendrá la " +
                     $"IP {reservation.IpAddress} " +
                     (active
                         ? "en el próximo arranque en modo red propia."
                         : "al arrancar en modo red propia."));
    });

    public Task<IpcReservationsResult> UnreserveClientAsync(string macAddress) =>
        Task.Run(() =>
        {
            HotspotSettings settings = SettingsStore.Load();
            bool removed = DhcpReservations.Remove(settings, macAddress);
            if (removed)
            {
                SettingsStore.Save(settings);
                _lastSettings = settings;
            }
            return new IpcReservationsResult(
                settings.Clone().DhcpReservations,
                AppliesOnNextStart: _engine.State == HotspotState.Activo,
                Message: removed
                    ? "Reserva retirada; se aplicará en el próximo arranque " +
                      "en modo red propia."
                    : "Ese dispositivo no tenía reserva; no se ha cambiado nada.");
        });

    public Task<OwnNetworkDnsStatus> ReloadDnsBlocklistAsync() => Task.Run(() =>
    {
        _engine.ReloadDnsBlocklist();
        return _engine.GetDnsStatus();
    });

    private HotspotStatusSnapshot Snapshot()
    {
        HotspotSettings settings = _lastSettings ?? new HotspotSettings();
        bool active = _engine.State == HotspotState.Activo;
        return new HotspotStatusSnapshot(
            State: _engine.State,
            Ssid: _engine.CurrentSsid ?? settings.Ssid,
            UpstreamConnectionName: _engine.UpstreamConnectionName
                                    ?? settings.UpstreamConnectionName,
            DownstreamConnectionName: _engine.DownstreamConnectionName,
            StartedAt: _engine.StartedAt,
            ClientCount: active ? _engine.GetClients().Count : 0,
            ServiceVersion: typeof(HotspotEngine).Assembly.GetName().Version
                                ?.ToString() ?? "",
            ProcessId: Environment.ProcessId,
            IsService: false,
            NetworkMode: active ? _engine.CurrentNetworkMode : settings.NetworkMode,
            GatewayAddress: _engine.GatewayAddress,
            DhcpServerRunning: _engine.DhcpServerRunning,
            DnsServerRunning: _engine.DnsServerRunning);
    }

    public void Dispose() => _engine.Dispose();
}

/// <summary>Detección de elevación y relanzamiento como administrador.</summary>
internal static class Elevation
{
    /// <summary>True si este proceso corre con token de administrador.</summary>
    public static bool IsElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Relanza esta misma app elevada (verbo runas, diálogo UAC) con los
    /// argumentos dados. Devuelve null si se lanzó, o el mensaje a mostrar
    /// si el usuario canceló el UAC o algo falló.
    /// </summary>
    public static string? RelaunchElevated(string arguments)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return "No se pudo localizar el ejecutable de la aplicación para " +
                   "relanzarla como administrador.";

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
            });
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED: el usuario dijo «No» en el diálogo UAC.
            return "Se canceló la solicitud de permisos de administrador. " +
                   "Sin el servicio instalado, el modo directo necesita esos " +
                   "permisos para configurar la red.";
        }
        catch (Exception ex)
        {
            return $"No se pudo relanzar la aplicación como administrador: {ex.Message}";
        }
    }
}

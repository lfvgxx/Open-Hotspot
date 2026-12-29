// Motor del hotspot: orquesta el AP Wi-Fi Direct con dos modos de red.
//  - ICS (defecto, estable): AP + ICS en el orden probado en la fase 0
//    (primero el AP, después localizar el adaptador virtual, después
//    activar ICS), revirtiendo en orden inverso si algo falla.
//  - Red propia (experimental, docs/INTEGRACION-NAT.md): AP + DNS/DHCP
//    propios y NAT propio via driver ohfilter 0.4+ (captura -> NAT ->
//    inyeccion, sin ICS ni WinNAT, va en MiniOS) o, sin driver, NAT
//    WinNAT en Windows completos. Preflight completo antes de tocar
//    nada; si el DHCP standalone de ICS aparece con el AP, se para
//    SharedAccess durante la sesión y se restaura siempre al salir.
//    Orden: AP -> downstream -> IP gateway/firewall (+RSC con driver,
//    +forwarding/WinNAT sin el) -> DNS -> NAT -> DHCP. Parada/fallo:
//    rollback inverso completo (consumo/captura apagados primero).
//
// Notas para quien consume (App/CLI):
//  - StartAsync/StopAsync están serializados internamente; llamarlos a la
//    vez desde varios hilos es seguro (se ponen en cola).
//  - Los eventos pueden dispararse desde hilos de fondo: la UI debe
//    marshallar a su hilo (Invoke/BeginInvoke o equivalente).
//  - ListConnections/CheckDiagnostics son síncronos y hacen COM/WMI:
//    pueden tardar un poco; no llamarlos en el hilo de UI si se puede evitar.
//  - Al quedar activo, el motor escribe runtime-state.json y vigila el
//    archivo stop-request (~1 s) para que `ohctl stop` desde otro proceso
//    detenga el hotspot.

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;
using OpenHotspot.Upnp;

namespace OpenHotspot.Core;

public sealed class HotspotEngine : IDisposable
{
    private readonly HotspotLogger _log;
    private readonly ClientTracker _clientTracker;
    private readonly WinNatManager _winNatManager;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile HotspotState _state = HotspotState.Detenido;
    private volatile string? _upstreamConnectionName;
    private volatile string? _downstreamConnectionName;
    private volatile IPAddress? _scopeAddress;
    private volatile string? _currentSsid;
    private volatile bool _disposed;
    private DateTimeOffset? _startedAt;

    // Solo se tocan con _gate adquirido (salvo lectura de estado).
    private WifiDirectAp? _wifiAp;
    private IcsActivation? _icsActivation;
    private DhcpNameListener? _dhcpNameListener;
    // Red propia (solo se tocan con _gate adquirido, salvo lecturas de
    // estado/estadísticas, que son seguras desde otros hilos).
    private OwnNetworkState? _ownNetworkState;
    private DriverNatGateway? _driverNatGateway;
    private string? _ownNetworkBackend;
    private DhcpServer? _dhcpServer;
    private DnsServer? _dnsServer;
    private UpnpIgdServer? _upnpServer;
    private OwnNetworkUpnpStatus? _lastUpnpStatus;
    // Interruptor UPnP (ajuste persistente, defecto activado) y el
    // contexto de la sesion en red propia con NAT propio, para poder
    // parar/arrancar el IGD en caliente sin reiniciar el hotspot.
    private volatile bool _upnpEnabled = true;
    private IPAddress? _upnpGateway;
    private ConnectionInfo? _upnpDownstream;
    private OwnNetworkDnsStatus? _lastDnsStatus;
    private string? _dnsBlocklistPath;
    private NetworkMode? _activeNetworkMode;
    private volatile IPAddress? _gatewayAddress;
    private bool _stoppedSharedAccess;
    private bool _ownsRuntimeState;
    private CancellationTokenSource? _stopWatcherCts;
    private CancellationTokenSource? _clientPollerCts;

    public HotspotEngine(
        HotspotLogger? logger = null, ClientHistoryStore? clientHistory = null)
    {
        _log = logger ?? new HotspotLogger();
        _clientTracker = new ClientTracker(
            clientHistory ?? new ClientHistoryStore(_log));
        _winNatManager = new WinNatManager(_log);
    }

    public HotspotState State => _state;

    /// <summary>Nombre de la conexión downstream (virtual Wi-Fi Direct)
    /// cuando el hotspot está en marcha; null en caso contrario.</summary>
    public string? DownstreamConnectionName => _downstreamConnectionName;

    /// <summary>Nombre de la conexión upstream elegida cuando el hotspot
    /// está en marcha; null en caso contrario.</summary>
    public string? UpstreamConnectionName => _upstreamConnectionName;

    /// <summary>SSID en marcha cuando el hotspot está activo; null si no.</summary>
    public string? CurrentSsid => _currentSsid;

    /// <summary>Cuándo quedó activo el hotspot; null si está detenido.</summary>
    public DateTimeOffset? StartedAt => _startedAt;

    /// <summary>Historial persistente de clientes que usa este motor.</summary>
    public ClientHistoryStore ClientHistory => _clientTracker.History;

    /// <summary>
    /// Modo de red de la sesión en marcha (o de la última). Con el hotspot
    /// detenido y sin sesión previa devuelve Ics; quien necesite el modo
    /// configurado debe mirar los ajustes.
    /// </summary>
    public NetworkMode CurrentNetworkMode => _activeNetworkMode ?? NetworkMode.Ics;

    /// <summary>IP gateway de la sesión en marcha; null si está detenido.</summary>
    public string? GatewayAddress => _gatewayAddress?.ToString();

    /// <summary>True si el DHCP propio está en marcha (red propia activa).</summary>
    public bool DhcpServerRunning => _dhcpServer?.IsRunning ?? false;

    /// <summary>True si el DNS propio está en marcha (red propia activa).</summary>
    public bool DnsServerRunning => _dnsServer?.IsRunning ?? false;

    /// <summary>"DriverNat"/"WinNat" en la sesion en marcha; null si no.</summary>
    public string? OwnNetworkBackend => _ownNetworkBackend;

    /// <summary>Estadisticas del NAT propio (foto de la ultima sesion si paro).</summary>
    public OwnNetworkNatStatus GetNatStatus() =>
        _driverNatGateway?.GetStatus()
        ?? new OwnNetworkNatStatus(
            Running: false,
            Backend: _ownNetworkBackend ?? "Ninguno",
            ExternalAddress: null, UpstreamConnectionName: null,
            DownstreamConnectionName: null, StartedAt: null,
            ActiveMappings: 0, MappingsCreated: 0, PacketsOutTranslated: 0,
            PacketsInTranslated: 0, HairpinPackets: 0, NatDrops: 0,
            InjectedUpstream: 0, InjectedDownstream: 0, InjectFailures: 0,
            CaptureDropped: 0, ConsumedClient: 0, ConsumedUpstream: 0,
            DroppedNeighborUnknown: 0, DroppedMalformed: 0, LastError: null);

    /// <summary>
    /// Estado del UPnP IGD y sus mapeos. Detenido, conserva la foto de
    /// la ultima sesion de este proceso si la hubo.
    /// </summary>
    public OwnNetworkUpnpStatus GetUpnpStatus()
    {
        UpnpIgdServer? upnp = _upnpServer;
        if (upnp is not null && upnp.IsRunning)
            return SnapshotUpnpStatus(upnp, running: true);
        OwnNetworkUpnpStatus status = _lastUpnpStatus
               ?? new OwnNetworkUpnpStatus(
                   Running: false, GatewayAddress: null,
                   ExternalAddress: null, HttpPort: 5000,
                   Mappings: Array.Empty<UpnpMappingSnapshot>(),
                   SsdpSearches: 0, SoapActions: 0, Rejected: 0,
                   LastError: null);
        // El interruptor manda sobre la foto: puede haber cambiado
        // tras parar el IGD o sin sesion en este proceso.
        return status with { Enabled = _upnpEnabled };
    }

    /// <summary>Interruptor UPnP tal como lo conoce el motor.</summary>
    public bool UpnpEnabled => _upnpEnabled;

    /// <summary>
    /// Anota el interruptor UPnP leido de los ajustes sin aplicarlo
    /// (arranque del servicio, saveSettings): la aplicacion en
    /// caliente es SetUpnpEnabledAsync y el arranque del hotspot
    /// lee el ajuste directamente.
    /// </summary>
    public void NoteUpnpEnabledSetting(bool enabled) =>
        _upnpEnabled = enabled;

    /// <summary>
    /// Aplica el interruptor UPnP en caliente (ohctl upnp on|off).
    /// Con el hotspot activo en red propia con NAT propio: off para
    /// SSDP/HTTP, borra los mapeos explicitos y restaura el rango de
    /// consumo del driver a 32768-49151 al instante; on arranca el
    /// IGD de nuevo sobre la misma sesion. Sin sesion aplicable solo
    /// anota el valor (la persistencia es de quien llama) y se
    /// aplicara en el proximo arranque en red propia. Serializado
    /// con Start/Stop por el mismo gate. Nunca lanza por fallo del
    /// IGD: queda en LastError y en el log, como al arrancar.
    /// </summary>
    public async Task<OwnNetworkUpnpStatus> SetUpnpEnabledAsync(bool enabled)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            bool changed = enabled != _upnpEnabled;
            _upnpEnabled = enabled;
            _log.Info(
                $"UPnP: interruptor {(enabled ? "activado" : "desactivado")} " +
                "via ohctl" +
                (changed ? "." : " (ya estaba asi)."));

            if (!enabled)
            {
                StopUpnpLocked();
            }
            else if (_state == HotspotState.Activo
                     && _upnpServer is null
                     && _upnpGateway is { } gateway
                     && _upnpDownstream is { } downstream)
            {
                StartUpnp(gateway, downstream);
            }
            return GetUpnpStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Para el IGD si esta en marcha: byebye, mapeos explicitos
    /// borrados (lo hace UpnpIgdServer.Stop) y rango de consumo
    /// restaurado al instante, sin esperar al refresco periodico de
    /// contadores. Asume _gate adquirido. Idempotente.
    /// </summary>
    private void StopUpnpLocked()
    {
        if (_upnpServer is null)
            return;
        UpnpIgdServer upnp = _upnpServer;
        _upnpServer = null;
        OwnNetworkUpnpStatus snapshot = SnapshotUpnpStatus(upnp, running: false);
        try { upnp.Stop(); }
        catch (Exception ex)
        {
            _log.Error("No se pudo detener el UPnP IGD limpiamente.", ex);
        }
        upnp.Dispose();
        // La foto conserva contadores/gateway, pero los mapeos ya no
        // existen: listarlos seria mentir en «ohctl upnp».
        _lastUpnpStatus = snapshot with
        {
            Mappings = Array.Empty<UpnpMappingSnapshot>(),
            Enabled = _upnpEnabled,
        };
        _driverNatGateway?.RefreshConsumeRange();
    }

    private OwnNetworkUpnpStatus SnapshotUpnpStatus(
        UpnpIgdServer upnp, bool running)
    {
        UpnpIgdStatus status = upnp.GetStatus();
        return new OwnNetworkUpnpStatus(
            Running: running,
            GatewayAddress: status.GatewayAddress,
            ExternalAddress: status.ExternalAddress,
            HttpPort: status.HttpPort,
            Mappings: status.Mappings
                .Select(m => new UpnpMappingSnapshot(
                    m.Protocol == OpenHotspot.Nat.NatMappingProtocol.Tcp
                        ? "TCP" : "UDP",
                    m.InternalAddress.ToString(),
                    m.InternalPort,
                    m.ExternalPort,
                    m.Description,
                    m.ExpiresAt))
                .ToList(),
            SsdpSearches: status.SsdpSearches,
            SoapActions: status.SoapActions,
            Rejected: status.Rejected,
            LastError: _lastUpnpStatus?.LastError,
            Enabled: _upnpEnabled);
    }

    /// <summary>
    /// Concesiones vigentes del DHCP propio; vacío si la red propia no
    /// está en marcha.
    /// </summary>
    public IReadOnlyList<DhcpLeaseSnapshot> GetDhcpLeases()
    {
        DhcpServer? dhcp = _dhcpServer;
        if (dhcp is null || !dhcp.IsRunning)
            return Array.Empty<DhcpLeaseSnapshot>();
        return dhcp.GetActiveLeases()
            .Select(lease => new DhcpLeaseSnapshot(
                lease.MacAddress,
                lease.IpAddress.ToString(),
                lease.Hostname,
                lease.GrantedAt,
                lease.ExpiresAt,
                lease.IsReservation))
            .ToList();
    }

    /// <summary>
    /// Estado/estadísticas del DNS propio. Detenido, conserva la foto de
    /// la última sesión de este proceso si la hubo.
    /// </summary>
    public OwnNetworkDnsStatus GetDnsStatus()
    {
        DnsServer? dns = _dnsServer;
        if (dns is not null && dns.IsRunning)
            return SnapshotDnsStatus(dns, running: true);
        return _lastDnsStatus
               ?? new OwnNetworkDnsStatus(
                   Running: false,
                   Statistics: null,
                   BlockedDomainCount: 0,
                   BlockingEnabled: false,
                   BlockResponse: DnsBlockResponseMode.NxDomain,
                   Upstreams: Array.Empty<string>(),
                   BlocklistPath: null);
    }

    /// <summary>
    /// Recarga la lista de bloqueo DNS sin reiniciar el hotspot.
    /// False si el DNS propio no está en marcha o la recarga falló
    /// (se conserva la lista anterior; detalle en el log).
    /// </summary>
    public bool ReloadDnsBlocklist() =>
        _dnsServer is { IsRunning: true } dns && dns.ReloadBlocklist();

    /// <summary>
    /// Reconcilia una sesión de red propia huérfana (estado persistente
    /// sin hotspot en marcha: el servicio murió o el PC se reinició con
    /// el modo activo) deshaciéndola. El servicio lo llama al iniciar;
    /// StartAsync también lo hace antes de arrancar en cualquier modo.
    /// No hace nada si el hotspot está activo. Devuelve avisos.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReconcileOwnNetworkStateAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == HotspotState.Activo || _ownNetworkState is not null)
                return Array.Empty<string>();
            IReadOnlyList<string> warnings =
                await _winNatManager.ReconcileOrphanAsync().ConfigureAwait(false);
            foreach (string warning in warnings)
                RaiseWarning(new DiagnosticWarning(
                    "OwnNetworkReconcileWarning", warning, IsBlocking: false));
            return warnings;
        }
        finally
        {
            _gate.Release();
        }
    }

    public event EventHandler<HotspotState>? StateChanged;

    /// <summary>Avisos no bloqueantes (o bloqueantes forzados) durante el
    /// arranque: filtros LWF ajenos, conflicto de subred forzado, etc.</summary>
    public event EventHandler<DiagnosticWarning>? WarningRaised;

    /// <summary>Un cliente nuevo apareció en la subred del hotspot
    /// (detectado al llamar a <see cref="GetClients"/>).</summary>
    public event EventHandler<HotspotClient>? ClientSeen;

    /// <summary>
    /// Lista las conexiones de red que conoce ICS.
    /// Lanza HotspotException "IcsUnavailable" si ICS no está disponible
    /// (normalmente: falta ejecutar como administrador).
    /// </summary>
    public IReadOnlyList<ConnectionInfo> ListConnections()
    {
        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
                throw IcsManager.IcsUnavailableException();

            return manager.Enumerate()
                .Select(c => c.Info)
                .ToList();
        }
        catch (HotspotException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HotspotException(
                "ListConnectionsFailed",
                "No se pudieron listar las conexiones de red: " + ex.Message +
                " Prueba a ejecutar como administrador.",
                ex);
        }
    }

    /// <summary>
    /// Diagnósticos previos sin tocar nada: conflicto de subred con la
    /// upstream indicada (o la automática), filtros LWF ajenos e ICS activo
    /// en otra conexión. Nunca lanza: los problemas salen como avisos
    /// bloqueantes en la lista.
    /// </summary>
    public IReadOnlyList<DiagnosticWarning> CheckDiagnostics(string? upstreamConnectionName)
    {
        var warnings = new List<DiagnosticWarning>();

        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
            {
                warnings.Add(new DiagnosticWarning(
                    "IcsUnavailable",
                    IcsManager.IcsUnavailableException().Message,
                    IsBlocking: true));
                return warnings;
            }

            List<IcsConnection> connections = manager.Enumerate();
            List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();
            IPAddress scope = Diagnostics.ScopeAddress();

            (ConnectionInfo? upstream, DiagnosticWarning? problem) =
                Diagnostics.ResolveUpstream(infos, upstreamConnectionName, scope);

            if (problem is not null)
                warnings.Add(problem);

            var lwfAdapters = new List<ConnectionInfo>();
            if (upstream is not null)
            {
                if (Diagnostics.HasSubnetConflict(upstream, scope))
                    warnings.Add(Diagnostics.SubnetConflictWarning(upstream, scope));

                List<IcsConnection> elsewhere = IcsManager.FindSharingElsewhere(
                    connections, upstream.Guid, downstreamGuid: null);
                if (elsewhere.Count > 0)
                {
                    warnings.Add(new DiagnosticWarning(
                        "IcsInUseElsewhere",
                        Diagnostics.IcsInUseElsewhereMessage(elsewhere),
                        IsBlocking: true));
                }

                lwfAdapters.Add(upstream);
            }

            lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));
            warnings.AddRange(Diagnostics.FindForeignLwfWarnings(lwfAdapters, _log));
        }
        catch (HotspotException ex)
        {
            warnings.Add(new DiagnosticWarning(ex.Code, ex.Message, IsBlocking: true));
        }
        catch (Exception ex)
        {
            _log.Error("Fallaron los diagnósticos previos.", ex);
            warnings.Add(new DiagnosticWarning(
                "DiagnosticsFailed",
                "No se pudieron completar los diagnósticos previos: " + ex.Message +
                " Prueba a ejecutar como administrador.",
                IsBlocking: true));
        }

        return warnings;
    }

    /// <summary>
    /// Diagnóstico integrado estructurado (fase 2): adaptador Wi-Fi,
    /// servicio, ICS, upstream con puerta de enlace, conflicto de subred,
    /// ICS en otra conexión y filtros LWF ajenos, cada uno con severidad y
    /// mensaje accionable. Nunca lanza. Ver <see cref="HotspotDiagnostics"/>.
    /// </summary>
    public IReadOnlyList<DiagnosticCheck> RunDiagnostics(
        string? upstreamConnectionName, bool runningInsideService = false,
        HotspotSettings? settings = null) =>
        HotspotDiagnostics.RunAll(
            upstreamConnectionName, _log, runningInsideService, settings);

    /// <summary>
    /// Arranca el hotspot: valida, comprueba administrador y diagnósticos,
    /// levanta el AP Wi-Fi Direct, localiza el adaptador virtual y activa
    /// ICS. Si ya está activo, no hace nada. Ante un fallo revierte lo que
    /// hubiera arrancado y lanza HotspotException con código y mensaje
    /// accionable en español. El estado queda en Error si el fallo fue tras
    /// arrancar el AP, y en Detenido si fue antes (validación, permisos,
    /// preflight).
    /// </summary>
    public async Task StartAsync(
        HotspotSettings settings,
        StartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= new StartOptions();

        if (_state == HotspotState.Activo)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool apStarted = false;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state == HotspotState.Activo)
                return;

            _upnpEnabled = settings.UpnpEnabled;

            // Sesión de red propia huérfana de un proceso anterior: se
            // deshace antes de arrancar en cualquier modo, para no dejar
            // un NAT/firewall/SharedAccess parado conviviendo con ICS.
            if (_ownNetworkState is null)
            {
                IReadOnlyList<string> reconcileWarnings =
                    await _winNatManager.ReconcileOrphanAsync()
                        .ConfigureAwait(false);
                foreach (string warning in reconcileWarnings)
                {
                    RaiseWarning(new DiagnosticWarning(
                        "OwnNetworkReconcileWarning", warning,
                        IsBlocking: false));
                }
            }

            if (settings.NetworkMode == NetworkMode.OwnNetwork)
            {
                await StartOwnNetworkLockedAsync(settings, options, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            if (HotspotValidation.ValidateSsid(settings.Ssid) is { } ssidError)
                throw new HotspotException("InvalidSsid", ssidError);
            if (HotspotValidation.ValidatePassword(settings.Password) is { } passwordError)
                throw new HotspotException("InvalidPassword", passwordError);

            if (!IsAdministrator())
            {
                throw new HotspotException(
                    "NotAdministrator",
                    "Open Hotspot necesita ejecutarse como administrador para crear el " +
                    "punto de acceso y compartir internet con ICS. Cierra el programa, " +
                    "haz clic derecho sobre él y elige «Ejecutar como administrador» " +
                    "(o acepta el aviso de UAC si te lo pide al abrirlo).");
            }

            SetState(HotspotState.Arrancando);
            _clientTracker.ClearSession();
            _log.Info(
                $"Arranque solicitado: SSID «{settings.Ssid}», upstream " +
                (string.IsNullOrWhiteSpace(settings.UpstreamConnectionName)
                    ? "(automático)"
                    : $"«{settings.UpstreamConnectionName}»") +
                (options.ForceSubnetConflict ? ", forzando conflicto de subred si lo hay." : "."));

            // Preflight COM/WMI fuera del hilo llamante (puede ser el de UI).
            PreflightResult preflight = await Task.Run(
                () => Preflight(settings), cancellationToken).ConfigureAwait(false);

            _scopeAddress = preflight.Scope;
            _upstreamConnectionName = preflight.Upstream.Name;
            _log.Info(
                $"Upstream elegido: «{preflight.Upstream.Name}» " +
                $"({preflight.Upstream.DeviceName}), IP " +
                $"{string.Join(", ", preflight.Upstream.IPv4Addresses)}, puerta " +
                $"{string.Join(", ", preflight.Upstream.IPv4Gateways)}. " +
                $"ICS usará la subred de {preflight.Scope}/24 para los clientes.");

            foreach (DiagnosticWarning warning in preflight.Warnings)
            {
                _log.Warn($"[{warning.Code}] {warning.Message}");
                RaiseWarning(warning);
            }

            if (preflight.SubnetConflict is not null && !options.ForceSubnetConflict)
            {
                // Antes de arrancar el AP: no se ha tocado nada.
                throw new HotspotException(
                    "SubnetConflict", preflight.SubnetConflict.Message);
            }

            // 1) AP Wi-Fi Direct legacy (orden probado en la fase 0).
            var ap = new WifiDirectAp(_log);
            ap.ConnectionRequested += OnWifiConnectionRequested;
            ap.Aborted += OnWifiApAborted;
            _wifiAp = ap;
            await ap.StartAsync(settings.Ssid, settings.Password, cancellationToken)
                .ConfigureAwait(false);
            apStarted = true;

            // 2) Localizar el adaptador virtual Wi-Fi Direct conectado.
            ConnectionInfo downstream = await Task.Run(
                () => FindDownstream(preflight.Upstream.Guid, cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
            _downstreamConnectionName = downstream.Name;
            _log.Info(
                $"Downstream localizado: «{downstream.Name}» ({downstream.DeviceName}).");

            // Filtro LWF en el downstream si no se comprobó en el preflight
            // (el adaptador virtual puede no existir hasta que el AP arranca).
            if (!preflight.LwfCheckedAdapterNames.Contains(downstream.Name))
            {
                List<DiagnosticWarning> lwfWarnings = await Task.Run(
                    () => Diagnostics.FindForeignLwfWarnings(
                        new[] { downstream }, _log),
                    CancellationToken.None).ConfigureAwait(false);
                foreach (DiagnosticWarning warning in lwfWarnings)
                {
                    _log.Warn($"[{warning.Code}] {warning.Message}");
                    RaiseWarning(warning);
                }
            }

            // Escucha pasiva DHCP (hostname opción 12) antes de activar
            // ICS: así ya está oyendo cuando los clientes pidan IP. Es
            // best-effort y nunca bloquea el arranque (ver
            // DhcpNameListener); el DHCP que reparte IPs sigue siendo ICS.
            StartDhcpNameListener(preflight.Scope, downstream.Guid);

            // 3) Activar ICS: upstream pública, downstream privada.
            IcsActivation activation = await Task.Run(
                () => IcsManager.EnablePair(
                    preflight.Upstream.Name, preflight.Upstream.Guid,
                    downstream.Name, downstream.Guid, _log),
                CancellationToken.None).ConfigureAwait(false);
            _icsActivation = activation;
            _upstreamConnectionName = activation.UpstreamName;
            _downstreamConnectionName = activation.DownstreamName;

            cancellationToken.ThrowIfCancellationRequested();

            // Estado en caliente para ohctl + vigilante de stop-request.
            // Se borra primero cualquier stop-request viejo para no
            // auto-detenernos nada más arrancar.
            RuntimeStateStore.DeleteStopRequest();
            RuntimeStateStore.WriteState(new HotspotRuntimeState(
                ProcessId: Environment.ProcessId,
                Ssid: settings.Ssid,
                UpstreamConnectionName: _upstreamConnectionName,
                DownstreamConnectionName: _downstreamConnectionName,
                StartedAt: DateTimeOffset.Now,
                State: "Activo"));
            _ownsRuntimeState = true;
            _currentSsid = settings.Ssid;
            _startedAt = DateTimeOffset.Now;
            _activeNetworkMode = NetworkMode.Ics;
            _gatewayAddress = preflight.Scope;

            SetState(HotspotState.Activo);
            StartStopWatcher();
            StartClientPoller();
            _log.Info(
                $"Hotspot activo: SSID «{settings.Ssid}», upstream " +
                $"«{_upstreamConnectionName}» -> downstream «{_downstreamConnectionName}», " +
                $"clientes en la subred de {_scopeAddress}/24.");
        }
        catch (OperationCanceledException)
        {
            _log.Warn("Arranque cancelado; revirtiendo lo que hubiera arrancado.");
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(HotspotState.Detenido);
            throw;
        }
        catch (HotspotException ex)
        {
            _log.Error("El arranque del hotspot falló.", ex);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw;
        }
        catch (Exception ex)
        {
            var wrapped = new HotspotException(
                "StartFailed",
                "No se pudo arrancar el hotspot: " + ex.Message +
                " Revisa el log de Open Hotspot para el detalle y vuelve a intentarlo " +
                "como administrador.",
                ex);
            _log.Error("El arranque del hotspot falló.", wrapped);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw wrapped;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Detiene el hotspot: desactiva ICS solo en el par que activamos o
    /// reutilizamos, para el AP y limpia runtime-state/stop-request.
    /// Idempotente y no lanza: los fallos parciales se registran y se
    /// avisan por <see cref="WarningRaised"/>.
    /// </summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == HotspotState.Detenido
                && _wifiAp is null
                && _icsActivation is null
                && _ownNetworkState is null
                && _dhcpServer is null
                && _dnsServer is null)
            {
                return;
            }

            SetState(HotspotState.Deteniendo);
            _log.Info("Deteniendo el hotspot...");
            StopWatcher();
            StopDhcpNameListener();

            // Red propia: NAT propio primero (consumo apagado =
            // pass-through inmediato), DHCP/DNS despues y deshacer el
            // montaje en orden inverso; por ultimo el AP.
            await StopOwnNetworkServersAsync().ConfigureAwait(false);
            _ownNetworkBackend = null;
            if (_ownNetworkState is not null)
            {
                OwnNetworkState ownState = _ownNetworkState;
                _ownNetworkState = null;
                IReadOnlyList<string> warnings =
                    await _winNatManager.TeardownAsync(ownState)
                        .ConfigureAwait(false);
                foreach (string warning in warnings)
                {
                    RaiseWarning(new DiagnosticWarning(
                        "OwnNetworkTeardownWarning", warning,
                        IsBlocking: false));
                }
                if (warnings.Count == 0)
                    _stoppedSharedAccess = false;
            }
            await RestoreSharedAccessIfNeededAsync().ConfigureAwait(false);

            if (_icsActivation is not null)
            {
                IcsActivation activation = _icsActivation;
                _icsActivation = null;
                try
                {
                    await Task.Run(() => IcsManager.DisablePair(
                        activation.UpstreamName, activation.UpstreamGuid,
                        activation.DownstreamName, activation.DownstreamGuid,
                        _log)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error("No se pudo desactivar ICS del todo al parar.", ex);
                    RaiseWarning(new DiagnosticWarning(
                        "IcsDisableFailed", ex.Message, IsBlocking: false));
                }
            }

            if (_wifiAp is not null)
            {
                _wifiAp.ConnectionRequested -= OnWifiConnectionRequested;
                _wifiAp.Aborted -= OnWifiApAborted;
                _wifiAp.Stop();
                _wifiAp = null;
            }

            if (_ownsRuntimeState)
            {
                RuntimeStateStore.ClearAll();
                _ownsRuntimeState = false;
            }

            _upstreamConnectionName = null;
            _downstreamConnectionName = null;
            _currentSsid = null;
            _startedAt = null;
            _gatewayAddress = null;
            _clientTracker.FlushHistory();
            SetState(HotspotState.Detenido);
            _log.Info("Hotspot detenido.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Clientes conocidos del hotspot. Si está activo, relee la tabla ARP
    /// de la subred ICS (disparando <see cref="ClientSeen"/> por cada MAC
    /// nueva); si no, devuelve lo último conocido.
    /// </summary>
    public IReadOnlyList<HotspotClient> GetClients()
    {
        if (_state == HotspotState.Activo)
        {
            IPAddress scope = _scopeAddress ?? Diagnostics.ScopeAddress();
            IReadOnlyList<HotspotClient> newClients =
                _clientTracker.Refresh(scope, _log);

            foreach (HotspotClient client in newClients)
                RaiseClientSeen(client);
        }

        return _clientTracker.Snapshot(hotspotActive: _state == HotspotState.Activo);
    }

    /// <summary>
    /// Historial completo de clientes conocidos (clients.json), con los de
    /// la sesión actual enriquecidos y marcados como conectados si procede.
    /// Si el hotspot está activo, antes relee la tabla ARP como
    /// <see cref="GetClients"/>.
    /// </summary>
    public IReadOnlyList<HotspotClient> GetClientHistory()
    {
        if (_state == HotspotState.Activo)
            GetClients();
        return _clientTracker.HistorySnapshot(
            hotspotActive: _state == HotspotState.Activo);
    }

    /// <summary>
    /// Renombra un cliente por MAC de forma persistente (nombre vacío o
    /// null lo quita). Funciona esté o no conectado, e incluso antes de que
    /// se conecte por primera vez. Lanza HotspotException
    /// "InvalidMacAddress"/"InvalidClientName" si los datos no valen.
    /// </summary>
    public HotspotClient RenameClient(string macAddress, string? customName) =>
        _clientTracker.Rename(
            macAddress, customName, hotspotActive: _state == HotspotState.Activo);

    /// <summary>
    /// Detiene el hotspot si estaba en marcha (best-effort, con espera
    /// acotada) y libera el motor. No llamarlo desde un handler de eventos
    /// del propio motor durante un arranque/parada en curso.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        StopWatcher();
        StopDhcpNameListener();

        bool stopped = true;
        if (_state is HotspotState.Activo or HotspotState.Arrancando
            or HotspotState.Deteniendo or HotspotState.Error)
        {
            try
            {
                stopped = StopAsync().Wait(TimeSpan.FromSeconds(45));
                if (!stopped)
                    _log.Warn("Dispose: la parada del hotspot no terminó en 45 s.");
            }
            catch (Exception ex)
            {
                _log.Error("Dispose: falló la parada del hotspot.", ex);
            }
        }

        // No disponer _gate nunca: un StartAsync/Reconcile en vuelo o
        // en cola (estado aún Detenido durante el preflight) lo está
        // usando y su Release final lanzaría ObjectDisposedException,
        // dejando el motor inutilizable. Un SemaphoreSlim sin
        // WaitHandle materializado lo recoge el GC sin problema.
        _ = stopped;
    }

    // ------------------------------------------------------------------
    // Red propia (experimental): WinNAT + DHCP/DNS propios
    // ------------------------------------------------------------------

    /// <summary>
    /// Arranque en modo red propia. Asume _gate adquirido (lo llama
    /// StartAsync). Preflight completo antes de tocar nada; después
    /// AP → downstream → (SharedAccess si su DHCP standalone ocupa los
    /// puertos) → IP gateway/forwarding/NAT/firewall → DNS → DHCP.
    /// Ante cualquier fallo deshace en orden inverso y relanza; el estado
    /// queda en Error si el AP ya había arrancado, Detenido si el fallo
    /// fue de preflight.
    /// </summary>
    private async Task StartOwnNetworkLockedAsync(
        HotspotSettings settings, StartOptions options,
        CancellationToken cancellationToken)
    {
        bool apStarted = false;
        try
        {
            if (HotspotValidation.ValidateSsid(settings.Ssid) is { } ssidError)
                throw new HotspotException("InvalidSsid", ssidError);
            if (HotspotValidation.ValidatePassword(settings.Password) is { } passwordError)
                throw new HotspotException("InvalidPassword", passwordError);
            HotspotValidation.NormalizeOwnNetwork(settings);
            if (HotspotValidation.ValidateOwnNetwork(settings) is { } ownError)
                throw new HotspotException("InvalidOwnNetworkSettings", ownError);

            if (!IsAdministrator())
            {
                throw new HotspotException(
                    "NotAdministrator",
                    "El modo red propia necesita ejecutarse como administrador " +
                    "(o a través del servicio Open Hotspot) para crear el punto " +
                    "de acceso, el NAT propio y las reglas de firewall. Sin el " +
                    "servicio, cierra el programa, haz clic derecho sobre él y " +
                    "elige «Ejecutar como administrador».");
            }

            SetState(HotspotState.Arrancando);
            _clientTracker.ClearSession();
            _log.Info(
                $"Arranque solicitado en modo RED PROPIA (experimental): SSID " +
                $"«{settings.Ssid}», upstream " +
                (string.IsNullOrWhiteSpace(settings.UpstreamConnectionName)
                    ? "(automático)"
                    : $"«{settings.UpstreamConnectionName}»") +
                $", gateway {settings.OwnNetworkGatewayAddress}/24.");

            IPAddress gateway = IPAddress.Parse(settings.OwnNetworkGatewayAddress);

            // Preflight 1 (COM): upstream, ICS ajeno, conflicto de subred, LWF.
            PreflightResult preflight = await Task.Run(
                () => PreflightOwnNetwork(settings, gateway), cancellationToken)
                .ConfigureAwait(false);
            _scopeAddress = gateway;
            _upstreamConnectionName = preflight.Upstream.Name;
            _log.Info(
                $"Red propia: upstream elegido «{preflight.Upstream.Name}» " +
                $"({preflight.Upstream.DeviceName}), IP " +
                $"{string.Join(", ", preflight.Upstream.IPv4Addresses)}, puerta " +
                $"{string.Join(", ", preflight.Upstream.IPv4Gateways)}. " +
                $"Clientes en {HotspotValidation.SubnetPrefix(gateway)} con " +
                $"gateway/DNS {gateway}.");

            foreach (DiagnosticWarning warning in preflight.Warnings)
            {
                _log.Warn($"[{warning.Code}] {warning.Message}");
                RaiseWarning(warning);
            }

            if (preflight.SubnetConflict is not null && !options.ForceSubnetConflict)
                throw new HotspotException(
                    "SubnetConflict", preflight.SubnetConflict.Message);

            // Preflight 2: backend NAT. Con driver ohfilter 0.4+ se
            // usa el NAT propio (sin WinNAT ni ruta por defecto
            // obligada: inyectamos por el upstream elegido). Sin
            // driver, la ruta WinNAT de siempre con sus puertas.
            (int? upstreamIndex, List<IPAddress> upstreamDns) =
                ResolveNicInfo(preflight.Upstream.Guid);
            FilterDriverClient? driverProbe =
                FilterDriverClient.TryOpen(out string driverReason);
            OwnNetworkNatBackend backend = driverProbe is not null
                ? OwnNetworkNatBackend.DriverNat
                : OwnNetworkNatBackend.WinNat;
            if (driverProbe is not null)
            {
                _log.Info(
                    $"Red propia: driver ohfilter {driverProbe.DriverMajor}." +
                    $"{driverProbe.DriverMinor} con captura+inyeccion+consumo; " +
                    "backend NAT propio (sin ICS ni WinNAT).");
                driverProbe.Dispose();
            }
            else
            {
                _log.Warn(
                    $"Red propia: sin driver NAT utilizable ({driverReason}); " +
                    "se intentara la ruta WinNAT.");
            }
            OwnNetworkPlan plan = OwnNetworkPlan.Resolve(settings, upstreamDns);
            _log.Info(
                $"Red propia: pool DHCP {plan.PoolStart}–{plan.PoolEnd}, " +
                $"{plan.Reservations.Count} reserva(s), DNS upstream " +
                $"{string.Join(", ", plan.DnsUpstreams)} ({plan.DnsUpstreamSource}), " +
                $"bloqueo DNS {(settings.DnsBlockingEnabled ? "activado" : "desactivado")}" +
                (settings.DnsBlocklistPath is not null
                    ? $" con lista «{settings.DnsBlocklistPath}»"
                    : " sin archivo de lista") + ".");

            if (settings.DnsBlockingEnabled
                && settings.DnsBlocklistPath is { } blocklistPath
                && !File.Exists(blocklistPath))
            {
                var warning = new DiagnosticWarning(
                    "DnsBlocklistMissing",
                    $"El archivo de lista de bloqueo DNS «{blocklistPath}» no " +
                    "existe; el hotspot arrancará sin bloquear dominios. " +
                    "Revisa la ruta en los ajustes de red propia.",
                    IsBlocking: false);
                _log.Warn($"[{warning.Code}] {warning.Message}");
                RaiseWarning(warning);
            }

            WinNatQueryResult? query = null;
            if (backend == OwnNetworkNatBackend.WinNat)
            {
            query = await _winNatManager.QueryAsync(
                preflight.Upstream.Name, gateway: gateway).ConfigureAwait(false);
            bool adoptNat = _winNatManager.ValidateNatPreflight(
                query, plan.SubnetPrefix);
            _log.Info(adoptNat
                ? $"Red propia: ya existe nuestro NAT «{WinNatManager.NatName}» " +
                  $"({plan.SubnetPrefix}); se adoptará."
                : "Red propia: proveedor WinNAT presente y sin NAT ajeno. " +
                  "Puertas 1 y 2 del spike D superadas.");
            }

            if (query is not null && query.DefaultRoutes.Count > 0)
            {
                DefaultRouteInfo best = query.DefaultRoutes[0];
                bool viaUpstream =
                    string.Equals(best.InterfaceAlias, preflight.Upstream.Name,
                                  StringComparison.OrdinalIgnoreCase)
                    || (upstreamIndex is not null
                        && best.InterfaceIndex == upstreamIndex.Value);
                if (!viaUpstream)
                {
                    throw new HotspotException(
                        "DefaultRouteElsewhere",
                        $"La ruta por defecto de este PC sale por " +
                        $"«{best.InterfaceAlias}» (puerta {best.NextHop}), no por " +
                        $"la conexión elegida «{preflight.Upstream.Name}». WinNAT " +
                        "no permite fijar el upstream como ICS: los clientes " +
                        "saldrían por la ruta por defecto del PC, no por la " +
                        "conexión que elegiste. Elige «{best.InterfaceAlias}» " +
                        "como conexión a compartir, o ajusta las métricas de " +
                        "interfaz en Windows para que la ruta por defecto pase " +
                        $"por «{preflight.Upstream.Name}», y reintenta.");
                }
                _log.Info(
                    $"Red propia: la ruta por defecto sale por " +
                    $"«{best.InterfaceAlias}» (puerta {best.NextHop}), como debe.");
            }
            else if (query is not null)
            {
                _log.Warn(
                    "Red propia: no se detectó ruta por defecto IPv4; se sigue, " +
                    "pero los clientes podrían no tener internet si el upstream " +
                    "no tiene salida real.");
            }

            IReadOnlyList<string> portConflictsBeforeAp =
                OwnNetworkPortProbe.FindConflicts(gateway);
            if (portConflictsBeforeAp.Count > 0)
            {
                _log.Info(
                    "Red propia: antes de arrancar el AP ya hay escucha en " +
                    string.Join("; ", portConflictsBeforeAp) +
                    ". Si sigue tras arrancar el AP, se intentará parar " +
                    "SharedAccess (DHCP standalone de ICS) durante la sesión.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            // 1) AP Wi-Fi Direct legacy (mismo orden probado que ICS).
            var ap = new WifiDirectAp(_log);
            ap.ConnectionRequested += OnWifiConnectionRequested;
            ap.Aborted += OnWifiApAborted;
            _wifiAp = ap;
            await ap.StartAsync(settings.Ssid, settings.Password, cancellationToken)
                .ConfigureAwait(false);
            apStarted = true;
            _log.Info("Red propia: AP Wi-Fi Direct en marcha.");

            // 2) Adaptador virtual downstream.
            ConnectionInfo downstream = await Task.Run(
                () => FindDownstream(preflight.Upstream.Guid, cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
            _downstreamConnectionName = downstream.Name;
            _log.Info(
                $"Red propia: downstream localizado «{downstream.Name}» " +
                $"({downstream.DeviceName}).");

            if (!preflight.LwfCheckedAdapterNames.Contains(downstream.Name))
            {
                List<DiagnosticWarning> lwfWarnings = await Task.Run(
                    () => Diagnostics.FindForeignLwfWarnings(
                        new[] { downstream }, _log),
                    CancellationToken.None).ConfigureAwait(false);
                foreach (DiagnosticWarning warning in lwfWarnings)
                {
                    _log.Warn($"[{warning.Code}] {warning.Message}");
                    RaiseWarning(warning);
                }
            }

            int? downstreamIndex = ResolveInterfaceIndex(downstream.Guid);
            if (downstreamIndex is null)
            {
                throw new HotspotException(
                    "NoDownstream",
                    $"No se pudo resolver el índice IPv4 del adaptador virtual " +
                    $"«{downstream.Name}». Sin él, el DHCP propio no puede " +
                    "limitarse a responder solo en el hotspot (podría contestar " +
                    "en la red upstream), así que no se arranca. Apaga y " +
                    "enciende el Wi-Fi y reintenta.");
            }

            // 3) Puertos 67/53: si el DHCP standalone de ICS apareció con
            // el AP (puerta 3 del spike D), parar SharedAccess durante la
            // sesión y comprobar que el AP sobrevive.
            bool sharedAccessWasRunning = await Task.Run(
                () => SharedAccessService.IsRunning(_log)).ConfigureAwait(false);
            await EnsureOwnNetworkPortsFreeAsync(gateway, downstream)
                .ConfigureAwait(false);

            // 4) IP gateway + firewall (+RSC con driver; +forwarding
            // y WinNAT sin el).
            OwnNetworkState ownState = await _winNatManager.SetupAsync(
                new OwnNetworkSetupRequest(
                    Gateway: gateway,
                    NatPrefix: plan.SubnetPrefix,
                    DownstreamAlias: downstream.Name,
                    DownstreamInterfaceIndex: downstreamIndex.Value,
                    UpstreamAlias: preflight.Upstream.Name,
                    UpstreamInterfaceIndex: upstreamIndex ?? 0,
                    SharedAccessWasRunning: sharedAccessWasRunning,
                    StoppedSharedAccess: _stoppedSharedAccess),
                backend)
                .ConfigureAwait(false);
            _ownNetworkState = ownState;
            _ownNetworkBackend = backend.ToString();

            cancellationToken.ThrowIfCancellationRequested();

            // 5) DNS propio en la gateway.
            _log.Info(
                $"Red propia: arrancando el DNS propio en {gateway}:53 " +
                $"(upstream {string.Join(", ", plan.DnsUpstreams)})...");
            var dnsOptions = new DnsServerOptions
            {
                ListenAddress = gateway,
                ListenPort = 53,
                EnableTcp = true,
                Upstreams = plan.DnsUpstreams
                    .Select(ip => new IPEndPoint(ip, 53))
                    .ToList(),
                AllowedClientNetwork = plan.SubnetPrefix,
                BlockingEnabled = settings.DnsBlockingEnabled,
                BlockResponse = settings.DnsBlockResponse,
                BlocklistPath = settings.DnsBlocklistPath,
                StaticHosts = BuildStaticHosts(settings, gateway),
            };
            _dnsBlocklistPath = settings.DnsBlocklistPath;
            var dnsServer = new DnsServer(dnsOptions, _log);
            _dnsServer = dnsServer;
            try
            {
                await dnsServer.StartAsync(CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                           or System.Net.Sockets.SocketException)
            {
                throw new HotspotException(
                    "DnsPortUnavailable",
                    $"No se pudo arrancar el DNS propio en {gateway}:53: " +
                    ex.Message + " Suele ser el proxy DNS de ICS/SharedAccess " +
                    "o un servidor DNS local ocupando el puerto 53. Revisa " +
                    "quién escucha con «netstat -ano | findstr :53» como " +
                    "administrador.",
                    ex);
            }
            _log.Info(
                $"Red propia: DNS propio en marcha ({dnsServer.BlockedDomainCount} " +
                "dominio(s) bloqueado(s) cargado(s)).");

            // 5D) NAT propio sobre el driver (antes del DHCP: el
            // primer paquete del cliente ya se traduce).
            if (backend == OwnNetworkNatBackend.DriverNat)
            {
                await StartDriverNatAsync(
                    preflight.Upstream, downstream,
                    upstreamIndex, downstreamIndex.Value, gateway)
                    .ConfigureAwait(false);

                // 5U) UPnP IGD sobre los mapeos explicitos del NAT
                // propio (T012-T014): la Xbox descubre la gateway y
                // pide sus puertos. Fallo suave: si SSDP/HTTP no
                // pueden atarse, el hotspot sigue sin UPnP (la NAT ya
                // sale abierta por el mapeo endpoint-independent).
                // El contexto se guarda aunque el interruptor este
                // apagado, para poder encenderlo en caliente.
                _upnpGateway = gateway;
                _upnpDownstream = downstream;
                if (settings.UpnpEnabled)
                {
                    StartUpnp(gateway, downstream);
                }
                else
                {
                    _log.Info(
                        "UPnP IGD desactivado por el interruptor " +
                        "(ohctl upnp on para activarlo en caliente); " +
                        "la NAT propia sigue con mapeo " +
                        "endpoint-independent.");
                    _lastUpnpStatus = new OwnNetworkUpnpStatus(
                        Running: false,
                        GatewayAddress: gateway.ToString(),
                        ExternalAddress:
                            _driverNatGateway?.ExternalAddressOrNull?.ToString(),
                        HttpPort: 5000,
                        Mappings: Array.Empty<UpnpMappingSnapshot>(),
                        SsdpSearches: 0, SoapActions: 0, Rejected: 0,
                        LastError: null,
                        Enabled: false);
                }
            }

            // 6) DHCP propio anunciando gateway como gateway y DNS.
            _log.Info(
                $"Red propia: arrancando el DHCP propio (pool " +
                $"{plan.PoolStart}–{plan.PoolEnd}, gateway/DNS {gateway})...");
            var dhcpOptions = new DhcpServerOptions
            {
                ServerAddress = gateway,
                InterfaceIndex = downstreamIndex.Value,
                SubnetMask = IPAddress.Parse("255.255.255.0"),
                GatewayAddress = gateway,
                PoolStart = plan.PoolStart,
                PoolEnd = plan.PoolEnd,
                DnsServers = new[] { gateway },
                DomainName = settings.LocalDomain,
                Reservations = plan.Reservations,
            };
            var dhcpServer = new DhcpServer(dhcpOptions, _log);
            dhcpServer.HostnameDiscovered += OnDhcpHostnameDiscovered;
            dhcpServer.LeaseGranted += OnDhcpLeaseGranted;
            dhcpServer.LeaseRenewed += OnDhcpLeaseRenewed;
            dhcpServer.LeaseReleased += OnDhcpLeaseEnded;
            dhcpServer.LeaseExpired += OnDhcpLeaseEnded;
            _dhcpServer = dhcpServer;
            await dhcpServer.StartAsync(CancellationToken.None)
                .ConfigureAwait(false);
            _log.Info("Red propia: DHCP propio en marcha.");
            // Sembrar en el NAT las concesiones recuperadas de disco:
            // sin esto, un cliente con lease vigente que aun no
            // renueva quedaria aprendido solo por captura (sin la
            // proteccion anti-spoof de la MAC sembrada).
            foreach (DhcpLeaseInfo lease in dhcpServer.GetActiveLeases())
                LearnNatClient(lease.IpAddress, lease.MacAddress);

            cancellationToken.ThrowIfCancellationRequested();

            RuntimeStateStore.DeleteStopRequest();
            RuntimeStateStore.WriteState(new HotspotRuntimeState(
                ProcessId: Environment.ProcessId,
                Ssid: settings.Ssid,
                UpstreamConnectionName: _upstreamConnectionName,
                DownstreamConnectionName: _downstreamConnectionName,
                StartedAt: DateTimeOffset.Now,
                State: "Activo",
                NetworkMode: nameof(NetworkMode.OwnNetwork),
                GatewayAddress: gateway.ToString()));
            _ownsRuntimeState = true;
            _currentSsid = settings.Ssid;
            _startedAt = DateTimeOffset.Now;
            _activeNetworkMode = NetworkMode.OwnNetwork;
            _gatewayAddress = gateway;

            SetState(HotspotState.Activo);
            StartStopWatcher();
            StartClientPoller();
            _log.Info(
                $"Hotspot activo en RED PROPIA: SSID «{settings.Ssid}», " +
                $"upstream «{_upstreamConnectionName}» -> downstream " +
                $"«{_downstreamConnectionName}», clientes en " +
                $"{plan.SubnetPrefix} (pool {plan.PoolStart}–{plan.PoolEnd}), " +
                (backend == OwnNetworkNatBackend.DriverNat
                    ? "NAT propio via driver ohfilter (captura/consumo/inyeccion), "
                    : $"NAT WinNAT «{WinNatManager.NatName}», ") +
                $"DHCP/DNS propios en {gateway}.");
        }
        catch (OperationCanceledException)
        {
            _log.Warn("Arranque en red propia cancelado; revirtiendo todo.");
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(HotspotState.Detenido);
            throw;
        }
        catch (HotspotException ex)
        {
            _log.Error("El arranque en red propia falló.", ex);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw;
        }
        catch (Exception ex)
        {
            var wrapped = new HotspotException(
                "StartFailed",
                "No se pudo arrancar el hotspot en modo red propia: " +
                ex.Message + " Revisa el log de Open Hotspot para el detalle; " +
                "el modo ICS sigue disponible como alternativa estable.",
                ex);
            _log.Error("El arranque en red propia falló.", wrapped);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw wrapped;
        }
    }

    /// <summary>
    /// Preflight COM de la red propia: mismo upstream que ICS, pero el
    /// conflicto se mide contra la subred propia y cualquier ICS activo
    /// (también en el upstream o el virtual) bloquea: su DHCP/DNS
    /// competirían con los nuestros y no se toca configuración ajena.
    /// </summary>
    private PreflightResult PreflightOwnNetwork(
        HotspotSettings settings, IPAddress gateway)
    {
        using var manager = new IcsManager();
        if (!manager.SharingInstalled)
            throw IcsManager.IcsUnavailableException();

        List<IcsConnection> connections = manager.Enumerate();
        List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();

        List<IcsConnection> sharing = connections
            .Where(c => c.Info.SharingEnabled)
            .ToList();
        if (sharing.Count > 0)
        {
            string list = string.Join(", ", sharing.Select(c => $"«{c.Info.Name}»"));
            throw new HotspotException(
                "IcsInUseElsewhere",
                $"El uso compartido de internet (ICS) está activo en {list} y " +
                "el modo red propia no puede convivir con él: el DHCP/DNS de " +
                "ICS competiría con los de Open Hotspot por los puertos 67/53. " +
                "Detén el hotspot en modo ICS (o el hotspot móvil de Windows) " +
                "antes de arrancar en red propia.");
        }

        (ConnectionInfo? upstream, DiagnosticWarning? problem) =
            Diagnostics.ResolveUpstream(
                infos, settings.UpstreamConnectionName, gateway);
        if (upstream is null)
        {
            throw new HotspotException(
                problem?.Code ?? "NoUpstream",
                problem?.Message ?? "No se encontró una conexión upstream.");
        }

        if (!upstream.IsUpstreamCandidate)
        {
            _log.Warn(
                $"La upstream elegida «{upstream.Name}» no parece tener internet " +
                $"(estado {upstream.StatusText}, puerta " +
                $"{(upstream.IPv4Gateways.Count > 0 ? string.Join(", ", upstream.IPv4Gateways) : "ninguna")}); " +
                "se intenta igualmente porque fue elección explícita o la única opción.");
        }

        var warnings = new List<DiagnosticWarning>();
        DiagnosticWarning? subnetConflict = null;
        if (Diagnostics.HasSubnetConflict(upstream, gateway))
        {
            subnetConflict = new DiagnosticWarning(
                "SubnetConflict",
                $"Conflicto de subred: la conexión upstream «{upstream.Name}» ya " +
                $"está en la red {HotspotValidation.SubnetPrefix(gateway)}, la " +
                "misma que la red propia quiere usar para los clientes " +
                $"(gateway {gateway}). Con dos interfaces en la misma subred " +
                "el NAT no puede distinguir dentro de fuera. Cambia la IP " +
                "gateway de la red propia en los ajustes a otra subred libre " +
                "(por ejemplo 192.168.150.1) o elige otra conexión upstream.",
                IsBlocking: true);
            warnings.Add(subnetConflict);
        }

        var lwfAdapters = new List<ConnectionInfo> { upstream };
        lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));
        warnings.AddRange(Diagnostics.FindForeignLwfWarnings(lwfAdapters, _log));

        return new PreflightResult(
            upstream,
            gateway,
            subnetConflict,
            warnings,
            new HashSet<string>(
                lwfAdapters.Select(a => a.Name), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Garantiza UDP 67 y UDP/TCP 53 libres para DHCP/DNS propios tras
    /// arrancar el AP. Si hay escucha y SharedAccess está en marcha, lo
    /// para durante la sesión (sin cambiar su tipo de inicio), verifica
    /// que el AP sobrevive y que los puertos quedan libres. Todo lo que
    /// se pare aquí se restaura en la parada/rollback
    /// (<see cref="_stoppedSharedAccess"/> + estado persistente).
    /// </summary>
    private async Task EnsureOwnNetworkPortsFreeAsync(
        IPAddress gateway, ConnectionInfo downstream)
    {
        IReadOnlyList<string> conflicts =
            OwnNetworkPortProbe.FindConflicts(gateway);
        if (conflicts.Count == 0)
        {
            _log.Info(
                "Red propia: puertos UDP 67 y UDP/TCP 53 libres; no hay DHCP " +
                "standalone de ICS compitiendo.");
            return;
        }

        _log.Warn(
            "Red propia: puertos ocupados tras arrancar el AP: " +
            string.Join("; ", conflicts) +
            ". Probable DHCP/DNS standalone de ICS (SharedAccess).");

        bool sharedAccessRunning = await Task.Run(
            () => SharedAccessService.IsRunning(_log)).ConfigureAwait(false);
        if (!sharedAccessRunning)
        {
            throw PortsInUseException(conflicts);
        }

        _log.Info(
            "Red propia: parando SharedAccess durante la sesión para liberar " +
            "los puertos 67/53 (se restaurará al detener el hotspot; " +
            "mientras tanto no habrá hotspot móvil de Windows ni red WSL2 nueva).");
        bool stopped = await Task.Run(() => SharedAccessService.Stop(_log))
            .ConfigureAwait(false);
        if (!stopped)
        {
            throw new HotspotException(
                "SharedAccessStopFailed",
                "No se pudo parar el servicio SharedAccess (ICS), cuyo DHCP " +
                "standalone ocupa los puertos que necesita la red propia (" +
                string.Join("; ", conflicts) +
                "). Revisa el servicio «Conexión compartida a Internet (ICS)» " +
                "en services.msc o usa el modo ICS.");
        }
        _stoppedSharedAccess = true;

        // ¿Sobrevive el AP sin SharedAccess? (puerta 3 del spike D: no se
        // puede saber sin probar en este hardware; si muere, rollback.)
        await Task.Delay(1000).ConfigureAwait(false);
        bool apAlive = await Task.Run(() =>
        {
            using var manager = new IcsManager();
            return manager.Enumerate()
                .Select(c => c.Info)
                .Any(c => IcsManager.NormalizeGuid(c.Guid)
                          == IcsManager.NormalizeGuid(downstream.Guid)
                          && c.IsConnected);
        }).ConfigureAwait(false);
        if (!apAlive)
        {
            throw new HotspotException(
                "SharedAccessKillsAp",
                "Al parar SharedAccess para liberar el DHCP, el adaptador " +
                $"virtual del AP «{downstream.Name}» dejó de estar conectado: " +
                "en este equipo el AP depende de ICS (puerta 3 del spike D). " +
                "El modo red propia no es viable aquí tal cual; se ha " +
                "revertido todo y SharedAccess se restaurará. Usa el modo ICS.");
        }
        _log.Info(
            "Red propia: el AP sigue en pie sin SharedAccess. Puerta 3 del " +
            "spike D superada en este equipo.");

        // Esperar a que los sockets se liberen de verdad.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (true)
        {
            conflicts = OwnNetworkPortProbe.FindConflicts(gateway);
            if (conflicts.Count == 0)
            {
                _log.Info("Red propia: puertos 67/53 libres tras parar SharedAccess.");
                return;
            }
            if (DateTime.UtcNow >= deadline)
                throw PortsInUseException(conflicts);
            await Task.Delay(500).ConfigureAwait(false);
        }
    }

    private static HotspotException PortsInUseException(
        IReadOnlyList<string> conflicts) => new(
        "OwnNetworkPortsInUse",
        "Los puertos que necesita la red propia están ocupados: " +
        string.Join("; ", conflicts) +
        ". El DHCP propio necesita UDP 67 y el DNS UDP/TCP 53 en exclusiva. " +
        "Identifica al dueño con «netstat -ano | findstr /R \\\":67 :53\\\"» " +
        "en PowerShell como administrador (suele ser ICS/SharedAccess, un " +
        "servidor DHCP/DNS local o un hotspot de otro programa), ciérralo " +
        "y reintenta; o usa el modo ICS.");

    /// <summary>
    /// Para NAT propio, DHCP y DNS si estan en marcha (idempotente).
    /// El NAT va primero: apagar el consumo devuelve el trafico a
    /// pass-through al instante (fail-open).
    /// </summary>
    private async Task StopOwnNetworkServersAsync()
    {
        // UPnP primero: retira el anuncio (byebye) y sus mapeos
        // explicitos antes de apagar el NAT que los sostiene, y
        // restaura el rango de consumo (StopUpnpLocked).
        StopUpnpLocked();
        _upnpGateway = null;
        _upnpDownstream = null;

        if (_driverNatGateway is not null)
        {
            DriverNatGateway gateway = _driverNatGateway;
            // No se anula: GetNatStatus conserva la foto de la sesion.
            gateway.Stop();
        }

        if (_dhcpServer is not null)
        {
            DhcpServer dhcp = _dhcpServer;
            _dhcpServer = null;
            dhcp.HostnameDiscovered -= OnDhcpHostnameDiscovered;
            dhcp.LeaseGranted -= OnDhcpLeaseGranted;
            dhcp.LeaseRenewed -= OnDhcpLeaseRenewed;
            dhcp.LeaseReleased -= OnDhcpLeaseEnded;
            dhcp.LeaseExpired -= OnDhcpLeaseEnded;
            try
            {
                await dhcp.StopAsync().ConfigureAwait(false);
                _log.Info("Red propia: DHCP propio detenido.");
            }
            catch (Exception ex)
            {
                _log.Error("No se pudo detener el DHCP propio limpiamente.", ex);
            }
            dhcp.Dispose();
        }

        if (_dnsServer is not null)
        {
            DnsServer dns = _dnsServer;
            _dnsServer = null;
            try
            {
                await dns.StopAsync().ConfigureAwait(false);
                _log.Info("Red propia: DNS propio detenido.");
            }
            catch (Exception ex)
            {
                _log.Error("No se pudo detener el DNS propio limpiamente.", ex);
            }
            _lastDnsStatus = SnapshotDnsStatus(dns, running: false);
            dns.Dispose();
        }
    }

    /// <summary>
    /// Restaura SharedAccess si lo paramos y el deshacer de WinNAT no lo
    /// hizo ya (p. ej. el montaje falló antes de crear el estado).
    /// </summary>
    private async Task RestoreSharedAccessIfNeededAsync()
    {
        if (!_stoppedSharedAccess)
            return;
        _stoppedSharedAccess = false;
        bool started = await Task.Run(() => SharedAccessService.Start(_log))
            .ConfigureAwait(false);
        if (started)
        {
            _log.Info("Red propia: SharedAccess restaurado.");
        }
        else
        {
            RaiseWarning(new DiagnosticWarning(
                "SharedAccessRestoreFailed",
                "No se pudo volver a arrancar el servicio SharedAccess (ICS) " +
                "tras la sesión de red propia. Sin él no funcionarán el modo " +
                "ICS ni el hotspot móvil de Windows: arráncalo a mano en " +
                "services.msc («Conexión compartida a Internet (ICS)») o con " +
                "«sc.exe start SharedAccess» como administrador.",
                IsBlocking: false));
        }
    }

    private OwnNetworkDnsStatus SnapshotDnsStatus(DnsServer dns, bool running) =>
        new(
            Running: running,
            Statistics: dns.GetStatistics(),
            BlockedDomainCount: dns.BlockedDomainCount,
            BlockingEnabled: dns.BlockingEnabled,
            BlockResponse: dns.BlockResponseMode,
            Upstreams: dns.Upstreams.Select(u => u.Address.ToString()).ToList(),
            BlocklistPath: _dnsBlocklistPath);

    private static IReadOnlyDictionary<string, IReadOnlyList<IPAddress>>
        BuildStaticHosts(HotspotSettings settings, IPAddress gateway)
    {
        var hosts = new Dictionary<string, IReadOnlyList<IPAddress>>(
            StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.LocalDomain))
        {
            hosts[$"gateway.{settings.LocalDomain}"] = new[] { gateway };
            hosts[$"hotspot.{settings.LocalDomain}"] = new[] { gateway };
        }
        return hosts;
    }

    private void OnDhcpHostnameDiscovered(
        object? sender, DhcpHostnameDiscoveredEventArgs e)
    {
        // La fuente más fiable del nombre: la opción 12 del propio
        // cliente. Pisa el nombre detectado por mDNS/NetBIOS, nunca el
        // personalizado (ver ClientTracker.NoteName).
        _clientTracker.NoteName(e.MacAddress, e.Hostname, overwriteExisting: true);
        _log.Info(
            $"Red propia: hostname DHCP de {e.MacAddress}: «{e.Hostname}»" +
            (e.IpAddress is not null ? $" ({e.IpAddress})" : "") + ".");
    }

    private void OnDhcpLeaseGranted(object? sender, DhcpLeaseEventArgs e)
    {
        LearnNatClient(e.Lease.IpAddress, e.Lease.MacAddress);
        HotspotClient? seen = _clientTracker.NoteClientEvent(
            e.Lease.MacAddress, e.Lease.IpAddress.ToString(),
            e.Lease.Hostname, source: "concesion DHCP", _log);
        if (seen is not null)
            RaiseClientSeen(seen);
        _log.Info(
            $"Red propia: concesión DHCP {e.Lease.IpAddress} a {e.Lease.MacAddress}" +
            (e.Lease.Hostname is not null ? $" «{e.Lease.Hostname}»" : "") +
            (e.Lease.IsReservation ? " (reserva)" : "") +
            $" hasta {e.Lease.ExpiresAt.ToLocalTime():HH:mm}.");
        if (e.Lease.Hostname is not null)
        {
            _clientTracker.NoteName(
                e.Lease.MacAddress, e.Lease.Hostname, overwriteExisting: true);
        }
    }

    private void OnDhcpLeaseRenewed(object? sender, DhcpLeaseEventArgs e)
    {
        LearnNatClient(e.Lease.IpAddress, e.Lease.MacAddress);
        _clientTracker.NoteClientEvent(
            e.Lease.MacAddress, e.Lease.IpAddress.ToString(),
            e.Lease.Hostname, source: "renovacion DHCP", _log);
        _log.Info(
            $"Red propia: concesión DHCP renovada {e.Lease.IpAddress} a " +
            $"{e.Lease.MacAddress} hasta {e.Lease.ExpiresAt.ToLocalTime():HH:mm}.");
    }

    private void OnDhcpLeaseEnded(object? sender, DhcpLeaseEventArgs e)
    {
        _log.Info(
            $"Red propia: concesión DHCP terminada {e.Lease.IpAddress} de " +
            $"{e.Lease.MacAddress} ({e.EndReason}).");
        // RELEASE/DECLINE es desconexion explicita en tiempo real; la
        // expiracion de la concesion no prueba desasociacion.
        if (e.EndReason is DhcpLeaseEndReason.Released
            or DhcpLeaseEndReason.Declined)
        {
            _clientTracker.NoteDisconnected(
                e.Lease.MacAddress, $"DHCP {e.EndReason}", _log);
        }
    }


    /// <summary>Siembra la MAC de un cliente en el NAT propio (DHCP).</summary>
    private void LearnNatClient(IPAddress ip, string macAddress)
    {
        if (_driverNatGateway is null) return;
        string hex = macAddress.Replace(":", "").Replace("-", "");
        if (hex.Length != 12) return;
        try
        {
            byte[] mac = Convert.FromHexString(hex);
            _driverNatGateway.LearnClient(ip, mac);
        }
        catch (FormatException) { /* MAC rara: el router la aprendera por captura */ }
    }

    /// <summary>
    /// Arranca la puerta NAT sobre el driver: resuelve identidades de
    /// adaptador en el driver (IfIndex/NetLuid/MAC), IP externa y red
    /// upstream, y enciende captura+consumo+bucle. Cualquier fallo
    /// lanza HotspotException accionable y el arranque revierte todo
    /// (ICS sigue disponible); nunca queda un NAT a medias.
    /// </summary>
    private async Task StartDriverNatAsync(
        ConnectionInfo upstream, ConnectionInfo downstream,
        int? upstreamIndex, int downstreamIndex, IPAddress gateway)
    {
        FilterDriverClient driver = FilterDriverClient.TryOpen(
            out string reason)
            ?? throw new HotspotException(
                "DriverNatUnavailable",
                $"El driver NAT dejo de responder antes de arrancar ({reason}). " +
                "Se revierte la red propia; el modo ICS sigue disponible.");
        try
        {
            // La MAC del adaptador virtual puede tardar un poco tras
            // el Restart (consulta OID en work item): reintentar ~5 s.
            FilterAdapterInfo? down = null;
            FilterAdapterInfo? up = null;
            for (int attempt = 0; attempt < 10; attempt++)
            {
                IReadOnlyList<FilterAdapterInfo> adapters = driver.GetAdapters();
                down = MatchFilterAdapter(adapters, downstreamIndex, downstream.Name);
                up = MatchFilterAdapter(adapters, upstreamIndex, upstream.Name);
                if (down?.MacAddress is { Length: 6 }
                    && up?.MacAddress is { Length: 6 })
                    break;
                await Task.Delay(500).ConfigureAwait(false);
            }
            if (down is null || up is null)
            {
                throw new HotspotException(
                    "DriverNatAdapterNotFound",
                    "El driver ohfilter no ve uno de los adaptadores " +
                    $"(downstream «{downstream.Name}» IfIndex {downstreamIndex}, " +
                    $"upstream «{upstream.Name}» IfIndex " +
                    $"{upstreamIndex?.ToString() ?? "?"}). Sin identidad en el " +
                    "driver no hay NAT propio; se revierte y el modo ICS " +
                    "sigue disponible. Revisa con «ohfilterctl counters» " +
                    "que el filtro esta enlazado a ambos.");
            }

            (IPAddress external, string upstreamCidr, IPAddress? upstreamGateway,
             int mtu) = ResolveUpstreamNetwork(upstream);

            var natGateway = new DriverNatGateway(_log, OnDriverNatFatal);
            _driverNatGateway = natGateway;
            natGateway.Start(driver, new DriverNatConfig(
                Gateway: gateway,
                ExternalAddress: external,
                UpstreamNetworkCidr: upstreamCidr,
                UpstreamGateway: upstreamGateway,
                Downstream: down,
                Upstream: up,
                UpstreamMtu: mtu));
            // El handle ya lo posee la puerta NAT.
            driver = null!;
        }
        finally
        {
            driver?.Dispose();
        }
    }

    /// <summary>
    /// Arranca el servidor UPnP IGD en la gateway (solo interfaz del
    /// hotspot) sobre el motor NAT en marcha. Nunca lanza: un fallo
    /// deja aviso en el log y en «ohctl upnp», y la red propia sigue.
    /// </summary>
    private void StartUpnp(IPAddress gateway, ConnectionInfo downstream)
    {
        DriverNatGateway? natGateway = _driverNatGateway;
        OpenHotspot.Nat.NatEngine? nat = natGateway?.NatEngineOrNull;
        IPAddress? external = natGateway?.ExternalAddressOrNull;
        if (natGateway is null || nat is null || external is null)
            return;
        try
        {
            byte[] gatewayBytes = gateway.GetAddressBytes();
            string cidr =
                $"{gatewayBytes[0]}.{gatewayBytes[1]}.{gatewayBytes[2]}.0/24";
            var upnp = new UpnpIgdServer(new UpnpIgdOptions
            {
                GatewayAddress = gateway,
                ExternalAddress = external,
                InternalNetworkCidr = cidr,
                Nat = nat,
                DeviceUuid = DeterministicUuid(downstream.Guid),
                LogInfo = message => _log.Info(message),
                LogWarn = message => _log.Warn(message),
            });
            // Al crear/borrar mapeos, el rango de consumo del driver
            // se ajusta para cubrir puertos bajos (Xbox 3074).
            upnp.MappingsChanged += natGateway.RefreshConsumeRange;
            upnp.Start();
            _upnpServer = upnp;
            _lastUpnpStatus = null;
        }
        catch (Exception ex)
        {
            _log.Warn(
                $"UPnP IGD no pudo arrancar ({ex.Message}); la red propia " +
                "sigue sin UPnP. Suele ser el puerto SSDP 1900/udp o el " +
                "HTTP 5000/tcp ocupados en la gateway (servicio SSDP de " +
                "Windows u otro programa). La NAT sigue saliendo abierta " +
                "por el mapeo endpoint-independent.");
            _lastUpnpStatus = new OwnNetworkUpnpStatus(
                Running: false,
                GatewayAddress: gateway.ToString(),
                ExternalAddress: external.ToString(),
                HttpPort: 5000,
                Mappings: Array.Empty<UpnpMappingSnapshot>(),
                SsdpSearches: 0, SoapActions: 0, Rejected: 0,
                LastError: ex.Message,
                Enabled: _upnpEnabled);
        }
    }

    /// <summary>
    /// UUID estable por adaptador downstream: la Xbox reconoce la
    /// misma gateway entre sesiones en vez de una nueva cada vez.
    /// </summary>
    private static string DeterministicUuid(string seed)
    {
        byte[] hash = System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(
                "OpenHotspot-IGD-" + seed));
        return new Guid(hash).ToString();
    }

    private void OnDriverNatFatal(string message)
    {
        RaiseWarning(new DiagnosticWarning(
            "DriverNatFailed",
            $"El NAT propio se detuvo por un error ({message}). El hotspot " +
            "se apaga limpio para no dejar la red a medias; vuelve a ICS " +
            "con «ohctl rollback-ics» o desde la app.",
            IsBlocking: true));
        // Fuera del hilo del bucle NAT y sin bloquear el gate: la
        // parada espera su turno si un arranque sigue en curso.
        _ = Task.Run(async () =>
        {
            try { await StopAsync().ConfigureAwait(false); }
            catch (Exception ex)
            {
                _log.Error("No se pudo detener el hotspot tras el fallo del NAT.", ex);
            }
        });
    }

    private static FilterAdapterInfo? MatchFilterAdapter(
        IReadOnlyList<FilterAdapterInfo> adapters, int? ifIndex, string name)
    {
        if (ifIndex is { } index)
        {
            FilterAdapterInfo? byIndex =
                adapters.FirstOrDefault(a => a.IfIndex == (uint)index);
            if (byIndex is not null) return byIndex;
        }
        return adapters.FirstOrDefault(a =>
            string.Equals(a.InstanceName, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// IP externa, CIDR, puerta y MTU del upstream desde
    /// NetworkInterface (por GUID de conexion). Lanza si no hay IPv4
    /// utilizable: sin IP externa no hay NAT.
    /// </summary>
    private (IPAddress External, string Cidr, IPAddress? Gateway, int Mtu)
        ResolveUpstreamNetwork(ConnectionInfo upstream)
    {
        string wanted = IcsManager.NormalizeGuid(upstream.Guid);
        foreach (NetworkInterface nic in
                 NetworkInterface.GetAllNetworkInterfaces())
        {
            if (IcsManager.NormalizeGuid(nic.Id) != wanted)
                continue;
            IPInterfaceProperties props = nic.GetIPProperties();
            UnicastIPAddressInformation? unicast = props.UnicastAddresses
                .FirstOrDefault(a =>
                    a.Address.AddressFamily
                        == System.Net.Sockets.AddressFamily.InterNetwork
                    && !a.Address.ToString().StartsWith("169.254."));
            if (unicast is null)
                break;
            IPAddress external = unicast.Address;
            IPAddress mask = unicast.IPv4Mask;
            byte[] ipBytes = external.GetAddressBytes();
            byte[] maskBytes = mask.GetAddressBytes();
            int bits = maskBytes.Sum(b =>
                System.Numerics.BitOperations.PopCount((uint)b));
            string network = string.Join(".", ipBytes.Zip(maskBytes,
                (i, m) => (i & m).ToString()));
            IPAddress? gateway = props.GatewayAddresses
                .Select(g => g.Address)
                .FirstOrDefault(a =>
                    a.AddressFamily
                        == System.Net.Sockets.AddressFamily.InterNetwork);
            int mtu = props.GetIPv4Properties()?.Mtu ?? 1500;
            return (external, $"{network}/{bits}", gateway, mtu);
        }
        throw new HotspotException(
            "DriverNatNoExternalIp",
            $"La conexion upstream «{upstream.Name}» no tiene una IPv4 " +
            "utilizable para el NAT propio. Comprueba que tiene internet " +
            "y reintenta; o usa el modo ICS.");
    }

    /// <summary>
    /// Índice IPv4 y DNS IPv4 de la interfaz de una conexión ICS, por GUID.
    /// (null, vacío) si no se puede resolver.
    /// </summary>
    private (int? Index, List<IPAddress> DnsServers) ResolveNicInfo(
        string connectionGuid)
    {
        try
        {
            string wanted = IcsManager.NormalizeGuid(connectionGuid);
            foreach (NetworkInterface nic in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                if (IcsManager.NormalizeGuid(nic.Id) != wanted)
                    continue;
                IPInterfaceProperties props = nic.GetIPProperties();
                int? index = props.GetIPv4Properties()?.Index;
                List<IPAddress> dns = props.DnsAddresses
                    .Where(ip => ip.AddressFamily
                                 == System.Net.Sockets.AddressFamily.InterNetwork)
                    .ToList();
                return (index, dns);
            }
        }
        catch (Exception ex)
        {
            _log.Warn(
                "No se pudo resolver índice/DNS de la conexión upstream " +
                $"({ex.Message}); se usará el alias y DNS de reserva si hace falta.");
        }
        return (null, new List<IPAddress>());
    }

    // ---- Internos ----

    private sealed record PreflightResult(
        ConnectionInfo Upstream,
        IPAddress Scope,
        DiagnosticWarning? SubnetConflict,
        List<DiagnosticWarning> Warnings,
        HashSet<string> LwfCheckedAdapterNames);

    /// <summary>
    /// Comprobaciones previas a tocar nada. Lanza HotspotException si ICS
    /// no está disponible, no hay upstream o ICS está activo en otra
    /// conexión ajena. El conflicto de subred y los LWF salen como avisos:
    /// decide el llamante (forzar o no) antes de arrancar el AP.
    /// </summary>
    private PreflightResult Preflight(HotspotSettings settings)
    {
        using var manager = new IcsManager();
        if (!manager.SharingInstalled)
            throw IcsManager.IcsUnavailableException();

        List<IcsConnection> connections = manager.Enumerate();
        List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();
        IPAddress scope = Diagnostics.ScopeAddress();

        (ConnectionInfo? upstream, DiagnosticWarning? problem) = Diagnostics.ResolveUpstream(
            infos, settings.UpstreamConnectionName, scope);
        if (upstream is null)
        {
            // problem nunca es null si upstream lo es.
            throw new HotspotException(
                problem?.Code ?? "NoUpstream",
                problem?.Message ?? "No se encontró una conexión upstream.");
        }

        if (!upstream.IsUpstreamCandidate)
        {
            _log.Warn(
                $"La upstream elegida «{upstream.Name}» no parece tener internet " +
                $"(estado {upstream.StatusText}, puerta " +
                $"{(upstream.IPv4Gateways.Count > 0 ? string.Join(", ", upstream.IPv4Gateways) : "ninguna")}); " +
                "se intenta igualmente porque fue elección explícita o la única opción.");
        }

        List<IcsConnection> elsewhere = IcsManager.FindSharingElsewhere(
            connections, upstream.Guid, downstreamGuid: null);
        if (elsewhere.Count > 0)
        {
            throw new HotspotException(
                "IcsInUseElsewhere",
                Diagnostics.IcsInUseElsewhereMessage(elsewhere));
        }

        var warnings = new List<DiagnosticWarning>();
        DiagnosticWarning? subnetConflict = null;
        if (Diagnostics.HasSubnetConflict(upstream, scope))
        {
            subnetConflict = Diagnostics.SubnetConflictWarning(upstream, scope);
            warnings.Add(subnetConflict);
        }

        var lwfAdapters = new List<ConnectionInfo> { upstream };
        lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));
        warnings.AddRange(Diagnostics.FindForeignLwfWarnings(lwfAdapters, _log));

        return new PreflightResult(
            upstream,
            scope,
            subnetConflict,
            warnings,
            new HashSet<string>(
                lwfAdapters.Select(a => a.Name), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Busca el adaptador virtual Wi-Fi Direct conectado tras arrancar el
    /// AP, con reintentos durante ~10 s (Windows tarda un poco en crearlo
    /// o en marcarlo conectado).
    /// </summary>
    private ConnectionInfo FindDownstream(string upstreamGuid, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string? seenButDisconnected = null;
        bool loggedWaiting = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var manager = new IcsManager())
            {
                if (!manager.SharingInstalled)
                    throw IcsManager.IcsUnavailableException();

                List<ConnectionInfo> infos = manager.Enumerate()
                    .Select(c => c.Info)
                    .ToList();

                List<ConnectionInfo> virtuals = infos
                    .Where(c => c.IsWiFiDirectVirtual
                                && IcsManager.NormalizeGuid(c.Guid)
                                    != IcsManager.NormalizeGuid(upstreamGuid))
                    .ToList();

                ConnectionInfo? connected = virtuals
                    .Where(c => c.IsConnected)
                    // Si hubiera varios, preferir el que ya comparte como
                    // privada (reutilización de un ICS anterior).
                    .OrderByDescending(c => c.SharingEnabled)
                    .FirstOrDefault();
                if (connected is not null)
                    return connected;

                seenButDisconnected = virtuals.FirstOrDefault()?.Name
                                      ?? seenButDisconnected;
            }

            if (DateTime.UtcNow >= deadline)
                break;

            if (!loggedWaiting)
            {
                _log.Info("Esperando a que aparezca el adaptador virtual Wi-Fi Direct conectado...");
                loggedWaiting = true;
            }
            Thread.Sleep(500);
        }

        throw new HotspotException(
            "NoDownstream",
            seenButDisconnected is not null
                ? $"El AP arrancó pero el adaptador virtual Wi-Fi Direct «{seenButDisconnected}» " +
                  "no llegó a marcarse como conectado en 10 segundos, así que no se puede " +
                  "compartir internet hacia él. Apaga y enciende el Wi-Fi, cierra cualquier " +
                  "otro hotspot y reintenta."
                : "El AP arrancó pero no apareció ningún adaptador virtual Wi-Fi Direct " +
                  "conectado en 10 segundos, así que no se puede compartir internet hacia " +
                  "los clientes. Comprueba que el adaptador Wi-Fi soporta Wi-Fi Direct, " +
                  "apaga y enciende el Wi-Fi y reintenta.");
    }

    /// <summary>
    /// Reversión tras un arranque fallido, en orden inverso: ICS off si se
    /// activó, AP stop, limpieza de estado. Asume _gate adquirido.
    /// </summary>
    private async Task CleanupAfterFailedStartAsync()
    {
        StopWatcher();
        StopDhcpNameListener();

        await StopOwnNetworkServersAsync().ConfigureAwait(false);
        if (_ownNetworkState is not null)
        {
            OwnNetworkState ownState = _ownNetworkState;
            _ownNetworkState = null;
            IReadOnlyList<string> warnings =
                await _winNatManager.TeardownAsync(ownState).ConfigureAwait(false);
            foreach (string warning in warnings)
            {
                RaiseWarning(new DiagnosticWarning(
                    "OwnNetworkTeardownWarning", warning, IsBlocking: false));
            }
            if (warnings.Count == 0)
                _stoppedSharedAccess = false;
        }
        await RestoreSharedAccessIfNeededAsync().ConfigureAwait(false);

        if (_icsActivation is not null)
        {
            IcsActivation activation = _icsActivation;
            _icsActivation = null;
            try
            {
                await Task.Run(() => IcsManager.DisablePair(
                    activation.UpstreamName, activation.UpstreamGuid,
                    activation.DownstreamName, activation.DownstreamGuid,
                    _log)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("No se pudo revertir ICS tras el arranque fallido.", ex);
            }
        }

        if (_wifiAp is not null)
        {
            _wifiAp.ConnectionRequested -= OnWifiConnectionRequested;
                _wifiAp.Aborted -= OnWifiApAborted;
            _wifiAp.Stop();
            _wifiAp = null;
        }

        if (_ownsRuntimeState)
        {
            RuntimeStateStore.ClearAll();
            _ownsRuntimeState = false;
        }

        _upstreamConnectionName = null;
        _downstreamConnectionName = null;
        _currentSsid = null;
        _startedAt = null;
        _gatewayAddress = null;
        _clientTracker.FlushHistory();
    }

    /// <summary>
    /// Vigila la aparición de stop-request para que `ohctl stop` desde otro
    /// proceso detenga este hotspot. Polling de ~1 s; al detectarlo llama a
    /// StopAsync sin esperarlo (StopAsync cancela este vigilante: esperarlo
    /// aquí sería reentrancia).
    /// </summary>
    private void StartStopWatcher()
    {
        StopWatcher();
        var cts = new CancellationTokenSource();
        _stopWatcherCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);

                    if (_state != HotspotState.Activo)
                        return;

                    bool stopRequested;
                    try
                    {
                        stopRequested = RuntimeStateStore.StopRequested;
                    }
                    catch (Exception ex)
                    {
                        // Un fallo leyendo el archivo no debe matar el
                        // vigilante para el resto de la sesión.
                        _log.Warn(
                            $"Vigilante stop-request: {ex.Message}; se reintenta.");
                        continue;
                    }
                    if (stopRequested)
                    {
                        _log.Info(
                            "Detectada petición de parada externa (stop-request, " +
                            "p. ej. ohctl stop); deteniendo el hotspot.");
                        _ = StopAsync();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Parada normal del vigilante.
            }
            catch (Exception ex)
            {
                _log.Error("Falló el vigilante de stop-request.", ex);
            }
        });
    }

    private void StopWatcher()
    {
        // No se dispone el CTS: el vigilante puede estar consultando su
        // token; sin temporizadores asociados, dejarlo al GC es seguro.
        try { _stopWatcherCts?.Cancel(); }
        catch { /* best-effort */ }
        _stopWatcherCts = null;

        try { _clientPollerCts?.Cancel(); }
        catch { /* best-effort */ }
        _clientPollerCts = null;
    }

    /// <summary>
    /// Mientras el hotspot está activo, relee los clientes cada 2 s aunque
    /// nadie pregunte: así ClientSeen salta en el servicio/CLI sin UI que
    /// refresque, y el historial (última vez visto, sesiones) se mantiene
    /// al día. GetClients ya es seguro desde varios hilos.
    /// </summary>
    private void StartClientPoller()
    {
        var cts = new CancellationTokenSource();
        _clientPollerCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cts.Token)
                        .ConfigureAwait(false);
                    if (_state != HotspotState.Activo)
                        return;
                    try
                    {
                        GetClients();
                    }
                    catch (Exception ex)
                    {
                        // Un fallo puntual (ARP/historial) no debe
                        // matar el refresco para toda la sesión.
                        _log.Warn(
                            $"Refresco periódico de clientes: {ex.Message}; " +
                            "se reintenta en 2 s.");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Parada normal.
            }
            catch (Exception ex)
            {
                _log.Error("Falló el refresco periódico de clientes.", ex);
            }
        });
    }

    /// <summary>
    /// Arranca la escucha pasiva DHCP para aprender el hostname (opción
    /// 12) de los clientes al pedir IP, como hace Connectify con su DHCP
    /// propio pero sin sustituir al de ICS. Best-effort: si no se puede
    /// atar UDP 67, DhcpNameListener lo registra y el hotspot sigue.
    /// Asume _gate adquirido.
    /// </summary>
    private void StartDhcpNameListener(IPAddress scope, string downstreamGuid)
    {
        StopDhcpNameListener();
        var listener = new DhcpNameListener(
            _log,
            (mac, hostname) => _clientTracker.NoteName(
                mac, hostname, overwriteExisting: true));
        if (listener.Start(scope, ResolveInterfaceIndex(downstreamGuid)))
            _dhcpNameListener = listener;
        else
            listener.Dispose();
    }

    private void StopDhcpNameListener()
    {
        try { _dhcpNameListener?.Stop(); }
        catch { /* best-effort: parar el hotspot manda */ }
        _dhcpNameListener = null;
    }

    /// <summary>
    /// Índice IPv4 de la interfaz downstream a partir de su GUID de
    /// conexión ICS, para que la escucha DHCP filtre por pktinfo lo que
    /// entra por el adaptador virtual y no por el upstream. Null si no se
    /// puede resolver (el oyente cae a filtrar por contenido).
    /// </summary>
    private int? ResolveInterfaceIndex(string connectionGuid)
    {
        try
        {
            string wanted = IcsManager.NormalizeGuid(connectionGuid);
            foreach (NetworkInterface nic in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                if (IcsManager.NormalizeGuid(nic.Id) != wanted)
                    continue;
                return nic.GetIPProperties().GetIPv4Properties()?.Index;
            }
        }
        catch (Exception ex)
        {
            _log.Warn(
                "No se pudo resolver el índice de la interfaz downstream " +
                $"para la escucha DHCP ({ex.Message}); se filtrará por el " +
                "contenido del paquete.");
        }

        return null;
    }

    private void OnWifiConnectionRequested(string name, string deviceId)
    {
        // Tiempo real: la peticion de asociacion crea/actualiza el
        // cliente ya, sin esperar al sondeo ARP. La IP llegara con la
        // concesion DHCP o la primera entrada ARP.
        string? mac = WifiDirectAp.TryExtractMac(deviceId);
        if (mac is null)
            return;
        HotspotClient? client = _clientTracker.NoteClientEvent(
            mac, ipAddress: null, deviceName: name,
            source: "asociacion Wi-Fi Direct", _log);
        if (client is not null)
            RaiseClientSeen(client);
    }

    private void OnWifiApAborted(string error)
    {
        // Solo si el hotspot estaba activo: durante el arranque el
        // propio StartAsync ya convierte el aborto en error accionable,
        // y durante la parada es esperado.
        if (_state != HotspotState.Activo)
            return;
        _log.Error(
            $"El AP Wi-Fi Direct se abortó en marcha (error: {error}); " +
            "se detiene el hotspot limpio en vez de quedar activo sin red.");
        RaiseWarning(new DiagnosticWarning(
            "WifiApAborted",
            "El punto de acceso Wi-Fi se detuvo inesperadamente " +
            $"(error: {error}). Open Hotspot se ha detenido; vuelve a " +
            "arrancarlo.",
            IsBlocking: true));
        _ = StopAsync();
    }

    private void RaiseClientSeen(HotspotClient client)
    {
        try
        {
            ClientSeen?.Invoke(this, client);
        }
        catch (Exception ex)
        {
            _log.Error("Un suscriptor de ClientSeen lanzó una excepción.", ex);
        }
    }

    private void SetState(HotspotState state)
    {
        if (_state == state)
            return;
        _state = state;
        _log.Info($"Estado del hotspot: {state}.");
        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            _log.Error("Un suscriptor de StateChanged lanzó una excepción.", ex);
        }
    }

    private void RaiseWarning(DiagnosticWarning warning)
    {
        try
        {
            WarningRaised?.Invoke(this, warning);
        }
        catch (Exception ex)
        {
            _log.Error("Un suscriptor de WarningRaised lanzó una excepción.", ex);
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            // El servicio corre como LocalSystem: privilegio de sobra para
            // ICS/AP aunque IsInRole no lo refleje en todos los tokens.
            if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true)
                return true;
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

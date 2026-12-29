// Tipos públicos del contrato de OpenHotspot.Core.
// Fase 1: ajustes, conexiones, clientes, avisos y errores.
// Fase 2 bloque 1: clientes enriquecidos (fabricante, nombre personalizado,
// historial, sesión), diagnóstico estructurado y estado para IPC.
// Los cambios sobre tipos de la fase 1 son aditivos y compatibles en código
// fuente: App/CLI de la fase 1 siguen compilando sin tocarlos.

namespace OpenHotspot.Core;

/// <summary>
/// Cómo se da internet a los clientes. <see cref="Ics"/> es el modo estable
/// (NAT+DHCP+DNS de Windows). <see cref="OwnNetwork"/> es el modo
/// experimental «red propia»: DHCP/DNS de Open Hotspot con reservas y
/// bloqueo DNS, y NAT propio via driver ohfilter 0.4+ (captura ->
/// NAT -> inyeccion, funciona en MiniOS sin Hyper-V/WinNAT) o, si el
/// driver no esta, NAT WinNAT en Windows completos. Ver
/// docs/INTEGRACION-NAT.md y docs/historico/FASE-RED-PROPIA.md.
/// </summary>
public enum NetworkMode
{
    Ics,
    OwnNetwork,
}

/// <summary>Estado del hotspot según el motor.</summary>
public enum HotspotState
{
    Detenido,
    Arrancando,
    Activo,
    Deteniendo,
    Error,
}

/// <summary>
/// Ajustes persistentes del hotspot. Se guardan con <see cref="SettingsStore"/>
/// en %ProgramData%\OpenHotspot\settings.json, con la clave protegida con
/// DPAPI (ámbito máquina; ver SettingsStore y docs/FASE2-BLOQUE1.md).
/// </summary>
public sealed class HotspotSettings
{
    /// <summary>Nombre de la red Wi-Fi que se anuncia (1-32 caracteres).</summary>
    public string Ssid { get; set; } = "OpenHotspot";

    /// <summary>
    /// Clave WPA2 (8-63 caracteres), en claro solo en memoria. En disco se
    /// guarda cifrada con DPAPI. Si está vacía al cargar los ajustes,
    /// <see cref="SettingsStore.Load"/> genera una y la guarda.
    /// </summary>
    public string Password { get; set; } = "";

    /// <summary>
    /// Nombre de la conexión upstream (la que tiene internet), tal como la
    /// nombra Windows, p. ej. "Wi-Fi" o "Ethernet 2". Null = elegir
    /// automáticamente la primera candidata con puerta de enlace.
    /// </summary>
    public string? UpstreamConnectionName { get; set; }

    /// <summary>
    /// Si la app (modo directo de la fase 1) debe arrancar el hotspot nada
    /// más abrirse. En modo servicio manda
    /// <see cref="AutoStartOnServiceStart"/>.
    /// </summary>
    public bool AutoStartHotspot { get; set; }

    /// <summary>
    /// Fase 2: si el servicio OpenHotspot debe arrancar el hotspot al
    /// iniciar (p. ej. al arrancar Windows si el servicio está en
    /// automático). Apagado por defecto: instalar el servicio nunca levanta
    /// el hotspot por sorpresa.
    /// </summary>
    public bool AutoStartOnServiceStart { get; set; }

    // ---- Red propia (experimental; ver docs/FASE-RED-PROPIA.md) ----
    // Todos los campos son aditivos: un settings.json anterior carga con
    // los valores por defecto (modo ICS) sin migración.

    /// <summary>Modo de red: ICS (defecto, estable) o red propia experimental.</summary>
    public NetworkMode NetworkMode { get; set; } = NetworkMode.Ics;

    /// <summary>
    /// IP gateway de la red propia; la subred es siempre su /24
    /// (192.168.138.0/24 por defecto, la misma que ya usa ICS en el PC de
    /// Leo, para que los clientes vean la misma red en ambos modos).
    /// Debe ser privada y no chocar con la subred upstream.
    /// </summary>
    public string OwnNetworkGatewayAddress { get; set; } = "192.168.138.1";

    /// <summary>Primera IP del pool DHCP. Null = automática (.100 de la /24).</summary>
    public string? DhcpPoolStart { get; set; }

    /// <summary>Última IP del pool DHCP. Null = automática (.200 de la /24).</summary>
    public string? DhcpPoolEnd { get; set; }

    /// <summary>Reservas MAC→IP del DHCP propio (IP fija por dispositivo).</summary>
    public List<DhcpReservationSetting> DhcpReservations { get; set; } = new();

    /// <summary>
    /// True = el DNS propio reenvía a los DNS de la conexión upstream
    /// detectada (si no se detecta ninguno, 1.1.1.1 y 8.8.8.8).
    /// False = usar <see cref="DnsUpstreamServers"/>.
    /// </summary>
    public bool DnsUpstreamAuto { get; set; } = true;

    /// <summary>DNS upstream manuales (IPv4, en orden) si no es automático.</summary>
    public List<string> DnsUpstreamServers { get; set; } = new();

    /// <summary>Activar el bloqueo DNS por lista en la red propia.</summary>
    public bool DnsBlockingEnabled { get; set; } = true;

    /// <summary>Qué responder a un dominio bloqueado: NXDOMAIN o 0.0.0.0.</summary>
    public DnsBlockResponseMode DnsBlockResponse { get; set; } =
        DnsBlockResponseMode.NxDomain;

    /// <summary>
    /// Ruta del archivo de lista de bloqueo (formato hosts, ver
    /// DnsBlocklist y docs/ejemplos/dns-bloqueo-ejemplo.txt).
    /// Null = sin archivo (no se bloquea nada aunque el bloqueo esté activo).
    /// </summary>
    public string? DnsBlocklistPath { get; set; }

    /// <summary>
    /// Dominio local a anunciar por DHCP (opción 15) y bajo el que el DNS
    /// propio resuelve gateway.&lt;dominio&gt;. Null = no anunciar dominio.
    /// Por defecto home.arpa (RFC 8375, pensado justo para redes caseras).
    /// </summary>
    public string? LocalDomain { get; set; } = "home.arpa";

    /// <summary>
    /// Interruptor del UPnP IGD en red propia (ohctl upnp on|off).
    /// Activado por defecto (comportamiento desde que UPnP existe).
    /// Desactivado, el IGD no arranca con el hotspot y, si estaba en
    /// marcha, se para en caliente borrando sus mapeos explicitos y
    /// restaurando el rango de consumo del driver a 32768-49151. La
    /// NAT propia sigue con mapeo endpoint-independent, que ya dio
    /// NAT abierta en Xbox sin UPnP (2026-12-28); el interruptor
    /// permite comparar A/B en la misma sesion. Ver docs/UPNP.md.
    /// </summary>
    public bool UpnpEnabled { get; set; } = true;

    /// <summary>Copia profunda (listas incluidas).</summary>
    public HotspotSettings Clone() => new()
    {
        Ssid = Ssid,
        Password = Password,
        UpstreamConnectionName = UpstreamConnectionName,
        AutoStartHotspot = AutoStartHotspot,
        AutoStartOnServiceStart = AutoStartOnServiceStart,
        NetworkMode = NetworkMode,
        OwnNetworkGatewayAddress = OwnNetworkGatewayAddress,
        DhcpPoolStart = DhcpPoolStart,
        DhcpPoolEnd = DhcpPoolEnd,
        DhcpReservations = DhcpReservations
            .Select(r => new DhcpReservationSetting
            {
                MacAddress = r.MacAddress,
                IpAddress = r.IpAddress,
                Name = r.Name,
            })
            .ToList(),
        DnsUpstreamAuto = DnsUpstreamAuto,
        DnsUpstreamServers = new List<string>(DnsUpstreamServers),
        DnsBlockingEnabled = DnsBlockingEnabled,
        DnsBlockResponse = DnsBlockResponse,
        DnsBlocklistPath = DnsBlocklistPath,
        LocalDomain = LocalDomain,
        UpnpEnabled = UpnpEnabled,
    };
}

/// <summary>Reserva DHCP MAC→IP persistente (ajustes de la red propia).</summary>
public sealed class DhcpReservationSetting
{
    /// <summary>MAC del dispositivo, normalizada «AA:BB:CC:DD:EE:FF».</summary>
    public string MacAddress { get; set; } = "";

    /// <summary>IP fija dentro de la subred de la red propia.</summary>
    public string IpAddress { get; set; } = "";

    /// <summary>Nombre opcional para reconocer la reserva en la UI/CLI.</summary>
    public string? Name { get; set; }
}

/// <summary>
/// Una conexión de red de Windows tal como la ve ICS (INetSharingManager),
/// enriquecida con IPs y puertas de enlace de NetworkInterface.
/// </summary>
/// <param name="Name">Nombre de la conexión, p. ej. "Wi-Fi".</param>
/// <param name="DeviceName">Descripción del adaptador, p. ej.
/// "Microsoft Wi-Fi Direct Virtual Adapter".</param>
/// <param name="Guid">GUID de la conexión tal como lo da ICS.</param>
/// <param name="StatusText">Estado en español: "conectado", "desconectado", etc.</param>
/// <param name="IsConnected">True si la conexión está activa.</param>
/// <param name="IsWiFiDirectVirtual">True si es el adaptador virtual Wi-Fi
/// Direct (el downstream del hotspot cuando el AP está en marcha).</param>
/// <param name="IsUpstreamCandidate">True si está conectada, tiene puerta de
/// enlace IPv4 y no es el adaptador virtual: puede ser upstream.</param>
/// <param name="SharingEnabled">True si ICS está activo en esta conexión.</param>
/// <param name="IPv4Addresses">Direcciones IPv4 asignadas.</param>
/// <param name="IPv4Gateways">Puertas de enlace IPv4.</param>
public sealed record ConnectionInfo(
    string Name,
    string DeviceName,
    string Guid,
    string StatusText,
    bool IsConnected,
    bool IsWiFiDirectVirtual,
    bool IsUpstreamCandidate,
    bool SharingEnabled,
    IReadOnlyList<string> IPv4Addresses,
    IReadOnlyList<string> IPv4Gateways);

/// <summary>
/// Un cliente del hotspot, visto en la subred ICS (tabla ARP) y enriquecido
/// con el historial persistente (clients.json).
///
/// Semántica de los campos de tiempo (fase 2):
/// <paramref name="FirstSeen"/>/<paramref name="LastSeen"/> son de la sesión
/// actual del hotspot (compatibles con la fase 1);
/// <paramref name="HistoryFirstSeen"/>/<paramref name="HistoryLastSeen"/>
/// cubren todo el historial conocido de esa MAC;
/// <paramref name="ConnectedSince"/> es cuándo empezó la presencia continua
/// actual y <paramref name="SessionSeconds"/> su duración hasta la última
/// vez visto (o hasta ahora si sigue conectado).
/// <paramref name="Name"/> es el nombre a mostrar: nombre personalizado si
/// lo hay, si no el nombre de dispositivo detectado, si no null.
/// <paramref name="IsRandomizedMac"/> indica MAC localmente administrada
/// (bit LA): en la práctica, MAC aleatoria de privacidad del móvil; su OUI
/// no identifica fabricante y puede cambiar entre redes.
/// </summary>
public sealed record HotspotClient(
    string MacAddress,
    string? IpAddress,
    string? Name,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    string? Vendor = null,
    bool IsRandomizedMac = false,
    string? CustomName = null,
    string? DeviceName = null,
    DateTimeOffset? HistoryFirstSeen = null,
    DateTimeOffset? HistoryLastSeen = null,
    DateTimeOffset? ConnectedSince = null,
    bool IsConnected = false,
    double SessionSeconds = 0,
    int TimesSeen = 0);

/// <summary>
/// Aviso de diagnóstico. <paramref name="Code"/> es estable para programar
/// contra él ("SubnetConflict", "ForeignLwf", ...); <paramref name="Message"/>
/// es el texto accionable en español para mostrar al usuario.
/// <paramref name="IsBlocking"/> = true si impide arrancar tal cual.
/// </summary>
public sealed record DiagnosticWarning(
    string Code,
    string Message,
    bool IsBlocking);

/// <summary>Severidad de una comprobación de diagnóstico (fase 2).</summary>
public enum DiagnosticSeverity
{
    /// <summary>Comprobación superada.</summary>
    Correcto,

    /// <summary>Dato útil, sin problema.</summary>
    Informativo,

    /// <summary>Problema que conviene resolver; no bloquea por sí solo.</summary>
    Aviso,

    /// <summary>Problema que impide arrancar o compartir internet.</summary>
    Error,
}

/// <summary>
/// Resultado estructurado de una comprobación de diagnóstico (fase 2).
/// <paramref name="Code"/> estable ("WifiAdapter", "ServiceRunning",
/// "IcsAvailable", "SubnetConflict", "ForeignLwf", "UpstreamGateway", ...),
/// <paramref name="Title"/> corto para la UI y <paramref name="Message"/>
/// accionable en español. Ver <see cref="HotspotDiagnostics"/>.
/// </summary>
public sealed record DiagnosticCheck(
    string Code,
    string Title,
    DiagnosticSeverity Severity,
    string Message)
{
    /// <summary>True si esta comprobación impide arrancar tal cual.</summary>
    public bool IsBlocking => Severity == DiagnosticSeverity.Error;
}

/// <summary>
/// Error del hotspot con código estable y mensaje en español listo para
/// mostrar. La UI/CLI debería enseñar <see cref="Exception.Message"/> y,
/// si quiere, registrar <see cref="Code"/>.
/// </summary>
public sealed class HotspotException : Exception
{
    /// <summary>Código estable del error, p. ej. "NotAdministrator",
    /// "NoUpstream", "SubnetConflict", "IcsUnavailable",
    /// "ServiceNotInstalled", "ServiceNotRunning", "UnknownMethod".</summary>
    public string Code { get; }

    public HotspotException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>Opciones puntuales de arranque (no se persisten).</summary>
public sealed class StartOptions
{
    /// <summary>
    /// Intentar arrancar aunque la conexión upstream ya use la subred de ICS
    /// (conflicto de subred). Por defecto false: el motor se niega antes de
    /// tocar nada y explica cómo mover la subred de ICS en el registro.
    /// </summary>
    public bool ForceSubnetConflict { get; set; }
}

/// <summary>
/// Estado en caliente que el motor escribe en
/// %ProgramData%\OpenHotspot\runtime-state.json al quedar activo, para que
/// otro proceso (ohctl en modo directo) sepa qué hay en marcha. Ver
/// <see cref="RuntimeStateStore"/>. En modo servicio la vía principal es el
/// IPC; este archivo se mantiene como fallback de la fase 1.
/// </summary>
public sealed record HotspotRuntimeState(
    int ProcessId,
    string Ssid,
    string? UpstreamConnectionName,
    string? DownstreamConnectionName,
    DateTimeOffset StartedAt,
    string State,
    string NetworkMode = "Ics",
    string? GatewayAddress = null);

/// <summary>
/// Foto del estado del hotspot tal como la devuelve el servicio por IPC
/// (método "status") y como la puede construir el modo directo.
/// Nunca incluye la clave Wi-Fi.
/// </summary>
/// <param name="State">Estado del motor.</param>
/// <param name="Ssid">SSID en marcha, o el configurado si está detenido.</param>
/// <param name="UpstreamConnectionName">Upstream en uso o configurada.</param>
/// <param name="DownstreamConnectionName">Adaptador virtual en uso.</param>
/// <param name="StartedAt">Cuándo quedó activo; null si está detenido.</param>
/// <param name="ClientCount">Clientes de la sesión actual.</param>
/// <param name="ServiceVersion">Versión del proceso que responde.</param>
/// <param name="ProcessId">PID del proceso que aloja el motor.</param>
/// <param name="IsService">True si responde el servicio Windows; false en
/// modo consola/directo.</param>
public sealed record HotspotStatusSnapshot(
    HotspotState State,
    string? Ssid,
    string? UpstreamConnectionName,
    string? DownstreamConnectionName,
    DateTimeOffset? StartedAt,
    int ClientCount,
    string ServiceVersion,
    int ProcessId,
    bool IsService,
    NetworkMode NetworkMode = NetworkMode.Ics,
    string? GatewayAddress = null,
    bool DhcpServerRunning = false,
    bool DnsServerRunning = false,
    string? OwnNetworkBackend = null,
    int NatActiveMappings = 0);

/// <summary>
/// Una concesión del DHCP propio, en formato serializable para IPC/UI/CLI
/// (DhcpLeaseInfo lleva IPAddress y no se serializa tal cual).
/// </summary>
public sealed record DhcpLeaseSnapshot(
    string MacAddress,
    string IpAddress,
    string? Hostname,
    DateTimeOffset GrantedAt,
    DateTimeOffset ExpiresAt,
    bool IsReservation);

/// <summary>
/// Estado del NAT propio (integracion captura -> NAT -> inyeccion con
/// el driver ohfilter 0.4+) para IPC/CLI. Con el hotspot detenido o en
/// modo ICS/WinNAT, <paramref name="Running"/> es false y el resto
/// conserva la foto de la ultima sesion si la hubo en este proceso.
/// </summary>
public sealed record OwnNetworkNatStatus(
    bool Running,
    string Backend,
    string? ExternalAddress,
    string? UpstreamConnectionName,
    string? DownstreamConnectionName,
    DateTimeOffset? StartedAt,
    int ActiveMappings,
    long MappingsCreated,
    long PacketsOutTranslated,
    long PacketsInTranslated,
    long HairpinPackets,
    long NatDrops,
    long InjectedUpstream,
    long InjectedDownstream,
    long InjectFailures,
    long CaptureDropped,
    long ConsumedClient,
    long ConsumedUpstream,
    long DroppedNeighborUnknown,
    long DroppedMalformed,
    string? LastError);

/// <summary>Un mapeo UPnP explicito, serializable para IPC/CLI.</summary>
public sealed record UpnpMappingSnapshot(
    string Protocol,
    string InternalAddress,
    int InternalPort,
    int ExternalPort,
    string Description,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Estado del servidor UPnP IGD (red propia con NAT propio) para
/// IPC/CLI. Con el hotspot detenido conserva la foto de la ultima
/// sesion si la hubo en este proceso (Running false).
/// <paramref name="Enabled"/> es el interruptor persistente
/// (ohctl upnp on|off): false = desactivado a proposito, no un
/// fallo; Running puede ser false tambien con Enabled true si el
/// hotspot esta detenido, en ICS/WinNAT o el IGD no pudo arrancar
/// (ver LastError).
/// </summary>
public sealed record OwnNetworkUpnpStatus(
    bool Running,
    string? GatewayAddress,
    string? ExternalAddress,
    int HttpPort,
    IReadOnlyList<UpnpMappingSnapshot> Mappings,
    long SsdpSearches,
    long SoapActions,
    long Rejected,
    string? LastError,
    bool Enabled = true);

/// <summary>
/// Estado del DNS propio para IPC/UI/CLI. Con el hotspot detenido,
/// <paramref name="Statistics"/> conserva la foto de la última sesión si
/// la hubo en este proceso; si no, null.
/// </summary>
public sealed record OwnNetworkDnsStatus(
    bool Running,
    DnsServerStatistics? Statistics,
    int BlockedDomainCount,
    bool BlockingEnabled,
    DnsBlockResponseMode BlockResponse,
    IReadOnlyList<string> Upstreams,
    string? BlocklistPath);

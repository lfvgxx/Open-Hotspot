// Servidor DHCPv4 propio de Open Hotspot (RFC 2131/2132), componente
// autónomo: todavía NO está conectado al motor; la integración (parar el
// asignador DHCP de ICS, elegir interfaz downstream, conectar eventos al
// historial de clientes) la hace el coordinador.
//
// Por qué propio: es la vía de Connectify para mostrar el nombre del
// dispositivo (opción 12 hostname en DISCOVER/REQUEST), controlar el
// pool/reservas/lease y saber qué IP tiene cada MAC sin depender de que
// ICS exponga sus concesiones (no lo hace). Sustituye a la escucha
// pasiva de DhcpNameListener cuando está activo: el hostname se anuncia
// por el evento HostnameDiscovered.
//
// Alcance deliberadamente pequeño (hotspot doméstico, una subred):
//   - DISCOVER→OFFER, REQUEST→ACK/NAK (selecting, init-reboot, renew y
//     rebind), RELEASE, DECLINE (cuarentena de la IP), INFORM.
//   - Opciones enviadas: 1 máscara, 3 gateway, 6 DNS, 15 dominio,
//     28 broadcast de subred, 51 lease, 53 tipo, 54 servidor, 58 T1,
//     59 T2 y 56 mensaje en el NAK. Nunca 114 (captive portal), 160,
//     252 (WPAD), 42 (NTP) ni 26 (MTU): no hay portal ni proxy que
//     anunciar y la MTU por defecto del enlace es la correcta;
//     inventarlas solo puede hacer creer a Android que hay portal.
//     Leídas: 12 hostname, 43 vendor specific (solo se registra su
//     tamaño), 50 IP pedida, 51 lease pedido (se respeta con tope),
//     53, 54, 55 y 60 vendor class. Cada mensaje entrante se registra
//     con tipo/estado, ciaddr, IP pedida, flag broadcast, xid, secs y
//     lista 55 (diagnóstico del ciclo de reaprovisionamiento Samsung
//     del 2026-12-28: sin eso no se distingue un RENEW unicast de un
//     init-reboot con ciaddr=0, y la diferencia es la pista).
//   - Sin relay: giaddr ≠ 0 se ignora (con aviso limitado en el log).
//   - Identidad del cliente = MAC (chaddr), como el resto del
//     historial; la opción 61 client identifier se ignora.
//   - Reservas MAC→IP con prioridad: nunca se ofrecen a otro cliente.
//   - Concesiones y cuarentenas persistentes (DhcpLeaseStore).
//
// Seguridad/robustez: parser defensivo (paquetes truncados, cookie
// mala, opciones malformadas, hlen raro → descarte silencioso), límite
// de paquetes por segundo global y por MAC contra floods, y ningún
// paquete puede tumbar el bucle de recepción. IMPORTANTE al integrar:
// hay que pasar InterfaceIndex del adaptador downstream (filtro por
// IP_PKTINFO, igual que DhcpNameListener) o el servidor podría responder
// a clientes de otra red (DHCP no autorizado en la Wi-Fi upstream); sin
// índice se registra un aviso al arrancar. El socket se ata a
// ListenAddress (0.0.0.0 por defecto: atar a la IP del gateway no
// recibe de forma fiable el broadcast limitado en Windows) con uso
// exclusivo de la dirección, para fallar al arrancar si otro servidor
// DHCP (ICS) sigue ocupando el UDP 67 en vez de competir con él.
//
// Envío fijado a la interfaz downstream (2026-12-28, escalón B): el
// OFFER/ACK/NAK broadcast NO puede salir con un SendTo pelado desde un
// socket atado a 0.0.0.0. En un PC multihomed, Windows elige la
// interfaz de salida del broadcast limitado 255.255.255.255 por
// métrica/ruta por defecto, que en el hotspot es el upstream (tiene
// puerta de enlace), no el adaptador virtual del AP: el OFFER salía
// por el tethering y el teléfono se quedaba en "obteniendo IP" sin
// mandar nunca REQUEST. Por eso, si hay InterfaceIndex y estamos en
// Windows, la respuesta se envía con WSASendMsg + IP_PKTINFO fijando
// ipi_ifindex al downstream y la IP origen al gateway. Si ese envío
// fallara, se reintenta como broadcast de subred (192.168.138.255),
// que Windows sí enruta por la interfaz dueña de la subred, y se
// registra el aviso. Sin InterfaceIndex (tests) se envía normal.

using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenHotspot.Core;

/// <summary>
/// Configuración de <see cref="DhcpServer"/>. Se valida en el constructor
/// del servidor (HotspotException "InvalidDhcpConfiguration" si algo no
/// encaja). Para el caso típico (gateway 192.168.138.1/24) ver
/// <see cref="ForSubnet"/>.
/// </summary>
public sealed class DhcpServerOptions
{
    /// <summary>
    /// IP del servidor en la subred de clientes (opción 54 y siaddr),
    /// p. ej. 192.168.138.1. Obligatoria.
    /// </summary>
    public required IPAddress ServerAddress { get; init; }

    /// <summary>
    /// Dirección local a la que se ata el socket UDP. Por defecto
    /// 0.0.0.0 con filtro por <see cref="InterfaceIndex"/>: atar a la IP
    /// del gateway puede no recibir el broadcast limitado 255.255.255.255
    /// en Windows.
    /// </summary>
    public IPAddress ListenAddress { get; init; } = IPAddress.Any;

    /// <summary>
    /// Índice IPv4 de la interfaz downstream (adaptador virtual Wi-Fi
    /// Direct). Si se indica, solo se responde a paquetes que entren por
    /// ella (IP_PKTINFO); sin él se responde en cualquier interfaz y se
    /// registra un aviso al arrancar. Muy recomendado pasarlo.
    /// </summary>
    public int? InterfaceIndex { get; init; }

    /// <summary>Puerto UDP de escucha. 67 en producción; otro en tests.</summary>
    public int ListenPort { get; init; } = 67;

    /// <summary>Puerto UDP del cliente al que se responde. 68 en producción.</summary>
    public int ClientPort { get; init; } = 68;

    /// <summary>Máscara de la subred de clientes (opción 1). Por defecto /24.</summary>
    public IPAddress SubnetMask { get; init; } = IPAddress.Parse("255.255.255.0");

    /// <summary>
    /// Puerta de enlace a anunciar (opción 3). Null = <see cref="ServerAddress"/>
    /// (el hotspot es el gateway, caso típico).
    /// </summary>
    public IPAddress? GatewayAddress { get; init; }

    /// <summary>Primera IP del pool dinámico (inclusive). Obligatoria.</summary>
    public required IPAddress PoolStart { get; init; }

    /// <summary>Última IP del pool dinámico (inclusive). Obligatoria.</summary>
    public required IPAddress PoolEnd { get; init; }

    /// <summary>
    /// Duración de la concesión (opción 51; T1 = mitad, T2 = 7/8).
    /// Por defecto 24 h. Si el cliente pide menos (opción 51 en su
    /// REQUEST) se respeta con un mínimo de 60 s.
    /// </summary>
    public TimeSpan LeaseTime { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Servidores DNS a anunciar (opción 6), en orden. Vacío = no se
    /// anuncia DNS. <see cref="ForSubnet"/> pone el propio gateway.
    /// </summary>
    public IReadOnlyList<IPAddress> DnsServers { get; init; } = Array.Empty<IPAddress>();

    /// <summary>Dominio a anunciar (opción 15), p. ej. "home.arpa". Null = no anunciar.</summary>
    public string? DomainName { get; init; }

    /// <summary>
    /// Reservas MAC→IP. Tienen prioridad sobre el pool y nunca se
    /// ofrecen a otro cliente. La IP reservada puede estar dentro o
    /// fuera del pool, pero dentro de la subred.
    /// </summary>
    public IReadOnlyDictionary<string, IPAddress> Reservations { get; init; } =
        new Dictionary<string, IPAddress>();

    /// <summary>
    /// Ruta de dhcp-leases.json. Null =
    /// %ProgramData%\OpenHotspot\dhcp-leases.json. Inyectable para tests.
    /// </summary>
    public string? LeaseStorePath { get; init; }

    /// <summary>
    /// Destino de las respuestas broadcast. Por defecto el broadcast
    /// limitado 255.255.255.255; se puede poner el broadcast de la
    /// subred. (La opción 28 siempre anuncia el broadcast de subred.)
    /// </summary>
    public IPAddress BroadcastReplyAddress { get; init; } = IPAddress.Broadcast;

    /// <summary>
    /// Cuánto se guarda una IP ofrecida (OFFER) para ese cliente antes
    /// de poder ofrecérsela a otro. Por defecto 60 s.
    /// </summary>
    public TimeSpan OfferHoldTime { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Cuánto queda en cuarentena una IP tras un DECLINE. Por defecto 1 h.
    /// </summary>
    public TimeSpan QuarantineTime { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Cuánto se retiene una concesión expirada para reofrecer la misma
    /// IP si el cliente vuelve. Por defecto 7 días.
    /// </summary>
    public TimeSpan ExpiredLeaseRetention { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Tope global de paquetes procesados por segundo (anti-flood);
    /// el exceso se descarta. Por defecto 200.
    /// </summary>
    public int MaxPacketsPerSecond { get; init; } = 200;

    /// <summary>
    /// Tope de paquetes por MAC cada 10 s (anti-flood por cliente).
    /// Por defecto 30, de sobra para DORA con reintentos.
    /// </summary>
    public int MaxPacketsPerMacPer10Seconds { get; init; } = 30;

    /// <summary>
    /// Maximo de clientes NUEVOS (MAC sin concesion ni reserva)
    /// admitidos por minuto entre OFFER y concesion. La identidad
    /// DHCP es el chaddr declarado: sin este limite, un cliente
    /// rotando MAC falsas agota el pool en ~1 s (el limite por MAC
    /// no aplica a MAC inventadas). Renovaciones y reservas no
    /// cuentan. 0 = sin limite. Sin ligadura con la MAC Ethernet
    /// real (el socket UDP no la expone) esto frena el ataque, no
    /// lo elimina: ver docs/AUDITORIA-2026-12-28.md.
    /// </summary>
    public int MaxNewClientsPerMinute { get; init; } = 30;

    /// <summary>
    /// Opciones para el caso típico: servidor/gateway en
    /// <paramref name="serverAddress"/>, pool .100–.200 en subredes /24 o
    /// mayores (en subredes menores, casi todo el rango útil), DNS = el
    /// propio gateway salvo que se pase otra lista (vacía = sin DNS).
    /// </summary>
    public static DhcpServerOptions ForSubnet(
        IPAddress serverAddress,
        IPAddress subnetMask,
        IReadOnlyList<IPAddress>? dnsServers = null,
        string? domainName = null,
        int? interfaceIndex = null)
    {
        uint server = DhcpIpMath.ToUInt32(serverAddress);
        uint mask = DhcpIpMath.ToUInt32(subnetMask);
        uint network = server & mask;
        uint broadcast = network | ~mask;
        uint size = broadcast - network + 1;

        uint startOffset = size >= 256 ? 100u : 2u;
        uint endOffset = size >= 256 ? 200u : size - 2;
        if (endOffset < startOffset)
            endOffset = startOffset;

        uint poolStart = network + startOffset;
        uint poolEnd = network + endOffset;
        // Si el servidor cae dentro del pool calculado, recortar el pool
        // para no ofrecer su propia IP (la validación lo rechazaría).
        if (server >= poolStart && server <= poolEnd)
        {
            if (server < poolEnd)
                poolStart = server + 1;
            else
                poolEnd = server - 1;
        }

        return new DhcpServerOptions
        {
            ServerAddress = serverAddress,
            SubnetMask = subnetMask,
            PoolStart = DhcpIpMath.FromUInt32(poolStart),
            PoolEnd = DhcpIpMath.FromUInt32(poolEnd),
            DnsServers = dnsServers ?? new[] { serverAddress },
            DomainName = domainName,
            InterfaceIndex = interfaceIndex,
        };
    }
}

/// <summary>Motivo por el que terminó una concesión.</summary>
public enum DhcpLeaseEndReason
{
    /// <summary>El cliente envió RELEASE.</summary>
    Released,

    /// <summary>El cliente envió DECLINE (la IP quedó en cuarentena).</summary>
    Declined,

    /// <summary>La concesión expiró sin renovarse.</summary>
    Expired,
}

/// <summary>Evento de concesión concedida, renovada o terminada.</summary>
public sealed class DhcpLeaseEventArgs : EventArgs
{
    internal DhcpLeaseEventArgs(DhcpLeaseInfo lease, DhcpLeaseEndReason? endReason = null)
    {
        Lease = lease;
        EndReason = endReason;
    }

    /// <summary>La concesión afectada.</summary>
    public DhcpLeaseInfo Lease { get; }

    /// <summary>
    /// Solo en LeaseReleased/LeaseExpired: por qué terminó. Null al
    /// conceder o renovar.
    /// </summary>
    public DhcpLeaseEndReason? EndReason { get; }
}

/// <summary>
/// Hostname (opción 12) descubierto en un DISCOVER/REQUEST/INFORM.
/// Se dispara una vez por MAC y nombre (no en cada renovación), para
/// conectarlo a ClientTracker.NoteName(mac, hostname,
/// overwriteExisting: true).
/// </summary>
public sealed class DhcpHostnameDiscoveredEventArgs : EventArgs
{
    internal DhcpHostnameDiscoveredEventArgs(
        string macAddress, string hostname, IPAddress? ipAddress)
    {
        MacAddress = macAddress;
        Hostname = hostname;
        IpAddress = ipAddress;
    }

    /// <summary>MAC normalizada del cliente.</summary>
    public string MacAddress { get; }

    /// <summary>Hostname limpio (ClientNameResolver.Sanitize).</summary>
    public string Hostname { get; }

    /// <summary>
    /// IP asociada si se conoce (concedida, pedida o ciaddr); null en un
    /// DISCOVER sin IP pedida.
    /// </summary>
    public IPAddress? IpAddress { get; }
}

/// <summary>
/// Servidor DHCPv4 de una subred. Ver el comentario de cabecera del
/// archivo para alcance y avisos de integración. Los eventos se invocan
/// en el hilo de recepción (fuera del lock interno); un manejador que
/// lance no tumba el servidor. Start/Stop son idempotentes y el servidor
/// se puede rearrancar tras pararlo.
/// </summary>
public sealed class DhcpServer : IAsyncDisposable, IDisposable
{
    private const int SioUdpConnReset = -1744830452;
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ThrottledLogInterval = TimeSpan.FromMinutes(1);

    private readonly DhcpServerOptions _options;
    private readonly HotspotLogger _log;
    private readonly DhcpLeaseStore _store;
    private readonly Func<DateTimeOffset> _clock;

    // Configuración ya validada/normalizada.
    private readonly uint _serverIp;
    private readonly uint _mask;
    private readonly uint _network;
    private readonly uint _subnetBroadcast;
    private readonly uint _gatewayIp;
    private readonly uint _poolStart;
    private readonly uint _poolEnd;
    private readonly Dictionary<string, uint> _reservationByMac =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, string> _reservationMacByIp = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, LeaseEntry> _leasesByMac =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, Offer> _offersByIp = new();
    private readonly Dictionary<uint, DhcpQuarantinedAddress> _quarantineByIp = new();
    // B-01: hostname anunciado por MAC, con su ultima vez visto para
    // poder purgar/LRU. Antes era un diccionario sin cota que
    // CleanupLocked nunca tocaba: rotar chaddr lo hacia crecer sin fin.
    private const int MaxTrackedHostnames = 512;
    private readonly Dictionary<string, TrackedHostname> _lastHostnameByMac =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _globalPacketTimes = new();
    private readonly Dictionary<string, Queue<DateTimeOffset>> _packetTimesByMac =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _newClientAdmissions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _newClientAdmissionTimes = new();

    private bool _stateLoaded;
    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private Task? _receiveTask;
    private Task? _cleanupTask;
    private volatile bool _running;

    private DateTimeOffset _lastPoolExhaustedLog = DateTimeOffset.MinValue;
    private DateTimeOffset _lastFloodLog = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRelayLog = DateTimeOffset.MinValue;
    private DateTimeOffset _lastWrongInterfaceLog = DateTimeOffset.MinValue;
    private DateTimeOffset _lastNewClientLimitLog = DateTimeOffset.MinValue;
    private long _droppedByFloodLimit;
    private long _lastPinnedSendFallbackLogTicks;

    /// <summary>Se concedió una IP nueva (o se recuperó una expirada).</summary>
    public event EventHandler<DhcpLeaseEventArgs>? LeaseGranted;

    /// <summary>Se renovó una concesión vigente (renew/rebind o re-REQUEST).</summary>
    public event EventHandler<DhcpLeaseEventArgs>? LeaseRenewed;

    /// <summary>
    /// Terminó una concesión por RELEASE o DECLINE del cliente
    /// (ver <see cref="DhcpLeaseEventArgs.EndReason"/>).
    /// </summary>
    public event EventHandler<DhcpLeaseEventArgs>? LeaseReleased;

    /// <summary>Una concesión expiró sin renovarse.</summary>
    public event EventHandler<DhcpLeaseEventArgs>? LeaseExpired;

    /// <summary>Hostname opción 12 nuevo o cambiado para una MAC.</summary>
    public event EventHandler<DhcpHostnameDiscoveredEventArgs>? HostnameDiscovered;

    /// <param name="options">Configuración; se valida aquí mismo.</param>
    /// <param name="logger">Logger compartido; null = uno nuevo en la carpeta por defecto.</param>
    /// <exception cref="HotspotException">
    /// "InvalidDhcpConfiguration" si las opciones no encajan (pool fuera
    /// de la subred, reserva duplicada, máscara no contigua, etc.).
    /// </exception>
    public DhcpServer(DhcpServerOptions options, HotspotLogger? logger = null)
        : this(options, logger, static () => DateTimeOffset.UtcNow)
    {
    }

    // Reloj inyectable para los tests sintéticos (expiración, cuarentena,
    // límites de flood) sin esperar tiempos reales.
    internal DhcpServer(
        DhcpServerOptions options,
        HotspotLogger? logger,
        Func<DateTimeOffset> clock)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _log = logger ?? new HotspotLogger();
        _clock = clock;

        ValidateOptions(options, _reservationByMac, _reservationMacByIp);
        _serverIp = DhcpIpMath.ToUInt32(options.ServerAddress);
        _mask = DhcpIpMath.ToUInt32(options.SubnetMask);
        _network = _serverIp & _mask;
        _subnetBroadcast = _network | ~_mask;
        _gatewayIp = DhcpIpMath.ToUInt32(options.GatewayAddress ?? options.ServerAddress);
        _poolStart = DhcpIpMath.ToUInt32(options.PoolStart);
        _poolEnd = DhcpIpMath.ToUInt32(options.PoolEnd);

        string storePath = string.IsNullOrWhiteSpace(options.LeaseStorePath)
            ? Path.Combine(AppPaths.BaseDirectory, "dhcp-leases.json")
            : options.LeaseStorePath;
        _store = new DhcpLeaseStore(storePath, _log);
    }

    /// <summary>Opciones con las que se creó el servidor.</summary>
    public DhcpServerOptions Options => _options;

    /// <summary>Ruta de dhcp-leases.json en uso.</summary>
    public string LeaseStorePath => _store.FilePath;

    /// <summary>True entre StartAsync y StopAsync.</summary>
    public bool IsRunning => _running;

    /// <summary>Concesiones vigentes ahora mismo, ordenadas por IP.</summary>
    public IReadOnlyList<DhcpLeaseInfo> GetActiveLeases()
    {
        lock (_gate)
        {
            EnsureStateLoadedLocked();
            DateTimeOffset now = _clock();
            return _leasesByMac.Values
                .Select(entry => entry.Info)
                .Where(lease => lease.IsActiveAt(now))
                .OrderBy(lease => DhcpIpMath.ToUInt32(lease.IpAddress))
                .ToList();
        }
    }

    /// <summary>IP en cuarentena ahora mismo, ordenadas por IP.</summary>
    public IReadOnlyList<DhcpQuarantinedAddress> GetQuarantinedAddresses()
    {
        lock (_gate)
        {
            EnsureStateLoadedLocked();
            DateTimeOffset now = _clock();
            return _quarantineByIp.Values
                .Where(entry => entry.QuarantinedUntil > now)
                .OrderBy(entry => DhcpIpMath.ToUInt32(entry.IpAddress))
                .ToList();
        }
    }

    /// <summary>
    /// Carga las concesiones guardadas, ata el socket UDP y empieza a
    /// responder. Idempotente si ya está en marcha.
    /// </summary>
    /// <exception cref="HotspotException">
    /// "DhcpPortUnavailable" si no se pudo atar el puerto (p. ej. el
    /// asignador DHCP de ICS sigue activo): el mensaje dice qué revisar.
    /// </exception>
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (_running)
                return;
            EnsureStateLoadedLocked();
        }

        Socket? socket = null;
        try
        {
            socket = new Socket(
                AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                // Uso exclusivo: si otro servidor DHCP (ICS) ya tiene el
                // 67, fallar aquí con un mensaje claro en vez de competir
                // ofreciendo IPs dos servidores a la vez. Sin
                // SO_REUSEADDR a propósito (eso es para la escucha pasiva
                // de DhcpNameListener, no para un servidor).
                socket.SetSocketOption(
                    SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
            }
            catch (Exception ex) when (ex is SocketException
                                           or PlatformNotSupportedException)
            {
                // No disponible en todas las plataformas; se sigue sin él.
            }
            socket.EnableBroadcast = true;
            try
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            }
            catch (Exception ex) when (ex is SocketException
                                           or PlatformNotSupportedException)
            {
                // Sin pktinfo no se puede filtrar por interfaz; si se
                // pidió InterfaceIndex, los paquetes se descartarán por
                // no poder verificar la interfaz (fail-closed).
            }
            try
            {
                socket.IOControl(SioUdpConnReset, new byte[] { 0 }, null);
            }
            catch (Exception ex) when (ex is SocketException
                                           or PlatformNotSupportedException)
            {
                // Solo Windows; en otros sistemas no aplica.
            }

            socket.Bind(new IPEndPoint(_options.ListenAddress, _options.ListenPort));
        }
        catch (SocketException ex)
        {
            try { socket?.Dispose(); } catch { /* best-effort */ }
            throw new HotspotException(
                "DhcpPortUnavailable",
                $"No se pudo atar el puerto UDP {_options.ListenPort} para el " +
                $"servidor DHCP propio ({ex.Message}). Lo más probable es que " +
                "otro servidor DHCP siga activo (el asignador de ICS de " +
                "Windows) o que el puerto esté ocupado por otro proceso: " +
                "desactiva ese DHCP antes de arrancar el propio, porque dos " +
                "servidores ofreciendo IPs a la vez rompen la red de clientes.",
                ex);
        }

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _socket = socket;
            _cts = cts;
            _running = true;
        }
        _receiveTask = Task.Run(
            () => ReceiveLoopAsync(socket!, cts.Token), CancellationToken.None);
        _cleanupTask = Task.Run(
            () => CleanupLoopAsync(cts.Token), CancellationToken.None);

        _log.Info(
            $"Servidor DHCP propio activo en UDP {_options.ListenPort}: " +
            $"servidor {_options.ServerAddress}, pool {_options.PoolStart}–" +
            $"{_options.PoolEnd}, lease {_options.LeaseTime.TotalHours:0.#} h, " +
            $"{_reservationByMac.Count} reserva(s), " +
            $"{GetActiveLeases().Count} concesión(es) vigente(s) recuperada(s)" +
            (_options.InterfaceIndex is { } index
                ? $", filtrando por la interfaz downstream (índice {index})."
                : "."));
        if (_options.InterfaceIndex is null
            && _options.ListenAddress.Equals(IPAddress.Any))
        {
            _log.Warn(
                "Servidor DHCP propio sin índice de interfaz downstream: " +
                "responderá a DISCOVER de cualquier red a la que esté " +
                "conectado el PC (p. ej. la Wi-Fi upstream), lo que en esa " +
                "red es un DHCP no autorizado. Pasa InterfaceIndex del " +
                "adaptador virtual del hotspot al integrar.");
        }
        if (!_options.ListenAddress.Equals(IPAddress.Any))
        {
            _log.Warn(
                $"Servidor DHCP propio atado a {_options.ListenAddress} en vez " +
                "de 0.0.0.0: en Windows eso puede no recibir el broadcast " +
                "limitado 255.255.255.255 de los clientes sin IP. Si los " +
                "clientes no obtienen IP, usa ListenAddress 0.0.0.0 con " +
                "InterfaceIndex.");
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <summary>
    /// Para el servidor y guarda las concesiones. Idempotente; nunca
    /// lanza por errores de red al cerrar.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Socket? socket;
        CancellationTokenSource? cts;
        Task? receiveTask;
        Task? cleanupTask;
        lock (_gate)
        {
            if (!_running && _socket is null)
                return;
            _running = false;
            socket = _socket;
            cts = _cts;
            receiveTask = _receiveTask;
            cleanupTask = _cleanupTask;
            _socket = null;
            _cts = null;
            _receiveTask = null;
            _cleanupTask = null;
        }

        try { cts?.Cancel(); } catch { /* best-effort */ }
        // Disponer el socket desbloquea el ReceiveMessageFromAsync en curso.
        try { socket?.Dispose(); } catch { /* best-effort */ }

        foreach (Task? task in new[] { receiveTask, cleanupTask })
        {
            if (task is null)
                continue;
            try
            {
                await task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException
                                           or TimeoutException)
            {
                // La parada no debe colgar el apagado del servicio.
            }
        }
        cts?.Dispose();

        lock (_gate)
        {
            if (_stateLoaded)
                SaveLocked();
        }
        _log.Info("Servidor DHCP propio detenido; concesiones guardadas.");
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    /// <inheritdoc/>
    public void Dispose()
    {
        // Parada síncrona best-effort para using clásico; el camino
        // normal del servicio es StopAsync.
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Dispose nunca debe lanzar.
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!token.IsCancellationRequested)
        {
            SocketReceiveMessageFromResult result;
            try
            {
                result = await socket.ReceiveMessageFromAsync(
                        buffer.AsMemory(), SocketFlags.None, remote)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is ObjectDisposedException or SocketException
                    or OperationCanceledException)
            {
                if (token.IsCancellationRequested || !_running)
                    return;
                _log.Warn(
                    $"Servidor DHCP: error recibiendo ({ex.Message}); se sigue escuchando.");
                try { await Task.Delay(1000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                if (TryHandlePacket(
                        buffer.AsSpan(0, result.ReceivedBytes),
                        result.RemoteEndPoint as IPEndPoint,
                        result.PacketInformation.Interface,
                        out DhcpOutboundPacket? response)
                    && response is not null)
                {
                    await SendResponseAsync(socket, response)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Un paquete raro o un envío fallido jamás debe matar el bucle.
                _log.Warn($"Servidor DHCP: paquete descartado ({ex.Message}).");
            }
        }
    }

    /// <summary>
    /// Envía una respuesta DHCP fijando la interfaz de salida al
    /// downstream cuando se conoce (ver nota de cabecera: sin fijarla,
    /// Windows manda el broadcast limitado por el upstream y el cliente
    /// sin IP nunca ve el OFFER). Camino principal en Windows:
    /// WSASendMsg con IP_PKTINFO (ipi_ifindex = downstream, ipi_addr =
    /// IP del servidor). Si falla, aviso en el log (limitado a uno por
    /// minuto) y reintento como broadcast de subred, que se enruta por
    /// la interfaz dueña de la subred. Sin índice de interfaz o fuera
    /// de Windows, envío normal.
    /// </summary>
    private async Task SendResponseAsync(Socket socket, DhcpOutboundPacket response)
    {
        if (_options.InterfaceIndex is { } interfaceIndex
            && OperatingSystem.IsWindows())
        {
            int error = TrySendPinnedToInterface(
                socket, response.Data, response.Destination,
                interfaceIndex, _options.ServerAddress);
            if (error == 0)
                return;

            long nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            long last = Interlocked.Read(ref _lastPinnedSendFallbackLogTicks);
            if (nowTicks - last > TimeSpan.TicksPerMinute
                && Interlocked.CompareExchange(
                       ref _lastPinnedSendFallbackLogTicks, nowTicks, last) == last)
            {
                _log.Warn(
                    "Servidor DHCP: el envío fijado a la interfaz downstream " +
                    $"({interfaceIndex}) falló (WSA {error}); se reintenta como " +
                    "broadcast de subred. Si los clientes no obtienen IP, " +
                    "este aviso es la pista principal.");
            }

            IPEndPoint fallback = response.Destination.Address.Equals(IPAddress.Broadcast)
                ? new IPEndPoint(
                    DhcpIpMath.FromUInt32(_subnetBroadcast), response.Destination.Port)
                : response.Destination;
            await socket.SendToAsync(
                    response.Data.AsMemory(), SocketFlags.None, fallback)
                .ConfigureAwait(false);
            return;
        }

        await socket.SendToAsync(
                response.Data.AsMemory(), SocketFlags.None, response.Destination)
            .ConfigureAwait(false);
    }

    // WSASendMsg + IP_PKTINFO: .NET no expone SendMessage con datos de
    // control, así que se construyen WSAMSG/WSABUF/CMSGHDR a mano en
    // buffers fijados. Layout x64 (el proyecto es PlatformTarget x64):
    //   WSAMSG  (56 B): name@0, namelen@8, lpBuffers@16,
    //                   dwBufferCount@24, Control.len@32 (ULONG),
    //                   Control.buf@40, dwFlags@48.
    //   WSABUF  (16 B): len@0 (ULONG), buf@8.
    //   CMSGHDR (16 B): cmsg_len@0 (SIZE_T), cmsg_level@8, cmsg_type@12,
    //                   datos@16: in_pktinfo { ipi_addr(4), ipi_ifindex(4) }.
    //   sockaddr_in (16 B): familia@0, puerto BE@2, dirección@4.
    // Devuelve 0 si envió, o el código WSAGetLastError si no.
    private static int TrySendPinnedToInterface(
        Socket socket, byte[] data, IPEndPoint destination,
        int interfaceIndex, IPAddress sourceAddress)
    {
        const int IpPktInfo = 19; // IP_PKTINFO en Windows (ws2ipdef.h)
        const int IpProtoIp = 0;  // IPPROTO_IP

        byte[] sockaddr = new byte[16];
        sockaddr[0] = 2; // AF_INET (little-endian en memoria)
        sockaddr[2] = (byte)(destination.Port >> 8);
        sockaddr[3] = (byte)destination.Port;
        destination.Address.GetAddressBytes().CopyTo(sockaddr, 4);

        byte[] control = new byte[24]; // CMSGHDR (16) + in_pktinfo (8)
        BitConverter.GetBytes((nint)24).CopyTo(control, 0);   // cmsg_len
        BitConverter.GetBytes(IpProtoIp).CopyTo(control, 8);  // cmsg_level
        BitConverter.GetBytes(IpPktInfo).CopyTo(control, 12); // cmsg_type
        sourceAddress.GetAddressBytes().CopyTo(control, 16);  // ipi_addr
        BitConverter.GetBytes(interfaceIndex).CopyTo(control, 20); // ipi_ifindex

        var pins = new List<GCHandle>(4);
        try
        {
            GCHandle dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
            GCHandle sockaddrPin = GCHandle.Alloc(sockaddr, GCHandleType.Pinned);
            GCHandle controlPin = GCHandle.Alloc(control, GCHandleType.Pinned);
            pins.AddRange(new[] { dataPin, sockaddrPin, controlPin });

            byte[] wsabuf = new byte[16];
            BitConverter.GetBytes((uint)data.Length).CopyTo(wsabuf, 0);
            BitConverter.GetBytes(dataPin.AddrOfPinnedObject()).CopyTo(wsabuf, 8);
            GCHandle wsabufPin = GCHandle.Alloc(wsabuf, GCHandleType.Pinned);
            pins.Add(wsabufPin);

            byte[] msg = new byte[56];
            BitConverter.GetBytes(sockaddrPin.AddrOfPinnedObject()).CopyTo(msg, 0);
            BitConverter.GetBytes(16).CopyTo(msg, 8);                    // namelen
            BitConverter.GetBytes(wsabufPin.AddrOfPinnedObject()).CopyTo(msg, 16);
            BitConverter.GetBytes(1u).CopyTo(msg, 24);                   // dwBufferCount
            BitConverter.GetBytes((uint)control.Length).CopyTo(msg, 32); // Control.len
            BitConverter.GetBytes(controlPin.AddrOfPinnedObject()).CopyTo(msg, 40);
            // dwFlags@48 = 0.

            GCHandle msgPin = GCHandle.Alloc(msg, GCHandleType.Pinned);
            pins.Add(msgPin);

            int result = WsaSendMsg(
                socket.Handle, msgPin.AddrOfPinnedObject(), 0,
                out uint bytesSent, IntPtr.Zero, IntPtr.Zero);
            if (result != 0)
                return Marshal.GetLastPInvokeError();
            return bytesSent == (uint)data.Length ? 0 : -1;
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException)
        {
            // Sin ws2_32 (no debería pasar en Windows): el llamador
            // reintenta por el camino de broadcast de subred.
            return -2;
        }
        finally
        {
            foreach (GCHandle pin in pins)
                pin.Free();
        }
    }

    [DllImport("ws2_32.dll", EntryPoint = "WSASendMsg",
        ExactSpelling = true, SetLastError = true)]
    private static extern int WsaSendMsg(
        IntPtr socket, IntPtr msg, uint flags,
        out uint bytesSent, IntPtr overlapped, IntPtr completionRoutine);

    private async Task CleanupLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(CleanupInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    List<Action> pendingEvents;
                    lock (_gate)
                    {
                        pendingEvents = new List<Action>();
                        if (CleanupLocked(_clock(), pendingEvents))
                            SaveLocked();
                    }
                    FireEvents(pendingEvents);
                }
                catch (Exception ex)
                {
                    // Un fallo de limpieza/guardado no debe matar el
                    // bucle: las concesiones seguirían sin expirar con
                    // el servidor en marcha y sin rastro en el log.
                    _log.Warn(
                        $"Servidor DHCP: fallo en la limpieza periódica " +
                        $"({ex.Message}); se reintenta en el próximo ciclo.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Parada normal.
        }
    }

    /// <summary>Respuesta lista para enviar (también la usan los tests).</summary>
    internal sealed record DhcpOutboundPacket(
        byte[] Data, IPEndPoint Destination, int MessageType, IPAddress? Yiaddr);

    private sealed class LeaseEntry
    {
        public required DhcpLeaseInfo Info { get; set; }

        // True cuando ya se disparó LeaseExpired (o la concesión cargó
        // expirada): no repetir el evento en cada limpieza.
        public bool ExpiryNotified { get; set; }
    }

    private sealed record Offer(string MacAddress, DateTimeOffset ExpiresAt);

    private sealed class TrackedHostname
    {
        public required string Hostname { get; set; }
        public DateTimeOffset LastSeen { get; set; }
    }

    /// <summary>Hostnames rastreados ahora (tests B-01: nunca pasa del cupo).</summary>
    internal int TrackedHostnameCount
    {
        get { lock (_gate) return _lastHostnameByMac.Count; }
    }

    /// <summary>
    /// Procesa un paquete de cliente y, si procede, produce la respuesta.
    /// Es el núcleo testeable sin socket: el bucle UDP lo llama con lo
    /// recibido y envía lo devuelto. Nunca lanza por paquetes malformados.
    /// Devuelve true si hay respuesta en <paramref name="response"/>.
    /// </summary>
    internal bool TryHandlePacket(
        ReadOnlySpan<byte> packet,
        IPEndPoint? source,
        int receivedOnInterface,
        out DhcpOutboundPacket? response)
    {
        response = null;
        List<Action> pendingEvents = new();
        try
        {
            lock (_gate)
            {
                EnsureStateLoadedLocked();
                DateTimeOffset now = _clock();

                if (!CheckGlobalRateLimitLocked(now))
                    return false;

                // Filtro de interfaz antes de parsear: lo de otra red no
                // es asunto nuestro. Fail-closed si se pidió índice y el
                // paquete no trae interfaz verificable (0): responder en
                // la red equivocada es peor que no responder.
                if (_options.InterfaceIndex is { } expected
                    && receivedOnInterface != expected)
                {
                    if (ShouldLogThrottled(ref _lastWrongInterfaceLog, now))
                    {
                        _log.Warn(
                            "Servidor DHCP: paquete descartado por entrar por " +
                            $"la interfaz {receivedOnInterface} y no por la " +
                            $"downstream ({expected}); si los clientes del " +
                            "hotspot no obtienen IP, revisa que el índice " +
                            "configurado sea el del adaptador virtual.");
                    }
                    return false;
                }

                if (!DhcpClientPacketParser.TryParse(packet, out DhcpClientPacket? client)
                    || client is null)
                {
                    return false; // Malformado/truncado/ruido: silencio.
                }

                if (!CheckMacRateLimitLocked(client.MacAddress, now))
                    return false;

                // Diagnóstico: cada mensaje entrante con su estado
                // exacto. Un REQUEST con ciaddr y sin opción 50/54 es
                // un RENEW (ACK unicast); con ciaddr=0 y opción 50 es
                // init-reboot/selecting (ACK broadcast), es decir el
                // cliente cree que no tiene IP. Confundirlos en el log
                // («renovación» a secas) tapó esa pista el 2026-12-28.
                _log.Info(DescribeInboundPacket(client));

                if (CleanupLocked(now, pendingEvents))
                    SaveLocked();

                if (client.Giaddr != 0)
                {
                    // Sin relay: un giaddr ≠ 0 viene de otra subred vía
                    // agente relay, que este servidor no atiende.
                    if (ShouldLogThrottled(ref _lastRelayLog, now))
                    {
                        _log.Warn(
                            "Servidor DHCP: paquete con giaddr " +
                            $"{DhcpIpMath.FromUInt32(client.Giaddr)} ignorado; " +
                            "este servidor no atiende relay DHCP, solo la " +
                            "subred de clientes del hotspot.");
                    }
                    return false;
                }

                NoteHostnameLocked(client, now, pendingEvents);

                response = client.MessageType switch
                {
                    DhcpMessageType.Discover => HandleDiscoverLocked(client, now),
                    DhcpMessageType.Request => HandleRequestLocked(client, now, pendingEvents),
                    DhcpMessageType.Decline => HandleDeclineLocked(client, now, pendingEvents),
                    DhcpMessageType.Release => HandleReleaseLocked(client, now, pendingEvents),
                    DhcpMessageType.Inform => HandleInformLocked(client, now),
                    _ => null,
                };
            }
        }
        catch (Exception ex)
        {
            // Red de seguridad: ningún paquete tumba el servidor.
            _log.Warn($"Servidor DHCP: paquete descartado por error interno ({ex.Message}).");
            response = null;
        }

        FireEvents(pendingEvents);
        return response is not null;
    }

    /// <summary>
    /// Admision de clientes nuevos: MAC con concesion (vigente o
    /// retenida) o reserva pasa siempre; una MAC desconocida consume
    /// un hueco del presupuesto por minuto la primera vez que pide
    /// OFFER/concesion. Frena el agotamiento del pool rotando chaddr.
    /// </summary>
    private bool AdmitNewClientLocked(string macAddress, DateTimeOffset now)
    {
        if (_options.MaxNewClientsPerMinute <= 0
            || _leasesByMac.ContainsKey(macAddress)
            || _reservationByMac.ContainsKey(macAddress))
            return true;

        if (_newClientAdmissions.TryGetValue(macAddress, out DateTimeOffset admittedAt)
            && now - admittedAt < TimeSpan.FromMinutes(10))
            return true;

        while (_newClientAdmissionTimes.Count > 0
               && now - _newClientAdmissionTimes.Peek()
                   >= TimeSpan.FromMinutes(1))
            _newClientAdmissionTimes.Dequeue();

        if (_newClientAdmissionTimes.Count
            >= _options.MaxNewClientsPerMinute)
        {
            if (ShouldLogThrottled(ref _lastNewClientLimitLog, now))
            {
                _log.Warn(
                    $"Servidor DHCP: limite de clientes nuevos alcanzado " +
                    $"({_options.MaxNewClientsPerMinute}/min); {macAddress} " +
                    "espera. Puede ser una llegada masiva legitima o un " +
                    "intento de agotar el pool rotando MAC; las " +
                    "renovaciones no se ven afectadas.");
            }
            return false;
        }

        if (_newClientAdmissions.Count > 4096)
        {
            var stale = _newClientAdmissions
                .Where(pair => now - pair.Value >= TimeSpan.FromMinutes(10))
                .Select(pair => pair.Key).ToList();
            foreach (string mac in stale)
                _newClientAdmissions.Remove(mac);
        }
        _newClientAdmissions[macAddress] = now;
        _newClientAdmissionTimes.Enqueue(now);
        return true;
    }

    private DhcpOutboundPacket? HandleDiscoverLocked(DhcpClientPacket client, DateTimeOffset now)
    {
        if (!AdmitNewClientLocked(client.MacAddress, now))
            return null;
        uint? candidate = ChooseCandidateIpLocked(client, now);
        if (candidate is null)
        {
            if (ShouldLogThrottled(ref _lastPoolExhaustedLog, now))
            {
                int active = _leasesByMac.Values.Count(
                    entry => entry.Info.IsActiveAt(now));
                _log.Warn(
                    $"Servidor DHCP: pool agotado ({_options.PoolStart}–" +
                    $"{_options.PoolEnd}, {active} concesión(es) vigente(s), " +
                    $"{_quarantineByIp.Count} IP en cuarentena); " +
                    $"{client.MacAddress} se queda sin IP. Amplía el pool, " +
                    "acorta el lease o revisa si hay IP en cuarentena por " +
                    "equipos con IP estática dentro del pool.");
            }
            return null;
        }

        uint ip = candidate.Value;
        _offersByIp[ip] = new Offer(client.MacAddress, now + _options.OfferHoldTime);
        DhcpOutboundPacket offer = BuildResponse(
            client, DhcpMessageType.Offer, ip,
            leaseSeconds: EffectiveLeaseSeconds(client), nakMessage: null);
        _log.Info(
            $"Servidor DHCP: OFFER {DhcpIpMath.FromUInt32(ip)} a " +
            $"{client.MacAddress}{DescribeClient(client)} " +
            $"[destino {offer.Destination}, flag broadcast cliente: " +
            $"{((client.Flags & 0x8000) != 0 ? "sí" : "no")}" +
            $"{DescribeSendPath()}].");
        return offer;
    }

    private DhcpOutboundPacket? HandleRequestLocked(
        DhcpClientPacket client, DateTimeOffset now, List<Action> pendingEvents)
    {
        // Selecting: eligió otro servidor. Soltar nuestra oferta y callar.
        if (client.ServerId is { } chosen && chosen != _serverIp)
        {
            RemoveOffersForMacLocked(client.MacAddress);
            _log.Info(
                $"Servidor DHCP: {client.MacAddress} eligió otro servidor " +
                $"DHCP ({DhcpIpMath.FromUInt32(chosen)}); se suelta la oferta.");
            return null;
        }

        uint? target = client.RequestedIp ?? (client.Ciaddr != 0 ? client.Ciaddr : null);
        if (target is null)
        {
            return BuildNak(client, "REQUEST sin IP solicitada ni ciaddr");
        }

        uint ip = target.Value;
        string? nakReason = ValidateRequestedIpLocked(client, ip, now);
        if (nakReason is not null)
        {
            DhcpOutboundPacket nak = BuildNak(client, nakReason);
            _log.Info(
                $"Servidor DHCP: NAK a {client.MacAddress} por " +
                $"{DhcpIpMath.FromUInt32(ip)}: {nakReason} " +
                $"[destino {nak.Destination}, flag broadcast cliente: " +
                $"{((client.Flags & 0x8000) != 0 ? "sí" : "no")}" +
                $"{DescribeSendPath()}].");
            return nak;
        }

        if (!AdmitNewClientLocked(client.MacAddress, now))
            return null;

        uint leaseSeconds = EffectiveLeaseSeconds(client);
        bool isReservation = _reservationByMac.TryGetValue(client.MacAddress, out uint reserved)
                             && reserved == ip;
        bool hadActiveLease = _leasesByMac.TryGetValue(client.MacAddress, out LeaseEntry? existing)
                              && existing.Info.IsActiveAt(now)
                              && DhcpIpMath.ToUInt32(existing.Info.IpAddress) == ip;

        var lease = new DhcpLeaseInfo(
            MacAddress: client.MacAddress,
            IpAddress: DhcpIpMath.FromUInt32(ip),
            Hostname: client.Hostname
                      ?? (existing is not null
                          && DhcpIpMath.ToUInt32(existing.Info.IpAddress) == ip
                              ? existing.Info.Hostname
                              : null),
            GrantedAt: hadActiveLease ? existing!.Info.GrantedAt : now,
            ExpiresAt: now + TimeSpan.FromSeconds(leaseSeconds),
            IsReservation: isReservation);

        _leasesByMac[client.MacAddress] = new LeaseEntry { Info = lease };
        RemoveOffersForMacLocked(client.MacAddress);
        SaveLocked();

        DhcpOutboundPacket ack = BuildResponse(
            client, DhcpMessageType.Ack, ip, leaseSeconds, nakMessage: null);
        _log.Info(
            $"Servidor DHCP: {(hadActiveLease ? "renovación" : "concesión")} " +
            $"{lease.IpAddress} a {client.MacAddress}{DescribeClient(client)} " +
            $"por {leaseSeconds / 3600.0:0.#} h" +
            (isReservation ? " (reserva)" : "") +
            $" [ACK a {ack.Destination}, flag broadcast cliente: " +
            $"{((client.Flags & 0x8000) != 0 ? "sí" : "no")}" +
            $"{DescribeSendPath()}].");

        pendingEvents.Add(() =>
        {
            if (hadActiveLease)
                LeaseRenewed?.Invoke(this, new DhcpLeaseEventArgs(lease));
            else
                LeaseGranted?.Invoke(this, new DhcpLeaseEventArgs(lease));
        });

        return ack;
    }

    private DhcpOutboundPacket? HandleDeclineLocked(
        DhcpClientPacket client, DateTimeOffset now, List<Action> pendingEvents)
    {
        uint? target = client.RequestedIp ?? (client.Ciaddr != 0 ? client.Ciaddr : null);
        if (target is null || !IsInSubnet(target.Value))
            return null;

        uint ip = target.Value;

        // Anti-abuso: solo se pone en cuarentena una IP que este cliente
        // tenía concedida/ofertada (o reservada). Un DECLINE sobre la IP
        // de otro no debe poder tumbarla.
        bool heldByClient =
            (_leasesByMac.TryGetValue(client.MacAddress, out LeaseEntry? entry)
             && DhcpIpMath.ToUInt32(entry.Info.IpAddress) == ip)
            || (_offersByIp.TryGetValue(ip, out Offer? offer)
                && string.Equals(offer.MacAddress, client.MacAddress,
                    StringComparison.OrdinalIgnoreCase))
            || (_reservationByMac.TryGetValue(client.MacAddress, out uint reserved)
                && reserved == ip);
        if (!heldByClient)
        {
            _log.Warn(
                $"Servidor DHCP: DECLINE de {client.MacAddress} sobre " +
                $"{DhcpIpMath.FromUInt32(ip)}, que no tenía concedida ni " +
                "ofertada; se ignora para no poner en cuarentena la IP de otro.");
            return null;
        }

        var quarantine = new DhcpQuarantinedAddress(
            IpAddress: DhcpIpMath.FromUInt32(ip),
            MacAddress: client.MacAddress,
            QuarantinedUntil: now + _options.QuarantineTime,
            Reason: "DECLINE del cliente: la IP ya estaba en uso en la red");
        _quarantineByIp[ip] = quarantine;
        _offersByIp.Remove(ip);

        if (entry is not null
            && DhcpIpMath.ToUInt32(entry.Info.IpAddress) == ip)
        {
            DhcpLeaseInfo ended = entry.Info;
            _leasesByMac.Remove(client.MacAddress);
            pendingEvents.Add(() => LeaseReleased?.Invoke(
                this, new DhcpLeaseEventArgs(ended, DhcpLeaseEndReason.Declined)));
        }
        SaveLocked();

        _log.Warn(
            $"Servidor DHCP: {client.MacAddress} rechazó " +
            $"{DhcpIpMath.FromUInt32(ip)} (DECLINE): esa IP ya estaba en uso " +
            "en la red, probablemente un equipo con IP estática dentro del " +
            $"pool. Queda en cuarentena hasta {quarantine.QuarantinedUntil:HH:mm} UTC " +
            "y no se ofrecerá a nadie; el cliente pedirá otra.");
        return null;
    }

    private DhcpOutboundPacket? HandleReleaseLocked(
        DhcpClientPacket client, DateTimeOffset now, List<Action> pendingEvents)
    {
        uint? target = client.Ciaddr != 0 ? client.Ciaddr : client.RequestedIp;
        if (target is null)
            return null;

        // Solo se libera la concesión propia y con la IP que declara:
        // un RELEASE ajeno o desfasado no toca nada.
        if (_leasesByMac.TryGetValue(client.MacAddress, out LeaseEntry? entry)
            && DhcpIpMath.ToUInt32(entry.Info.IpAddress) == target.Value)
        {
            DhcpLeaseInfo ended = entry.Info;
            _leasesByMac.Remove(client.MacAddress);
            SaveLocked();
            _log.Info(
                $"Servidor DHCP: {client.MacAddress} liberó {ended.IpAddress} (RELEASE).");
            pendingEvents.Add(() => LeaseReleased?.Invoke(
                this, new DhcpLeaseEventArgs(ended, DhcpLeaseEndReason.Released)));
        }

        return null;
    }

    private DhcpOutboundPacket? HandleInformLocked(DhcpClientPacket client, DateTimeOffset now)
    {
        // INFORM: el cliente ya tiene IP (estática) y solo pide la
        // configuración. ACK sin yiaddr ni lease; no se crea concesión.
        if (client.Ciaddr == 0 || !IsInSubnet(client.Ciaddr)
            || client.Ciaddr == _network || client.Ciaddr == _subnetBroadcast)
        {
            return null;
        }

        _log.Info(
            $"Servidor DHCP: INFORM de {client.MacAddress} " +
            $"({DhcpIpMath.FromUInt32(client.Ciaddr)}){DescribeClient(client)}; " +
            "se envía la configuración sin concesión.");
        return BuildResponse(
            client, DhcpMessageType.Ack, yiaddr: 0,
            leaseSeconds: null, nakMessage: null);
    }

    /// <summary>
    /// IP a ofrecer en un DISCOVER, por prioridad: reserva, concesión
    /// anterior del mismo cliente (vigente o retenida), IP pedida si
    /// está libre en la subred (aunque caiga fuera del pool, caso ICS),
    /// y por último la primera libre del pool.
    /// Null si no hay ninguna (pool agotado).
    /// </summary>
    private uint? ChooseCandidateIpLocked(DhcpClientPacket client, DateTimeOffset now)
    {
        if (_reservationByMac.TryGetValue(client.MacAddress, out uint reserved)
            && IsAvailableForLocked(reserved, client.MacAddress, now))
        {
            return reserved;
        }
        // Reserva en cuarentena/ocupada: se cae al pool para que el
        // cliente no se quede sin red; al expirar la cuarentena volverá
        // a su IP reservada en la siguiente concesión.

        if (_leasesByMac.TryGetValue(client.MacAddress, out LeaseEntry? entry))
        {
            uint previous = DhcpIpMath.ToUInt32(entry.Info.IpAddress);
            if (IsInSubnet(previous)
                && IsAvailableForLocked(previous, client.MacAddress, now))
            {
                return previous;
            }
        }

        // IP pedida (opción 50) libre dentro de la subred, aunque caiga
        // fuera del pool: ofrecerla evita el bucle al venir de ICS,
        // que reparte en toda la /24 (ver ValidateRequestedIpLocked).
        if (client.RequestedIp is { } requested
            && IsInSubnet(requested)
            && IsAvailableForLocked(requested, client.MacAddress, now))
        {
            return requested;
        }

        for (uint ip = _poolStart; ip <= _poolEnd; ip++)
        {
            if (IsAvailableForLocked(ip, client.MacAddress, now))
                return ip;
            if (ip == uint.MaxValue)
                break;
        }
        return null;
    }

    /// <summary>
    /// Null si la IP pedida en un REQUEST se puede conceder a este
    /// cliente; si no, el motivo del NAK (también va en la opción 56).
    /// </summary>
    private string? ValidateRequestedIpLocked(
        DhcpClientPacket client, uint ip, DateTimeOffset now)
    {
        if (!IsInSubnet(ip))
            return "la IP pedida no es de esta subred";
        if (ip == _network || ip == _subnetBroadcast)
            return "la IP pedida es la de red o broadcast";
        if (ip == _serverIp || ip == _gatewayIp)
            return "la IP pedida es la del servidor/gateway";
        if (_quarantineByIp.TryGetValue(ip, out DhcpQuarantinedAddress? quarantine)
            && quarantine.QuarantinedUntil > now)
        {
            return "la IP pedida está en cuarentena por un DECLINE";
        }
        if (_reservationMacByIp.TryGetValue(ip, out string? reservationOwner)
            && !string.Equals(reservationOwner, client.MacAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return "la IP pedida está reservada para otro cliente";
        }

        LeaseEntry? holder = FindLeaseByIpLocked(ip);
        if (holder is not null
            && holder.Info.IsActiveAt(now)
            && !string.Equals(holder.Info.MacAddress, client.MacAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return "la IP pedida ya está concedida a otro cliente";
        }

        if (_offersByIp.TryGetValue(ip, out Offer? offer)
            && offer.ExpiresAt > now
            && !string.Equals(offer.MacAddress, client.MacAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return "la IP pedida está ofertada a otro cliente";
        }

        // Fuera del pool pero libre dentro de la subred: se acepta.
        // ICS reparte en toda la /24, así que un cliente que viene del
        // modo ICS pide su IP anterior (p. ej. .88 con pool .100-.200);
        // responder NAK lo metía en un bucle NAK/OFFER sin llegar a
        // aceptar la oferta (escalón B, 2026-12-28). Ya se comprobó
        // arriba que no es red/broadcast/servidor, ni está en
        // cuarentena, reservada o concedida/ofertada a otro. Si en
        // realidad la usa un equipo con IP estática, el cliente hará
        // DECLINE y la IP quedará en cuarentena, como con el pool.
        return null;
    }

    private bool IsAvailableForLocked(uint ip, string macAddress, DateTimeOffset now)
    {
        if (ip == _serverIp || ip == _gatewayIp
            || ip == _network || ip == _subnetBroadcast)
        {
            return false;
        }
        if (_quarantineByIp.TryGetValue(ip, out DhcpQuarantinedAddress? quarantine)
            && quarantine.QuarantinedUntil > now)
        {
            return false;
        }
        if (_reservationMacByIp.TryGetValue(ip, out string? reservationOwner)
            && !string.Equals(reservationOwner, macAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        LeaseEntry? holder = FindLeaseByIpLocked(ip);
        if (holder is not null
            && holder.Info.IsActiveAt(now)
            && !string.Equals(holder.Info.MacAddress, macAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_offersByIp.TryGetValue(ip, out Offer? offer)
            && offer.ExpiresAt > now
            && !string.Equals(offer.MacAddress, macAddress,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private LeaseEntry? FindLeaseByIpLocked(uint ip)
    {
        foreach (LeaseEntry entry in _leasesByMac.Values)
        {
            if (DhcpIpMath.ToUInt32(entry.Info.IpAddress) == ip)
                return entry;
        }
        return null;
    }

    private void RemoveOffersForMacLocked(string macAddress)
    {
        List<uint> mine = _offersByIp
            .Where(pair => string.Equals(
                pair.Value.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key)
            .ToList();
        foreach (uint ip in mine)
            _offersByIp.Remove(ip);
    }

    private void NoteHostnameLocked(
        DhcpClientPacket client, DateTimeOffset now, List<Action> pendingEvents)
    {
        if (client.Hostname is null)
            return;
        if (_lastHostnameByMac.TryGetValue(
                client.MacAddress, out TrackedHostname? previous))
        {
            previous.LastSeen = now;
            if (string.Equals(
                    previous.Hostname, client.Hostname, StringComparison.Ordinal))
            {
                return; // Ya anunciado en esta sesión; no repetir en renovaciones.
            }
            previous.Hostname = client.Hostname;
        }
        else
        {
            _lastHostnameByMac[client.MacAddress] = new TrackedHostname
            {
                Hostname = client.Hostname,
                LastSeen = now,
            };
            EvictHostnamesLocked();
        }

        uint? ip = client.Ciaddr != 0 ? client.Ciaddr : client.RequestedIp;
        if (ip is null
            && _leasesByMac.TryGetValue(client.MacAddress, out LeaseEntry? entry)
            && entry.Info.IsActiveAt(now))
        {
            ip = DhcpIpMath.ToUInt32(entry.Info.IpAddress);
        }

        string mac = client.MacAddress;
        string hostname = client.Hostname;
        IPAddress? ipAddress = ip is { } value ? DhcpIpMath.FromUInt32(value) : null;
        pendingEvents.Add(() => HostnameDiscovered?.Invoke(
            this, new DhcpHostnameDiscoveredEventArgs(mac, hostname, ipAddress)));
    }

    /// <summary>
    /// Cupo duro de hostnames rastreados (B-01): al superarlo salen
    /// los vistos hace mas tiempo (LRU por LastSeen). El coste es
    /// escanear como mucho cupo+1 entradas y solo al insertar una MAC
    /// nueva por encima del cupo, ya acotado por el rate limit global.
    /// Llamar con _gate adquirido.
    /// </summary>
    private void EvictHostnamesLocked()
    {
        while (_lastHostnameByMac.Count > MaxTrackedHostnames)
        {
            string? oldestMac = null;
            DateTimeOffset oldest = DateTimeOffset.MaxValue;
            foreach ((string mac, TrackedHostname tracked) in _lastHostnameByMac)
            {
                if (tracked.LastSeen < oldest)
                {
                    oldest = tracked.LastSeen;
                    oldestMac = mac;
                }
            }
            if (oldestMac is null)
                return;
            _lastHostnameByMac.Remove(oldestMac);
        }
    }

    /// <summary>
    /// Limpieza de ofertas, cuarentenas y concesiones expiradas.
    /// Devuelve true si cambió algo persistente (hay que guardar).
    /// </summary>
    private bool CleanupLocked(DateTimeOffset now, List<Action> pendingEvents)
    {
        bool changed = false;

        List<uint> expiredOffers = _offersByIp
            .Where(pair => pair.Value.ExpiresAt <= now)
            .Select(pair => pair.Key)
            .ToList();
        foreach (uint ip in expiredOffers)
            _offersByIp.Remove(ip);

        List<uint> expiredQuarantines = _quarantineByIp
            .Where(pair => pair.Value.QuarantinedUntil <= now)
            .Select(pair => pair.Key)
            .ToList();
        foreach (uint ip in expiredQuarantines)
        {
            _quarantineByIp.Remove(ip);
            changed = true;
            _log.Info(
                $"Servidor DHCP: {DhcpIpMath.FromUInt32(ip)} sale de " +
                "cuarentena y vuelve a estar disponible.");
        }

        List<string> purgeMacs = new();
        foreach ((string mac, LeaseEntry entry) in _leasesByMac)
        {
            if (entry.Info.IsActiveAt(now))
                continue;
            if (!entry.ExpiryNotified)
            {
                entry.ExpiryNotified = true;
                DhcpLeaseInfo expired = entry.Info;
                _log.Info(
                    $"Servidor DHCP: concesión de {expired.IpAddress} a " +
                    $"{expired.MacAddress} expirada sin renovar.");
                pendingEvents.Add(() => LeaseExpired?.Invoke(
                    this, new DhcpLeaseEventArgs(expired, DhcpLeaseEndReason.Expired)));
            }
            if (now - entry.Info.ExpiresAt > _options.ExpiredLeaseRetention)
                purgeMacs.Add(mac);
        }
        foreach (string mac in purgeMacs)
        {
            _leasesByMac.Remove(mac);
            // B-01: el hostname rastreado muere con su concesion; si
            // el cliente vuelve, se anuncia de nuevo.
            _lastHostnameByMac.Remove(mac);
            changed = true;
        }

        // B-01: hostnames de MAC sin concesion (DISCOVER que nunca
        // llego a lease, RELEASE/DECLINE ya procesados) se purgan
        // tras la misma retencion que una concesion expirada.
        List<string> staleHostnames = _lastHostnameByMac
            .Where(pair => !_leasesByMac.ContainsKey(pair.Key)
                           && now - pair.Value.LastSeen
                               > _options.ExpiredLeaseRetention)
            .Select(pair => pair.Key)
            .ToList();
        foreach (string mac in staleHostnames)
            _lastHostnameByMac.Remove(mac);

        return changed;
    }

    private void EnsureStateLoadedLocked()
    {
        if (_stateLoaded)
            return;
        _stateLoaded = true;

        (List<DhcpLeaseInfo> leases, List<DhcpQuarantinedAddress> quarantined) =
            _store.Load();
        DateTimeOffset now = _clock();

        foreach (DhcpLeaseInfo lease in leases)
        {
            uint ip = DhcpIpMath.ToUInt32(lease.IpAddress);
            // Concesiones de otra subred (cambió la configuración) o de
            // IP que ahora es del servidor/gateway: fuera, para no
            // ofrecer ni respetar direcciones que ya no son nuestras.
            if (!IsInSubnet(ip) || ip == _serverIp || ip == _gatewayIp
                || ip == _network || ip == _subnetBroadcast)
            {
                continue;
            }
            // Si el archivo trae dos MAC con la misma IP, manda la que
            // expira más tarde.
            LeaseEntry? clash = FindLeaseByIpLocked(ip);
            if (clash is not null
                && !string.Equals(clash.Info.MacAddress, lease.MacAddress,
                    StringComparison.OrdinalIgnoreCase))
            {
                if (clash.Info.ExpiresAt >= lease.ExpiresAt)
                    continue;
                _leasesByMac.Remove(clash.Info.MacAddress);
                _lastHostnameByMac.Remove(clash.Info.MacAddress);
            }

            bool isReservation = _reservationByMac.TryGetValue(
                                     lease.MacAddress, out uint reserved)
                                 && reserved == ip;
            _leasesByMac[lease.MacAddress] = new LeaseEntry
            {
                Info = lease with { IsReservation = isReservation },
                ExpiryNotified = !lease.IsActiveAt(now),
            };
            if (lease.Hostname is not null)
            {
                _lastHostnameByMac[lease.MacAddress] = new TrackedHostname
                {
                    Hostname = lease.Hostname,
                    // Recencia aproximada para el LRU: cuando expira.
                    LastSeen = lease.ExpiresAt,
                };
            }
        }
        EvictHostnamesLocked();

        foreach (DhcpQuarantinedAddress entry in quarantined)
        {
            uint ip = DhcpIpMath.ToUInt32(entry.IpAddress);
            if (IsInSubnet(ip) && entry.QuarantinedUntil > now)
                _quarantineByIp[ip] = entry;
        }
    }

    private void SaveLocked()
    {
        _store.Save(
            _leasesByMac.Values.Select(entry => entry.Info).ToList(),
            _quarantineByIp.Values.ToList());
    }

    private bool CheckGlobalRateLimitLocked(DateTimeOffset now)
    {
        while (_globalPacketTimes.Count > 0
               && now - _globalPacketTimes.Peek() > TimeSpan.FromSeconds(1))
        {
            _globalPacketTimes.Dequeue();
        }

        if (_globalPacketTimes.Count >= _options.MaxPacketsPerSecond)
        {
            _droppedByFloodLimit++;
            if (ShouldLogThrottled(ref _lastFloodLog, now))
            {
                _log.Warn(
                    $"Servidor DHCP: límite anti-flood alcanzado " +
                    $"({_options.MaxPacketsPerSecond} paquetes/s); se han " +
                    $"descartado {_droppedByFloodLimit} paquete(s). Puede ser " +
                    "un cliente defectuoso o un intento de agotar el pool.");
                _droppedByFloodLimit = 0;
            }
            return false;
        }

        _globalPacketTimes.Enqueue(now);
        return true;
    }

    private bool CheckMacRateLimitLocked(string macAddress, DateTimeOffset now)
    {
        if (!_packetTimesByMac.TryGetValue(macAddress, out Queue<DateTimeOffset>? times))
        {
            // Cota de memoria ante MAC aleatorias en flood: podar colas
            // vacías/viejas si el diccionario crece demasiado.
            if (_packetTimesByMac.Count > 2048)
            {
                List<string> stale = _packetTimesByMac
                    .Where(pair => pair.Value.Count == 0
                                   || now - pair.Value.Peek() > TimeSpan.FromSeconds(10))
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (string mac in stale)
                    _packetTimesByMac.Remove(mac);
            }
            times = new Queue<DateTimeOffset>();
            _packetTimesByMac[macAddress] = times;
        }

        while (times.Count > 0 && now - times.Peek() > TimeSpan.FromSeconds(10))
            times.Dequeue();

        if (times.Count >= _options.MaxPacketsPerMacPer10Seconds)
        {
            if (ShouldLogThrottled(ref _lastFloodLog, now))
            {
                _log.Warn(
                    $"Servidor DHCP: {macAddress} supera el límite de " +
                    $"{_options.MaxPacketsPerMacPer10Seconds} paquetes/10 s; " +
                    "se descartan sus paquetes hasta que se calme.");
            }
            return false;
        }

        times.Enqueue(now);
        return true;
    }

    private static bool ShouldLogThrottled(ref DateTimeOffset lastLog, DateTimeOffset now)
    {
        if (now - lastLog < ThrottledLogInterval)
            return false;
        lastLog = now;
        return true;
    }

    private void FireEvents(List<Action> pendingEvents)
    {
        foreach (Action fire in pendingEvents)
        {
            try
            {
                fire();
            }
            catch (Exception ex)
            {
                _log.Warn(
                    $"Servidor DHCP: un manejador de eventos falló ({ex.Message}); " +
                    "el servidor sigue funcionando.");
            }
        }
    }

    private uint EffectiveLeaseSeconds(DhcpClientPacket client)
    {
        uint configured = (uint)_options.LeaseTime.TotalSeconds;
        if (client.RequestedLeaseSeconds is { } requested && requested > 0)
            return Math.Clamp(requested, 60u, configured);
        return configured;
    }

    private bool IsInSubnet(uint ip) => (ip & _mask) == _network;

    private bool IsInPool(uint ip) => ip >= _poolStart && ip <= _poolEnd;

    /// <summary>
    /// Cómo saldrá la respuesta, para el log: fijada a la interfaz
    /// downstream (camino normal en producción) o sin fijar. Es la
    /// pista que faltó en el escalón B del 2026-12-28.
    /// </summary>
    private string DescribeSendPath() =>
        _options.InterfaceIndex is { } index
            ? $", salida fijada a interfaz {index}"
            : ", salida sin fijar interfaz";

    /// <summary>
    /// Estado DHCP del mensaje según RFC 2131 §4.3.2/§4.4: para un
    /// REQUEST distingue selecting (opción 54), init-reboot (opción 50
    /// sin 54 y ciaddr=0: el cliente cree que no tiene IP), renew
    /// (ciaddr, sin 50/54, sin flag broadcast: unicast al servidor) y
    /// rebind (ciaddr con flag broadcast). Es la distinción que decide
    /// si un «renueva cada 30 s» es el cliente reaprovisionándose o
    /// una renovación normal.
    /// </summary>
    internal static string ClassifyInboundState(DhcpClientPacket client) =>
        client.MessageType switch
        {
            DhcpMessageType.Discover => "DISCOVER",
            DhcpMessageType.Request when client.ServerId is not null =>
                "REQUEST selecting",
            DhcpMessageType.Request when client.Ciaddr != 0
                && (client.Flags & 0x8000) != 0 => "REQUEST rebind",
            DhcpMessageType.Request when client.Ciaddr != 0 =>
                "REQUEST renew",
            DhcpMessageType.Request => "REQUEST init-reboot",
            DhcpMessageType.Decline => "DECLINE",
            DhcpMessageType.Release => "RELEASE",
            DhcpMessageType.Inform => "INFORM",
            _ => $"tipo {client.MessageType}",
        };

    /// <summary>
    /// Línea de diagnóstico por mensaje entrante: tipo/estado, MAC,
    /// ciaddr, IP pedida (50), servidor elegido (54), giaddr, flag
    /// broadcast, xid, secs, lease pedido (51) y parámetros pedidos
    /// (55). Sin secretos: es lo mismo que viaja en claro por el aire.
    /// </summary>
    internal static string DescribeInboundPacket(DhcpClientPacket client)
    {
        string Ip(uint? value) =>
            value is { } ip ? DhcpIpMath.FromUInt32(ip).ToString() : "-";
        string prl = client.ParameterRequestList is { Length: > 0 } list
            ? string.Join(",", list)
            : "-";
        return
            $"DHCP entrante: {ClassifyInboundState(client)} de " +
            $"{client.MacAddress}{DescribeClient(client)} " +
            $"[ciaddr {Ip(client.Ciaddr == 0 ? null : client.Ciaddr)}, " +
            $"IP pedida {Ip(client.RequestedIp)}, " +
            $"servidor elegido {Ip(client.ServerId)}, " +
            $"giaddr {Ip(client.Giaddr == 0 ? null : client.Giaddr)}, " +
            $"flag broadcast {((client.Flags & 0x8000) != 0 ? "sí" : "no")}, " +
            $"xid 0x{client.Xid:X8}, secs {client.Secs}, " +
            $"lease pedido {(client.RequestedLeaseSeconds is { } lease ? lease + " s" : "-")}, " +
            $"opciones pedidas (55): {prl}].";
    }

    private static string DescribeClient(DhcpClientPacket client)
    {
        var parts = new List<string>();
        if (client.Hostname is not null)
            parts.Add($"«{client.Hostname}»");
        if (client.VendorClass is not null)
            parts.Add($"vendor class «{client.VendorClass}»");
        if (client.VendorSpecificLength is { } length)
            parts.Add($"opción 43 de {length} byte(s)");
        return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
    }

    private DhcpOutboundPacket BuildNak(DhcpClientPacket client, string reason) =>
        BuildResponse(client, DhcpMessageType.Nak, yiaddr: 0,
            leaseSeconds: null, nakMessage: reason);

    /// <summary>
    /// Construye OFFER/ACK/NAK (RFC 2131 §4.3.1): copia xid, flags y
    /// chaddr; yiaddr según el caso; ciaddr solo se ecoa en ACK a un
    /// cliente que ya tiene IP (renew/inform). Destino: NAK siempre
    /// broadcast; ACK/OFFER unicast a ciaddr si el cliente ya tiene IP y
    /// no pidió broadcast, y broadcast en caso contrario (un cliente sin
    /// IP no puede recibir unicast de forma fiable).
    /// </summary>
    private DhcpOutboundPacket BuildResponse(
        DhcpClientPacket client,
        int messageType,
        uint yiaddr,
        uint? leaseSeconds,
        string? nakMessage)
    {
        var packet = new List<byte>(300)
        {
            2, // op = BOOTREPLY
            1, // htype = Ethernet
            6, // hlen = MAC
            0, // hops
        };
        AppendUInt32(packet, client.Xid);
        AppendUInt16(packet, 0); // secs
        AppendUInt16(packet, (ushort)(client.Flags & 0x8000));
        uint ciaddr = messageType == DhcpMessageType.Ack ? client.Ciaddr : 0;
        AppendUInt32(packet, ciaddr);
        AppendUInt32(packet, yiaddr);
        AppendUInt32(packet, _serverIp); // siaddr
        AppendUInt32(packet, 0);         // giaddr: sin relay
        packet.AddRange(client.Chaddr);  // 16 bytes
        packet.AddRange(new byte[64]);   // sname
        packet.AddRange(new byte[128]);  // file
        packet.AddRange(new byte[] { 99, 130, 83, 99 }); // cookie

        AppendOption(packet, 53, new[] { (byte)messageType });
        AppendIpOption(packet, 54, _serverIp);
        if (leaseSeconds is { } lease)
        {
            AppendUInt32Option(packet, 51, lease);
            AppendUInt32Option(packet, 58, lease / 2);       // T1
            AppendUInt32Option(packet, 59, lease * 7 / 8);   // T2
        }
        AppendIpOption(packet, 1, _mask);
        AppendIpOption(packet, 3, _gatewayIp);
        if (_options.DnsServers.Count > 0)
        {
            var dns = new List<byte>(_options.DnsServers.Count * 4);
            foreach (IPAddress server in _options.DnsServers)
                AppendUInt32(dns, DhcpIpMath.ToUInt32(server));
            AppendOption(packet, 6, dns.ToArray());
        }
        if (!string.IsNullOrWhiteSpace(_options.DomainName))
            AppendOption(packet, 15, Encoding.ASCII.GetBytes(_options.DomainName.Trim()));
        AppendIpOption(packet, 28, _subnetBroadcast);
        if (nakMessage is not null)
        {
            // Opción 56: motivo legible; los clientes lo ignoran, pero
            // ayuda en capturas de paquetes.
            byte[] message = Encoding.ASCII.GetBytes(
                nakMessage.Length <= 200 ? nakMessage : nakMessage[..200]);
            AppendOption(packet, 56, message);
        }
        packet.Add(255); // End

        // Mínimo histórico BOOTP/DHCP de 300 bytes; algunos clientes y
        // relays antiguos lo esperan.
        while (packet.Count < 300)
            packet.Add(0);

        bool broadcast = messageType == DhcpMessageType.Nak
                         || client.Ciaddr == 0
                         || (client.Flags & 0x8000) != 0;
        IPAddress destination = broadcast
            ? _options.BroadcastReplyAddress
            : DhcpIpMath.FromUInt32(client.Ciaddr);

        return new DhcpOutboundPacket(
            packet.ToArray(),
            new IPEndPoint(destination, _options.ClientPort),
            messageType,
            yiaddr == 0 ? null : DhcpIpMath.FromUInt32(yiaddr));
    }

    private static void AppendOption(List<byte> packet, byte code, byte[] value)
    {
        packet.Add(code);
        packet.Add((byte)value.Length);
        packet.AddRange(value);
    }

    private static void AppendIpOption(List<byte> packet, byte code, uint ip)
    {
        var value = new List<byte>(4);
        AppendUInt32(value, ip);
        AppendOption(packet, code, value.ToArray());
    }

    private static void AppendUInt32Option(List<byte> packet, byte code, uint value)
    {
        var bytes = new List<byte>(4);
        AppendUInt32(bytes, value);
        AppendOption(packet, code, bytes.ToArray());
    }

    private static void AppendUInt32(List<byte> packet, uint value)
    {
        packet.Add((byte)(value >> 24));
        packet.Add((byte)(value >> 16));
        packet.Add((byte)(value >> 8));
        packet.Add((byte)value);
    }

    private static void AppendUInt16(List<byte> packet, ushort value)
    {
        packet.Add((byte)(value >> 8));
        packet.Add((byte)value);
    }

    private static void ValidateOptions(
        DhcpServerOptions options,
        Dictionary<string, uint> reservationByMac,
        Dictionary<uint, string> reservationMacByIp)
    {
        static HotspotException Invalid(string message) =>
            new("InvalidDhcpConfiguration", message);

        static uint RequireIpv4(IPAddress? address, string name)
        {
            if (address is null
                || address.AddressFamily != AddressFamily.InterNetwork)
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: {name} debe ser una " +
                    "dirección IPv4.");
            }
            return DhcpIpMath.ToUInt32(address);
        }

        uint server = RequireIpv4(options.ServerAddress, "ServerAddress");
        uint mask = RequireIpv4(options.SubnetMask, "SubnetMask");
        uint poolStart = RequireIpv4(options.PoolStart, "PoolStart");
        uint poolEnd = RequireIpv4(options.PoolEnd, "PoolEnd");
        uint gateway = RequireIpv4(
            options.GatewayAddress ?? options.ServerAddress, "GatewayAddress");
        RequireIpv4(options.ListenAddress, "ListenAddress");
        RequireIpv4(options.BroadcastReplyAddress, "BroadcastReplyAddress");

        if (server == 0 || server == uint.MaxValue)
        {
            throw Invalid(
                "La configuración DHCP no es válida: ServerAddress no puede " +
                "ser 0.0.0.0 ni 255.255.255.255; usa la IP del hotspot en la " +
                "subred de clientes, p. ej. 192.168.138.1.");
        }
        if (!DhcpIpMath.IsContiguousMask(mask))
        {
            throw Invalid(
                $"La configuración DHCP no es válida: la máscara " +
                $"{options.SubnetMask} no es contigua (usa p. ej. 255.255.255.0).");
        }
        int prefix = DhcpIpMath.PrefixLength(mask);
        if (prefix is < 8 or > 30)
        {
            throw Invalid(
                $"La configuración DHCP no es válida: la subred /{prefix} no " +
                "sirve para un hotspot (se admite entre /8 y /30; lo típico " +
                "es /24).");
        }

        uint network = server & mask;
        uint broadcast = network | ~mask;
        bool InSubnet(uint ip) => (ip & mask) == network;

        if (server == network || server == broadcast)
        {
            throw Invalid(
                "La configuración DHCP no es válida: ServerAddress es la " +
                "dirección de red o de broadcast de la subred.");
        }
        if (!InSubnet(gateway) || gateway == network || gateway == broadcast)
        {
            throw Invalid(
                $"La configuración DHCP no es válida: el gateway " +
                $"{DhcpIpMath.FromUInt32(gateway)} no está dentro de la " +
                "subred de clientes.");
        }
        if (poolStart > poolEnd)
        {
            throw Invalid(
                "La configuración DHCP no es válida: PoolStart es mayor que PoolEnd.");
        }
        foreach ((uint ip, string name) in new[]
                 { (poolStart, "PoolStart"), (poolEnd, "PoolEnd") })
        {
            if (!InSubnet(ip) || ip == network || ip == broadcast)
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: {name} " +
                    $"({DhcpIpMath.FromUInt32(ip)}) no es una IP útil de la subred.");
            }
        }
        if (server >= poolStart && server <= poolEnd)
        {
            throw Invalid(
                "La configuración DHCP no es válida: el pool incluye la IP " +
                "del propio servidor; mueve el pool (p. ej. .100–.200 con " +
                "servidor en .1).");
        }
        if (gateway >= poolStart && gateway <= poolEnd && gateway != server)
        {
            throw Invalid(
                "La configuración DHCP no es válida: el pool incluye la IP " +
                "del gateway; mueve el pool para no ofrecerla a un cliente.");
        }

        if (options.ListenPort is < 1 or > 65535
            || options.ClientPort is < 1 or > 65535)
        {
            throw Invalid(
                "La configuración DHCP no es válida: los puertos deben estar " +
                "entre 1 y 65535 (67/68 en producción).");
        }
        if (options.LeaseTime < TimeSpan.FromMinutes(1)
            || options.LeaseTime > TimeSpan.FromDays(30))
        {
            throw Invalid(
                "La configuración DHCP no es válida: el lease debe durar " +
                "entre 1 minuto y 30 días (lo típico, 12–24 h).");
        }
        if (options.OfferHoldTime < TimeSpan.FromSeconds(5)
            || options.OfferHoldTime > TimeSpan.FromMinutes(10))
        {
            throw Invalid(
                "La configuración DHCP no es válida: OfferHoldTime debe estar " +
                "entre 5 s y 10 min.");
        }
        if (options.QuarantineTime < TimeSpan.FromMinutes(1)
            || options.QuarantineTime > TimeSpan.FromDays(7))
        {
            throw Invalid(
                "La configuración DHCP no es válida: QuarantineTime debe estar " +
                "entre 1 min y 7 días.");
        }
        if (options.ExpiredLeaseRetention < TimeSpan.Zero
            || options.ExpiredLeaseRetention > TimeSpan.FromDays(365))
        {
            throw Invalid(
                "La configuración DHCP no es válida: ExpiredLeaseRetention " +
                "debe estar entre 0 y 365 días.");
        }
        if (options.MaxPacketsPerSecond is < 10 or > 10000
            || options.MaxPacketsPerMacPer10Seconds is < 5 or > 1000
            || options.MaxNewClientsPerMinute is < 0 or > 1000)
        {
            throw Invalid(
                "La configuración DHCP no es válida: los límites anti-flood " +
                "están fuera de rango.");
        }

        if (options.DnsServers.Count > 8)
        {
            throw Invalid(
                "La configuración DHCP no es válida: como mucho 8 servidores " +
                "DNS a anunciar (con 1–2 basta).");
        }
        foreach (IPAddress dns in options.DnsServers)
        {
            uint ip = RequireIpv4(dns, "DnsServers");
            if (ip == 0 || ip == uint.MaxValue)
            {
                throw Invalid(
                    "La configuración DHCP no es válida: un servidor DNS no " +
                    "puede ser 0.0.0.0 ni 255.255.255.255.");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.DomainName)
            && !IsValidDomainName(options.DomainName.Trim()))
        {
            throw Invalid(
                $"La configuración DHCP no es válida: «{options.DomainName}» " +
                "no es un nombre de dominio válido para la opción 15 " +
                "(p. ej. home.arpa).");
        }

        foreach ((string macText, IPAddress ipAddress) in options.Reservations)
        {
            string? mac = MacAddressInfo.Normalize(macText);
            if (mac is null)
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: la reserva «{macText}» " +
                    "no es una MAC válida (formato AA:BB:CC:DD:EE:FF).");
            }
            uint ip = RequireIpv4(ipAddress, $"la reserva de {mac}");
            if (!InSubnet(ip) || ip == network || ip == broadcast
                || ip == server || ip == gateway)
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: la IP reservada " +
                    $"{ipAddress} para {mac} no es una IP útil de la subred " +
                    "de clientes (o es la del servidor/gateway).");
            }
            if (reservationByMac.TryGetValue(mac, out uint existingIp)
                && existingIp != ip)
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: {mac} tiene dos " +
                    "reservas con IP distintas.");
            }
            if (reservationMacByIp.TryGetValue(ip, out string? owner)
                && !string.Equals(owner, mac, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(
                    $"La configuración DHCP no es válida: la IP {ipAddress} " +
                    $"está reservada para dos clientes ({owner} y {mac}).");
            }
            reservationByMac[mac] = ip;
            reservationMacByIp[ip] = mac;
        }
    }

    private static bool IsValidDomainName(string domain)
    {
        if (domain.Length is 0 or > 253 || domain.StartsWith('.')
            || domain.EndsWith('.'))
        {
            return false;
        }
        foreach (string label in domain.Split('.'))
        {
            if (label.Length is 0 or > 63
                || label.StartsWith('-') || label.EndsWith('-'))
            {
                return false;
            }
            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c != '-')
                    return false;
            }
        }
        return true;
    }
}

/// <summary>Tipos de mensaje DHCP (opción 53, RFC 2132).</summary>
internal static class DhcpMessageType
{
    public const int Discover = 1;
    public const int Offer = 2;
    public const int Request = 3;
    public const int Decline = 4;
    public const int Ack = 5;
    public const int Nak = 6;
    public const int Release = 7;
    public const int Inform = 8;
}

/// <summary>Paquete de cliente ya parseado y validado en lo básico.</summary>
internal sealed record DhcpClientPacket(
    int MessageType,
    uint Xid,
    ushort Secs,
    ushort Flags,
    uint Ciaddr,
    uint Giaddr,
    string MacAddress,
    byte[] Chaddr,
    string? Hostname,
    string? VendorClass,
    int? VendorSpecificLength,
    uint? RequestedIp,
    uint? ServerId,
    uint? RequestedLeaseSeconds,
    byte[]? ParameterRequestList);

/// <summary>
/// Parseo defensivo de paquetes BOOTP/DHCP de cliente (RFC 2131/2132),
/// mismo enfoque que DhcpPacketParser de DhcpNameListener pero con todo
/// lo que necesita un servidor: tipo de mensaje, xid, flags, ciaddr,
/// giaddr, IP pedida (50), servidor elegido (54), lease pedido (51),
/// hostname (12), vendor class (60), vendor specific (43, solo tamaño)
/// y parámetros pedidos (55). Cualquier desviación del formato devuelve
/// false; nunca lanza con paquetes truncados o corruptos.
/// </summary>
internal static class DhcpClientPacketParser
{
    private const int FixedLength = 236;
    private const int OptionsOffset = 240;
    private const int MaxPacketLength = 4096;

    public static bool TryParse(
        ReadOnlySpan<byte> packet, out DhcpClientPacket? client)
    {
        client = null;
        if (packet.Length < OptionsOffset || packet.Length > MaxPacketLength)
            return false;

        byte op = packet[0];    // 1 = BOOTREQUEST (cliente)
        byte htype = packet[1]; // 1 = Ethernet
        byte hlen = packet[2];  // 6 = MAC
        if (op != 1 || htype != 1 || hlen != 6)
            return false;

        if (packet[FixedLength] != 99 || packet[FixedLength + 1] != 130
            || packet[FixedLength + 2] != 83 || packet[FixedLength + 3] != 99)
        {
            return false; // Sin cookie DHCP: BOOTP antiguo o ruido.
        }

        ReadOnlySpan<byte> chaddr = packet.Slice(28, 16);
        ReadOnlySpan<byte> macBytes = chaddr[..6];
        bool allZero = true, allOnes = true;
        foreach (byte b in macBytes)
        {
            allZero &= b == 0;
            allOnes &= b == 0xFF;
        }
        if (allZero || allOnes || (macBytes[0] & 0x01) != 0)
            return false; // Sin MAC, broadcast o multicast: no es un cliente.

        string mac = string.Join(
            ":", macBytes.ToArray().Select(b => b.ToString("X2")));
        uint xid = ReadUInt32(packet, 4);
        ushort secs = (ushort)((packet[8] << 8) | packet[9]);
        ushort flags = (ushort)((packet[10] << 8) | packet[11]);
        uint ciaddr = ReadUInt32(packet, 12);
        uint giaddr = ReadUInt32(packet, 24);

        string? hostname = null;
        string? vendorClass = null;
        int? vendorSpecificLength = null;
        uint? requestedIp = null;
        uint? serverId = null;
        uint? requestedLeaseSeconds = null;
        byte[]? parameterRequestList = null;
        int messageType = 0;

        int offset = OptionsOffset;
        while (offset < packet.Length)
        {
            byte code = packet[offset++];
            if (code == 0)
                continue; // Pad
            if (code == 255)
                break;    // End

            if (offset >= packet.Length)
                return false; // Opción sin byte de longitud
            int length = packet[offset++];
            if (offset + length > packet.Length)
                return false; // Opción truncada

            ReadOnlySpan<byte> value = packet.Slice(offset, length);
            switch (code)
            {
                case 12: // Hostname
                    hostname = DecodeText(value);
                    break;
                case 43: // Vendor specific: solo se registra el tamaño
                    vendorSpecificLength = length;
                    break;
                case 50: // Requested IP
                    if (length != 4)
                        return false;
                    requestedIp = ReadUInt32(value, 0);
                    break;
                case 51: // Lease time pedido
                    if (length != 4)
                        return false;
                    requestedLeaseSeconds = ReadUInt32(value, 0);
                    break;
                case 53: // DHCP message type
                    if (length < 1)
                        return false;
                    messageType = value[0];
                    break;
                case 54: // Server identifier
                    if (length != 4)
                        return false;
                    serverId = ReadUInt32(value, 0);
                    break;
                case 55: // Parameter request list
                    parameterRequestList = value.ToArray();
                    break;
                case 60: // Vendor class identifier
                    vendorClass = DecodeText(value);
                    break;
                // Resto (61 client id, 82 relay info, etc.): se ignora.
            }

            offset += length;
        }

        // Solo mensajes de cliente que un servidor atiende. Sin opción 53
        // no es DHCP moderno; OFFER/ACK/NAK son de servidor.
        if (messageType is not (DhcpMessageType.Discover
                                or DhcpMessageType.Request
                                or DhcpMessageType.Decline
                                or DhcpMessageType.Release
                                or DhcpMessageType.Inform))
        {
            return false;
        }

        client = new DhcpClientPacket(
            MessageType: messageType,
            Xid: xid,
            Secs: secs,
            Flags: flags,
            Ciaddr: ciaddr,
            Giaddr: giaddr,
            MacAddress: mac,
            Chaddr: chaddr.ToArray(),
            Hostname: ClientNameResolver.Sanitize(hostname),
            VendorClass: ClientNameResolver.Sanitize(vendorClass),
            VendorSpecificLength: vendorSpecificLength,
            RequestedIp: requestedIp,
            ServerId: serverId,
            RequestedLeaseSeconds: requestedLeaseSeconds,
            ParameterRequestList: parameterRequestList);
        return true;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) =>
        ((uint)bytes[offset] << 24)
        | ((uint)bytes[offset + 1] << 16)
        | ((uint)bytes[offset + 2] << 8)
        | bytes[offset + 3];

    /// <summary>
    /// Texto de una opción DHCP: UTF-8 cortado en el primer NUL; la
    /// limpieza final la hace ClientNameResolver.Sanitize.
    /// </summary>
    private static string? DecodeText(ReadOnlySpan<byte> value)
    {
        int end = value.IndexOf((byte)0);
        if (end >= 0)
            value = value[..end];
        if (value.IsEmpty)
            return null;
        return Encoding.UTF8.GetString(value);
    }
}

/// <summary>Conversiones IPv4 ↔ uint (orden de red) y máscaras.</summary>
internal static class DhcpIpMath
{
    public static uint ToUInt32(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            return 0;
        return ((uint)bytes[0] << 24)
               | ((uint)bytes[1] << 16)
               | ((uint)bytes[2] << 8)
               | bytes[3];
    }

    public static IPAddress FromUInt32(uint value) => new(new[]
    {
        (byte)(value >> 24),
        (byte)(value >> 16),
        (byte)(value >> 8),
        (byte)value,
    });

    public static bool IsContiguousMask(uint mask)
    {
        // Una máscara válida es unos seguidos de ceros: ~mask + 1 debe
        // ser potencia de dos (o ~mask == 0 para /32).
        uint inverted = ~mask;
        return (inverted & (inverted + 1)) == 0;
    }

    public static int PrefixLength(uint mask)
    {
        int prefix = 0;
        while (mask != 0)
        {
            prefix += (int)(mask & 1);
            mask >>= 1;
        }
        return prefix;
    }
}

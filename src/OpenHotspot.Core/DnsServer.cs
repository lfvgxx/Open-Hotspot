// Servidor DNS propio del hotspot: reenviador con caché y bloqueo por
// lista (estilo Pi-hole) para los clientes de la subred del hotspot.
//
// Por qué propio y no el proxy DNS de ICS: ICS no permite bloquear
// dominios ni da estadísticas, y su comportamiento es opaco. Escuchando
// nosotros en la IP gateway (192.168.138.1:53) y anunciando esa IP por
// DHCP controlamos resolución, bloqueo y hosts estáticos de los clientes.
//
// Decisiones de diseño:
//  - UDP y TCP en el mismo puerto. TCP hace falta para respuestas que no
//    caben en UDP (bit TC) y para clientes que lo exigen; el coste es un
//    bucle de aceptación sencillo. Las consultas TCP de una conexión se
//    procesan en orden (sin pipeline paralelo), suficiente para stubs.
//  - Si un upstream responde TC por UDP, se reintenta por TCP contra ese
//    mismo upstream y se entrega la respuesta completa; solo si eso falla
//    se entrega la truncada para que el cliente reintente por TCP.
//  - Caché genérica de registros: se cachea cualquier tipo (A, AAAA,
//    CNAME, MX, TXT, HTTPS...), no solo A/AAAA/CNAME. Para ello los
//    registros se parsean y los nombres dentro del RDATA de los tipos
//    conocidos (CNAME, NS, PTR, MX, SOA, SRV, etc.) se descomprimen y se
//    re-codifican sin compresión al servir; el resto de RDATA es opaco
//    (RFC 3597 prohíbe compresión en tipos desconocidos). Si un registro
//    no se puede parsear con seguridad, la respuesta se reenvía pero no
//    se cachea. Las consultas con DO/CD (DNSSEC) tampoco se cachean: se
//    reenvían tal cual para no mezclar respuestas validadas y sin validar.
//  - Orden de resolución: hosts estáticos > bloqueo > caché > upstream.
//    Un host estático explícito gana a la lista de bloqueo.
//  - Siempre recursivo para el cliente (RA=1) aunque pida RD=0: es un
//    reenviador para la subred del hotspot, no un servidor autoritativo.
//  - Anti-flood: límite de consultas concurrentes (el exceso se descarta
//    en silencio), límite por IP y segundo, y tope de conexiones TCP.
//    Descartar sin responder evita amplificación y colas sin fin.
//  - Logs en español y muestreados: no se registra cada consulta; los
//    bloqueos y errores de upstream se registran como máximo uno por
//    intervalo (con el número de omitidos), y el resto va en estadísticas.
//
// Sin dependencias de Windows (solo BCL de red) para poder probarlo con
// un arnés en cualquier sistema; el servicio lo aloja como LocalSystem.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OpenHotspot.Core;

/// <summary>Qué responder cuando un dominio está bloqueado.</summary>
public enum DnsBlockResponseMode
{
    /// <summary>
    /// NXDOMAIN ("no existe") para cualquier tipo de consulta. Es lo que
    /// mejor entienden los clientes y corta también HTTPS/SVCB.
    /// </summary>
    NxDomain,

    /// <summary>
    /// 0.0.0.0 para A y :: para AAAA (estilo hosts/Pi-hole clásico);
    /// NODATA (NOERROR sin respuestas) para el resto de tipos, para que
    /// un registro HTTPS no se salte el bloqueo.
    /// </summary>
    ZeroAddress,
}

/// <summary>
/// Opciones del servidor DNS. Se copian al construir el servidor: cambiar
/// el objeto después no afecta a un servidor ya creado (crear uno nuevo o
/// usar <see cref="DnsServer.ReloadBlocklist"/> para la lista).
/// </summary>
public sealed class DnsServerOptions
{
    /// <summary>
    /// IP de escucha. Por defecto la gateway del hotspot; en tests se
    /// puede usar 127.0.0.1 con puerto 0 (efímero).
    /// </summary>
    public IPAddress ListenAddress { get; set; } = IPAddress.Parse("192.168.138.1");

    /// <summary>Puerto UDP/TCP de escucha (53 en producción, 0 = efímero).</summary>
    public int ListenPort { get; set; } = 53;

    /// <summary>Escuchar también por TCP en el mismo puerto.</summary>
    public bool EnableTcp { get; set; } = true;

    /// <summary>
    /// Resolutores upstream en orden de preferencia. Se prueba el
    /// siguiente si uno agota el timeout o responde SERVFAIL/REFUSED.
    /// Lista vacía = solo hosts estáticos/bloqueo/caché; el resto SERVFAIL.
    /// </summary>
    public IReadOnlyList<IPEndPoint> Upstreams { get; set; } = new[]
    {
        new IPEndPoint(IPAddress.Parse("1.1.1.1"), 53),
        new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53),
    };

    /// <summary>Timeout por intento contra cada upstream.</summary>
    public TimeSpan UpstreamTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Reenvío escalonado: si un upstream no ha respondido en este
    /// tiempo, se lanza el siguiente sin esperar a su timeout completo
    /// y gana la primera respuesta útil. Sin esto, un primer upstream
    /// lento (el DNS del teléfono en tethering tarda a veces más de
    /// 2 s) retrasaba cada consulta hasta el timeout y la validación
    /// de conectividad de Android marcaba la red «sin internet»,
    /// desconectando y reconectando el cliente en ciclo. El orden de
    /// preferencia se respeta en el caso normal: el siguiente solo se
    /// consulta si el anterior tarda. 0 = todos en paralelo.
    /// </summary>
    public TimeSpan HedgeDelay { get; set; } =
        TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// Costura solo para tests: sustituye la consulta UDP real al
    /// upstream (upstream, paquete reenviado, id, token) por una
    /// función en memoria. Null en producción.
    /// </summary>
    internal Func<IPEndPoint, byte[], ushort, CancellationToken,
        Task<byte[]?>>? UpstreamQueryOverride { get; set; }

    /// <summary>Activar el bloqueo por lista/domnios configurados.</summary>
    public bool BlockingEnabled { get; set; } = true;

    /// <summary>Respuesta para dominios bloqueados.</summary>
    public DnsBlockResponseMode BlockResponse { get; set; } =
        DnsBlockResponseMode.NxDomain;

    /// <summary>
    /// Ruta del archivo de bloqueo en formato hosts (ver DnsBlocklist).
    /// Null = sin archivo. Se carga al arrancar y con ReloadBlocklist;
    /// si falta o falla se sigue sin bloqueo por archivo (con aviso).
    /// </summary>
    public string? BlocklistPath { get; set; }

    /// <summary>
    /// Dominios bloqueados adicionales en memoria (además del archivo),
    /// con la misma semántica de subdominios incluidos.
    /// </summary>
    public IReadOnlyCollection<string> BlockedDomains { get; set; } =
        Array.Empty<string>();

    /// <summary>TTL de las respuestas de bloqueo 0.0.0.0/::.</summary>
    public uint BlockedTtlSeconds { get; set; } = 60;

    /// <summary>
    /// Hosts estáticos nombre → IPs. Coincidencia exacta (sin
    /// subdominios); A devuelve las IPv4 y AAAA las IPv6. Si el nombre
    /// existe pero no hay IP de esa familia, NODATA sin reenviar.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<IPAddress>> StaticHosts
    {
        get;
        set;
    } = new Dictionary<string, IReadOnlyList<IPAddress>>();

    /// <summary>TTL de las respuestas de hosts estáticos.</summary>
    public uint StaticHostTtlSeconds { get; set; } = 60;

    /// <summary>
    /// Máximo de entradas de caché (positivas y negativas juntas, LRU).
    /// 0 desactiva la caché.
    /// </summary>
    public int MaxCacheEntries { get; set; } = 4096;

    /// <summary>
    /// Tope de TTL cacheado: un TTL upstream mayor se recorta a esto para
    /// no servir datos viejos durante días si el upstream exagera.
    /// </summary>
    public uint MaxCacheTtlSeconds { get; set; } = 3600;

    /// <summary>Tope de TTL de la caché negativa (NXDOMAIN/NODATA).</summary>
    public uint MaxNegativeCacheTtlSeconds { get; set; } = 300;

    /// <summary>
    /// TTL negativo cuando la respuesta no trae SOA (RFC 2308 pide no
    /// cachear sin SOA; un valor corto evita machacar el upstream con
    /// dominios inexistentes repetidos). 0 = no cachear sin SOA.
    /// </summary>
    public uint NegativeCacheWithoutSoaSeconds { get; set; } = 30;

    /// <summary>
    /// Consultas UDP en curso a la vez; el exceso se descarta sin
    /// responder (anti-flood). Las TCP se limitan por conexión.
    /// </summary>
    public int MaxConcurrentQueries { get; set; } = 256;

    /// <summary>Conexiones TCP simultáneas máximas.</summary>
    public int MaxTcpConnections { get; set; } = 64;

    /// <summary>
    /// Consultas por segundo y por IP de cliente (ventana fija de 1 s);
    /// el exceso se descarta sin responder. 0 = sin límite.
    /// </summary>
    public int MaxQueriesPerSecondPerClient { get; set; } = 300;

    /// <summary>
    /// Red de clientes permitida en CIDR ("192.168.138.0/24"). Si se
    /// define, consultas con origen fuera de ella (spoof hacia la LAN
    /// upstream u otros clientes) se descartan en silencio: el DNS
    /// escucha en la gateway, pero eso no basta contra un cliente que
    /// falsifica su IP origen para usarlo de reflector. La propia IP
    /// de escucha siempre puede consultar. Null = sin filtro (tests).
    /// </summary>
    public string? AllowedClientNetwork { get; set; }

    /// <summary>
    /// Tope global de consultas por segundo (rotar IP origen no debe
    /// saltarse el limite por cliente). 0 = sin limite.
    /// </summary>
    public int MaxQueriesPerSecondGlobal { get; set; } = 1000;

    /// <summary>
    /// Intervalo mínimo entre líneas de log de bloqueo (muestreo). El
    /// total exacto siempre está en las estadísticas.
    /// </summary>
    public TimeSpan BlockedLogMinInterval { get; set; } =
        TimeSpan.FromSeconds(5);

    /// <summary>
    /// Reloj para TTL de caché y ventanas anti-flood. Inyectable para
    /// tests; en producción, el del sistema.
    /// </summary>
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;
}

/// <summary>
/// Contadores acumulados desde la construcción del servidor (no se
/// reinician al parar/arrancar). Queries cuenta consultas bien formadas
/// aceptadas; las malformadas y descartadas van aparte.
/// </summary>
/// <param name="Queries">Consultas válidas procesadas.</param>
/// <param name="Blocked">Consultas respondidas por bloqueo.</param>
/// <param name="CacheHits">Respuestas servidas de caché (incluye negativas).</param>
/// <param name="NegativeCacheHits">De las anteriores, NXDOMAIN/NODATA cacheados.</param>
/// <param name="Forwarded">Consultas reenviadas a upstream (al menos un intento).</param>
/// <param name="UpstreamAttempts">Intentos totales contra upstreams.</param>
/// <param name="StaticHostAnswers">Respuestas de hosts estáticos.</param>
/// <param name="ServFail">Consultas que terminaron en SERVFAIL.</param>
/// <param name="Errors">Intentos upstream fallidos (timeout, socket, respuesta inválida).</param>
/// <param name="Malformed">Paquetes descartados o FORMERR por malformados.</param>
/// <param name="Dropped">Consultas descartadas por anti-flood/concurrencia.</param>
/// <param name="TcpQueries">Consultas válidas recibidas por TCP.</param>
public sealed record DnsServerStatistics(
    long Queries,
    long Blocked,
    long CacheHits,
    long NegativeCacheHits,
    long Forwarded,
    long UpstreamAttempts,
    long StaticHostAnswers,
    long ServFail,
    long Errors,
    long Malformed,
    long Dropped,
    long TcpQueries);

/// <summary>
/// Servidor DNS reenviador con caché y bloqueo. Ver cabecera del archivo.
/// Seguro para uso concurrente; Start/Stop son idempotentes en el sentido
/// de que parar un servidor parado no hace nada (arrancar uno en marcha
/// sí lanza, para detectar errores de integración).
/// </summary>
public sealed class DnsServer : IAsyncDisposable, IDisposable
{
    // Tipos y clases DNS usados.
    private const ushort TypeA = 1;
    private const ushort TypeNs = 2;
    private const ushort TypeCname = 5;
    private const ushort TypeSoa = 6;
    private const ushort TypePtr = 12;
    private const ushort TypeMx = 15;
    private const ushort TypeTxt = 16;
    private const ushort TypeAaaa = 28;
    private const ushort TypeSrv = 33;
    private const ushort TypeOpt = 41;
    private const ushort TypeAny = 255;
    private const ushort ClassIn = 1;
    private const ushort ClassAny = 255;

    // Rcodes.
    private const int RcodeNoError = 0;
    private const int RcodeFormErr = 1;
    private const int RcodeServFail = 2;
    private const int RcodeNxDomain = 3;
    private const int RcodeNotImp = 4;
    private const int RcodeRefused = 5;

    private const int MaxUdpPacketBytes = 16384;
    private const int OurEdnsUdpSize = 1232;
    private static readonly TimeSpan ErrorLogMinInterval =
        TimeSpan.FromSeconds(10);

    private readonly HotspotLogger? _log;
    private readonly IPAddress _listenAddress;
    private readonly int _listenPort;
    private readonly bool _enableTcp;
    private readonly IPEndPoint[] _upstreams;
    private readonly TimeSpan _upstreamTimeout;
    private readonly TimeSpan _hedgeDelay;
    private readonly Func<IPEndPoint, byte[], ushort, CancellationToken,
        Task<byte[]?>>? _upstreamQueryOverride;
    private readonly bool _blockingEnabled;
    private readonly DnsBlockResponseMode _blockResponse;
    private readonly string? _blocklistPath;
    private readonly DnsBlocklist _extraBlocked;
    private readonly uint _blockedTtl;
    private readonly Dictionary<string, IPAddress[]> _staticHosts;
    private readonly uint _staticHostTtl;
    private readonly int _maxCacheEntries;
    private readonly uint _maxCacheTtl;
    private readonly uint _maxNegativeCacheTtl;
    private readonly uint _negativeWithoutSoa;
    private readonly int _maxQueriesPerSecondPerClient;
    private readonly int _maxQueriesPerSecondGlobal;
    private readonly uint? _allowedNetwork;
    private readonly uint _allowedMask;
    private readonly TimeSpan _blockedLogMinInterval;
    private readonly TimeProvider _time;

    private readonly SemaphoreSlim _querySlots;
    private readonly SemaphoreSlim _tcpSlots;
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<Task, byte> _inFlight = new();

    private volatile DnsBlocklist _fileBlocklist = DnsBlocklist.Empty;

    private UdpClient? _udp;
    private TcpListener? _tcpListener;
    private CancellationTokenSource? _stopCts;
    private Task? _udpLoop;
    private Task? _tcpLoop;
    private volatile bool _isRunning;

    // Caché LRU: diccionario a nodo de lista enlazada (frente = reciente).
    private readonly object _cacheGate = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _cache =
        new();
    private readonly LinkedList<CacheEntry> _cacheLru = new();

    // Anti-flood por IP: ventana fija de 1 segundo.
    private readonly object _rateGate = new();
    private readonly Dictionary<IPAddress, RateWindow> _rateWindows = new();
    private RateWindow? _globalRateWindow;

    // Muestreo de logs.
    private readonly object _logGate = new();
    private DateTimeOffset _lastBlockedLog = DateTimeOffset.MinValue;
    private long _suppressedBlockedLogs;
    private DateTimeOffset _lastErrorLog = DateTimeOffset.MinValue;
    private long _suppressedErrorLogs;

    // Estadísticas (Interlocked).
    private long _queries;
    private long _blocked;
    private long _cacheHits;
    private long _negativeCacheHits;
    private long _forwarded;
    private long _upstreamAttempts;
    private long _staticAnswers;
    private long _servFail;
    private long _errors;
    private long _malformed;
    private long _dropped;
    private long _tcpQueries;

    public DnsServer(DnsServerOptions options, HotspotLogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _log = log;

        _listenAddress = options.ListenAddress
            ?? throw new ArgumentException(
                "La IP de escucha DNS no puede ser nula.", nameof(options));
        if (options.ListenPort is < 0 or > 65535)
        {
            throw new ArgumentException(
                $"Puerto de escucha DNS inválido: {options.ListenPort}.",
                nameof(options));
        }

        _listenPort = options.ListenPort;
        _enableTcp = options.EnableTcp;

        if (options.Upstreams is null
            || options.Upstreams.Any(u => u is null))
        {
            throw new ArgumentException(
                "La lista de upstreams DNS no puede contener nulos.",
                nameof(options));
        }

        _upstreams = options.Upstreams.ToArray();

        if (options.UpstreamTimeout <= TimeSpan.Zero
            || options.UpstreamTimeout > TimeSpan.FromSeconds(30))
        {
            throw new ArgumentException(
                "El timeout upstream DNS debe estar entre 0 y 30 s.",
                nameof(options));
        }

        _upstreamTimeout = options.UpstreamTimeout;
        _hedgeDelay = options.HedgeDelay < TimeSpan.Zero
            ? TimeSpan.Zero
            : options.HedgeDelay;
        _upstreamQueryOverride = options.UpstreamQueryOverride;
        _blockingEnabled = options.BlockingEnabled;
        _blockResponse = options.BlockResponse;
        _blocklistPath = string.IsNullOrWhiteSpace(options.BlocklistPath)
            ? null
            : options.BlocklistPath;
        _blockedTtl = options.BlockedTtlSeconds;
        _staticHostTtl = options.StaticHostTtlSeconds;
        _maxCacheEntries = Math.Max(0, options.MaxCacheEntries);
        _maxCacheTtl = options.MaxCacheTtlSeconds;
        _maxNegativeCacheTtl = options.MaxNegativeCacheTtlSeconds;
        _negativeWithoutSoa = options.NegativeCacheWithoutSoaSeconds;
        _maxQueriesPerSecondPerClient =
            Math.Max(0, options.MaxQueriesPerSecondPerClient);
        _maxQueriesPerSecondGlobal =
            Math.Max(0, options.MaxQueriesPerSecondGlobal);
        if (!string.IsNullOrWhiteSpace(options.AllowedClientNetwork))
        {
            string[] parts = options.AllowedClientNetwork.Split('/');
            if (parts.Length != 2
                || !IPAddress.TryParse(parts[0], out IPAddress? network)
                || network.AddressFamily != AddressFamily.InterNetwork
                || !int.TryParse(parts[1], out int bits)
                || bits is < 0 or > 32)
            {
                throw new ArgumentException(
                    $"AllowedClientNetwork invalido: {options.AllowedClientNetwork}",
                    nameof(options));
            }
            _allowedMask = bits == 0 ? 0u : 0xFFFFFFFFu << (32 - bits);
            _allowedNetwork = ToUInt32(network) & _allowedMask;
        }
        _blockedLogMinInterval = options.BlockedLogMinInterval < TimeSpan.Zero
            ? TimeSpan.Zero
            : options.BlockedLogMinInterval;
        _time = options.TimeProvider ?? TimeProvider.System;

        if (options.MaxConcurrentQueries <= 0
            || options.MaxTcpConnections <= 0)
        {
            throw new ArgumentException(
                "Los límites de concurrencia DNS deben ser positivos.",
                nameof(options));
        }

        _querySlots = new SemaphoreSlim(options.MaxConcurrentQueries);
        _tcpSlots = new SemaphoreSlim(options.MaxTcpConnections);

        // Dominios bloqueados en memoria: inválido = error de configuración
        // accionable, no silencio.
        var extra = new List<string>();
        foreach (string domain in options.BlockedDomains
                     ?? Array.Empty<string>())
        {
            string? normalized = DnsName.Normalize(domain);
            if (normalized is null)
            {
                throw new ArgumentException(
                    $"Dominio bloqueado inválido en las opciones DNS: " +
                    $"\"{domain}\".", nameof(options));
            }

            extra.Add(normalized);
        }

        _extraBlocked = DnsBlocklist.Parse(extra, out _);

        _staticHosts = new Dictionary<string, IPAddress[]>(
            StringComparer.Ordinal);
        foreach ((string name, IReadOnlyList<IPAddress> addresses)
                 in options.StaticHosts
                    ?? new Dictionary<string, IReadOnlyList<IPAddress>>())
        {
            string? normalized = DnsName.Normalize(name);
            if (normalized is null)
            {
                throw new ArgumentException(
                    $"Nombre de host estático DNS inválido: \"{name}\".",
                    nameof(options));
            }

            if (addresses is null || addresses.Count == 0
                || addresses.Any(a => a is null))
            {
                throw new ArgumentException(
                    $"El host estático DNS \"{name}\" no tiene IPs válidas.",
                    nameof(options));
            }

            _staticHosts[normalized] = addresses.ToArray();
        }
    }

    /// <summary>True si está escuchando.</summary>
    public bool IsRunning => _isRunning;

    /// <summary>Endpoint configurado (antes de arrancar, puerto tal cual).</summary>
    public IPEndPoint ConfiguredListenEndPoint =>
        new(_listenAddress, _listenPort);

    /// <summary>
    /// Endpoint UDP real tras arrancar (con puerto 0, el efímero asignado).
    /// Null si no está en marcha.
    /// </summary>
    public IPEndPoint? UdpLocalEndPoint =>
        _udp?.Client.LocalEndPoint as IPEndPoint;

    /// <summary>Endpoint TCP real tras arrancar; null si no hay TCP.</summary>
    public IPEndPoint? TcpLocalEndPoint =>
        _tcpListener?.LocalEndpoint as IPEndPoint;

    /// <summary>Upstreams configurados, en orden.</summary>
    public IReadOnlyList<IPEndPoint> Upstreams => _upstreams;

    /// <summary>Si el bloqueo está activado en las opciones.</summary>
    public bool BlockingEnabled => _blockingEnabled;

    /// <summary>Modo de respuesta de bloqueo configurado.</summary>
    public DnsBlockResponseMode BlockResponseMode => _blockResponse;

    /// <summary>
    /// Dominios bloqueados cargados (archivo + memoria; puede contar dos
    /// veces un dominio presente en ambos). El archivo se carga al
    /// arrancar y con <see cref="ReloadBlocklist"/>.
    /// </summary>
    public int BlockedDomainCount =>
        _fileBlocklist.Count + _extraBlocked.Count;

    /// <summary>Entradas actuales en caché.</summary>
    public int CacheEntryCount
    {
        get { lock (_cacheGate) return _cache.Count; }
    }

    /// <summary>Foto de los contadores acumulados.</summary>
    public DnsServerStatistics GetStatistics() => new(
        Interlocked.Read(ref _queries),
        Interlocked.Read(ref _blocked),
        Interlocked.Read(ref _cacheHits),
        Interlocked.Read(ref _negativeCacheHits),
        Interlocked.Read(ref _forwarded),
        Interlocked.Read(ref _upstreamAttempts),
        Interlocked.Read(ref _staticAnswers),
        Interlocked.Read(ref _servFail),
        Interlocked.Read(ref _errors),
        Interlocked.Read(ref _malformed),
        Interlocked.Read(ref _dropped),
        Interlocked.Read(ref _tcpQueries));

    /// <summary>Vacía la caché (p. ej. tras cambiar de upstream).</summary>
    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _cache.Clear();
            _cacheLru.Clear();
        }
    }

    /// <summary>
    /// Recarga la lista de bloqueo desde el archivo configurado. En caso
    /// de error conserva la lista anterior, registra el motivo accionable
    /// y devuelve false; nunca lanza por problemas del archivo.
    /// </summary>
    public bool ReloadBlocklist()
    {
        if (_blocklistPath is null)
        {
            _log?.Warn(
                "Recarga de lista de bloqueo DNS pedida sin ruta " +
                "configurada; no hay archivo que recargar.");
            return false;
        }

        if (DnsBlocklist.TryLoad(
                _blocklistPath, out DnsBlocklist loaded, out string? message))
        {
            _fileBlocklist = loaded;
            if (message is not null)
                _log?.Warn(message);
            _log?.Info(
                $"Lista de bloqueo DNS cargada: {loaded.Count} dominios " +
                $"desde \"{_blocklistPath}\"" +
                (_blockingEnabled ? "." : " (bloqueo desactivado)."));
            return true;
        }

        _log?.Warn(
            $"{message} Se conserva la lista anterior " +
            $"({_fileBlocklist.Count} dominios).");
        return false;
    }

    /// <summary>
    /// Carga la lista de bloqueo y empieza a escuchar UDP (y TCP si está
    /// activado). Lanza <see cref="InvalidOperationException"/> con
    /// mensaje accionable si no puede enlazar el puerto (p. ej. el proxy
    /// DNS de ICS o el servicio DNS de Windows ya ocupan el 53).
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateGate)
        {
            if (_isRunning)
            {
                throw new InvalidOperationException(
                    "El servidor DNS ya está en marcha.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Lista al arrancar: si falla, ReloadBlocklist ya avisa y se
            // sigue con la anterior (vacía la primera vez).
            if (_blocklistPath is not null)
                ReloadBlocklist();

            ClearCache();

            var stopCts = new CancellationTokenSource();
            UdpClient? udp = null;
            TcpListener? tcp = null;
            try
            {
                udp = new UdpClient(new IPEndPoint(_listenAddress, _listenPort));
                DisableUdpConnectionReset(udp);

                int boundPort =
                    ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
                if (_enableTcp)
                {
                    // Mismo puerto que UDP (relevante con puerto efímero).
                    tcp = new TcpListener(_listenAddress, boundPort);
                    tcp.Start();
                }
            }
            catch (SocketException ex)
            {
                udp?.Dispose();
                try { tcp?.Stop(); } catch { /* rollback best-effort */ }
                stopCts.Dispose();

                string message =
                    $"No se pudo escuchar DNS en " +
                    $"{_listenAddress}:{_listenPort} " +
                    $"({ex.SocketErrorCode}: {ex.Message}). " +
                    "Si el puerto es el 53, comprueba que ningún otro " +
                    "servicio lo ocupa (proxy DNS de ICS, servicio DNS " +
                    "de Windows u otro bloqueador) y que la IP gateway " +
                    "del hotspot ya existe en el adaptador virtual.";
                _log?.Error(message);
                throw new InvalidOperationException(message, ex);
            }

            _udp = udp;
            _tcpListener = tcp;
            _stopCts = stopCts;
            _isRunning = true;
            _udpLoop = Task.Run(() => UdpReceiveLoopAsync(stopCts.Token));
            _tcpLoop = tcp is null
                ? null
                : Task.Run(() => TcpAcceptLoopAsync(stopCts.Token));

            _log?.Info(
                $"Servidor DNS escuchando en {UdpLocalEndPoint} " +
                $"(UDP{(_enableTcp ? " y TCP" : "")}); upstreams: " +
                (_upstreams.Length == 0
                    ? "ninguno (solo local/caché)"
                    : string.Join(", ", _upstreams.Select(u => u.ToString()))) +
                "; bloqueo " +
                (_blockingEnabled
                    ? $"activado ({BlockedDomainCount} dominios, " +
                      $"respuesta {_blockResponse})"
                    : "desactivado") +
                $"; hosts estáticos: {_staticHosts.Count}.");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Para de escuchar y espera brevemente a las consultas en curso.
    /// Idempotente. Las estadísticas se conservan.
    /// </summary>
    public async Task StopAsync()
    {
        Task? udpLoop;
        Task? tcpLoop;
        lock (_stateGate)
        {
            if (!_isRunning)
                return;

            _isRunning = false;
            udpLoop = _udpLoop;
            tcpLoop = _tcpLoop;
            _udpLoop = null;
            _tcpLoop = null;

            try { _stopCts?.Cancel(); } catch { /* ya cancelado */ }
            try { _tcpListener?.Stop(); } catch { /* best-effort */ }
            try { _udp?.Dispose(); } catch { /* best-effort */ }
            _tcpListener = null;
            _udp = null;
        }

        Task[] loops = new[] { udpLoop, tcpLoop }
            .Where(t => t is not null).Cast<Task>().ToArray();
        Task[] inFlight = _inFlight.Keys.ToArray();
        try
        {
            await Task.WhenAll(loops.Concat(inFlight))
                .WaitAsync(TimeSpan.FromSeconds(2))
                .ConfigureAwait(false);
        }
        catch
        {
            // Consultas que no terminaron a tiempo: los sockets ya están
            // cerrados y sus tareas acabarán por timeout; no bloquear el
            // apagado del servicio por ellas.
        }

        lock (_stateGate)
        {
            _stopCts?.Dispose();
            _stopCts = null;
        }

        DnsServerStatistics stats = GetStatistics();
        _log?.Info(
            $"Servidor DNS parado. Consultas: {stats.Queries}, " +
            $"bloqueadas: {stats.Blocked}, caché: {stats.CacheHits}, " +
            $"reenviadas: {stats.Forwarded}, SERVFAIL: {stats.ServFail}, " +
            $"malformadas: {stats.Malformed}, descartadas: {stats.Dropped}.");
    }

    public async ValueTask DisposeAsync() =>
        await StopAsync().ConfigureAwait(false);

    public void Dispose()
    {
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Dispose nunca lanza.
        }
    }

    // ---- Bucles de escucha ---------------------------------------------------

    private async Task UdpReceiveLoopAsync(CancellationToken stopToken)
    {
        UdpClient udp = _udp!;
        while (!stopToken.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(stopToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                // En Windows, un ICMP "puerto inalcanzable" puede asomar
                // aquí; no debe tumbar el bucle.
                if (stopToken.IsCancellationRequested)
                    return;
                LogErrorThrottled(
                    $"Error de socket recibiendo DNS UDP: " +
                    $"{ex.SocketErrorCode}: {ex.Message}");
                // Pausa breve: un error persistente no debe girar en
                // vacío quemando CPU en el servicio.
                try
                {
                    await Task.Delay(250, stopToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                continue;
            }

            byte[] packet = received.Buffer;
            IPEndPoint client = received.RemoteEndPoint;

            if (!_querySlots.Wait(0))
            {
                Interlocked.Increment(ref _dropped);
                continue;
            }

            Task handler = HandleUdpQueryAsync(
                udp, packet, client, stopToken);
            _inFlight[handler] = 0;
            _ = handler.ContinueWith(
                t =>
                {
                    _inFlight.TryRemove(t, out _);
                    _querySlots.Release();
                },
                TaskScheduler.Default);
        }
    }

    private async Task HandleUdpQueryAsync(
        UdpClient udp, byte[] packet, IPEndPoint client,
        CancellationToken stopToken)
    {
        try
        {
            byte[]? response = await HandleQueryAsync(
                    packet, client, viaTcp: false, stopToken)
                .ConfigureAwait(false);
            if (response is null)
                return;

            await udp.SendAsync(response, client, stopToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Parada en curso.
        }
        catch (Exception ex) when (
            ex is SocketException or ObjectDisposedException)
        {
            // Cliente desaparecido o socket cerrado al parar: sin ruido.
        }
        catch (Exception ex)
        {
            // Última red: una consulta jamás debe tumbar el servidor.
            Interlocked.Increment(ref _errors);
            LogErrorThrottled(
                $"Error inesperado procesando consulta DNS de {client}: " +
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task TcpAcceptLoopAsync(CancellationToken stopToken)
    {
        TcpListener listener = _tcpListener!;
        while (!stopToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stopToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                if (stopToken.IsCancellationRequested)
                    return;
                LogErrorThrottled(
                    $"Error aceptando conexión DNS TCP: " +
                    $"{ex.SocketErrorCode}: {ex.Message}");
                try
                {
                    await Task.Delay(250, stopToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                continue;
            }

            if (!_tcpSlots.Wait(0))
            {
                Interlocked.Increment(ref _dropped);
                client.Dispose();
                continue;
            }

            Task handler = HandleTcpConnectionAsync(client, stopToken);
            _inFlight[handler] = 0;
            _ = handler.ContinueWith(
                t =>
                {
                    _inFlight.TryRemove(t, out _);
                    _tcpSlots.Release();
                },
                TaskScheduler.Default);
        }
    }

    private async Task HandleTcpConnectionAsync(
        TcpClient client, CancellationToken stopToken)
    {
        using (client)
        {
            var remote = client.Client.RemoteEndPoint as IPEndPoint
                         ?? new IPEndPoint(IPAddress.None, 0);
            try
            {
                NetworkStream stream = client.GetStream();
                var lengthBuffer = new byte[2];

                while (!stopToken.IsCancellationRequested)
                {
                    // Timeout de inactividad: una conexión TCP DNS no debe
                    // quedarse abierta para siempre ocupando un hueco.
                    using var idleCts = CancellationTokenSource
                        .CreateLinkedTokenSource(stopToken);
                    idleCts.CancelAfter(TimeSpan.FromSeconds(30));

                    if (!await ReadExactAsync(
                            stream, lengthBuffer, idleCts.Token)
                        .ConfigureAwait(false))
                    {
                        return; // Cierre limpio del cliente.
                    }

                    int length = (lengthBuffer[0] << 8) | lengthBuffer[1];
                    if (length < 12)
                        return; // Ni cabecera DNS: cerrar.

                    var packet = new byte[length];
                    if (!await ReadExactAsync(stream, packet, idleCts.Token)
                        .ConfigureAwait(false))
                    {
                        return;
                    }

                    byte[]? response = await HandleQueryAsync(
                            packet, remote, viaTcp: true, stopToken)
                        .ConfigureAwait(false);
                    if (response is null)
                        continue;

                    var framed = new byte[response.Length + 2];
                    framed[0] = (byte)(response.Length >> 8);
                    framed[1] = (byte)response.Length;
                    response.CopyTo(framed, 2);
                    await stream.WriteAsync(framed, stopToken)
                        .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Parada o inactividad.
            }
            catch (Exception ex) when (
                ex is IOException or SocketException
                    or ObjectDisposedException)
            {
                // Cliente que corta: normal.
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                LogErrorThrottled(
                    $"Error inesperado en conexión DNS TCP de {remote}: " +
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static async Task<bool> ReadExactAsync(
        NetworkStream stream, byte[] buffer, CancellationToken token)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(
                    buffer.AsMemory(read), token)
                .ConfigureAwait(false);
            if (n == 0)
                return false;
            read += n;
        }

        return true;
    }

    // ---- Procesado de una consulta -------------------------------------------

    /// <summary>
    /// Procesa un paquete de consulta y devuelve la respuesta, o null si
    /// hay que descartarlo en silencio (malformado sin ID utilizable,
    /// anti-flood, o era una respuesta y no una consulta).
    /// </summary>
    /// <summary>Solo tests: procesa una consulta sin socket.</summary>
    internal Task<byte[]?> HandleQueryForTestsAsync(byte[] packet) =>
        HandleQueryForTestsAsync(
            packet, IPAddress.Parse("192.168.138.100"));

    internal Task<byte[]?> HandleQueryForTestsAsync(
        byte[] packet, IPAddress clientAddress) =>
        HandleQueryAsync(
            packet,
            new IPEndPoint(clientAddress, 12345),
            viaTcp: false,
            CancellationToken.None);

    private async Task<byte[]?> HandleQueryAsync(
        byte[] packet, IPEndPoint client, bool viaTcp,
        CancellationToken stopToken)
    {
        if (!IsAllowedClient(client.Address)
            || !IsWithinRateLimit(client.Address))
        {
            Interlocked.Increment(ref _dropped);
            return null;
        }

        if (packet.Length > MaxUdpPacketBytes && !viaTcp)
        {
            Interlocked.Increment(ref _malformed);
            return null;
        }

        ParsedQuery? query = ParseQuery(
            packet, out int errorRcode, out bool dropSilently);
        if (query is null)
        {
            Interlocked.Increment(ref _malformed);
            if (dropSilently || packet.Length < 12)
                return null;

            // FORMERR/NOTIMP con solo cabecera: el ID se copia para que el
            // cliente pueda emparejar la respuesta.
            return BuildHeaderOnlyResponse(packet, errorRcode);
        }

        Interlocked.Increment(ref _queries);
        if (viaTcp)
            Interlocked.Increment(ref _tcpQueries);

        int udpLimit = viaTcp ? 65535 : query.UdpLimit;

        // 1) Hosts estáticos (exacto; gana al bloqueo).
        if (_staticHosts.TryGetValue(
                query.Name, out IPAddress[]? staticAddresses))
        {
            Interlocked.Increment(ref _staticAnswers);
            return BuildStaticResponse(query, staticAddresses, udpLimit);
        }

        // 2) Bloqueo por lista/memoria (dominio y subdominios). Las
        // sondas de validación de conectividad nunca se bloquean: si
        // una lista futura trajera connectivitycheck.gstatic.com, el
        // NXDOMAIN haría que Android marcara la red «sin internet» y
        // reaprovisionara en ciclo aunque todo lo demás funcionara.
        // No son dominios de publicidad; son el generate_204 del SO.
        if (_blockingEnabled
            && !IsConnectivityProbeDomain(query.Name)
            && (_fileBlocklist.IsBlocked(query.Name)
                || _extraBlocked.IsBlocked(query.Name)))
        {
            Interlocked.Increment(ref _blocked);
            LogBlockedThrottled(query, client);
            return BuildBlockedResponse(query, udpLimit);
        }

        // ANY no se reenvia: es el vector clasico de amplificacion
        // (consulta pequena, respuesta enorme). REFUSED es lo que
        // recomienda RFC 8482 para quien no lo sirve.
        if (query.Type == TypeAny)
        {
            return BuildResponse(
                query, RcodeRefused,
                Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
                Array.Empty<DnsRecord>(),
                authoritative: false, authenticatedData: false, udpLimit);
        }

        // 3) Caché (no para ANY ni DNSSEC DO/CD).
        bool cacheable = _maxCacheEntries > 0
                         && query.Type != TypeAny
                         && !query.DnssecOk
                         && !query.CheckingDisabled;
        if (cacheable
            && TryGetCached(query, out CacheEntry? entry, out long elapsed))
        {
            Interlocked.Increment(ref _cacheHits);
            if (entry!.IsNegative)
                Interlocked.Increment(ref _negativeCacheHits);

            return BuildCachedResponse(query, entry, elapsed, udpLimit);
        }

        // 4) Reenvío a upstream.
        return await ForwardAsync(query, packet, udpLimit, stopToken)
            .ConfigureAwait(false);
    }

    private byte[] BuildStaticResponse(
        ParsedQuery query, IPAddress[] addresses, int udpLimit)
    {
        var answers = new List<DnsRecord>();
        foreach (IPAddress address in addresses)
        {
            bool isV4 = address.AddressFamily == AddressFamily.InterNetwork;
            bool wanted = query.Type == TypeAny
                          || (query.Type == TypeA && isV4)
                          || (query.Type == TypeAaaa && !isV4);
            if (!wanted)
                continue;

            answers.Add(new DnsRecord(
                query.Name,
                isV4 ? TypeA : TypeAaaa,
                ClassIn,
                _staticHostTtl,
                address.GetAddressBytes()));
        }

        // Sin IP de la familia pedida (u otro tipo): NODATA, no reenviar.
        return BuildResponse(
            query, RcodeNoError, answers,
            Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
            authoritative: true, authenticatedData: false, udpLimit);
    }

    private byte[] BuildBlockedResponse(ParsedQuery query, int udpLimit)
    {
        if (_blockResponse == DnsBlockResponseMode.NxDomain)
        {
            return BuildResponse(
                query, RcodeNxDomain,
                Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
                Array.Empty<DnsRecord>(),
                authoritative: true, authenticatedData: false, udpLimit);
        }

        var answers = new List<DnsRecord>();
        if (query.Type == TypeA)
        {
            answers.Add(new DnsRecord(
                query.Name, TypeA, ClassIn, _blockedTtl,
                IPAddress.Any.GetAddressBytes()));
        }
        else if (query.Type == TypeAaaa)
        {
            answers.Add(new DnsRecord(
                query.Name, TypeAaaa, ClassIn, _blockedTtl,
                IPAddress.IPv6Any.GetAddressBytes()));
        }

        // Otros tipos (HTTPS, SVCB, TXT...): NODATA para no filtrar nada.
        return BuildResponse(
            query, RcodeNoError, answers,
            Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
            authoritative: true, authenticatedData: false, udpLimit);
    }

    private byte[] BuildCachedResponse(
        ParsedQuery query, CacheEntry entry, long elapsedSeconds,
        int udpLimit)
    {
        DnsRecord[] Decrement(DnsRecord[] records, bool dropExpired)
        {
            var result = new List<DnsRecord>(records.Length);
            foreach (DnsRecord record in records)
            {
                long ttl = (long)record.Ttl - elapsedSeconds;
                if (ttl <= 0)
                {
                    if (dropExpired)
                        continue;
                    ttl = 0; // No debería pasar en respuestas (ver expiración).
                }

                result.Add(record with { Ttl = (uint)ttl });
            }

            return result.ToArray();
        }

        return BuildResponse(
            query, entry.Rcode,
            Decrement(entry.Answers, dropExpired: false),
            Decrement(entry.Authority, dropExpired: true),
            Decrement(entry.Additional, dropExpired: true),
            authoritative: entry.Authoritative,
            authenticatedData: entry.AuthenticatedData,
            udpLimit);
    }

    // ---- Reenvío a upstream ----------------------------------------------------

    private async Task<byte[]?> ForwardAsync(
        ParsedQuery query, byte[] packet, int udpLimit,
        CancellationToken stopToken)
    {
        if (_upstreams.Length == 0)
        {
            Interlocked.Increment(ref _servFail);
            LogErrorThrottled(
                "Consulta DNS sin upstreams configurados: se responde " +
                "SERVFAIL. Configura al menos un resolutor upstream.");
            return BuildResponse(
                query, RcodeServFail,
                Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
                Array.Empty<DnsRecord>(),
                authoritative: false, authenticatedData: false, udpLimit);
        }

        Interlocked.Increment(ref _forwarded);
        byte[]? lastErrorResponse = null;

        // Reenvío escalonado (ver HedgeDelay): se lanza el primer
        // upstream y, si tarda más que el retardo, el siguiente sin
        // esperar a su timeout; gana la primera respuesta útil y los
        // demás intentos se cancelan. Un fallo o un SERVFAIL/REFUSED
        // lanza el siguiente al instante, como en el bucle secuencial.
        using var winnerCts = CancellationTokenSource
            .CreateLinkedTokenSource(stopToken);
        var pending = new List<Task<UpstreamAttempt>>();
        int nextUpstream = 0;

        void LaunchNext()
        {
            IPEndPoint upstream = _upstreams[nextUpstream++];
            Interlocked.Increment(ref _upstreamAttempts);
            // ID impredecible (M-06): con Random.Shared un atacante
            // que observe IDs podia predecir el siguiente y forjar
            // la respuesta upstream si ademas acierta el puerto.
            ushort upstreamId =
                (ushort)RandomNumberGenerator.GetInt32(65536);
            byte[] forwarded = (byte[])packet.Clone();
            forwarded[0] = (byte)(upstreamId >> 8);
            forwarded[1] = (byte)upstreamId;
            forwarded[2] |= 0x01; // RD=1: pedimos recursión al upstream.
            pending.Add(RunAttemptAsync(
                upstream, forwarded, upstreamId, query, winnerCts.Token));
        }

        LaunchNext();
        while (pending.Count > 0)
        {
            if (stopToken.IsCancellationRequested)
                return null;

            Task<UpstreamAttempt> finished;
            if (nextUpstream < _upstreams.Length)
            {
                Task hedgeTimer = Task.Delay(_hedgeDelay, stopToken);
                Task first = await Task.WhenAny(
                        pending.Cast<Task>().Append(hedgeTimer))
                    .ConfigureAwait(false);
                if (first == hedgeTimer)
                {
                    if (stopToken.IsCancellationRequested)
                        return null;
                    LaunchNext();
                    continue;
                }
                finished = (Task<UpstreamAttempt>)first;
            }
            else
            {
                finished = await Task.WhenAny(pending).ConfigureAwait(false);
            }
            pending.Remove(finished);
            UpstreamAttempt attempt = await finished.ConfigureAwait(false);

            if (attempt.Cancelled)
                continue;
            if (attempt.Error is { } error)
            {
                Interlocked.Increment(ref _errors);
                LogErrorThrottled(
                    $"Upstream DNS {attempt.Upstream} sin respuesta " +
                    $"({error.GetType().Name}: {error.Message}); " +
                    "se prueba el siguiente.");
                if (nextUpstream < _upstreams.Length)
                    LaunchNext();
                continue;
            }
            if (attempt.Response is null)
            {
                Interlocked.Increment(ref _errors);
                LogErrorThrottled(
                    $"Upstream DNS {attempt.Upstream} no respondió en " +
                    $"{_upstreamTimeout.TotalSeconds:0.#} s o devolvió " +
                    "una respuesta inválida; se prueba el siguiente.");
                if (nextUpstream < _upstreams.Length)
                    LaunchNext();
                continue;
            }

            byte[] response = attempt.Response;
            int flags = ReadU16(response, 2);
            int rcode = flags & 0x000F;
            bool truncated = (flags & 0x0200) != 0;

            if (rcode is RcodeServFail or RcodeRefused)
            {
                // Otro upstream puede resolverlo; guardar por si es el
                // último y hay que devolver algo coherente.
                lastErrorResponse = response;
                if (nextUpstream < _upstreams.Length)
                    LaunchNext();
                continue;
            }

            // Ganador: cancelar los intentos que sigan en vuelo.
            winnerCts.Cancel();

            if (truncated)
            {
                // Reintento TCP contra el mismo upstream para entregar la
                // respuesta completa en vez de pasar el TC al cliente.
                byte[]? tcpResponse = await TryQueryUpstreamTcpAsync(
                        attempt.Upstream, attempt.Forwarded,
                        attempt.UpstreamId, query, stopToken)
                    .ConfigureAwait(false);
                if (tcpResponse is not null)
                {
                    response = tcpResponse;
                    flags = ReadU16(response, 2);
                    truncated = (flags & 0x0200) != 0;
                }
            }

            if (!truncated)
                TryStoreInCache(query, response);

            return PrepareRelayedResponse(query, response, udpLimit);
        }

        Interlocked.Increment(ref _servFail);
        if (lastErrorResponse is not null)
            return PrepareRelayedResponse(query, lastErrorResponse, udpLimit);

        LogErrorThrottled(
            "Todos los upstreams DNS fallaron; se responde SERVFAIL. " +
            "Comprueba la conexión upstream del hotspot.");
        return BuildResponse(
            query, RcodeServFail,
            Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
            Array.Empty<DnsRecord>(),
            authoritative: false, authenticatedData: false, udpLimit);
    }

    /// <summary>Resultado de un intento contra un upstream.</summary>
    private sealed record UpstreamAttempt(
        IPEndPoint Upstream,
        byte[] Forwarded,
        ushort UpstreamId,
        byte[]? Response,
        Exception? Error,
        bool Cancelled);

    private async Task<UpstreamAttempt> RunAttemptAsync(
        IPEndPoint upstream, byte[] forwarded, ushort upstreamId,
        ParsedQuery query, CancellationToken token)
    {
        try
        {
            byte[]? response = _upstreamQueryOverride is { } over
                ? await over(upstream, forwarded, upstreamId, token)
                    .ConfigureAwait(false)
                : await QueryUpstreamUdpAsync(
                        upstream, forwarded, upstreamId, query, token)
                    .ConfigureAwait(false);
            return new UpstreamAttempt(
                upstream, forwarded, upstreamId, response, null, false);
        }
        catch (OperationCanceledException)
            when (token.IsCancellationRequested)
        {
            // Ganó otro intento (o parada): no es un error del upstream.
            return new UpstreamAttempt(
                upstream, forwarded, upstreamId, null, null, true);
        }
        catch (Exception ex) when (
            ex is SocketException or IOException
                or OperationCanceledException)
        {
            return new UpstreamAttempt(
                upstream, forwarded, upstreamId, null, ex, false);
        }
    }

    /// <summary>
    /// Ajusta una respuesta upstream para el cliente: su ID, RA=1, RD/CD
    /// como pidió, y truncado con TC si no cabe en su límite UDP.
    /// </summary>
    private static byte[] PrepareRelayedResponse(
        ParsedQuery query, byte[] response, int udpLimit)
    {
        if (response.Length > udpLimit)
        {
            // No cabe: cabecera + pregunta con TC para que reintente TCP.
            return BuildResponse(
                query, ReadU16(response, 2) & 0x000F,
                Array.Empty<DnsRecord>(), Array.Empty<DnsRecord>(),
                Array.Empty<DnsRecord>(),
                authoritative: false, authenticatedData: false,
                udpLimit, forceTruncated: true);
        }

        var relayed = (byte[])response.Clone();
        relayed[0] = (byte)(query.Id >> 8);
        relayed[1] = (byte)query.Id;
        // Byte 2: QR/opcode/AA/TC se conservan; RD como el cliente.
        relayed[2] = (byte)((relayed[2] & 0xFE)
                            | (query.RecursionDesired ? 1 : 0));
        // Byte 3: RA=1, Z=0, AD se conserva, CD como el cliente, rcode igual.
        relayed[3] = (byte)((relayed[3] & 0x2F) | 0x80
                            | (query.CheckingDisabled ? 0x10 : 0));
        return relayed;
    }

    private async Task<byte[]?> QueryUpstreamUdpAsync(
        IPEndPoint upstream, byte[] forwarded, ushort upstreamId,
        ParsedQuery query, CancellationToken stopToken)
    {
        using var udp = new UdpClient(upstream.AddressFamily);
        DisableUdpConnectionReset(udp);
        // Connect filtra por origen: solo aceptamos de ese upstream.
        udp.Connect(upstream);
        await udp.SendAsync(forwarded, stopToken).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource
            .CreateLinkedTokenSource(stopToken);
        timeoutCts.CancelAfter(_upstreamTimeout);

        while (true)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
                when (!stopToken.IsCancellationRequested)
            {
                return null; // Timeout del intento.
            }

            if (IsValidUpstreamResponse(
                    received.Buffer, upstreamId, query))
            {
                return received.Buffer;
            }

            // Respuesta que no empareja (ID/pregunta): ignorar y seguir
            // esperando hasta el timeout (anti-suplantación básica).
        }
    }

    private async Task<byte[]?> TryQueryUpstreamTcpAsync(
        IPEndPoint upstream, byte[] forwarded, ushort upstreamId,
        ParsedQuery query, CancellationToken stopToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource
                .CreateLinkedTokenSource(stopToken);
            timeoutCts.CancelAfter(_upstreamTimeout);

            using var tcp = new TcpClient(upstream.AddressFamily);
            await tcp.ConnectAsync(upstream, timeoutCts.Token)
                .ConfigureAwait(false);
            NetworkStream stream = tcp.GetStream();

            var framed = new byte[forwarded.Length + 2];
            framed[0] = (byte)(forwarded.Length >> 8);
            framed[1] = (byte)forwarded.Length;
            forwarded.CopyTo(framed, 2);
            await stream.WriteAsync(framed, timeoutCts.Token)
                .ConfigureAwait(false);

            var lengthBuffer = new byte[2];
            if (!await ReadExactAsync(stream, lengthBuffer, timeoutCts.Token)
                .ConfigureAwait(false))
            {
                return null;
            }

            int length = (lengthBuffer[0] << 8) | lengthBuffer[1];
            if (length < 12)
                return null;

            var response = new byte[length];
            if (!await ReadExactAsync(stream, response, timeoutCts.Token)
                .ConfigureAwait(false))
            {
                return null;
            }

            return IsValidUpstreamResponse(response, upstreamId, query)
                ? response
                : null;
        }
        catch (Exception ex) when (
            ex is SocketException or IOException
                or OperationCanceledException)
        {
            if (stopToken.IsCancellationRequested)
                throw;
            Interlocked.Increment(ref _errors);
            LogErrorThrottled(
                $"Reintento TCP contra upstream DNS {upstream} falló " +
                $"({ex.GetType().Name}: {ex.Message}); se entrega la " +
                "respuesta UDP truncada.");
            return null;
        }
    }

    private static bool IsValidUpstreamResponse(
        byte[] packet, ushort expectedId, ParsedQuery query)
    {
        if (packet.Length < 12)
            return false;

        int id = ReadU16(packet, 0);
        int flags = ReadU16(packet, 2);
        if (id != expectedId || (flags & 0x8000) == 0)
            return false; // No es respuesta o no es la nuestra.

        int questions = ReadU16(packet, 4);
        if (questions == 0)
        {
            // Algunos upstreams devuelven errores sin pregunta, pero
            // solo se aceptan los que no afirman nada sobre el
            // nombre (M-06): FORMERR/SERVFAIL/REFUSED. Un NXDOMAIN
            // o NOERROR sin pregunta coincidente podria ser un
            // paquete forjado/malformado que casualmente acierta ID
            // y puerto efimero; para esos se exige QDCOUNT=1 con la
            // pregunta exacta (abajo).
            return (flags & 0x000F) is RcodeFormErr
                or RcodeServFail or RcodeRefused;
        }

        if (questions != 1)
            return false;

        int offset = 12;
        if (!TryReadName(packet, ref offset, out string name)
            || offset + 4 > packet.Length)
        {
            return false;
        }

        int type = ReadU16(packet, offset);
        int qclass = ReadU16(packet, offset + 2);
        return string.Equals(name, query.Name, StringComparison.Ordinal)
               && type == query.Type
               && (qclass == query.Class
                   || (query.Class == ClassAny && qclass == ClassIn));
    }

    // ---- Caché -----------------------------------------------------------------

    private bool TryGetCached(
        ParsedQuery query, out CacheEntry? entry, out long elapsedSeconds)
    {
        entry = null;
        elapsedSeconds = 0;
        var key = new CacheKey(query.Name, query.Type, query.Class);
        DateTimeOffset now = _time.GetUtcNow();

        lock (_cacheGate)
        {
            if (!_cache.TryGetValue(
                    key, out LinkedListNode<CacheEntry>? node))
            {
                return false;
            }

            if (now >= node.Value.ExpiresAtUtc)
            {
                // Caducada: jamás servirla.
                _cache.Remove(key);
                _cacheLru.Remove(node);
                return false;
            }

            // Marcar como reciente (LRU).
            _cacheLru.Remove(node);
            _cacheLru.AddFirst(node);

            entry = node.Value;
            elapsedSeconds = (long)(now - entry.StoredAtUtc).TotalSeconds;
            if (elapsedSeconds < 0)
                elapsedSeconds = 0; // Reloj hacia atrás: no inflar TTL.
            return true;
        }
    }

    private void TryStoreInCache(ParsedQuery query, byte[] response)
    {
        if (_maxCacheEntries == 0
            || query.Type == TypeAny
            || query.DnssecOk
            || query.CheckingDisabled)
        {
            return;
        }

        int flags = ReadU16(response, 2);
        int rcode = flags & 0x000F;
        if (rcode is not (RcodeNoError or RcodeNxDomain))
            return;

        if (!TryParseResponseRecords(
                response,
                out DnsRecord[] answers,
                out DnsRecord[] authority,
                out DnsRecord[] additional))
        {
            return; // Se reenvía, pero no se cachea lo que no se entiende.
        }

        bool isNegative = rcode == RcodeNxDomain || answers.Length == 0;
        uint entryTtl;
        if (isNegative)
        {
            entryTtl = NegativeTtl(authority);
            if (entryTtl == 0)
                return;

            // Ningún registro de una respuesta negativa debe vivir más
            // que la propia entrada negativa.
            answers = CapTtls(answers, entryTtl);
            authority = CapTtls(authority, entryTtl);
            additional = CapTtls(additional, entryTtl);
        }
        else
        {
            answers = CapTtls(answers, _maxCacheTtl);
            authority = CapTtls(authority, _maxCacheTtl);
            additional = CapTtls(additional, _maxCacheTtl);
            entryTtl = answers.Min(r => r.Ttl);
            if (entryTtl == 0)
                return; // TTL 0: no cachear.
        }

        DateTimeOffset now = _time.GetUtcNow();
        var entry = new CacheEntry(
            new CacheKey(query.Name, query.Type, query.Class),
            rcode,
            Authoritative: (flags & 0x0400) != 0,
            AuthenticatedData: (flags & 0x0020) != 0,
            isNegative,
            answers, authority, additional,
            now, now.AddSeconds(entryTtl));

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(
                    entry.Key, out LinkedListNode<CacheEntry>? old))
            {
                _cacheLru.Remove(old);
                _cache.Remove(entry.Key);
            }

            while (_cache.Count >= _maxCacheEntries
                   && _cacheLru.Last is { } last)
            {
                _cache.Remove(last.Value.Key);
                _cacheLru.RemoveLast();
            }

            LinkedListNode<CacheEntry> node = _cacheLru.AddFirst(entry);
            _cache[entry.Key] = node;
        }
    }

    /// <summary>
    /// TTL negativo RFC 2308: mínimo entre el TTL del SOA de autoridad y
    /// su campo MINIMUM, acotado por opciones. Sin SOA, el valor corto
    /// configurado (0 = no cachear).
    /// </summary>
    private uint NegativeTtl(DnsRecord[] authority)
    {
        foreach (DnsRecord record in authority)
        {
            if (record.Type != TypeSoa)
                continue;

            // RDATA normalizado: MNAME, RNAME, serial/refresh/retry/
            // expire/minimum (5 × u32). El MINIMUM es el último u32.
            if (record.Rdata.Length < 20)
                continue;

            uint minimum = ReadU32(record.Rdata, record.Rdata.Length - 4);
            uint ttl = Math.Min(record.Ttl, minimum);
            return Math.Min(ttl, _maxNegativeCacheTtl);
        }

        return Math.Min(_negativeWithoutSoa, _maxNegativeCacheTtl);
    }

    private static DnsRecord[] CapTtls(DnsRecord[] records, uint cap) =>
        records.Select(r => r.Ttl > cap ? r with { Ttl = cap } : r)
            .ToArray();

    // ---- Anti-flood y logs muestreados -----------------------------------------

    private bool IsAllowedClient(IPAddress client)
    {
        if (_allowedNetwork is not { } network)
            return true;
        if (client.Equals(_listenAddress))
            return true;
        if (client.AddressFamily != AddressFamily.InterNetwork)
            return false;
        uint ip = ToUInt32(client);
        return (ip & _allowedMask) == network
            && ip != network
            && ip != (network | ~_allowedMask);
    }

    private static uint ToUInt32(IPAddress address)
    {
        byte[] b = address.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private bool IsWithinRateLimit(IPAddress client)
    {
        if (_maxQueriesPerSecondPerClient == 0
            && _maxQueriesPerSecondGlobal == 0)
            return true;

        DateTimeOffset now = _time.GetUtcNow();
        lock (_rateGate)
        {
            if (_maxQueriesPerSecondGlobal > 0)
            {
                if (_globalRateWindow is null
                    || now - _globalRateWindow.WindowStart
                        >= TimeSpan.FromSeconds(1))
                {
                    _globalRateWindow = new RateWindow(now, 1);
                }
                else if (++_globalRateWindow.Count
                         > _maxQueriesPerSecondGlobal)
                {
                    return false;
                }
            }

            if (_maxQueriesPerSecondPerClient == 0)
                return true;

            if (!_rateWindows.TryGetValue(client, out RateWindow? window)
                || now - window.WindowStart >= TimeSpan.FromSeconds(1))
            {
                if (!_rateWindows.ContainsKey(client)
                    && _rateWindows.Count >= 4096)
                {
                    // Cota dura: podar ventanas viejas y, si aun asi
                    // esta lleno (spoof de IPs frescas), expulsar la
                    // mas antigua en vez de crecer sin limite o
                    // escanear el diccionario en cada consulta.
                    var stale = _rateWindows
                        .Where(kv => now - kv.Value.WindowStart
                                     > TimeSpan.FromSeconds(2))
                        .Select(kv => kv.Key).ToList();
                    foreach (IPAddress ip in stale)
                        _rateWindows.Remove(ip);
                    while (_rateWindows.Count >= 4096)
                    {
                        IPAddress oldest = _rateWindows
                            .MinBy(kv => kv.Value.WindowStart).Key;
                        _rateWindows.Remove(oldest);
                    }
                }
                _rateWindows[client] = new RateWindow(now, 1);
                return true;
            }

            window.Count++;
            return window.Count <= _maxQueriesPerSecondPerClient;
        }
    }

    /// <summary>
    /// Dominios de sonda de conectividad de los SO clientes
    /// (generate_204 de Android, captive de Apple, NCSI de Windows).
    /// Exentos de la blocklist: bloquearlos no quita publicidad, solo
    /// hace que el cliente declare la red sin internet. El nombre ya
    /// viene en minúsculas del parser.
    /// </summary>
    internal static bool IsConnectivityProbeDomain(string name) =>
        name is "connectivitycheck.gstatic.com"
            or "connectivitycheck.android.com"
            or "clients3.google.com"
            or "captive.apple.com"
            or "www.msftconnecttest.com"
            or "www.msftncsi.com";

    private void LogBlockedThrottled(ParsedQuery query, IPEndPoint client)
    {
        if (_log is null)
            return;

        string? line = null;
        lock (_logGate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now - _lastBlockedLog >= _blockedLogMinInterval)
            {
                long suppressed = _suppressedBlockedLogs;
                _suppressedBlockedLogs = 0;
                _lastBlockedLog = now;
                line =
                    $"DNS bloqueado: {query.Name} " +
                    $"({TypeName(query.Type)}) para {client.Address}" +
                    (suppressed > 0
                        ? $" (+{suppressed} bloqueos más sin registrar)"
                        : "") + ".";
            }
            else
            {
                _suppressedBlockedLogs++;
            }
        }

        if (line is not null)
            _log.Info(line);
    }

    private void LogErrorThrottled(string message)
    {
        if (_log is null)
            return;

        string? line = null;
        lock (_logGate)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (now - _lastErrorLog >= ErrorLogMinInterval)
            {
                long suppressed = _suppressedErrorLogs;
                _suppressedErrorLogs = 0;
                _lastErrorLog = now;
                line = message
                       + (suppressed > 0
                           ? $" (+{suppressed} errores DNS más sin registrar)"
                           : "");
            }
            else
            {
                _suppressedErrorLogs++;
            }
        }

        if (line is not null)
            _log.Warn(line);
    }

    private static string TypeName(ushort type) => type switch
    {
        TypeA => "A",
        TypeNs => "NS",
        TypeCname => "CNAME",
        TypeSoa => "SOA",
        TypePtr => "PTR",
        TypeMx => "MX",
        TypeTxt => "TXT",
        TypeAaaa => "AAAA",
        TypeSrv => "SRV",
        64 => "SVCB",
        65 => "HTTPS",
        TypeAny => "ANY",
        _ => $"TYPE{type}",
    };

    /// <summary>
    /// En Windows, un ICMP "puerto inalcanzable" sobre un socket UDP puede
    /// hacer que el siguiente Receive lance ConnectionReset y tumbe el
    /// bucle; SIO_UDP_CONNRESET lo desactiva. Best-effort.
    /// </summary>
    private static void DisableUdpConnectionReset(UdpClient udp)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            const int SioUdpConnReset = -1744830452;
            udp.Client.IOControl(
                (IOControlCode)SioUdpConnReset,
                new byte[] { 0, 0, 0, 0 }, null);
        }
        catch
        {
            // Si no se puede, el bucle ya captura SocketException.
        }
    }

    // ---- Parseo de consultas ---------------------------------------------------

    private sealed record ParsedQuery(
        ushort Id,
        int Opcode,
        bool RecursionDesired,
        bool CheckingDisabled,
        string Name,
        ushort Type,
        ushort Class,
        byte[] RawQuestionName,
        bool HasEdns,
        bool DnssecOk,
        int UdpLimit);

    /// <summary>
    /// Parsea y valida una consulta. Null si es inválida: entonces
    /// <paramref name="errorRcode"/> dice qué responder (FORMERR/NOTIMP)
    /// o <paramref name="dropSilently"/> pide descartar sin responder
    /// (paquete demasiado corto o que ya es una respuesta).
    /// </summary>
    private static ParsedQuery? ParseQuery(
        byte[] packet, out int errorRcode, out bool dropSilently)
    {
        errorRcode = RcodeFormErr;
        dropSilently = false;

        if (packet.Length < 12)
        {
            dropSilently = true;
            return null;
        }

        int id = ReadU16(packet, 0);
        int flags = ReadU16(packet, 2);
        if ((flags & 0x8000) != 0)
        {
            dropSilently = true; // Es una respuesta, no una consulta.
            return null;
        }

        int opcode = (flags >> 11) & 0x0F;
        if (opcode != 0)
        {
            errorRcode = RcodeNotImp;
            return null;
        }

        int questions = ReadU16(packet, 4);
        if (questions != 1)
            return null; // QDCOUNT raro: FORMERR sin pregunta.

        int offset = 12;
        int nameStart = offset;
        if (!TryReadQueryName(packet, ref offset, out string name))
            return null;

        if (offset + 4 > packet.Length)
            return null;

        byte[] rawName = packet[nameStart..offset];
        ushort type = (ushort)ReadU16(packet, offset);
        ushort qclass = (ushort)ReadU16(packet, offset + 2);
        offset += 4;

        if (qclass is not (ClassIn or ClassAny))
        {
            errorRcode = RcodeRefused;
            return null;
        }

        // Secciones extra: normalmente solo un OPT en adicionales. Se
        // recorren para detectar EDNS (tamaño UDP y DO) y validar que el
        // paquete no está truncado; cualquier inconsistencia = FORMERR.
        int answers = ReadU16(packet, 6);
        int authority = ReadU16(packet, 8);
        int additional = ReadU16(packet, 10);

        bool hasEdns = false;
        bool dnssecOk = false;
        int udpLimit = 512;

        for (int section = 0; section < 3; section++)
        {
            int count = section switch
            {
                0 => answers,
                1 => authority,
                _ => additional,
            };

            for (int i = 0; i < count; i++)
            {
                if (!TrySkipRecord(
                        packet, ref offset,
                        out ushort recordType, out ushort recordClass,
                        out uint recordTtl))
                {
                    return null;
                }

                if (section == 2 && recordType == TypeOpt)
                {
                    if (hasEdns)
                        return null; // Dos OPT: FORMERR.

                    hasEdns = true;
                    int version = (int)((recordTtl >> 16) & 0xFF);
                    if (version > 0)
                    {
                        // BADVERS se construye en BuildHeaderOnlyResponse
                        // vía errorRcode especial... ver nota abajo.
                        errorRcode = -1;
                        return null;
                    }

                    dnssecOk = (recordTtl & 0x8000) != 0;
                    udpLimit = Math.Clamp((int)recordClass, 512, OurEdnsUdpSize);
                }
            }
        }

        return new ParsedQuery(
            (ushort)id,
            opcode,
            RecursionDesired: (flags & 0x0100) != 0,
            CheckingDisabled: (flags & 0x0010) != 0,
            name,
            type,
            qclass,
            rawName,
            hasEdns,
            dnssecOk,
            udpLimit);
    }

    /// <summary>
    /// Nombre de pregunta: etiquetas sin compresión (un puntero aquí es
    /// malformado), caracteres LDH/guión bajo/asterisco. Devuelve el
    /// nombre en minúsculas sin punto final ("" para la raíz).
    /// </summary>
    private static bool TryReadQueryName(
        byte[] packet, ref int offset, out string name)
    {
        name = "";
        var labels = new List<string>();
        int totalLength = 0;

        while (true)
        {
            if (offset >= packet.Length)
                return false;

            int length = packet[offset];
            if (length == 0)
            {
                offset++;
                break;
            }

            // Punteros y tipos de etiqueta reservados: no en preguntas.
            if ((length & 0xC0) != 0 || length > 63)
                return false;

            if (offset + 1 + length > packet.Length)
                return false;

            totalLength += length + 1;
            if (totalLength > 255)
                return false;

            for (int i = 0; i < length; i++)
            {
                byte b = packet[offset + 1 + i];
                bool ok = b is >= (byte)'a' and <= (byte)'z'
                    or >= (byte)'A' and <= (byte)'Z'
                    or >= (byte)'0' and <= (byte)'9'
                    or (byte)'-' or (byte)'_' or (byte)'*';
                if (!ok)
                    return false;
            }

            labels.Add(Encoding.ASCII
                .GetString(packet, offset + 1, length)
                .ToLowerInvariant());
            offset += 1 + length;
        }

        name = string.Join(".", labels);
        return true;
    }

    // ---- Parseo de respuestas (para caché) --------------------------------------

    private sealed record DnsRecord(
        string Name, ushort Type, ushort Class, uint Ttl, byte[] Rdata);

    private readonly record struct CacheKey(
        string Name, ushort Type, ushort Class);

    private sealed record CacheEntry(
        CacheKey Key,
        int Rcode,
        bool Authoritative,
        bool AuthenticatedData,
        bool IsNegative,
        DnsRecord[] Answers,
        DnsRecord[] Authority,
        DnsRecord[] Additional,
        DateTimeOffset StoredAtUtc,
        DateTimeOffset ExpiresAtUtc);

    private sealed class RateWindow(DateTimeOffset start, int count)
    {
        public DateTimeOffset WindowStart { get; } = start;
        public int Count { get; set; } = count;
    }

    private static bool TryParseResponseRecords(
        byte[] packet,
        out DnsRecord[] answers,
        out DnsRecord[] authority,
        out DnsRecord[] additional)
    {
        answers = Array.Empty<DnsRecord>();
        authority = Array.Empty<DnsRecord>();
        additional = Array.Empty<DnsRecord>();

        if (packet.Length < 12 || ReadU16(packet, 4) != 1)
            return false;

        int offset = 12;
        if (!TryReadName(packet, ref offset, out _)
            || offset + 4 > packet.Length)
        {
            return false;
        }

        offset += 4;

        return TryParseSection(packet, ref offset, ReadU16(packet, 6),
                   out answers)
               && TryParseSection(packet, ref offset, ReadU16(packet, 8),
                   out authority)
               && TryParseSection(packet, ref offset, ReadU16(packet, 10),
                   out additional, skipOpt: true);
    }

    private static bool TryParseSection(
        byte[] packet, ref int offset, int count,
        out DnsRecord[] records, bool skipOpt = false)
    {
        var list = new List<DnsRecord>(Math.Min(count, 256));
        records = Array.Empty<DnsRecord>();

        for (int i = 0; i < count; i++)
        {
            if (!TryReadName(packet, ref offset, out string name)
                || offset + 10 > packet.Length)
            {
                return false;
            }

            ushort type = (ushort)ReadU16(packet, offset);
            ushort rclass = (ushort)ReadU16(packet, offset + 2);
            uint ttl = ReadU32(packet, offset + 4);
            int rdLength = ReadU16(packet, offset + 8);
            int rdataOffset = offset + 10;
            if (rdataOffset + rdLength > packet.Length)
                return false;

            offset = rdataOffset + rdLength;

            if (skipOpt && type == TypeOpt)
                continue;

            if (!TryNormalizeRdata(
                    packet, rdataOffset, rdLength, type, out byte[] rdata))
            {
                return false;
            }

            // Validaciones mínimas de cordura por tipo conocido.
            if ((type == TypeA && rdata.Length != 4)
                || (type == TypeAaaa && rdata.Length != 16))
            {
                return false;
            }

            list.Add(new DnsRecord(name, type, rclass, ttl, rdata));
        }

        records = list.ToArray();
        return true;
    }

    /// <summary>
    /// Deja el RDATA listo para re-servir en otro paquete: en los tipos
    /// con nombres conocidos los descomprime y re-codifica; el resto se
    /// copia opaco. False si el RDATA no encaja con su tipo (no cachear).
    /// </summary>
    private static bool TryNormalizeRdata(
        byte[] packet, int offset, int length, ushort type,
        out byte[] rdata)
    {
        rdata = Array.Empty<byte>();
        int end = offset + length;

        // Tipos cuyo RDATA es (prefijo fijo opcional +) nombres.
        // (bytes de prefijo, nº de nombres, bytes finales fijos)
        (int Prefix, int Names, int Suffix)? shape = type switch
        {
            TypeNs or TypeCname or TypePtr or 39 => (0, 1, 0), // + DNAME
            TypeMx or 36 or 18 or 21 => (2, 1, 0),             // MX KX AFSDB RT
            TypeSrv => (6, 1, 0),
            TypeSoa => (0, 2, 20),
            14 or 17 => (0, 2, 0),                             // MINFO, RP
            _ => null,
        };

        if (type == 35) // NAPTR: u16 u16, 3 cadenas, nombre
        {
            int cursor = offset;
            if (cursor + 4 > end)
                return false;
            cursor += 4;
            for (int i = 0; i < 3; i++)
            {
                if (cursor >= end || cursor + 1 + packet[cursor] > end)
                    return false;
                cursor += 1 + packet[cursor];
            }

            return TryReencodeNames(
                packet, offset, cursor, end, names: 1, suffix: 0,
                out rdata);
        }

        if (shape is null)
        {
            rdata = packet[offset..end];
            return true;
        }

        (int prefix, int names, int suffix) = shape.Value;
        if (offset + prefix > end)
            return false;

        return TryReencodeNames(
            packet, offset, offset + prefix, end, names, suffix, out rdata);
    }

    private static bool TryReencodeNames(
        byte[] packet, int rdataStart, int namesStart, int rdataEnd,
        int names, int suffix, out byte[] rdata)
    {
        rdata = Array.Empty<byte>();
        using var stream = new MemoryStream();
        stream.Write(packet, rdataStart, namesStart - rdataStart);

        int cursor = namesStart;
        for (int i = 0; i < names; i++)
        {
            if (!TryReadName(packet, ref cursor, out string name))
                return false;
            WriteName(stream, name);
        }

        if (cursor + suffix != rdataEnd)
            return false;

        stream.Write(packet, cursor, suffix);
        rdata = stream.ToArray();
        return true;
    }

    /// <summary>
    /// Lee un nombre siguiendo punteros de compresión, con límites anti
    /// bucle (saltos y offsets visitados). Devuelve minúsculas sin punto
    /// final; nextOffset queda tras el nombre en su posición original.
    /// </summary>
    private static bool TryReadName(
        byte[] packet, ref int offset, out string name)
    {
        name = "";
        var labels = new List<string>();
        var visitedPointers = new HashSet<int>();
        int cursor = offset;
        int nextOffset = -1;
        int totalLength = 0;

        while (true)
        {
            if (cursor >= packet.Length)
                return false;

            int length = packet[cursor];
            if (length == 0)
            {
                cursor++;
                break;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (cursor + 1 >= packet.Length)
                    return false;

                int pointer = ((length & 0x3F) << 8) | packet[cursor + 1];
                if (pointer >= packet.Length
                    || !visitedPointers.Add(pointer)
                    || visitedPointers.Count > 16)
                {
                    return false;
                }

                if (nextOffset < 0)
                    nextOffset = cursor + 2;
                cursor = pointer;
                continue;
            }

            if ((length & 0xC0) != 0 || length > 63
                || cursor + 1 + length > packet.Length)
            {
                return false;
            }

            totalLength += length + 1;
            if (totalLength > 255)
                return false;

            // En respuestas se es más permisivo que en preguntas, pero un
            // punto o control dentro de una etiqueta rompería el nombre
            // reconstruido: no cachear eso.
            for (int i = 0; i < length; i++)
            {
                byte b = packet[cursor + 1 + i];
                if (b < 0x21 || b > 0x7E || b == (byte)'.')
                    return false;
            }

            labels.Add(Encoding.ASCII
                .GetString(packet, cursor + 1, length)
                .ToLowerInvariant());
            cursor += 1 + length;
        }

        offset = nextOffset >= 0 ? nextOffset : cursor;
        name = string.Join(".", labels);
        return true;
    }

    private static bool TrySkipRecord(
        byte[] packet, ref int offset,
        out ushort type, out ushort rclass, out uint ttl)
    {
        type = 0;
        rclass = 0;
        ttl = 0;

        if (!TryReadName(packet, ref offset, out _)
            || offset + 10 > packet.Length)
        {
            return false;
        }

        type = (ushort)ReadU16(packet, offset);
        rclass = (ushort)ReadU16(packet, offset + 2);
        ttl = ReadU32(packet, offset + 4);
        int rdLength = ReadU16(packet, offset + 8);
        offset += 10 + rdLength;
        return offset <= packet.Length;
    }

    // ---- Construcción de respuestas ----------------------------------------------

    /// <summary>
    /// Respuesta de solo cabecera (FORMERR/NOTIMP/REFUSED/BADVERS).
    /// errorRcode -1 = BADVERS (EDNS versión no soportada, RFC 6891):
    /// rcode extendido 16 en un OPT.
    /// </summary>
    private static byte[] BuildHeaderOnlyResponse(
        byte[] packet, int errorRcode)
    {
        int id = ReadU16(packet, 0);
        int flags = ReadU16(packet, 2);
        bool badVers = errorRcode < 0;

        using var stream = new MemoryStream();
        WriteU16(stream, (ushort)id);
        int responseFlags = 0x8000                       // QR
                            | (flags & 0x7800)           // opcode
                            | (flags & 0x0100)           // RD
                            | 0x0080                     // RA
                            | (badVers ? 0 : errorRcode & 0x000F);
        WriteU16(stream, (ushort)responseFlags);
        WriteU16(stream, 0);                             // QDCOUNT
        WriteU16(stream, 0);                             // ANCOUNT
        WriteU16(stream, 0);                             // NSCOUNT
        WriteU16(stream, (ushort)(badVers ? 1 : 0));     // ARCOUNT
        if (badVers)
        {
            stream.WriteByte(0);                         // nombre raíz
            WriteU16(stream, TypeOpt);
            WriteU16(stream, OurEdnsUdpSize);
            WriteU32(stream, 16u << 24);                 // BADVERS, versión 0
            WriteU16(stream, 0);
        }

        return stream.ToArray();
    }

    private static byte[] BuildResponse(
        ParsedQuery query, int rcode,
        IReadOnlyList<DnsRecord> answers,
        IReadOnlyList<DnsRecord> authority,
        IReadOnlyList<DnsRecord> additional,
        bool authoritative, bool authenticatedData, int udpLimit,
        bool forceTruncated = false)
    {
        byte[] Build(bool truncated)
        {
            using var stream = new MemoryStream();
            WriteU16(stream, query.Id);
            int flags = 0x8000                           // QR
                        | (query.Opcode << 11)
                        | (authoritative ? 0x0400 : 0)   // AA
                        | (truncated ? 0x0200 : 0)       // TC
                        | (query.RecursionDesired ? 0x0100 : 0)
                        | 0x0080                         // RA
                        | (authenticatedData ? 0x0020 : 0)
                        | (query.CheckingDisabled ? 0x0010 : 0)
                        | (rcode & 0x000F);
            WriteU16(stream, (ushort)flags);
            WriteU16(stream, 1);
            WriteU16(stream, (ushort)(truncated ? 0 : answers.Count));
            WriteU16(stream, (ushort)(truncated ? 0 : authority.Count));
            WriteU16(stream, (ushort)(
                (truncated ? 0 : additional.Count)
                + (query.HasEdns ? 1 : 0)));

            // Pregunta tal cual la envió el cliente (conserva mayúsculas).
            stream.Write(query.RawQuestionName, 0,
                query.RawQuestionName.Length);
            WriteU16(stream, query.Type);
            WriteU16(stream, query.Class);

            if (!truncated)
            {
                foreach (DnsRecord record in answers)
                    WriteRecord(stream, query, record);
                foreach (DnsRecord record in authority)
                    WriteRecord(stream, query, record);
                foreach (DnsRecord record in additional)
                    WriteRecord(stream, query, record);
            }

            if (query.HasEdns)
            {
                stream.WriteByte(0);
                WriteU16(stream, TypeOpt);
                WriteU16(stream, OurEdnsUdpSize);
                WriteU32(stream, query.DnssecOk ? 0x8000u : 0u);
                WriteU16(stream, 0);
            }

            return stream.ToArray();
        }

        byte[] response = Build(forceTruncated);
        if (!forceTruncated && response.Length > udpLimit)
            response = Build(truncated: true);
        return response;
    }

    private static void WriteRecord(
        Stream stream, ParsedQuery query, DnsRecord record)
    {
        if (string.Equals(
                record.Name, query.Name, StringComparison.Ordinal))
        {
            // Puntero de compresión a la pregunta (offset 12).
            WriteU16(stream, 0xC00C);
        }
        else
        {
            WriteName(stream, record.Name);
        }

        WriteU16(stream, record.Type);
        WriteU16(stream, record.Class);
        WriteU32(stream, record.Ttl);
        WriteU16(stream, (ushort)record.Rdata.Length);
        stream.Write(record.Rdata, 0, record.Rdata.Length);
    }

    private static void WriteName(Stream stream, string name)
    {
        if (name.Length == 0)
        {
            stream.WriteByte(0);
            return;
        }

        foreach (string label in name.Split('.'))
        {
            byte[] bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        stream.WriteByte(0);
    }

    private static int ReadU16(byte[] packet, int offset) =>
        (packet[offset] << 8) | packet[offset + 1];

    private static uint ReadU32(byte[] packet, int offset) =>
        ((uint)packet[offset] << 24)
        | ((uint)packet[offset + 1] << 16)
        | ((uint)packet[offset + 2] << 8)
        | packet[offset + 3];

    private static void WriteU16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteU32(Stream stream, uint value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }
}

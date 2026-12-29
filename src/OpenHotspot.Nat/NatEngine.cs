// OpenHotspot.Nat — motor NAT (NAPT IPv4) puro en modo usuario (T009).
//
// Contrato de este escalon: entra un paquete IPv4 completo (sin trama
// Ethernet; la cabecera L2 la pone quien integra captura/inyeccion) y
// sale el paquete traducido listo para inyectar, o un descarte con
// motivo. Sin sockets, sin driver, sin reloj real obligatorio: el
// tiempo entra por un delegado inyectable, asi los timeouts se prueban
// con reloj falso y el motor es determinista.
//
// Decisiones de diseno (detalle en docs/NAT.md):
//  - Mapeo endpoint-independent (RFC 4787 REQ-1): un mismo endpoint
//    interno (IP:puerto, protocolo) reusa siempre el mismo puerto
//    externo sea cual sea el destino. Es lo que los juegos y la Xbox
//    necesitan para reportar NAT abierta/moderada en vez de estricta.
//  - Filtrado dependiente de direccion (address-dependent): entra
//    trafico de cualquier puerto de una IP a la que el cliente ya
//    envio algo por ese mapeo; de IPs nunca contactadas, no. UPnP
//    (fase siguiente) abrira mapeos explicitos que saltan este filtro.
//  - Puerto externo: se intenta preservar el puerto interno
//    (RFC 4787 REQ-2); si esta ocupado, se asigna del rango efimero
//    configurado con un cursor secuencial (sin colisiones, nunca se
//    reusa un puerto vivo para otro mapeo del mismo protocolo).
//  - Hairpinning (RFC 4787 REQ-9): un cliente que envia a la IP
//    externa:puerto mapeado de otro cliente (o de si mismo) recibe el
//    paquete traducido de vuelta hacia la red interna.
//  - Fragmentos IP: se descartan y se cuentan. Reensamblar en el NAT
//    es superficie de ataque y de bugs; el trafico real de clientes
//    (TCP con MSS, UDP de juegos/DNS) no fragmenta en la LAN. Si un
//    dia hace falta, se implementa con tests propios.
//  - ICMP: solo echo request/reply (el identificador hace de puerto).
//    Otros tipos (destination unreachable, time exceeded...) se
//    descartan contados en este escalon; traducir el paquete embebido
//    es trabajo posterior con sus tests.
//  - TTL: se decrementa como en cualquier router; TTL <= 1 se descarta.
//  - Checksums IP y TCP/UDP/ICMP se recalculan siempre completos.
//    UDP con checksum 0 a la entrada se acepta (valido en IPv4) y a la
//    salida siempre sale con checksum calculado (0 calculado -> 0xFFFF).

using System.Net;

namespace OpenHotspot.Nat;

/// <summary>Motivo por el que un paquete no se tradujo.</summary>
public enum NatDropReason
{
    None = 0,
    /// <summary>Paquete truncado o cabeceras incoherentes.</summary>
    Malformed,
    /// <summary>No es IPv4 (version distinta de 4).</summary>
    NotIpv4,
    /// <summary>Fragmento IP (MF o offset != 0): descarte documentado.</summary>
    Fragmented,
    /// <summary>Protocolo distinto de TCP/UDP/ICMP.</summary>
    UnsupportedProtocol,
    /// <summary>Tipo ICMP distinto de echo request/reply.</summary>
    UnsupportedIcmpType,
    /// <summary>Checksum de cabecera IP incorrecto.</summary>
    BadIpChecksum,
    /// <summary>TTL agotado (<= 1 al atravesar el NAT).</summary>
    TtlExpired,
    /// <summary>Entrada sin mapeo vivo (o filtrada): nadie lo pidio.</summary>
    NoMapping,
    /// <summary>Tabla de mapeos llena o sin puertos externos libres.</summary>
    TableFull,
    /// <summary>Salida cuya IP origen no es de la red interna.</summary>
    SourceNotInternal,
    /// <summary>Checksum TCP/UDP/ICMP incorrecto.</summary>
    BadTransportChecksum,
}

/// <summary>Resultado de traducir un paquete.</summary>
public readonly struct NatResult
{
    public bool Translated { get; private init; }
    /// <summary>Paquete IPv4 traducido (copia nueva), o null si descarte.</summary>
    public byte[]? Packet { get; private init; }
    public NatDropReason DropReason { get; private init; }
    /// <summary>
    /// True si es hairpinning: el paquete saliente iba dirigido a un
    /// mapeo propio y debe inyectarse de vuelta hacia la red interna,
    /// no hacia upstream.
    /// </summary>
    public bool Hairpin { get; private init; }

    internal static NatResult Ok(byte[] packet, bool hairpin = false) =>
        new() { Translated = true, Packet = packet, Hairpin = hairpin };

    internal static NatResult Drop(NatDropReason reason) =>
        new() { Translated = false, DropReason = reason };
}

/// <summary>Configuracion del motor. Valores por defecto segun RFC 4787/5382/5508.</summary>
public sealed class NatOptions
{
    /// <summary>IP externa (upstream) a la que se traduce. Obligatoria.</summary>
    public required IPAddress ExternalAddress { get; init; }

    /// <summary>
    /// Red interna en formato CIDR ("192.168.138.0/24"). Si se define,
    /// la salida con IP origen fuera de la red se descarta. Null = no
    /// comprobar (util en tests y si quien integra ya filtra).
    /// </summary>
    public string? InternalNetworkCidr { get; init; }

    /// <summary>Rango de puertos externos asignables (inclusivo).</summary>
    public ushort PortRangeStart { get; init; } = 49152;
    public ushort PortRangeEnd { get; init; } = 65535;

    /// <summary>
    /// Intentar preservar el puerto interno como externo (RFC 4787
    /// REQ-2, defecto). La integracion captura/inyeccion lo apaga y
    /// usa un rango dedicado por debajo del efimero de Windows
    /// (32768-49151): asi el driver puede consumir en el upstream
    /// solo las respuestas dirigidas a ese rango sin tocar el
    /// trafico propio del PC, cuyos puertos efimeros son >= 49152.
    /// Con esto apagado, TODO puerto externo sale del rango.
    /// </summary>
    public bool PreserveExternalPort { get; init; } = true;

    /// <summary>
    /// MSS TCP maximo a anunciar (clamp en SYN y SYN-ACK). Null = no
    /// tocar. Quien integra lo fija a MTU_upstream - 40 si el
    /// upstream tiene MTU menor que 1500 (p. ej. PPPoE 1492), para
    /// que el servidor no mande segmentos que haya que fragmentar.
    /// </summary>
    public ushort? MaxTcpMss { get; init; }

    /// <summary>Maximo de mapeos vivos simultaneos.</summary>
    public int MaxMappings { get; init; } = 16384;

    /// <summary>
    /// Maximo de mapeos vivos por IP interna. Sin cuota, un cliente
    /// variando su puerto origen ocupa toda la tabla y denega NAT a
    /// los demas. 2048 es de sobra para telefono/Xbox/PC domestico.
    /// </summary>
    public int MaxMappingsPerClient { get; init; } = 2048;

    /// <summary>
    /// Maximo de IPs remotas recordadas por mapeo para el filtrado
    /// dependiente de direccion (FIFO). Sin cota, enviar desde un
    /// puerto a millones de destinos hacia crecer la memoria sin
    /// limite mientras el mapeo se refrescaba.
    /// </summary>
    public int MaxContactedIpsPerMapping { get; init; } = 256;

    /// <summary>
    /// Timeout UDP: RFC 4787 REQ-5 exige >= 120 s; usamos 300 s, como
    /// la mayoria de NAT domesticos. Con 120 s, una sesion UDP de
    /// validacion/Teredo/QUIC de un telefono en reposo expiraba entre
    /// sondas y el entrante posterior se descartaba sin mapeo, lo que
    /// encaja con el ciclo de desconexion de ~2:16 observado en
    /// hardware (2026-12-28): trafico congelado y descartes NAT al
    /// expirar los mapeos creados al asociarse.
    /// </summary>
    public TimeSpan UdpTimeout { get; init; } = TimeSpan.FromSeconds(300);

    /// <summary>Timeout ICMP echo: RFC 5508 recomienda 60 s.</summary>
    public TimeSpan IcmpTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>TCP establecido: RFC 5382 REQ-5 exige >= 2 h 4 min; usamos 2 h.</summary>
    public TimeSpan TcpEstablishedTimeout { get; init; } = TimeSpan.FromHours(2);

    /// <summary>TCP transitorio (SYN sin completar, FIN/RST): RFC 5382, >= 4 min para SYN.</summary>
    public TimeSpan TcpTransitoryTimeout { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>Tras RST o FIN de ambos lados, el mapeo muere pronto.</summary>
    public TimeSpan TcpClosingTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Contadores acumulados del motor (foto en el momento de leer).</summary>
public sealed class NatStatistics
{
    public long MappingsCreated { get; internal set; }
    public long MappingsExpired { get; internal set; }
    public long PacketsOutTranslated { get; internal set; }
    public long PacketsInTranslated { get; internal set; }
    public long HairpinPackets { get; internal set; }
    public int ActiveMappings { get; internal set; }
    private readonly Dictionary<NatDropReason, long> _drops = new();
    public IReadOnlyDictionary<NatDropReason, long> Drops => _drops;
    internal void CountDrop(NatDropReason reason) =>
        _drops[reason] = _drops.TryGetValue(reason, out var n) ? n + 1 : 1;
    public long TotalDrops => _drops.Values.Sum();

    /// <summary>Copia independiente: leerla fuera del lock es seguro.</summary>
    internal NatStatistics Snapshot(int activeMappings)
    {
        var copy = new NatStatistics
        {
            MappingsCreated = MappingsCreated,
            MappingsExpired = MappingsExpired,
            PacketsOutTranslated = PacketsOutTranslated,
            PacketsInTranslated = PacketsInTranslated,
            HairpinPackets = HairpinPackets,
            ActiveMappings = activeMappings,
        };
        foreach (var pair in _drops)
            copy._drops[pair.Key] = pair.Value;
        return copy;
    }
}

/// <summary>Protocolo de un mapeo explicito (UPnP).</summary>
public enum NatMappingProtocol
{
    Tcp = 6,
    Udp = 17,
}

/// <summary>Resultado de pedir un mapeo explicito al motor.</summary>
public enum NatExplicitMappingResult
{
    /// <summary>Mapeo creado o renovado.</summary>
    Ok,
    /// <summary>El puerto externo pedido lo usa otro endpoint interno.</summary>
    Conflict,
    /// <summary>Tabla llena o sin puertos libres para asignar.</summary>
    TableFull,
    /// <summary>Argumentos invalidos (puerto 0 interno, IP no interna...).</summary>
    Invalid,
}

/// <summary>
/// Foto de un mapeo explicito (UPnP) vivo, para listar y para que quien
/// integra sepa que rango de puertos debe consumir el driver.
/// </summary>
public sealed record NatExplicitMapping(
    NatMappingProtocol Protocol,
    IPAddress InternalAddress,
    ushort InternalPort,
    ushort ExternalPort,
    string Description,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Motor NAPT IPv4. Seguro entre hilos (un lock interno; la ruta
/// caliente de integracion puede serializar por su cuenta si quiere).
/// </summary>
public sealed class NatEngine
{
    private const byte ProtoIcmp = 1;
    private const byte ProtoTcp = 6;
    private const byte ProtoUdp = 17;

    private readonly NatOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly uint _externalIp;
    private readonly uint _internalNetwork;
    private readonly uint _internalMask;
    private readonly bool _checkInternalSource;
    private readonly object _gate = new();
    private readonly NatStatistics _stats = new();

    // Clave de mapeo saliente: endpoint-independent.
    private readonly Dictionary<(byte Proto, uint Ip, ushort Port), Mapping> _byInternal = new();
    // Busqueda de entrada: puerto externo por protocolo.
    private readonly Dictionary<(byte Proto, ushort Port), Mapping> _byExternal = new();
    private readonly Dictionary<uint, int> _mappingsPerClient = new();
    private ushort _portCursor;
    private DateTimeOffset _nextExpiry = DateTimeOffset.MaxValue;

    private sealed class Mapping
    {
        public required byte Proto;
        public required uint InternalIp;
        public required ushort InternalPort;
        public required ushort ExternalPort;
        public DateTimeOffset ExpiresAt;
        // Mapeo explicito (UPnP): salta el filtrado dependiente de
        // direccion y su vida la manda el lease, no el trafico (ni lo
        // acorta un FIN/RST ni lo alarga el uso; renovar es volver a
        // pedirlo). ExpiresAt guarda el fin del lease en ese caso.
        public bool Explicit;
        public string Description = "";
        // IPs remotas contactadas (filtrado dependiente de direccion),
        // con orden FIFO para acotar el conjunto.
        public readonly HashSet<uint> ContactedIps = new();
        public readonly Queue<uint> ContactedOrder = new();
        // Estado TCP minimo para timeouts.
        public bool TcpSynSeen;
        public bool TcpEstablished;
        public bool TcpFinOut;
        public bool TcpFinIn;
    }

    public NatEngine(NatOptions options, Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _externalIp = ToUInt(options.ExternalAddress);
        _portCursor = options.PortRangeStart;
        if (options.InternalNetworkCidr is { } cidr)
        {
            var parts = cidr.Split('/');
            if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var net)
                || !int.TryParse(parts[1], out var bits) || bits is < 0 or > 32)
                throw new ArgumentException($"CIDR invalido: {cidr}", nameof(options));
            _internalMask = bits == 0 ? 0u : 0xFFFFFFFFu << (32 - bits);
            _internalNetwork = ToUInt(net) & _internalMask;
            _checkInternalSource = true;
        }
    }

    public NatStatistics Statistics
    {
        get
        {
            lock (_gate)
                return _stats.Snapshot(_byInternal.Count);
        }
    }

    /// <summary>Expira mapeos vencidos segun el reloj. Devuelve cuantos.</summary>
    public int ExpireMappings()
    {
        lock (_gate) return ExpireLocked(_clock());
    }

    /// <summary>
    /// Crea o renueva un mapeo explicito (UPnP AddPortMapping): el
    /// endpoint interno queda alcanzable desde cualquier IP externa en
    /// <paramref name="externalPort"/> (0 = asignar uno libre, primero
    /// se intenta el interno si esta en el rango asignable) durante
    /// <paramref name="lease"/>. Si el endpoint ya tenia mapeo dinamico
    /// con otro puerto externo, se mueve al pedido (el trafico saliente
    /// pasa a usar el explicito: mismo endpoint, mismo puerto, que es
    /// lo que la Xbox espera). Conflicto si otro endpoint vivo usa el
    /// puerto externo pedido con el mismo protocolo.
    /// </summary>
    public NatExplicitMappingResult AddExplicitMapping(
        NatMappingProtocol protocol,
        IPAddress internalAddress,
        ushort internalPort,
        ushort externalPort,
        TimeSpan lease,
        string description,
        out ushort assignedExternalPort)
    {
        assignedExternalPort = 0;
        if (internalPort == 0 || lease <= TimeSpan.Zero
            || internalAddress.AddressFamily
                != System.Net.Sockets.AddressFamily.InterNetwork)
            return NatExplicitMappingResult.Invalid;
        uint internalIp = ToUInt(internalAddress);
        if (_checkInternalSource
            && ((internalIp & _internalMask) != _internalNetwork
                || IsNetworkOrBroadcast(internalIp)))
            return NatExplicitMappingResult.Invalid;

        lock (_gate)
        {
            DateTimeOffset now = _clock();
            byte proto = (byte)protocol;
            var internalKey = (proto, internalIp, internalPort);
            _byInternal.TryGetValue(internalKey, out Mapping? existing);
            if (existing is not null && existing.ExpiresAt <= now)
            {
                RemoveLocked(existing);
                _stats.MappingsExpired++;
                existing = null;
            }

            ushort wanted = externalPort;
            if (wanted == 0)
            {
                // Asignar: preservar el interno si cae en el rango
                // asignable y esta libre; si no, cursor del rango.
                wanted = internalPort >= _options.PortRangeStart
                    && internalPort <= _options.PortRangeEnd
                    && !_byExternal.ContainsKey((proto, internalPort))
                    ? internalPort
                    : AllocatePortLocked(proto, now);
                if (wanted == 0)
                    return NatExplicitMappingResult.TableFull;
            }
            else if (_byExternal.TryGetValue((proto, wanted), out Mapping? occupant)
                     && !ReferenceEquals(occupant, existing))
            {
                if (occupant.ExpiresAt > now)
                    return NatExplicitMappingResult.Conflict;
                RemoveLocked(occupant);
                _stats.MappingsExpired++;
            }

            if (existing is null)
            {
                if (_byInternal.Count >= _options.MaxMappings
                    || MappingsForClientLocked(internalIp)
                        >= Math.Max(1, _options.MaxMappingsPerClient))
                {
                    ExpireLocked(now);
                    if (_byInternal.Count >= _options.MaxMappings
                        || MappingsForClientLocked(internalIp)
                            >= Math.Max(1, _options.MaxMappingsPerClient))
                        return NatExplicitMappingResult.TableFull;
                }
                existing = new Mapping
                {
                    Proto = proto,
                    InternalIp = internalIp,
                    InternalPort = internalPort,
                    ExternalPort = wanted,
                    ExpiresAt = now + lease,
                };
                RegisterMappingLocked(existing);
                _stats.MappingsCreated++;
            }
            else if (existing.ExternalPort != wanted)
            {
                _byExternal.Remove((proto, existing.ExternalPort));
                existing.ExternalPort = wanted;
            }
            _byExternal[(proto, wanted)] = existing;
            existing.Explicit = true;
            existing.Description = description ?? "";
            existing.ExpiresAt = now + lease;
            NoteExpiryLocked(existing.ExpiresAt);
            assignedExternalPort = wanted;
            return NatExplicitMappingResult.Ok;
        }
    }

    /// <summary>
    /// Borra el mapeo explicito de ese puerto externo/protocolo (UPnP
    /// DeletePortMapping). Solo borra explicitos: un mapeo dinamico con
    /// ese puerto no es asunto de UPnP y se queda. False si no habia.
    /// </summary>
    public bool DeleteExplicitMapping(
        NatMappingProtocol protocol, ushort externalPort)
    {
        lock (_gate)
        {
            if (_byExternal.TryGetValue(
                    ((byte)protocol, externalPort), out Mapping? mapping)
                && mapping.Explicit
                && mapping.ExpiresAt > _clock())
            {
                RemoveLocked(mapping);
                return true;
            }
            return false;
        }
    }

    /// <summary>Mapeos explicitos vivos, ordenados por protocolo/puerto.</summary>
    public IReadOnlyList<NatExplicitMapping> ListExplicitMappings()
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            return _byInternal.Values
                .Where(m => m.Explicit && m.ExpiresAt > now)
                .OrderBy(m => m.Proto).ThenBy(m => m.ExternalPort)
                .Select(m => new NatExplicitMapping(
                    (NatMappingProtocol)m.Proto,
                    ToIpAddress(m.InternalIp),
                    m.InternalPort,
                    m.ExternalPort,
                    m.Description,
                    m.ExpiresAt))
                .ToList();
        }
    }

    private static IPAddress ToIpAddress(uint ip) => new(new[]
    {
        (byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip,
    });

    /// <summary>
    /// Traduce un paquete que sale de un cliente interno hacia fuera.
    /// Si el destino es un mapeo propio (hairpinning), el resultado
    /// viene marcado Hairpin y debe volver a la red interna.
    /// </summary>
    public NatResult TranslateOutbound(ReadOnlySpan<byte> packet)
    {
        lock (_gate)
        {
            var now = _clock();
            if (!TryParse(packet, out var p, out var drop)) return DropLocked(drop);
            // La IP de red y la de broadcast estan "en" la red interna
            // pero no son de ningun cliente: sin excluirlas se les
            // creaba mapeo y cuota como a un cliente mas (A-08). El
            // router ya exige un origen legitimo; esto es la segunda
            // barrera para quien llame al motor directamente.
            if (_checkInternalSource
                && ((p.SrcIp & _internalMask) != _internalNetwork
                    || IsNetworkOrBroadcast(p.SrcIp)))
                return DropLocked(NatDropReason.SourceNotInternal);
            if (p.Ttl <= 1) return DropLocked(NatDropReason.TtlExpired);

            // Hairpinning: destino = IP externa + puerto mapeado.
            if (p.DstIp == _externalIp
                && _byExternal.TryGetValue((p.Proto, p.DstPort), out var target)
                && target.ExpiresAt > now)
            {
                // ICMP echo reply hairpin (M-08): el identificador
                // que trae es el externo del emisor original (el
                // mapeo destino localizado), y hay un solo campo de
                // identificador. No se crea mapeo del que responde
                // (antes se creaba uno espurio con ese identificador
                // como puerto interno, consumiendo cuota) ni se
                // escribe su externo: se restaura el identificador
                // interno original para que el ping case en el
                // emisor. El origen se presenta como la IP externa,
                // que es a quien el emisor hizo ping.
                if (p.Proto == ProtoIcmp && p.IcmpType == 0)
                {
                    TouchLocked(target, p, now, outbound: false);
                    var reply = packet[..p.TotalLength].ToArray();
                    WriteIp(reply, 12, _externalIp);
                    WriteIp(reply, 16, target.InternalIp);
                    WritePort(reply, p, src: false, target.InternalPort);
                    FinishPacket(reply, p);
                    _stats.HairpinPackets++;
                    _stats.PacketsOutTranslated++;
                    return NatResult.Ok(reply, hairpin: true);
                }
                // El origen tambien se traduce (mapeo del emisor) para
                // que la respuesta vuelva por el NAT (RFC 4787 REQ-9).
                var sender = GetOrCreateMappingLocked(p, now);
                if (sender is null) return DropLocked(NatDropReason.TableFull);
                TouchLocked(sender, p, now, outbound: true);
                TouchLocked(target, p, now, outbound: false);
                var hp = packet[..p.TotalLength].ToArray();
                WriteIp(hp, 12, _externalIp);
                WriteIp(hp, 16, target.InternalIp);
                WritePort(hp, p, src: true, sender.ExternalPort);
                // En ICMP el identificador es un unico campo: debe
                // quedar el externo del emisor, no el interno del
                // destino, o la respuesta no casa con su mapeo.
                if (p.Proto != ProtoIcmp)
                    WritePort(hp, p, src: false, target.InternalPort);
                FinishPacket(hp, p);
                _stats.HairpinPackets++;
                _stats.PacketsOutTranslated++;
                return NatResult.Ok(hp, hairpin: true);
            }

            var mapping = GetOrCreateMappingLocked(p, now);
            if (mapping is null) return DropLocked(NatDropReason.TableFull);
            TouchLocked(mapping, p, now, outbound: true);

            var outPacket = packet[..p.TotalLength].ToArray();
            WriteIp(outPacket, 12, _externalIp);
            WritePort(outPacket, p, src: true, mapping.ExternalPort);
            FinishPacket(outPacket, p);
            _stats.PacketsOutTranslated++;
            return NatResult.Ok(outPacket);
        }
    }

    /// <summary>
    /// Traduce un paquete que entra desde upstream dirigido a la IP
    /// externa. Sin mapeo vivo (o IP origen nunca contactada) se
    /// descarta: nadie lo pidio.
    /// </summary>
    public NatResult TranslateInbound(ReadOnlySpan<byte> packet)
    {
        lock (_gate)
        {
            var now = _clock();
            if (!TryParse(packet, out var p, out var drop)) return DropLocked(drop);
            if (p.DstIp != _externalIp) return DropLocked(NatDropReason.NoMapping);
            if (p.Ttl <= 1) return DropLocked(NatDropReason.TtlExpired);
            if (!_byExternal.TryGetValue((p.Proto, p.DstPort), out var mapping)
                || mapping.ExpiresAt <= now)
                return DropLocked(NatDropReason.NoMapping);
            // Filtrado dependiente de direccion; los mapeos explicitos
            // (UPnP) lo saltan: para eso se pidieron.
            if (!mapping.Explicit && !mapping.ContactedIps.Contains(p.SrcIp))
                return DropLocked(NatDropReason.NoMapping);

            TouchLocked(mapping, p, now, outbound: false);
            var inPacket = packet[..p.TotalLength].ToArray();
            WriteIp(inPacket, 16, mapping.InternalIp);
            WritePort(inPacket, p, src: false, mapping.InternalPort);
            FinishPacket(inPacket, p);
            _stats.PacketsInTranslated++;
            return NatResult.Ok(inPacket);
        }
    }

    // ---- internos ----

    /// <summary>
    /// True si la IP es la de red o la de broadcast de la red interna.
    /// En /31 y /32 esas direcciones son de host (o la unica), asi
    /// que no se excluyen.
    /// </summary>
    private bool IsNetworkOrBroadcast(uint ip) =>
        ~_internalMask > 1
        && (ip == _internalNetwork
            || ip == (_internalNetwork | ~_internalMask));

    private NatResult DropLocked(NatDropReason reason)
    {
        _stats.CountDrop(reason);
        return NatResult.Drop(reason);
    }

    private Mapping? GetOrCreateMappingLocked(Parsed p, DateTimeOffset now)
    {
        var key = (p.Proto, p.SrcIp, p.SrcPort);
        if (_byInternal.TryGetValue(key, out var existing))
        {
            if (existing.ExpiresAt > now) return existing;
            RemoveLocked(existing);
            _stats.MappingsExpired++;
        }

        if (_byInternal.Count >= _options.MaxMappings
            || MappingsForClientLocked(p.SrcIp)
                >= Math.Max(1, _options.MaxMappingsPerClient))
        {
            ExpireLocked(now);
            if (_byInternal.Count >= _options.MaxMappings
                || MappingsForClientLocked(p.SrcIp)
                    >= Math.Max(1, _options.MaxMappingsPerClient))
                return null;
        }

        // Preservar puerto interno si esta libre (y no es 0) y la
        // configuracion lo permite (ver PreserveExternalPort).
        ushort externalPort;
        if (_options.PreserveExternalPort && p.SrcPort != 0
            && !_byExternal.ContainsKey((p.Proto, p.SrcPort)))
        {
            externalPort = p.SrcPort;
        }
        else
        {
            externalPort = AllocatePortLocked(p.Proto, now);
            if (externalPort == 0) return null;
        }

        var mapping = new Mapping
        {
            Proto = p.Proto,
            InternalIp = p.SrcIp,
            InternalPort = p.SrcPort,
            ExternalPort = externalPort,
            ExpiresAt = now, // TouchLocked lo fija enseguida.
        };
        RegisterMappingLocked(mapping);
        _stats.MappingsCreated++;
        return mapping;
    }

    private ushort AllocatePortLocked(byte proto, DateTimeOffset now)
    {
        int start = _options.PortRangeStart, end = _options.PortRangeEnd;
        int span = end - start + 1;
        for (int i = 0; i < span; i++)
        {
            int candidate = start + ((_portCursor - start + i) % span);
            if (!_byExternal.TryGetValue((proto, (ushort)candidate), out var occupant))
            {
                _portCursor = (ushort)(candidate == end ? start : candidate + 1);
                return (ushort)candidate;
            }
            if (occupant.ExpiresAt <= now)
            {
                RemoveLocked(occupant);
                _stats.MappingsExpired++;
                _portCursor = (ushort)(candidate == end ? start : candidate + 1);
                return (ushort)candidate;
            }
        }
        return 0;
    }

    private void TouchLocked(Mapping m, Parsed p, DateTimeOffset now, bool outbound)
    {
        if (outbound && m.ContactedIps.Add(p.DstIp))
        {
            m.ContactedOrder.Enqueue(p.DstIp);
            int cap = Math.Max(1, _options.MaxContactedIpsPerMapping);
            while (m.ContactedIps.Count > cap
                   && m.ContactedOrder.Count > 0)
                m.ContactedIps.Remove(m.ContactedOrder.Dequeue());
        }
        // Explicito (UPnP): la vida la manda el lease. El trafico ni
        // lo alarga ni un FIN/RST lo acorta.
        if (m.Explicit) return;

        TimeSpan timeout = m.Proto switch
        {
            ProtoUdp => _options.UdpTimeout,
            ProtoIcmp => _options.IcmpTimeout,
            _ => TcpTimeoutLocked(m, p, outbound),
        };
        var expiry = now + timeout;
        // Un paquete nunca acorta la vida ya concedida salvo cierre TCP,
        // donde TcpTimeoutLocked devuelve el timeout corto a proposito.
        if (m.Proto == ProtoTcp && ((p.TcpFlags & 0x04) != 0 // RST
            || (m.TcpFinOut && m.TcpFinIn))) // FIN de ambos lados
            m.ExpiresAt = expiry;
        else if (expiry > m.ExpiresAt)
            m.ExpiresAt = expiry;
        NoteExpiryLocked(m.ExpiresAt);
    }

    private int MappingsForClientLocked(uint internalIp) =>
        _mappingsPerClient.TryGetValue(internalIp, out int count)
            ? count
            : 0;

    private void RegisterMappingLocked(Mapping mapping)
    {
        _byInternal[(mapping.Proto, mapping.InternalIp,
            mapping.InternalPort)] = mapping;
        _byExternal[(mapping.Proto, mapping.ExternalPort)] = mapping;
        _mappingsPerClient[mapping.InternalIp] =
            MappingsForClientLocked(mapping.InternalIp) + 1;
        NoteExpiryLocked(mapping.ExpiresAt);
    }

    private void NoteExpiryLocked(DateTimeOffset expiry)
    {
        if (expiry < _nextExpiry)
            _nextExpiry = expiry;
    }

    private TimeSpan TcpTimeoutLocked(Mapping m, Parsed p, bool outbound)
    {
        const byte Fin = 0x01, Syn = 0x02, Rst = 0x04, Ack = 0x10;
        byte flags = p.TcpFlags;
        if ((flags & Rst) != 0) return _options.TcpClosingTimeout;
        if ((flags & Syn) != 0 && (flags & Ack) == 0) m.TcpSynSeen = true;
        if ((flags & Syn) != 0 && (flags & Ack) != 0) m.TcpEstablished = true;
        if (m.TcpSynSeen && (flags & Ack) != 0 && (flags & Syn) == 0) m.TcpEstablished = true;
        if ((flags & Fin) != 0)
        {
            if (outbound) m.TcpFinOut = true; else m.TcpFinIn = true;
            if (m.TcpFinOut && m.TcpFinIn) return _options.TcpClosingTimeout;
            return _options.TcpTransitoryTimeout;
        }
        return m.TcpEstablished
            ? _options.TcpEstablishedTimeout
            : _options.TcpTransitoryTimeout;
    }

    private int ExpireLocked(DateTimeOffset now)
    {
        // Amortizado: sin vencimiento alcanzado no se escanea la
        // tabla (antes cada intento con la tabla llena era O(n)
        // bajo el lock global).
        if (now < _nextExpiry)
            return 0;
        var dead = _byInternal.Values.Where(m => m.ExpiresAt <= now).ToList();
        foreach (var m in dead) RemoveLocked(m);
        _stats.MappingsExpired += dead.Count;
        _nextExpiry = _byInternal.Count == 0
            ? DateTimeOffset.MaxValue
            : _byInternal.Values.Min(m => m.ExpiresAt);
        return dead.Count;
    }

    private void RemoveLocked(Mapping m)
    {
        _byInternal.Remove((m.Proto, m.InternalIp, m.InternalPort));
        _byExternal.Remove((m.Proto, m.ExternalPort));
        int remaining = MappingsForClientLocked(m.InternalIp) - 1;
        if (remaining > 0)
            _mappingsPerClient[m.InternalIp] = remaining;
        else
            _mappingsPerClient.Remove(m.InternalIp);
    }

    // ---- parseo defensivo ----

    private struct Parsed
    {
        public required byte Proto;
        public required uint SrcIp;
        public required uint DstIp;
        public required ushort SrcPort; // puerto o identificador ICMP
        public required ushort DstPort;
        public required int Ihl;
        public required int TotalLength;
        public required int Ttl;
        public required byte TcpFlags;
        public required int TcpDataOffset; // 0 si no es TCP
        public required byte IcmpType; // 8/0 si ICMP echo; 0 en el resto
    }

    private static bool TryParse(ReadOnlySpan<byte> packet, out Parsed parsed, out NatDropReason drop)
    {
        parsed = default;
        drop = NatDropReason.Malformed;
        if (packet.Length < 20) return false;
        if ((packet[0] >> 4) != 4) { drop = NatDropReason.NotIpv4; return false; }
        int ihl = (packet[0] & 0x0F) * 4;
        if (ihl < 20 || ihl > packet.Length) return false;
        int totalLength = (packet[2] << 8) | packet[3];
        if (totalLength < ihl || totalLength > packet.Length) return false;

        // Fragmentacion: MF (0x2000) u offset != 0.
        int frag = (packet[6] << 8) | packet[7];
        if ((frag & 0x2000) != 0 || (frag & 0x1FFF) != 0)
        { drop = NatDropReason.Fragmented; return false; }

        if (Checksum(packet[..ihl]) != 0)
        { drop = NatDropReason.BadIpChecksum; return false; }

        byte proto = packet[9];
        if (proto is not (ProtoTcp or ProtoUdp or ProtoIcmp))
        { drop = NatDropReason.UnsupportedProtocol; return false; }

        // Opciones IP: se conservan las inocuas, pero source routing
        // (131 loose / 137 strict) no atraviesa un NAT domestico.
        if (!IpOptionsAllowed(packet[20..ihl])) return false;

        var l4 = packet[ihl..totalLength];
        ushort srcPort, dstPort;
        byte tcpFlags = 0;
        int tcpDataOffset = 0;
        byte icmpType = 0;
        switch (proto)
        {
            case ProtoUdp:
                if (l4.Length < 8) return false;
                int udpLength = (l4[4] << 8) | l4[5];
                if (udpLength < 8 || udpLength > l4.Length) return false;
                srcPort = ReadU16(l4, 0);
                dstPort = ReadU16(l4, 2);
                if (srcPort == 0 || dstPort == 0) return false;
                break;
            case ProtoTcp:
                if (l4.Length < 20) return false;
                int dataOffset = (l4[12] >> 4) * 4;
                if (dataOffset < 20 || dataOffset > l4.Length) return false;
                srcPort = ReadU16(l4, 0);
                dstPort = ReadU16(l4, 2);
                if (srcPort == 0 || dstPort == 0) return false;
                tcpFlags = l4[13];
                tcpDataOffset = dataOffset;
                break;
            default: // ICMP echo: el identificador hace de puerto.
                if (l4.Length < 8) return false;
                byte type = l4[0];
                if (type is not (8 or 0))
                { drop = NatDropReason.UnsupportedIcmpType; return false; }
                icmpType = type;
                srcPort = ReadU16(l4, 4);
                dstPort = srcPort;
                break;
        }

        // Verificar el checksum L4 antes de tocar estado: sin esto,
        // un RST con checksum invalido (que el endpoint ignoraria)
        // acortaba el mapeo TCP a 30 s. UDP con checksum 0 es valido
        // en IPv4 y se acepta.
        if (!TransportChecksumValid(packet, ihl, totalLength, proto))
        { drop = NatDropReason.BadTransportChecksum; return false; }

        parsed = new Parsed
        {
            Proto = proto,
            SrcIp = ReadU32(packet, 12),
            DstIp = ReadU32(packet, 16),
            SrcPort = srcPort,
            DstPort = dstPort,
            Ihl = ihl,
            TotalLength = totalLength,
            Ttl = packet[8],
            TcpFlags = tcpFlags,
            TcpDataOffset = tcpDataOffset,
            IcmpType = icmpType,
        };
        drop = NatDropReason.None;
        return true;
    }

    private static bool IpOptionsAllowed(ReadOnlySpan<byte> options)
    {
        int i = 0;
        while (i < options.Length)
        {
            byte kind = options[i];
            if (kind == 0) return true; // fin de opciones
            if (kind == 1) { i++; continue; } // NOP
            if (kind is 131 or 137) return false; // source routing
            if (i + 1 >= options.Length) return false;
            int length = options[i + 1];
            if (length < 2 || i + length > options.Length) return false;
            i += length;
        }
        return true;
    }

    private static bool TransportChecksumValid(
        ReadOnlySpan<byte> packet, int ihl, int totalLength, byte proto)
    {
        var l4 = packet[ihl..totalLength];
        if (proto == ProtoIcmp)
            return Checksum(l4) == 0;
        int l4Length = proto == ProtoUdp
            ? (l4[4] << 8) | l4[5]
            : l4.Length;
        if (proto == ProtoUdp && l4[6] == 0 && l4[7] == 0)
            return true; // checksum opcional en IPv4
        uint sum = 0;
        sum += (uint)(packet[12] << 8 | packet[13]);
        sum += (uint)(packet[14] << 8 | packet[15]);
        sum += (uint)(packet[16] << 8 | packet[17]);
        sum += (uint)(packet[18] << 8 | packet[19]);
        sum += proto;
        sum += (uint)l4Length;
        sum += SumWords(l4[..l4Length]);
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return sum == 0xFFFF;
    }

    // ---- reescritura + checksums ----

    private void FinishPacket(byte[] packet, Parsed p)
    {
        packet[8] = (byte)(p.Ttl - 1);
        packet[10] = packet[11] = 0;
        WriteU16(packet, 10, Checksum(packet.AsSpan(0, p.Ihl)));

        int l4Offset = p.Ihl;
        int l4Length = p.TotalLength - p.Ihl;
        if (p.Proto == ProtoUdp)
        {
            int udpLength = (packet[l4Offset + 4] << 8) | packet[l4Offset + 5];
            l4Length = udpLength;
            packet[l4Offset + 6] = packet[l4Offset + 7] = 0;
            ushort sum = TransportChecksum(packet, l4Offset, l4Length, p.Proto);
            WriteU16(packet, l4Offset + 6, sum == 0 ? (ushort)0xFFFF : sum);
        }
        else if (p.Proto == ProtoTcp)
        {
            ClampTcpMss(packet, p);
            packet[l4Offset + 16] = packet[l4Offset + 17] = 0;
            WriteU16(packet, l4Offset + 16,
                TransportChecksum(packet, l4Offset, l4Length, p.Proto));
        }
        else // ICMP: checksum sin pseudo-cabecera.
        {
            packet[l4Offset + 2] = packet[l4Offset + 3] = 0;
            WriteU16(packet, l4Offset + 2,
                Checksum(packet.AsSpan(l4Offset, l4Length)));
        }
    }

    // Clamp de MSS: solo en SYN (con o sin ACK) y solo si la opcion
    // MSS existe y anuncia mas que el maximo configurado. Recorre las
    // opciones TCP de forma defensiva: cualquier incoherencia deja el
    // paquete como estaba (el checksum se recalcula despues igual).
    private void ClampTcpMss(byte[] packet, Parsed p)
    {
        if (_options.MaxTcpMss is not { } maxMss) return;
        if ((p.TcpFlags & 0x02) == 0) return; // sin SYN no hay MSS
        int optionsStart = p.Ihl + 20;
        int optionsEnd = p.Ihl + p.TcpDataOffset;
        if (optionsEnd > p.TotalLength) return;
        int i = optionsStart;
        while (i < optionsEnd)
        {
            byte kind = packet[i];
            if (kind == 0) break;          // fin de opciones
            if (kind == 1) { i++; continue; } // NOP
            if (i + 1 >= optionsEnd) break;
            int length = packet[i + 1];
            if (length < 2 || i + length > optionsEnd) break;
            if (kind == 2 && length == 4)  // MSS
            {
                int announced = (packet[i + 2] << 8) | packet[i + 3];
                if (announced > maxMss)
                {
                    packet[i + 2] = (byte)(maxMss >> 8);
                    packet[i + 3] = (byte)maxMss;
                }
                return;
            }
            i += length;
        }
    }

    private static ushort TransportChecksum(byte[] packet, int l4Offset, int l4Length, byte proto)
    {
        uint sum = 0;
        sum += (uint)(packet[12] << 8 | packet[13]);
        sum += (uint)(packet[14] << 8 | packet[15]);
        sum += (uint)(packet[16] << 8 | packet[17]);
        sum += (uint)(packet[18] << 8 | packet[19]);
        sum += proto;
        sum += (uint)l4Length;
        sum += SumWords(packet.AsSpan(l4Offset, l4Length));
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    /// <summary>Checksum Internet (RFC 1071) del tramo dado.</summary>
    private static ushort Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = SumWords(data);
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return (ushort)~sum;
    }

    private static uint SumWords(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        int i = 0;
        for (; i + 1 < data.Length; i += 2)
            sum += (uint)(data[i] << 8 | data[i + 1]);
        if (i < data.Length) sum += (uint)(data[i] << 8);
        return sum;
    }

    private static void WritePort(byte[] packet, Parsed p, bool src, ushort port)
    {
        // En ICMP el "puerto" es el identificador (offset 4, unico campo:
        // src y dst son el mismo; escribir una vez basta).
        if (p.Proto == ProtoIcmp)
        {
            WriteU16(packet, p.Ihl + 4, port);
            return;
        }
        WriteU16(packet, p.Ihl + (src ? 0 : 2), port);
    }

    private static ushort ReadU16(ReadOnlySpan<byte> b, int offset) =>
        (ushort)(b[offset] << 8 | b[offset + 1]);

    private static uint ReadU32(ReadOnlySpan<byte> b, int offset) =>
        (uint)(b[offset] << 24 | b[offset + 1] << 16 | b[offset + 2] << 8 | b[offset + 3]);

    private static void WriteU16(byte[] b, int offset, ushort value)
    {
        b[offset] = (byte)(value >> 8);
        b[offset + 1] = (byte)value;
    }

    private static void WriteIp(byte[] b, int offset, uint ip)
    {
        b[offset] = (byte)(ip >> 24);
        b[offset + 1] = (byte)(ip >> 16);
        b[offset + 2] = (byte)(ip >> 8);
        b[offset + 3] = (byte)ip;
    }

    private static uint ToUInt(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            throw new ArgumentException($"Solo IPv4: {address}", nameof(address));
        return ReadU32(bytes, 0);
    }
}

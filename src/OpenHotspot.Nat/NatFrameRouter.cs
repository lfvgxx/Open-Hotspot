// OpenHotspot.Nat — clasificacion de tramas capturadas y construccion
// de la trama a inyectar (integracion captura -> NAT -> inyeccion,
// T010/T011). Logica pura: sin driver, sin sockets, sin reloj. Quien
// integra (el servicio en modo red propia, u ohfilterctl en el
// escalon A en seco) le pasa cada registro de captura y ejecuta la
// decision: inyectar la trama devuelta por el adaptador indicado, o
// no hacer nada. Asi la clasificacion se prueba con tramas sinteticas
// en cualquier sistema antes de tocar la PC de Leo.
//
// Reglas de clasificacion (las mismas que aplica el driver 0.4 al
// consumir el original; si cambian aqui, cambian alli y en
// docs/INTEGRACION-NAT.md):
//  - TX (hacia la red) en cualquier adaptador: ignorar. Es trafico
//    del propio PC o el eco en captura de lo que nosotros inyectamos;
//    procesarlo seria un bucle.
//  - RX en el adaptador del AP (downstream), IPv4 de un cliente
//    legitimo (IP interna que no sea red/broadcast/gateway y MAC
//    origen unicast no cero, sin impersonar a un cliente conocido:
//    sembrado por DHCP o aprendido antes por captura) y destino
//    fuera de la red interna y no multicast/broadcast: salida de
//    cliente -> NAT outbound. Una salida con origen ilegitimo se
//    descarta contada, nunca se traduce (anti-spoofing, auditorias
//    A-08/M-05). La tabla IP->MAC solo cambia de MAC desde una
//    concesion DHCP autoritativa (LearnClient); el trafico de
//    cliente/ARP solo aprende IPs nuevas, nunca sobrescribe.
//    Si el NAT marca hairpinning, la trama vuelve por el AP; si no,
//    sale por el upstream con MAC destino = siguiente salto.
//  - RX en el upstream, IPv4 con destino = IP externa y puerto (o
//    identificador ICMP echo reply) dentro del rango NAT dedicado:
//    respuesta para un cliente -> NAT inbound -> inyectar por el AP
//    con MAC destino = MAC del cliente (aprendida de sus tramas).
//  - Todo lo demas (ARP, DHCP/DNS hacia la gateway, cliente a
//    cliente, multicast local tipo mDNS/SSDP, trafico propio del PC,
//    IPv6, otros adaptadores): ignorar; la pila local ya lo atiende
//    porque el original NO se consume en esos casos.
//
// El rango NAT dedicado (defecto 32768-49151) esta por debajo del
// rango efimero de Windows (>= 49152) a proposito: permite distinguir
// las respuestas NAT del trafico propio del PC sin conocer los
// mapeos en el driver. El motor debe configurarse con
// PreserveExternalPort=false y el mismo rango.

using System.Net;

namespace OpenHotspot.Nat;

/// <summary>Direccion de un registro de captura del driver.</summary>
public enum CapturedDirection
{
    /// <summary>Hacia la red (Send del filtro).</summary>
    Tx = 0,
    /// <summary>Desde la red (Receive del filtro).</summary>
    Rx = 1,
}

/// <summary>Una trama capturada por el driver, ya interpretada.</summary>
public readonly record struct CapturedFrame(
    CapturedDirection Direction,
    uint IfIndex,
    ulong NetLuid,
    byte[] Frame,
    bool Truncated = false,
    ulong Sequence = 0);

/// <summary>Que hacer con una trama capturada.</summary>
public enum RouteDecisionKind
{
    /// <summary>Trafico del PC o eco de nuestra inyeccion (TX).</summary>
    IgnoreHostTraffic,
    /// <summary>Trafico local que atiende la pila (ARP/DHCP/DNS/LAN).</summary>
    IgnoreLocalTraffic,
    /// <summary>Otro adaptador, origen ajeno o no IPv4.</summary>
    IgnoreForeign,
    /// <summary>Inyectar FrameToInject por el adaptador upstream.</summary>
    InjectUpstream,
    /// <summary>Inyectar FrameToInject por el adaptador del AP.</summary>
    InjectDownstream,
    /// <summary>Era trafico NAT pero el motor lo descarto (motivo en DropReason).</summary>
    DropByNat,
    /// <summary>Traducido pero sin MAC del siguiente salto/cliente conocida.</summary>
    DropNeighborUnknown,
    /// <summary>Trama truncada en captura o malformada para clasificar.</summary>
    DropMalformed,
}

/// <summary>Decision del router para una trama.</summary>
public readonly struct RouteDecision
{
    public RouteDecisionKind Kind { get; private init; }
    /// <summary>Trama Ethernet completa a inyectar (solo Inject*).</summary>
    public byte[]? FrameToInject { get; private init; }
    /// <summary>Motivo si Kind == DropByNat.</summary>
    public NatDropReason DropReason { get; private init; }
    /// <summary>True si es hairpinning entre clientes.</summary>
    public bool Hairpin { get; private init; }

    internal static RouteDecision Ignore(RouteDecisionKind kind) =>
        new() { Kind = kind };
    internal static RouteDecision Inject(
        RouteDecisionKind kind, byte[] frame, bool hairpin = false) =>
        new() { Kind = kind, FrameToInject = frame, Hairpin = hairpin };
    internal static RouteDecision Drop(
        RouteDecisionKind kind, NatDropReason reason = NatDropReason.None) =>
        new() { Kind = kind, DropReason = reason };
}

/// <summary>Configuracion del router (identidades ya resueltas).</summary>
public sealed class NatRouterConfig
{
    public required IPAddress GatewayAddress { get; init; }
    /// <summary>Red interna, p. ej. "192.168.138.0/24".</summary>
    public required string InternalNetworkCidr { get; init; }
    public required IPAddress ExternalAddress { get; init; }
    /// <summary>Red del upstream, p. ej. "192.168.1.0/24" (para el siguiente salto).</summary>
    public required string UpstreamNetworkCidr { get; init; }
    /// <summary>Puerta de enlace del upstream; null si no hay (salida directa).</summary>
    public IPAddress? UpstreamGateway { get; init; }

    public required uint DownstreamIfIndex { get; init; }
    public required ulong DownstreamNetLuid { get; init; }
    public required byte[] DownstreamMac { get; init; }
    public required uint UpstreamIfIndex { get; init; }
    public required ulong UpstreamNetLuid { get; init; }
    public required byte[] UpstreamMac { get; init; }

    /// <summary>Rango NAT dedicado (debe coincidir con el del motor y el driver).</summary>
    public ushort PortRangeStart { get; init; } = 32768;
    public ushort PortRangeEnd { get; init; } = 49151;

    /// <summary>
    /// Rango de puertos destino entrantes que se clasifican como NAT.
    /// Por defecto el dedicado; quien integra lo ensancha hacia abajo
    /// cuando un mapeo explicito UPnP pide un puerto menor (p. ej. el
    /// 3074 de Xbox) y reconfigura el consumo del driver en el mismo
    /// rango. Null = usar PortRangeStart/End.
    /// </summary>
    public ushort? InboundPortRangeStart { get; init; }
    public ushort? InboundPortRangeEnd { get; init; }
}

/// <summary>Contadores del router (foto al leer).</summary>
public sealed class NatRouterStatistics
{
    public long Seen { get; internal set; }
    public long IgnoredHost { get; internal set; }
    public long IgnoredLocal { get; internal set; }
    public long IgnoredForeign { get; internal set; }
    public long InjectedUpstream { get; internal set; }
    public long InjectedDownstream { get; internal set; }
    public long Hairpin { get; internal set; }
    public long DroppedByNat { get; internal set; }
    public long DroppedNeighborUnknown { get; internal set; }
    public long DroppedMalformed { get; internal set; }
    public int LearnedClients { get; internal set; }
}

/// <summary>
/// Clasifica tramas capturadas, traduce con el motor NAT y construye
/// la trama Ethernet a inyectar. Seguro entre hilos (un lock; el bucle
/// de integracion es de un solo hilo de todas formas).
/// </summary>
public sealed class NatFrameRouter
{
    private const int MaxLearnedClients = 1024;

    private readonly NatRouterConfig _config;
    private readonly NatEngine _nat;
    private readonly Func<IPAddress, byte[]?> _resolveNeighborMac;
    private readonly object _gate = new();
    private readonly NatRouterStatistics _stats = new();
    private readonly Dictionary<uint, byte[]> _clientMacs = new();
    // MAC sembradas desde concesiones DHCP: autoritativas. Una trama
    // con esa IP pero otra MAC es spoofing y no debe envenenar la
    // tabla ni crear mapeos impersonando al cliente. Lo mismo vale
    // para una MAC aprendida por captura (M-05): la primera vista
    // manda hasta que una concesion DHCP autoritativa la cambie.
    private readonly HashSet<uint> _seededClients = new();

    private ushort _inboundPortRangeStart;
    private ushort _inboundPortRangeEnd;
    private readonly uint _gatewayIp;
    private readonly uint _externalIp;
    private readonly uint _internalNetwork;
    private readonly uint _internalMask;
    private readonly uint _upstreamNetwork;
    private readonly uint _upstreamMask;
    private readonly uint? _upstreamGatewayIp;

    /// <param name="resolveNeighborMac">
    /// Resuelve la MAC de un vecino del upstream (puerta de enlace o
    /// destino en la misma subred) desde la cache de quien integra.
    /// Debe ser rapido y no bloquear: si devuelve null, el paquete se
    /// descarta contado y quien integra resuelve en segundo plano
    /// (el cliente reintentara; TCP/UDP lo toleran).
    /// </param>
    public NatFrameRouter(
        NatRouterConfig config,
        NatEngine nat,
        Func<IPAddress, byte[]?> resolveNeighborMac)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _nat = nat ?? throw new ArgumentNullException(nameof(nat));
        _resolveNeighborMac = resolveNeighborMac
            ?? throw new ArgumentNullException(nameof(resolveNeighborMac));
        if (config.DownstreamMac.Length != 6 || config.UpstreamMac.Length != 6)
            throw new ArgumentException("Las MAC de adaptador deben tener 6 bytes.", nameof(config));
        _inboundPortRangeStart =
            config.InboundPortRangeStart ?? config.PortRangeStart;
        _inboundPortRangeEnd =
            config.InboundPortRangeEnd ?? config.PortRangeEnd;
        _gatewayIp = ToUInt(config.GatewayAddress);
        _externalIp = ToUInt(config.ExternalAddress);
        (_internalNetwork, _internalMask) = ParseCidr(config.InternalNetworkCidr);
        (_upstreamNetwork, _upstreamMask) = ParseCidr(config.UpstreamNetworkCidr);
        _upstreamGatewayIp = config.UpstreamGateway is { } gw ? ToUInt(gw) : null;
    }

    public NatEngine Nat => _nat;

    /// <summary>
    /// Ajusta en caliente el rango entrante clasificado como NAT
    /// (mapeos UPnP por debajo del rango dedicado). Quien integra debe
    /// reconfigurar el consumo del driver con el mismo rango.
    /// </summary>
    public void UpdateInboundPortRange(ushort start, ushort end)
    {
        lock (_gate)
        {
            _inboundPortRangeStart = start;
            _inboundPortRangeEnd = end;
        }
    }

    public NatRouterStatistics Statistics
    {
        get
        {
            lock (_gate)
            {
                // Copia: devolver el objeto vivo permitia leerlo
                // mientras el bucle NAT lo mutaba.
                return new NatRouterStatistics
                {
                    Seen = _stats.Seen,
                    IgnoredHost = _stats.IgnoredHost,
                    IgnoredLocal = _stats.IgnoredLocal,
                    IgnoredForeign = _stats.IgnoredForeign,
                    InjectedUpstream = _stats.InjectedUpstream,
                    InjectedDownstream = _stats.InjectedDownstream,
                    Hairpin = _stats.Hairpin,
                    DroppedByNat = _stats.DroppedByNat,
                    DroppedNeighborUnknown = _stats.DroppedNeighborUnknown,
                    DroppedMalformed = _stats.DroppedMalformed,
                    LearnedClients = _clientMacs.Count,
                };
            }
        }
    }

    /// <summary>
    /// Siembra la MAC de un cliente desde una concesion DHCP
    /// autoritativa, para poder entregarle respuestas aunque aun no
    /// hayamos visto una trama suya por captura. Es la UNICA via que
    /// puede cambiar la MAC de una IP ya conocida (M-05): quien
    /// integra debe llamarla al conceder/renovar y al arrancar con
    /// las concesiones activas recuperadas. El trafico de cliente y
    /// el ARP solo aprenden IPs nuevas.
    /// </summary>
    public void LearnClient(IPAddress ip, byte[] mac)
    {
        if (mac.Length != 6 || (mac[0] & 1) != 0) return;
        lock (_gate)
        {
            uint ipValue = ToUInt(ip);
            if (LearnClientLocked(ipValue, mac, authoritative: true))
                _seededClients.Add(ipValue);
        }
    }

    /// <summary>Procesa una trama capturada y devuelve la decision.</summary>
    public RouteDecision Process(CapturedFrame captured)
    {
        lock (_gate)
        {
            _stats.Seen++;
            return ProcessLocked(captured);
        }
    }

    private RouteDecision ProcessLocked(CapturedFrame captured)
    {
        // TX: trafico del PC o eco de lo inyectado. Nunca procesar.
        if (captured.Direction == CapturedDirection.Tx)
        {
            _stats.IgnoredHost++;
            return RouteDecision.Ignore(RouteDecisionKind.IgnoreHostTraffic);
        }

        bool isDownstream = captured.IfIndex == _config.DownstreamIfIndex
            && captured.NetLuid == _config.DownstreamNetLuid;
        bool isUpstream = captured.IfIndex == _config.UpstreamIfIndex
            && captured.NetLuid == _config.UpstreamNetLuid;
        if (!isDownstream && !isUpstream)
        {
            _stats.IgnoredForeign++;
            return RouteDecision.Ignore(RouteDecisionKind.IgnoreForeign);
        }

        if (!TryParseEthernet(captured.Frame, out int ipOffset,
                out ushort etherType, out byte[] srcMac))
        {
            _stats.DroppedMalformed++;
            return RouteDecision.Drop(RouteDecisionKind.DropMalformed);
        }

        // ARP y demas no-IP: lo atiende la pila local (el original no
        // se consume). En el AP, un ARP de cliente tambien ensena su MAC.
        if (etherType != 0x0800)
        {
            if (isDownstream && etherType == 0x0806)
                LearnFromArpLocked(captured.Frame, ipOffset, srcMac);
            _stats.IgnoredLocal++;
            return RouteDecision.Ignore(RouteDecisionKind.IgnoreLocalTraffic);
        }

        if (!TryParseIpv4Header(captured.Frame, ipOffset, out var ip))
        {
            // Cabecera ilegible: en el AP/upstream NAT el driver pudo
            // haber consumido el original; contar y descartar.
            _stats.DroppedMalformed++;
            return RouteDecision.Drop(RouteDecisionKind.DropMalformed);
        }

        return isDownstream
            ? ProcessClientFrameLocked(captured, ipOffset, ip, srcMac)
            : ProcessUpstreamFrameLocked(captured, ipOffset, ip);
    }

    private RouteDecision ProcessClientFrameLocked(
        CapturedFrame captured, int ipOffset, Ipv4Header ip, byte[] srcMac)
    {
        bool srcInternal = (ip.SrcIp & _internalMask) == _internalNetwork;
        bool srcIsClient = srcInternal
            && ip.SrcIp != _gatewayIp
            && ip.SrcIp != _internalNetwork
            && ip.SrcIp != (_internalNetwork | ~_internalMask)
            && (srcMac[0] & 1) == 0 // MAC origen unicast
            && (srcMac[0] | srcMac[1] | srcMac[2]
                | srcMac[3] | srcMac[4] | srcMac[5]) != 0; // ni MAC cero
        // Impersonacion de un cliente ya conocido, sembrado por DHCP
        // o solo aprendido por captura (M-05): antes, para el no
        // sembrado, LearnClientLocked sobrescribia la MAC y las
        // respuestas/hairpin de la victima iban al atacante.
        bool spoofedKnownClient = srcIsClient
            && _clientMacs.TryGetValue(ip.SrcIp, out byte[]? knownMac)
            && !knownMac.AsSpan().SequenceEqual(srcMac);
        if (srcIsClient && !spoofedKnownClient)
            LearnClientLocked(ip.SrcIp, srcMac, authoritative: false);

        bool dstInternal = (ip.DstIp & _internalMask) == _internalNetwork;
        bool dstMulticast = (ip.DstIp >> 28) == 0xE;
        bool dstBroadcast = ip.DstIp == 0xFFFFFFFFu;
        if (dstInternal || dstMulticast || dstBroadcast)
        {
            // DHCP (origen 0.0.0.0, destino broadcast), DNS a la
            // gateway, cliente a cliente, mDNS/SSDP local: la pila
            // local lo atiende (el original no se consume) y aqui no
            // se reenvia nada, sea cual sea el origen.
            _stats.IgnoredLocal++;
            return RouteDecision.Ignore(RouteDecisionKind.IgnoreLocalTraffic);
        }
        if (!srcIsClient || spoofedKnownClient)
        {
            // Salida (o hairpin) que no viene de un cliente legitimo:
            // MAC origen multicast/broadcast/cero, IP de red,
            // broadcast o gateway, origen ajeno, o impersonacion de
            // un cliente conocido (sembrado o aprendido). Antes esto solo se
            // rechazaba si srcIsClient era verdadero, asi que una MAC
            // multicast/broadcast (o la IP de red/broadcast) eludia
            // el anti-spoofing y se traducia a nombre de la victima
            // (auditoria A-08). Descartar contado, sin aprender MAC
            // ni crear mapeos.
            _stats.DroppedMalformed++;
            return RouteDecision.Drop(RouteDecisionKind.DropMalformed);
        }

        // Salida de cliente hacia fuera (o hairpin a la IP externa).
        if (captured.Truncated || ip.TotalLength > captured.Frame.Length - ipOffset)
        {
            _stats.DroppedMalformed++;
            return RouteDecision.Drop(RouteDecisionKind.DropMalformed);
        }
        var packet = captured.Frame.AsSpan(ipOffset, ip.TotalLength);
        NatResult result = _nat.TranslateOutbound(packet);
        if (!result.Translated)
        {
            _stats.DroppedByNat++;
            return RouteDecision.Drop(
                RouteDecisionKind.DropByNat, result.DropReason);
        }

        byte[] translated = result.Packet!;
        if (result.Hairpin)
        {
            uint targetIp = ReadU32(translated, 16);
            if (!_clientMacs.TryGetValue(targetIp, out byte[]? targetMac))
            {
                _stats.DroppedNeighborUnknown++;
                return RouteDecision.Drop(RouteDecisionKind.DropNeighborUnknown);
            }
            _stats.Hairpin++;
            _stats.InjectedDownstream++;
            return RouteDecision.Inject(
                RouteDecisionKind.InjectDownstream,
                BuildFrame(targetMac, _config.DownstreamMac, translated),
                hairpin: true);
        }

        // Siguiente salto: el destino si esta en la subred upstream,
        // si no la puerta de enlace del upstream.
        uint nextHop = (ip.DstIp & _upstreamMask) == _upstreamNetwork
            ? ip.DstIp
            : _upstreamGatewayIp ?? ip.DstIp;
        byte[]? nextHopMac = _resolveNeighborMac(ToIp(nextHop));
        if (nextHopMac is not { Length: 6 })
        {
            _stats.DroppedNeighborUnknown++;
            return RouteDecision.Drop(RouteDecisionKind.DropNeighborUnknown);
        }
        _stats.InjectedUpstream++;
        return RouteDecision.Inject(
            RouteDecisionKind.InjectUpstream,
            BuildFrame(nextHopMac, _config.UpstreamMac, translated));
    }

    private RouteDecision ProcessUpstreamFrameLocked(
        CapturedFrame captured, int ipOffset, Ipv4Header ip)
    {
        if (ip.DstIp != _externalIp || !IsNatInboundPort(captured.Frame, ipOffset, ip))
        {
            // Trafico propio del PC (puertos efimeros >= 49152) u otra
            // cosa que no es respuesta NAT: la pila lo atiende.
            _stats.IgnoredHost++;
            return RouteDecision.Ignore(RouteDecisionKind.IgnoreHostTraffic);
        }

        if (captured.Truncated || ip.TotalLength > captured.Frame.Length - ipOffset)
        {
            _stats.DroppedMalformed++;
            return RouteDecision.Drop(RouteDecisionKind.DropMalformed);
        }
        var packet = captured.Frame.AsSpan(ipOffset, ip.TotalLength);
        NatResult result = _nat.TranslateInbound(packet);
        if (!result.Translated)
        {
            _stats.DroppedByNat++;
            return RouteDecision.Drop(
                RouteDecisionKind.DropByNat, result.DropReason);
        }

        byte[] translated = result.Packet!;
        uint clientIp = ReadU32(translated, 16);
        if (!_clientMacs.TryGetValue(clientIp, out byte[]? clientMac))
        {
            _stats.DroppedNeighborUnknown++;
            return RouteDecision.Drop(RouteDecisionKind.DropNeighborUnknown);
        }
        _stats.InjectedDownstream++;
        return RouteDecision.Inject(
            RouteDecisionKind.InjectDownstream,
            BuildFrame(clientMac, _config.DownstreamMac, translated));
    }

    /// <summary>
    /// True si el paquete entrante va dirigido a un puerto (TCP/UDP)
    /// o identificador (ICMP echo reply) del rango NAT dedicado.
    /// Fragmentos: sin puerto visible no se clasifica como NAT (el
    /// driver tampoco los consume en el upstream).
    /// </summary>
    private bool IsNatInboundPort(byte[] frame, int ipOffset, Ipv4Header ip)
    {
        if (ip.Fragmented) return false;
        int l4 = ipOffset + ip.Ihl;
        ushort port;
        switch (ip.Protocol)
        {
            case 6: // TCP
            case 17: // UDP
                if (frame.Length < l4 + 4) return false;
                port = ReadU16(frame, l4 + 2);
                break;
            case 1: // ICMP: solo echo reply (tipo 0), id en +4
                if (frame.Length < l4 + 6 || frame[l4] != 0) return false;
                port = ReadU16(frame, l4 + 4);
                break;
            default:
                return false;
        }
        return port >= _inboundPortRangeStart && port <= _inboundPortRangeEnd;
    }

    /// <summary>
    /// Aprende IP->MAC. Sin autoridad (trafico de cliente o ARP)
    /// solo aprende IPs nuevas: una IP ya conocida con otra MAC NO
    /// se sobrescribe (M-05), la primera MAC vista manda. Solo una
    /// concesion DHCP autoritativa (<paramref name="authoritative"/>)
    /// puede cambiarla, p. ej. al reasignar la IP a otro cliente.
    /// Devuelve si la tabla quedo con esa MAC para esa IP.
    /// </summary>
    private bool LearnClientLocked(uint ip, byte[] mac, bool authoritative)
    {
        // Nunca aprender una MAC no unicast o cero: envenenaria la
        // entrega de respuestas (defensa en profundidad; los
        // llamadores ya lo filtran).
        if ((mac[0] & 1) != 0
            || (mac[0] | mac[1] | mac[2] | mac[3] | mac[4] | mac[5]) == 0)
            return false;
        if (_clientMacs.TryGetValue(ip, out byte[]? known))
        {
            if (known.AsSpan().SequenceEqual(mac))
                return true;
            if (!authoritative)
                return false; // no envenenar una IP ya conocida
            _clientMacs[ip] = (byte[])mac.Clone();
            return true;
        }
        if (_clientMacs.Count >= MaxLearnedClients)
            return false; // acotado: no crecer sin limite por spoofing
        _clientMacs[ip] = (byte[])mac.Clone();
        return true;
    }

    private void LearnFromArpLocked(byte[] frame, int arpOffset, byte[] srcMac)
    {
        // ARP Ethernet/IPv4: SHA en +8, SPA en +14. Solo si es de la
        // red interna, la MAC Ethernet coincide con SHA y no
        // contradice una MAC ya conocida/sembrada: un ARP suelto no
        // debe envenenar la tabla de clientes.
        if (frame.Length < arpOffset + 28) return;
        if (ReadU16(frame, arpOffset) != 1       // Ethernet
            || ReadU16(frame, arpOffset + 2) != 0x0800
            || frame[arpOffset + 4] != 6
            || frame[arpOffset + 5] != 4)
            return;
        if ((srcMac[0] & 1) != 0
            || !frame.AsSpan(arpOffset + 8, 6).SequenceEqual(srcMac))
            return;
        uint spa = ReadU32(frame, arpOffset + 14);
        if ((spa & _internalMask) != _internalNetwork
            || spa == _gatewayIp
            || spa == _internalNetwork
            || spa == (_internalNetwork | ~_internalMask))
            return;
        // Sin autoridad: LearnClientLocked no sobrescribe una IP
        // ya conocida con otra MAC (M-05, igual que el trafico IP).
        LearnClientLocked(spa, srcMac, authoritative: false);
    }

    private static byte[] BuildFrame(byte[] dstMac, byte[] srcMac, byte[] ipPacket)
    {
        var frame = new byte[14 + ipPacket.Length];
        dstMac.CopyTo(frame, 0);
        srcMac.CopyTo(frame, 6);
        frame[12] = 0x08;
        frame[13] = 0x00;
        ipPacket.CopyTo(frame, 14);
        return frame;
    }

    private readonly struct Ipv4Header
    {
        public required uint SrcIp { get; init; }
        public required uint DstIp { get; init; }
        public required byte Protocol { get; init; }
        public required int Ihl { get; init; }
        public required int TotalLength { get; init; }
        public required bool Fragmented { get; init; }
    }

    private static bool TryParseEthernet(
        byte[] frame, out int payloadOffset, out ushort etherType, out byte[] srcMac)
    {
        payloadOffset = 0;
        etherType = 0;
        srcMac = Array.Empty<byte>();
        if (frame.Length < 14) return false;
        srcMac = frame[6..12];
        int offset = 12;
        etherType = ReadU16(frame, offset);
        // Hasta dos etiquetas VLAN (802.1Q / QinQ): se saltan; la
        // trama inyectada se construye sin VLAN.
        for (int tags = 0; tags < 2 && etherType is 0x8100 or 0x88A8; tags++)
        {
            if (frame.Length < offset + 6) return false;
            offset += 4;
            etherType = ReadU16(frame, offset);
        }
        payloadOffset = offset + 2;
        return frame.Length >= payloadOffset;
    }

    private static bool TryParseIpv4Header(
        byte[] frame, int offset, out Ipv4Header ip)
    {
        ip = default;
        if (frame.Length < offset + 20) return false;
        if ((frame[offset] >> 4) != 4) return false;
        int ihl = (frame[offset] & 0x0F) * 4;
        if (ihl < 20 || frame.Length < offset + ihl) return false;
        int totalLength = ReadU16(frame, offset + 2);
        if (totalLength < ihl) return false;
        int frag = ReadU16(frame, offset + 6);
        ip = new Ipv4Header
        {
            SrcIp = ReadU32(frame, offset + 12),
            DstIp = ReadU32(frame, offset + 16),
            Protocol = frame[offset + 9],
            Ihl = ihl,
            TotalLength = totalLength,
            Fragmented = (frag & 0x2000) != 0 || (frag & 0x1FFF) != 0,
        };
        return true;
    }

    private static (uint Network, uint Mask) ParseCidr(string cidr)
    {
        var parts = cidr.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var net)
            || !int.TryParse(parts[1], out int bits) || bits is < 0 or > 32)
            throw new ArgumentException($"CIDR invalido: {cidr}", nameof(cidr));
        uint mask = bits == 0 ? 0u : 0xFFFFFFFFu << (32 - bits);
        return (ToUInt(net) & mask, mask);
    }

    private static ushort ReadU16(byte[] b, int offset) =>
        (ushort)(b[offset] << 8 | b[offset + 1]);

    private static uint ReadU32(byte[] b, int offset) =>
        (uint)(b[offset] << 24 | b[offset + 1] << 16
               | b[offset + 2] << 8 | b[offset + 3]);

    private static uint ToUInt(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            throw new ArgumentException($"Solo IPv4: {address}", nameof(address));
        return ReadU32(bytes, 0);
    }

    private static IPAddress ToIp(uint ip) => new(new[]
    {
        (byte)(ip >> 24), (byte)(ip >> 16), (byte)(ip >> 8), (byte)ip,
    });
}

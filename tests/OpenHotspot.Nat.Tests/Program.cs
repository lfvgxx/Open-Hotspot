// Tests sinteticos del motor NAT (T009). Sin NuGet: aserciones propias.
// El builder de paquetes y el verificador de checksums de este archivo
// son implementaciones independientes de las del motor (suma con
// acarreo en cada paso, construccion campo a campo), para que un error
// compartido no se tape a si mismo.
// Uso: dotnet run --project tests/OpenHotspot.Nat.Tests -c Release

using System.Net;
using OpenHotspot.Nat;

int passed = 0, failed = 0;
void Check(bool condition, string name)
{
    if (condition) { passed++; }
    else { failed++; Console.WriteLine($"FALLO: {name}"); }
}
void Eq<T>(T expected, T actual, string name) =>
    Check(EqualityComparer<T>.Default.Equals(expected, actual),
        $"{name} (esperado {expected}, obtenido {actual})");

// ---------- builder independiente ----------
static ushort Sum16(IEnumerable<byte> data)
{
    int sum = 0;
    var bytes = data.ToArray();
    for (int i = 0; i < bytes.Length; i += 2)
    {
        int word = bytes[i] << 8;
        if (i + 1 < bytes.Length) word |= bytes[i + 1];
        sum += word;
        sum = (sum & 0xFFFF) + (sum >> 16); // acarreo en cada paso
    }
    return (ushort)~sum;
}
static byte[] Ip(string s) => IPAddress.Parse(s).GetAddressBytes();
static void Put16(byte[] b, int off, int v) { b[off] = (byte)(v >> 8); b[off + 1] = (byte)v; }
static int Get16(byte[] b, int off) => b[off] << 8 | b[off + 1];
static string GetIp(byte[] b, int off) => new IPAddress(b[off..(off + 4)]).ToString();

static byte[] Packet(string src, string dst, byte proto, byte[] l4,
    int ttl = 64, int fragField = 0, byte[]? ipOptions = null, bool badIpChecksum = false)
{
    int ihl = 20 + (ipOptions?.Length ?? 0);
    var p = new byte[ihl + l4.Length];
    p[0] = (byte)(0x40 | (ihl / 4));
    Put16(p, 2, p.Length);
    Put16(p, 4, 0x1234); // id
    Put16(p, 6, fragField);
    p[8] = (byte)ttl;
    p[9] = proto;
    Ip(src).CopyTo(p, 12);
    Ip(dst).CopyTo(p, 16);
    ipOptions?.CopyTo(p, 20);
    l4.CopyTo(p, ihl);
    Put16(p, 10, Sum16(p[..ihl]) ^ (badIpChecksum ? 0x00FF : 0));
    return p;
}
static byte[] Udp(string src, string dst, int sport, int dport, byte[] payload,
    bool zeroChecksum = false)
{
    var l4 = new byte[8 + payload.Length];
    Put16(l4, 0, sport); Put16(l4, 2, dport); Put16(l4, 4, l4.Length);
    payload.CopyTo(l4, 8);
    if (!zeroChecksum)
        Put16(l4, 6, Sum16(Ip(src).Concat(Ip(dst))
            .Concat(new byte[] { 0, 17, (byte)(l4.Length >> 8), (byte)l4.Length })
            .Concat(l4)));
    return Packet(src, dst, 17, l4);
}
static byte[] Tcp(string src, string dst, int sport, int dport, byte flags, byte[]? payload = null)
{
    payload ??= Array.Empty<byte>();
    var l4 = new byte[20 + payload.Length];
    Put16(l4, 0, sport); Put16(l4, 2, dport);
    l4[12] = 0x50; l4[13] = flags;
    Put16(l4, 14, 65535);
    payload.CopyTo(l4, 20);
    Put16(l4, 16, Sum16(Ip(src).Concat(Ip(dst))
        .Concat(new byte[] { 0, 6, (byte)(l4.Length >> 8), (byte)l4.Length })
        .Concat(l4)));
    return Packet(src, dst, 6, l4);
}
static byte[] IcmpEcho(string src, string dst, byte type, int id, byte[] payload)
{
    var l4 = new byte[8 + payload.Length];
    l4[0] = type; Put16(l4, 4, id); Put16(l4, 6, 1);
    payload.CopyTo(l4, 8);
    Put16(l4, 2, Sum16(l4));
    return Packet(src, dst, 1, l4);
}
// Verificacion independiente: checksum correcto => suma total 0xFFFF.
static bool IpChecksumOk(byte[] p) => Sum16(p[..((p[0] & 0xF) * 4)]) == 0;
static bool L4ChecksumOk(byte[] p)
{
    int ihl = (p[0] & 0xF) * 4;
    int len = Get16(p, 2) - ihl;
    if (p[9] == 1) return Sum16(p[ihl..(ihl + len)]) == 0;
    if (p[9] == 17) len = Get16(p, ihl + 4);
    var pseudo = p[12..20].Concat(new byte[] { 0, p[9], (byte)(len >> 8), (byte)len });
    return Sum16(pseudo.Concat(p[ihl..(ihl + len)])) == 0;
}

const string Ext = "203.0.113.7";       // IP externa (TEST-NET-3)
const string ClientA = "192.168.138.161";
const string ClientB = "192.168.138.162";
const string Server = "198.51.100.9";   // TEST-NET-2
var now = DateTimeOffset.UnixEpoch;
NatEngine NewEngine(NatOptions? extra = null) => new(
    extra ?? new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
    },
    () => now);

// ---------- UDP ida y vuelta, preservacion de puerto ----------
{
    var nat = NewEngine();
    var out1 = nat.TranslateOutbound(Udp(ClientA, Server, 50000, 53, new byte[] { 1, 2, 3 }));
    Check(out1.Translated, "UDP salida traducido");
    Eq(Ext, GetIp(out1.Packet!, 12), "UDP salida IP origen = externa");
    Eq(Server, GetIp(out1.Packet!, 16), "UDP salida IP destino intacta");
    Eq(50000, Get16(out1.Packet!, 20), "UDP puerto preservado");
    Eq(63, (int)out1.Packet![8], "TTL decrementado");
    Check(IpChecksumOk(out1.Packet!) && L4ChecksumOk(out1.Packet!), "UDP checksums validos");

    var in1 = nat.TranslateInbound(Udp(Server, Ext, 53, 50000, new byte[] { 4, 5 }));
    Check(in1.Translated, "UDP entrada traducido");
    Eq(ClientA, GetIp(in1.Packet!, 16), "UDP entrada destino = cliente");
    Eq(50000, Get16(in1.Packet!, 22), "UDP entrada puerto destino = interno");
    Check(IpChecksumOk(in1.Packet!) && L4ChecksumOk(in1.Packet!), "UDP entrada checksums validos");

    // Mismo endpoint interno a otro destino: mismo puerto externo (EIM).
    var out2 = nat.TranslateOutbound(Udp(ClientA, "198.51.100.10", 50000, 1234, new byte[] { 9 }));
    Eq(50000, Get16(out2.Packet!, 20), "EIM: mismo puerto externo a otro destino");
    // Entrada desde la segunda IP contactada, puerto distinto: ADF lo permite.
    Check(nat.TranslateInbound(Udp("198.51.100.10", Ext, 9999, 50000, new byte[] { 1 })).Translated,
        "ADF: entrada de IP contactada con otro puerto");
    // Entrada de IP nunca contactada: filtrada.
    Eq(NatDropReason.NoMapping,
        nat.TranslateInbound(Udp("198.51.100.99", Ext, 53, 50000, new byte[] { 1 })).DropReason,
        "ADF: entrada de IP no contactada descartada");
}

// ---------- colision de puertos entre dos clientes ----------
{
    var nat = NewEngine();
    var a = nat.TranslateOutbound(Udp(ClientA, Server, 50000, 53, new byte[] { 1 }));
    var b = nat.TranslateOutbound(Udp(ClientB, Server, 50000, 53, new byte[] { 2 }));
    Eq(50000, Get16(a.Packet!, 20), "colision: primero preserva");
    Check(Get16(b.Packet!, 20) != 50000, "colision: segundo recibe otro puerto");
    int bPort = Get16(b.Packet!, 20);
    var backB = nat.TranslateInbound(Udp(Server, Ext, 53, bPort, new byte[] { 3 }));
    Eq(ClientB, GetIp(backB.Packet!, 16), "colision: respuesta va al cliente B");
    Eq(50000, Get16(backB.Packet!, 22), "colision: puerto interno de B restaurado");
    var backA = nat.TranslateInbound(Udp(Server, Ext, 53, 50000, new byte[] { 3 }));
    Eq(ClientA, GetIp(backA.Packet!, 16), "colision: respuesta va al cliente A");
}

// ---------- TCP: SYN, establecido, FIN, RST ----------
{
    var nat = NewEngine();
    var syn = nat.TranslateOutbound(Tcp(ClientA, Server, 40000, 443, 0x02));
    Check(syn.Translated && IpChecksumOk(syn.Packet!) && L4ChecksumOk(syn.Packet!),
        "TCP SYN traducido con checksums");
    var synAck = nat.TranslateInbound(Tcp(Server, Ext, 443, 40000, 0x12));
    Check(synAck.Translated, "TCP SYN-ACK entra");
    Eq(ClientA, GetIp(synAck.Packet!, 16), "TCP SYN-ACK destino cliente");
    Check(nat.TranslateOutbound(Tcp(ClientA, Server, 40000, 443, 0x10)).Translated, "TCP ACK sale");
    var data = nat.TranslateInbound(Tcp(Server, Ext, 443, 40000, 0x18, new byte[100]));
    Check(data.Translated && L4ChecksumOk(data.Packet!), "TCP datos entran con checksum");

    // Establecido: sobrevive mucho mas que el timeout transitorio.
    now += TimeSpan.FromHours(1);
    Check(nat.TranslateInbound(Tcp(Server, Ext, 443, 40000, 0x10)).Translated,
        "TCP establecido vivo tras 1 h");
    // FIN de ambos lados: muere en el timeout de cierre (30 s).
    nat.TranslateOutbound(Tcp(ClientA, Server, 40000, 443, 0x11));
    nat.TranslateInbound(Tcp(Server, Ext, 443, 40000, 0x11));
    now += TimeSpan.FromSeconds(31);
    Eq(NatDropReason.NoMapping,
        nat.TranslateInbound(Tcp(Server, Ext, 443, 40000, 0x10)).DropReason,
        "TCP FIN ambos lados expira a los 30 s");
    now = DateTimeOffset.UnixEpoch;

    // RST: cierre corto tambien.
    var nat2 = NewEngine();
    nat2.TranslateOutbound(Tcp(ClientA, Server, 40001, 443, 0x02));
    nat2.TranslateInbound(Tcp(Server, Ext, 443, 40001, 0x14)); // RST+ACK
    now += TimeSpan.FromSeconds(31);
    Eq(NatDropReason.NoMapping,
        nat2.TranslateInbound(Tcp(Server, Ext, 443, 40001, 0x10)).DropReason,
        "TCP RST expira a los 30 s");
    now = DateTimeOffset.UnixEpoch;

    // SYN sin respuesta: timeout transitorio 4 min.
    var nat3 = NewEngine();
    nat3.TranslateOutbound(Tcp(ClientA, Server, 40002, 443, 0x02));
    now += TimeSpan.FromMinutes(3);
    Check(nat3.TranslateInbound(Tcp(Server, Ext, 443, 40002, 0x12)).Translated,
        "TCP SYN vivo a los 3 min");
    now = DateTimeOffset.UnixEpoch;
    var nat4 = NewEngine();
    nat4.TranslateOutbound(Tcp(ClientA, Server, 40003, 443, 0x02));
    now += TimeSpan.FromMinutes(5);
    Eq(NatDropReason.NoMapping,
        nat4.TranslateInbound(Tcp(Server, Ext, 443, 40003, 0x12)).DropReason,
        "TCP SYN expirado a los 5 min");
    now = DateTimeOffset.UnixEpoch;
}

// ---------- ICMP echo ----------
{
    var nat = NewEngine();
    var req = nat.TranslateOutbound(IcmpEcho(ClientA, Server, 8, 0xBEEF, new byte[] { 7, 7 }));
    Check(req.Translated, "ICMP echo request traducido");
    Eq(Ext, GetIp(req.Packet!, 12), "ICMP origen externo");
    Check(IpChecksumOk(req.Packet!) && L4ChecksumOk(req.Packet!), "ICMP checksums validos");
    var rep = nat.TranslateInbound(IcmpEcho(Server, Ext, 0, 0xBEEF, new byte[] { 7, 7 }));
    Check(rep.Translated, "ICMP echo reply entra");
    Eq(ClientA, GetIp(rep.Packet!, 16), "ICMP reply destino cliente");
    Eq(0xBEEF, Get16(rep.Packet!, 24), "ICMP identificador preservado/restaurado");
    // Otro cliente con el mismo identificador: identificador externo distinto.
    var reqB = nat.TranslateOutbound(IcmpEcho(ClientB, Server, 8, 0xBEEF, new byte[] { 1 }));
    Check(Get16(reqB.Packet!, 24) != 0xBEEF, "ICMP colision de identificador resuelta");
    // Tipo no echo: descarte contado.
    var unreach = Packet(Server, Ext, 1, new byte[] { 3, 1, 0, 0, 0, 0, 0, 0 });
    Eq(NatDropReason.UnsupportedIcmpType, nat.TranslateInbound(unreach).DropReason,
        "ICMP destination unreachable descartado (escalon actual)");
}

// ---------- timeouts UDP / expiracion / barrido ----------
{
    var nat = NewEngine();
    nat.TranslateOutbound(Udp(ClientA, Server, 51000, 53, new byte[] { 1 }));
    now += TimeSpan.FromSeconds(299);
    Check(nat.TranslateInbound(Udp(Server, Ext, 53, 51000, new byte[] { 1 })).Translated,
        "UDP vivo a los 299 s (timeout 300 s)");
    now += TimeSpan.FromSeconds(301); // la entrada anterior renovo el mapeo
    Eq(NatDropReason.NoMapping,
        nat.TranslateInbound(Udp(Server, Ext, 53, 51000, new byte[] { 1 })).DropReason,
        "UDP expirado tras 300 s sin trafico");
    Eq(1, nat.ExpireMappings(), "barrido expira el mapeo vencido");
    Eq(0, nat.Statistics.ActiveMappings, "sin mapeos activos tras barrido");
    Check(nat.Statistics.MappingsExpired >= 1, "estadistica de expirados");
    now = DateTimeOffset.UnixEpoch;
}

// ---------- hairpinning ----------
{
    var nat = NewEngine();
    // B abre mapeo UDP 52000 (preservado).
    nat.TranslateOutbound(Udp(ClientB, Server, 52000, 9999, new byte[] { 1 }));
    // A envia a la IP externa:puerto de B.
    var hp = nat.TranslateOutbound(Udp(ClientA, Ext, 53000, 52000, new byte[] { 42 }));
    Check(hp.Translated && hp.Hairpin, "hairpin detectado y marcado");
    Eq(ClientB, GetIp(hp.Packet!, 16), "hairpin destino = cliente B interno");
    Eq(52000, Get16(hp.Packet!, 22), "hairpin puerto destino interno");
    Eq(Ext, GetIp(hp.Packet!, 12), "hairpin origen = IP externa (respuesta via NAT)");
    Check(IpChecksumOk(hp.Packet!) && L4ChecksumOk(hp.Packet!), "hairpin checksums validos");
    // La respuesta de B a Ext:53000 tambien es hairpin hacia A.
    var hpBack = nat.TranslateOutbound(Udp(ClientB, Ext, 52000, 53000, new byte[] { 43 }));
    Check(hpBack.Translated && hpBack.Hairpin, "hairpin de vuelta");
    Eq(ClientA, GetIp(hpBack.Packet!, 16), "hairpin de vuelta destino A");
}

// ---------- malformados y descartes ----------
{
    var nat = NewEngine();
    Eq(NatDropReason.Malformed, nat.TranslateOutbound(new byte[] { 0x45, 0, 0 }).DropReason,
        "truncado descartado");
    Eq(NatDropReason.NotIpv4, nat.TranslateOutbound(new byte[40]).DropReason,
        "no IPv4 descartado");
    var frag = Packet(ClientA, Server, 17,
        new byte[] { 0, 1, 0, 2, 0, 8, 0, 0 }, fragField: 0x2000);
    Eq(NatDropReason.Fragmented, nat.TranslateOutbound(frag).DropReason,
        "fragmento MF descartado");
    var frag2 = Packet(ClientA, Server, 17,
        new byte[] { 0, 1, 0, 2, 0, 8, 0, 0 }, fragField: 0x0001);
    Eq(NatDropReason.Fragmented, nat.TranslateOutbound(frag2).DropReason,
        "fragmento con offset descartado");
    var badSum = Packet(ClientA, Server, 17,
        new byte[] { 0, 1, 0, 2, 0, 8, 0, 0 }, badIpChecksum: true);
    Eq(NatDropReason.BadIpChecksum, nat.TranslateOutbound(badSum).DropReason,
        "checksum IP malo descartado");
    Eq(NatDropReason.UnsupportedProtocol,
        nat.TranslateOutbound(Packet(ClientA, Server, 47, new byte[8])).DropReason,
        "protocolo GRE descartado");
    Eq(NatDropReason.TtlExpired,
        nat.TranslateOutbound(Packet(ClientA, Server, 17,
            new byte[] { 0, 1, 0, 2, 0, 8, 0, 0 }, ttl: 1)).DropReason,
        "TTL 1 descartado");
    Eq(NatDropReason.SourceNotInternal,
        nat.TranslateOutbound(Udp("10.0.0.5", Server, 50000, 53, new byte[] { 1 })).DropReason,
        "origen fuera de la red interna descartado");
    Eq(NatDropReason.NoMapping,
        nat.TranslateInbound(Udp(Server, Ext, 53, 60000, new byte[] { 1 })).DropReason,
        "entrada sin mapeo descartada");
    // UDP con longitud incoherente.
    var badUdp = Udp(ClientA, Server, 50000, 53, new byte[] { 1 });
    Put16(badUdp, 24, 9999);
    Eq(NatDropReason.Malformed, nat.TranslateOutbound(badUdp).DropReason,
        "UDP longitud incoherente descartado");
    // TCP con data offset incoherente.
    var badTcp = Tcp(ClientA, Server, 50000, 443, 0x02);
    badTcp[32] = 0x10;
    Eq(NatDropReason.Malformed, nat.TranslateOutbound(badTcp).DropReason,
        "TCP data offset incoherente descartado");
    Check(nat.Statistics.TotalDrops >= 10, "descartes contados en estadisticas");
}

// ---------- opciones IP, payload impar, checksum UDP cero ----------
{
    var nat = NewEngine();
    var withOptions = Packet(ClientA, Server, 17,
        new byte[] { 0xC3, 0x50, 0, 53, 0, 11, 0, 0, 1, 2, 3 },
        ipOptions: new byte[] { 1, 1, 1, 0 }); // NOPs + fin
    // checksum UDP del builder manual: lo dejamos a cero (valido) y el
    // motor debe salir con checksum calculado.
    var r = nat.TranslateOutbound(withOptions);
    Check(r.Translated, "opciones IP + payload impar traducido");
    Check(IpChecksumOk(r.Packet!) && L4ChecksumOk(r.Packet!),
        "checksums validos con opciones IP y payload impar");
    Check(Get16(r.Packet!, 24 + 6) != 0, "UDP checksum cero a la entrada, calculado a la salida");

    var zeroIn = nat.TranslateInbound(Udp(Server, Ext, 53, 50000, new byte[] { 5 },
        zeroChecksum: true));
    Check(zeroIn.Translated && L4ChecksumOk(zeroIn.Packet!),
        "UDP checksum cero entrante aceptado y recalculado");
}

// ---------- limite de tabla y rango de puertos ----------
{
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        MaxMappings = 2,
        PortRangeStart = 60000,
        PortRangeEnd = 60001,
    });
    // Puertos internos ocupados por preservacion fuera de rango tambien
    // cuentan como mapeo; el limite es de mapeos.
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1000, 53, new byte[] { 1 })).Translated, "limite: mapeo 1");
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1001, 53, new byte[] { 1 })).Translated, "limite: mapeo 2");
    Eq(NatDropReason.TableFull,
        nat.TranslateOutbound(Udp(ClientA, Server, 1002, 53, new byte[] { 1 })).DropReason,
        "limite: tercer mapeo descartado TableFull");
    // Tras expirar, hay sitio otra vez.
    now += TimeSpan.FromSeconds(301); // timeout UDP 300 s
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1002, 53, new byte[] { 1 })).Translated,
        "limite: tras expiracion se acepta de nuevo");
    now = DateTimeOffset.UnixEpoch;
}


// ---------- integracion: rango dedicado sin preservacion + MSS ----------
{
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
        MaxTcpMss = 1452,
    });
    var udp = nat.TranslateOutbound(Udp(ClientA, Server, 50000, 53, new byte[] { 1 }));
    Check(udp.Translated && Get16(udp.Packet!, 20) is >= 32768 and <= 49151,
        "rango dedicado: puerto externo dentro de 32768-49151 sin preservar");
    // SYN con MSS 1460 -> clamp a 1452; SYN-ACK entrante tambien.
    var synL4 = new byte[24];
    Put16(synL4, 0, 40000); Put16(synL4, 2, 443);
    synL4[12] = 0x60; synL4[13] = 0x02; Put16(synL4, 14, 65535);
    synL4[20] = 2; synL4[21] = 4; Put16(synL4, 22, 1460);
    Put16(synL4, 16, Sum16(Ip(ClientA).Concat(Ip(Server))
        .Concat(new byte[] { 0, 6, 0, 24 }).Concat(synL4)));
    var syn = nat.TranslateOutbound(Packet(ClientA, Server, 6, synL4));
    Check(syn.Translated && Get16(syn.Packet!, 42) == 1452 && L4ChecksumOk(syn.Packet!),
        "MSS clamp en SYN saliente con checksum valido");
    int extPort = Get16(syn.Packet!, 20);
    var ackL4 = new byte[24];
    Put16(ackL4, 0, 443); Put16(ackL4, 2, extPort);
    ackL4[12] = 0x60; ackL4[13] = 0x12; Put16(ackL4, 14, 65535);
    ackL4[20] = 2; ackL4[21] = 4; Put16(ackL4, 22, 1460);
    Put16(ackL4, 16, Sum16(Ip(Server).Concat(Ip(Ext))
        .Concat(new byte[] { 0, 6, 0, 24 }).Concat(ackL4)));
    var synAck = nat.TranslateInbound(Packet(Server, Ext, 6, ackL4));
    Check(synAck.Translated && Get16(synAck.Packet!, 42) == 1452,
        "MSS clamp en SYN-ACK entrante");
}

// ---------- router de tramas (clasificacion captura -> inyeccion) ----------
{
    byte[] Mac(string s) => s.Split(':').Select(x => Convert.ToByte(x, 16)).ToArray();
    byte[] Frame(byte[] dst, byte[] src, ushort type, byte[] payload)
    {
        var f = new byte[14 + payload.Length];
        dst.CopyTo(f, 0); src.CopyTo(f, 6); Put16(f, 12, type);
        payload.CopyTo(f, 14);
        return f;
    }
    var apMac = Mac("02:00:00:00:00:01");
    var upMac = Mac("02:00:00:00:00:02");
    var clientMac = Mac("02:00:00:00:00:0A");
    var clientBMac = Mac("02:00:00:00:00:0B");
    var gwMac = Mac("02:00:00:00:00:FE");
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    var router = new NatFrameRouter(new NatRouterConfig
    {
        GatewayAddress = IPAddress.Parse("192.168.138.1"),
        InternalNetworkCidr = "192.168.138.0/24",
        ExternalAddress = IPAddress.Parse(Ext),
        UpstreamNetworkCidr = "192.168.1.0/24",
        UpstreamGateway = IPAddress.Parse("192.168.1.1"),
        DownstreamIfIndex = 10, DownstreamNetLuid = 100,
        DownstreamMac = apMac,
        UpstreamIfIndex = 20, UpstreamNetLuid = 200,
        UpstreamMac = upMac,
    }, nat, ip => ip.ToString() == "192.168.1.1" ? gwMac : null);
    CapturedFrame RxDown(byte[] f) => new(CapturedDirection.Rx, 10, 100, f);
    CapturedFrame RxUp(byte[] f) => new(CapturedDirection.Rx, 20, 200, f);

    // Salida de cliente: inyectar por upstream, MAC destino = puerta
    // upstream, origen = MAC upstream, IP origen traducida.
    var outDecision = router.Process(RxDown(Frame(apMac, clientMac, 0x0800,
        Udp(ClientA, Server, 50000, 53, new byte[] { 9 }))));
    Eq(RouteDecisionKind.InjectUpstream, outDecision.Kind,
        "router: salida de cliente -> inyectar upstream");
    Check(outDecision.FrameToInject![..6].SequenceEqual(gwMac)
        && outDecision.FrameToInject[6..12].SequenceEqual(upMac)
        && GetIp(outDecision.FrameToInject, 14 + 12) == Ext,
        "router: trama saliente con MACs e IP traducida correctas");
    int mappedPort = Get16(outDecision.FrameToInject!, 14 + 20);
    Check(mappedPort is >= 32768 and <= 49151,
        "router: puerto mapeado en rango dedicado");

    // Respuesta upstream al puerto mapeado: inyectar por el AP al cliente.
    var inDecision = router.Process(RxUp(Frame(upMac, gwMac, 0x0800,
        Udp(Server, Ext, 53, mappedPort, new byte[] { 7 }))));
    Eq(RouteDecisionKind.InjectDownstream, inDecision.Kind,
        "router: respuesta NAT -> inyectar downstream");
    Check(inDecision.FrameToInject![..6].SequenceEqual(clientMac)
        && GetIp(inDecision.FrameToInject, 14 + 16) == ClientA,
        "router: respuesta entregada a la MAC/IP del cliente");

    // Trafico propio del PC en upstream (puerto efimero): ignorar.
    Eq(RouteDecisionKind.IgnoreHostTraffic, router.Process(RxUp(
        Frame(upMac, gwMac, 0x0800,
            Udp(Server, Ext, 443, 52000, new byte[] { 1 })))).Kind,
        "router: respuesta a puerto efimero del PC ignorada");
    // Eco TX de lo inyectado: ignorar (sin bucle).
    Eq(RouteDecisionKind.IgnoreHostTraffic, router.Process(
        new CapturedFrame(CapturedDirection.Tx, 20, 200,
            outDecision.FrameToInject!)).Kind,
        "router: eco TX ignorado");
    // DNS a la gateway y DHCP: local, lo atiende la pila.
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(RxDown(
        Frame(apMac, clientMac, 0x0800,
            Udp(ClientA, "192.168.138.1", 50001, 53, new byte[] { 1 })))).Kind,
        "router: DNS a la gateway es local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(RxDown(
        Frame(Mac("FF:FF:FF:FF:FF:FF"), clientMac, 0x0800,
            Udp("0.0.0.0", "255.255.255.255", 68, 67, new byte[] { 1 })))).Kind,
        "router: DHCP broadcast es local");
    // Cliente a cliente y multicast local: local.
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(RxDown(
        Frame(clientBMac, clientMac, 0x0800,
            Udp(ClientA, ClientB, 50002, 50003, new byte[] { 1 })))).Kind,
        "router: cliente a cliente es local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(RxDown(
        Frame(Mac("01:00:5E:00:00:FB"), clientMac, 0x0800,
            Udp(ClientA, "224.0.0.251", 5353, 5353, new byte[] { 1 })))).Kind,
        "router: multicast mDNS es local");
    // ARP de cliente: local y aprende la MAC.
    var arp = new byte[28];
    Put16(arp, 0, 1); Put16(arp, 2, 0x0800); arp[4] = 6; arp[5] = 4;
    Put16(arp, 6, 1); clientBMac.CopyTo(arp, 8);
    Ip(ClientB).CopyTo(arp, 14); Ip("192.168.138.1").CopyTo(arp, 24);
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(RxDown(
        Frame(Mac("FF:FF:FF:FF:FF:FF"), clientBMac, 0x0806, arp))).Kind,
        "router: ARP es local");
    // Otro adaptador: ajeno.
    Eq(RouteDecisionKind.IgnoreForeign, router.Process(
        new CapturedFrame(CapturedDirection.Rx, 99, 900,
            Frame(apMac, clientMac, 0x0800,
                Udp(ClientA, Server, 50000, 53, new byte[] { 1 })))).Kind,
        "router: otro adaptador ignorado");
    // Entrante al rango NAT sin mapeo: descarte del motor.
    var noMapping = router.Process(RxUp(Frame(upMac, gwMac, 0x0800,
        Udp(Server, Ext, 53, 40000, new byte[] { 1 }))));
    Check(noMapping.Kind == RouteDecisionKind.DropByNat
        && noMapping.DropReason == NatDropReason.NoMapping,
        "router: entrante sin mapeo descartado por el NAT");
    // Trama truncada de cliente: descarte contado, no inyeccion.
    Eq(RouteDecisionKind.DropMalformed, router.Process(
        new CapturedFrame(CapturedDirection.Rx, 10, 100,
            Frame(apMac, clientMac, 0x0800,
                Udp(ClientA, Server, 50004, 53, new byte[100])),
            Truncated: true)).Kind,
        "router: trama truncada descartada");
    // Destino en la subred upstream: siguiente salto = el destino;
    // sin MAC conocida se descarta contado.
    Eq(RouteDecisionKind.DropNeighborUnknown, router.Process(RxDown(
        Frame(apMac, clientMac, 0x0800,
            Udp(ClientA, "192.168.1.50", 50005, 80, new byte[] { 1 })))).Kind,
        "router: vecino upstream sin MAC descartado contado");
    // Hairpinning: A envia a la IP externa:puerto mapeado de B.
    var bOut = router.Process(RxDown(Frame(apMac, clientBMac, 0x0800,
        Udp(ClientB, Server, 51000, 53, new byte[] { 1 }))));
    int bPort = Get16(bOut.FrameToInject!, 14 + 20);
    var hairpin = router.Process(RxDown(Frame(apMac, clientMac, 0x0800,
        Udp(ClientA, Ext, 52000, bPort, new byte[] { 3 }))));
    Check(hairpin.Kind == RouteDecisionKind.InjectDownstream && hairpin.Hairpin
        && hairpin.FrameToInject![..6].SequenceEqual(clientBMac),
        "router: hairpinning vuelve por el AP al otro cliente");
    // VLAN en la trama capturada: se clasifica igual, inyeccion sin VLAN.
    var vlanPayload = Udp(ClientA, Server, 50006, 53, new byte[] { 1 });
    var vlanFrame = new byte[18 + vlanPayload.Length];
    apMac.CopyTo(vlanFrame, 0); clientMac.CopyTo(vlanFrame, 6);
    Put16(vlanFrame, 12, 0x8100); Put16(vlanFrame, 14, 7);
    Put16(vlanFrame, 16, 0x0800); vlanPayload.CopyTo(vlanFrame, 18);
    var vlanDecision = router.Process(RxDown(vlanFrame));
    Check(vlanDecision.Kind == RouteDecisionKind.InjectUpstream
        && Get16(vlanDecision.FrameToInject!, 12) == 0x0800,
        "router: trama con VLAN clasificada, inyeccion sin VLAN");
    // Estadisticas coherentes con lo procesado.
    var stats = router.Statistics;
    Check(stats.InjectedUpstream == 3 && stats.InjectedDownstream == 2
        && stats.Hairpin == 1 && stats.LearnedClients == 2,
        "router: estadisticas coherentes");
}


// ---------- auditoria 2026-12-28: cuotas, checksums, spoof ----------
{
    // Cuota por cliente: un cliente no ocupa toda la tabla.
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        MaxMappingsPerClient = 2,
    });
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1000, 53, new byte[] { 1 })).Translated,
        "cuota: mapeo 1 del cliente A");
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1001, 53, new byte[] { 1 })).Translated,
        "cuota: mapeo 2 del cliente A");
    Eq(NatDropReason.TableFull,
        nat.TranslateOutbound(Udp(ClientA, Server, 1002, 53, new byte[] { 1 })).DropReason,
        "cuota: tercer mapeo del mismo cliente rechazado");
    Check(nat.TranslateOutbound(Udp(ClientB, Server, 1002, 53, new byte[] { 1 })).Translated,
        "cuota: otro cliente sigue teniendo NAT");

    // ContactedIps acotado FIFO: la IP mas antigua sale del filtro.
    var nat2 = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        MaxContactedIpsPerMapping = 2,
    });
    nat2.TranslateOutbound(Udp(ClientA, "198.51.100.1", 50000, 53, new byte[] { 1 }));
    nat2.TranslateOutbound(Udp(ClientA, "198.51.100.2", 50000, 53, new byte[] { 1 }));
    nat2.TranslateOutbound(Udp(ClientA, "198.51.100.3", 50000, 53, new byte[] { 1 }));
    Check(!nat2.TranslateInbound(Udp("198.51.100.1", Ext, 53, 50000, new byte[] { 1 })).Translated,
        "contactadas: la mas antigua expira del conjunto acotado");
    Check(nat2.TranslateInbound(Udp("198.51.100.3", Ext, 53, 50000, new byte[] { 1 })).Translated,
        "contactadas: la reciente sigue entrando");

    // Checksum L4 invalido: descarte antes de tocar estado.
    var nat3 = NewEngine();
    byte[] badUdp = Udp(ClientA, Server, 50000, 53, new byte[] { 1, 2, 3 });
    badUdp[^1] ^= 0xFF;
    Eq(NatDropReason.BadTransportChecksum,
        nat3.TranslateOutbound(badUdp).DropReason,
        "checksum UDP invalido descartado");
    Eq(0, nat3.Statistics.ActiveMappings,
        "checksum invalido no crea mapeo");
    Check(!nat3.TranslateOutbound(Udp(ClientA, Server, 0, 53, new byte[] { 1 })).Translated,
        "puerto origen 0 descartado");

    // Source routing en opciones IP no atraviesa el NAT.
    byte[] udpPacket = Udp(ClientA, Server, 50000, 53, new byte[] { 1 });
    byte[] sourceRouted = Packet(ClientA, Server, 17, udpPacket[20..],
        ipOptions: new byte[] { 131, 7, 4, 0 });
    Check(!nat3.TranslateOutbound(sourceRouted).Translated,
        "opcion IP source-route descartada");

    // Hairpin ICMP: queda el identificador externo del emisor.
    var nat4 = NewEngine();
    var bEcho = nat4.TranslateOutbound(
        IcmpEcho(ClientB, Server, 8, 0x1111, new byte[] { 1 }));
    int bId = Get16(bEcho.Packet!, 24);
    var hpEcho = nat4.TranslateOutbound(
        IcmpEcho(ClientA, Ext, 8, 0x2222, new byte[] { 2 }));
    // El destino del hairpin se busca por identificador: A debe
    // enviar al identificador externo de B, no al suyo.
    hpEcho = nat4.TranslateOutbound(
        IcmpEcho(ClientA, Ext, 8, bId, new byte[] { 2 }));
    Check(hpEcho.Translated && hpEcho.Hairpin
        && GetIp(hpEcho.Packet!, 16) == ClientB
        && Get16(hpEcho.Packet!, 24) != bId,
        "hairpin ICMP llega al otro cliente");

    // Estadisticas: foto independiente del objeto vivo.
    var snapshot = nat4.Statistics;
    long createdBefore = snapshot.MappingsCreated;
    nat4.TranslateOutbound(Udp(ClientA, Server, 41000, 53, new byte[] { 1 }));
    Check(snapshot.MappingsCreated == createdBefore
        && nat4.Statistics.MappingsCreated == createdBefore + 1,
        "estadisticas NAT son una foto, no el objeto vivo");
}
{
    // Router: MAC sembrada por DHCP manda; spoof y ARP poison no.
    byte[] Mac2(string s) => s.Split(':').Select(x => Convert.ToByte(x, 16)).ToArray();
    byte[] Frame2(byte[] dst, byte[] src, ushort type, byte[] payload)
    {
        var f = new byte[14 + payload.Length];
        dst.CopyTo(f, 0); src.CopyTo(f, 6); Put16(f, 12, type);
        payload.CopyTo(f, 14);
        return f;
    }
    var apMac = Mac2("02:00:00:00:00:01");
    var upMac = Mac2("02:00:00:00:00:02");
    var clientMac = Mac2("02:00:00:00:00:0A");
    var attackerMac = Mac2("02:00:00:00:00:66");
    var gwMac = Mac2("02:00:00:00:00:FE");
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    var router = new NatFrameRouter(new NatRouterConfig
    {
        GatewayAddress = IPAddress.Parse("192.168.138.1"),
        InternalNetworkCidr = "192.168.138.0/24",
        ExternalAddress = IPAddress.Parse(Ext),
        UpstreamNetworkCidr = "192.168.1.0/24",
        UpstreamGateway = IPAddress.Parse("192.168.1.1"),
        DownstreamIfIndex = 10, DownstreamNetLuid = 100,
        DownstreamMac = apMac,
        UpstreamIfIndex = 20, UpstreamNetLuid = 200,
        UpstreamMac = upMac,
    }, nat, ip => ip.ToString() == "192.168.1.1" ? gwMac : null);
    router.LearnClient(IPAddress.Parse(ClientA), clientMac);

    Eq(RouteDecisionKind.DropMalformed, router.Process(
        new CapturedFrame(CapturedDirection.Rx, 10, 100,
            Frame2(apMac, attackerMac, 0x0800,
                Udp(ClientA, Server, 50000, 53, new byte[] { 1 })))).Kind,
        "router: salida spoofeando IP con MAC sembrada descartada");

    var legit = router.Process(new CapturedFrame(
        CapturedDirection.Rx, 10, 100,
        Frame2(apMac, clientMac, 0x0800,
            Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))));
    int mapped = Get16(legit.FrameToInject!, 14 + 20);

    var arp = new byte[28];
    Put16(arp, 0, 1); Put16(arp, 2, 0x0800); arp[4] = 6; arp[5] = 4;
    Put16(arp, 6, 2); attackerMac.CopyTo(arp, 8);
    Ip(ClientA).CopyTo(arp, 14); Ip("192.168.138.1").CopyTo(arp, 24);
    router.Process(new CapturedFrame(CapturedDirection.Rx, 10, 100,
        Frame2(apMac, attackerMac, 0x0806, arp)));

    var inbound = router.Process(new CapturedFrame(
        CapturedDirection.Rx, 20, 200,
        Frame2(upMac, gwMac, 0x0800,
            Udp(Server, Ext, 53, mapped, new byte[] { 7 }))));
    Check(inbound.Kind == RouteDecisionKind.InjectDownstream
        && inbound.FrameToInject![..6].SequenceEqual(clientMac),
        "router: ARP poison no cambia la MAC sembrada del cliente");
}

{
    // A-08: bypass anti-spoofing con MAC origen multicast/broadcast
    // o IP de red/broadcast/gateway. Ninguna salida con origen
    // ilegitimo se traduce, crea mapeo ni envenena la tabla; el
    // trafico local (DHCP/DNS/cliente a cliente/mDNS/SSDP) sigue
    // siendo local y el hairpin legitimo sigue funcionando.
    byte[] Mac3(string s) => s.Split(':').Select(x => Convert.ToByte(x, 16)).ToArray();
    byte[] Frame3(byte[] dst, byte[] src, ushort type, byte[] payload)
    {
        var f = new byte[14 + payload.Length];
        dst.CopyTo(f, 0); src.CopyTo(f, 6); Put16(f, 12, type);
        payload.CopyTo(f, 14);
        return f;
    }
    var apMac = Mac3("02:00:00:00:00:01");
    var upMac = Mac3("02:00:00:00:00:02");
    var clientMac = Mac3("02:00:00:00:00:0A");
    var clientBMac = Mac3("02:00:00:00:00:0B");
    var attackerMac = Mac3("02:00:00:00:00:66");
    var gwMac = Mac3("02:00:00:00:00:FE");
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    var router = new NatFrameRouter(new NatRouterConfig
    {
        GatewayAddress = IPAddress.Parse("192.168.138.1"),
        InternalNetworkCidr = "192.168.138.0/24",
        ExternalAddress = IPAddress.Parse(Ext),
        UpstreamNetworkCidr = "192.168.1.0/24",
        UpstreamGateway = IPAddress.Parse("192.168.1.1"),
        DownstreamIfIndex = 10, DownstreamNetLuid = 100,
        DownstreamMac = apMac,
        UpstreamIfIndex = 20, UpstreamNetLuid = 200,
        UpstreamMac = upMac,
    }, nat, ip => ip.ToString() == "192.168.1.1" ? gwMac : null);
    CapturedFrame Down(byte[] f) => new(CapturedDirection.Rx, 10, 100, f);
    // Victima sembrada por DHCP, como en produccion.
    router.LearnClient(IPAddress.Parse(ClientA), clientMac);

    (string Name, byte[] Frame)[] spoofs =
    {
        ("MAC multicast suplantando a la victima sembrada",
            Frame3(apMac, Mac3("01:00:5E:00:00:01"), 0x0800,
                Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))),
        ("MAC broadcast suplantando a la victima sembrada",
            Frame3(apMac, Mac3("FF:FF:FF:FF:FF:FF"), 0x0800,
                Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))),
        ("MAC cero suplantando a la victima sembrada",
            Frame3(apMac, Mac3("00:00:00:00:00:00"), 0x0800,
                Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))),
        ("MAC multicast con IP de cliente no sembrado",
            Frame3(apMac, Mac3("01:00:5E:00:00:01"), 0x0800,
                Udp(ClientB, Server, 50000, 53, new byte[] { 1 }))),
        ("IP de red con MAC unicast",
            Frame3(apMac, attackerMac, 0x0800,
                Udp("192.168.138.0", Server, 50000, 53, new byte[] { 1 }))),
        ("IP broadcast de la red con MAC unicast",
            Frame3(apMac, attackerMac, 0x0800,
                Udp("192.168.138.255", Server, 50000, 53, new byte[] { 1 }))),
        ("IP gateway suplantada con MAC unicast",
            Frame3(apMac, attackerMac, 0x0800,
                Udp("192.168.138.1", Server, 50000, 53, new byte[] { 1 }))),
        ("IP ajena a la red interna",
            Frame3(apMac, attackerMac, 0x0800,
                Udp("10.0.0.5", Server, 50000, 53, new byte[] { 1 }))),
    };
    foreach ((string name, byte[] frame) in spoofs)
        Eq(RouteDecisionKind.DropMalformed, router.Process(Down(frame)).Kind,
            $"A-08 router: salida con {name} descartada");
    Eq(0, nat.Statistics.ActiveMappings,
        "A-08 router: ningun spoof creo mapeo");
    Eq(0L, nat.Statistics.MappingsCreated,
        "A-08 router: ningun spoof creo mapeo (contador)");

    // La victima legitima sigue saliendo y su respuesta vuelve a su
    // MAC sembrada (la tabla no quedo envenenada).
    var legit = router.Process(Down(Frame3(apMac, clientMac, 0x0800,
        Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))));
    Eq(RouteDecisionKind.InjectUpstream, legit.Kind,
        "A-08 router: la victima legitima sigue saliendo");
    int mapped = Get16(legit.FrameToInject!, 14 + 20);
    var inbound = router.Process(new CapturedFrame(
        CapturedDirection.Rx, 20, 200,
        Frame3(upMac, gwMac, 0x0800,
            Udp(Server, Ext, 53, mapped, new byte[] { 7 }))));
    Check(inbound.Kind == RouteDecisionKind.InjectDownstream
        && inbound.FrameToInject![..6].SequenceEqual(clientMac),
        "A-08 router: respuesta a la MAC sembrada, sin envenenar");

    // Hairpin: el legitimo entra; el suplantado con MAC multicast no.
    var bOut = router.Process(Down(Frame3(apMac, clientBMac, 0x0800,
        Udp(ClientB, Server, 51000, 53, new byte[] { 1 }))));
    int bPort = Get16(bOut.FrameToInject!, 14 + 20);
    Eq(RouteDecisionKind.DropMalformed, router.Process(Down(
        Frame3(apMac, Mac3("01:00:5E:00:00:01"), 0x0800,
            Udp(ClientA, Ext, 52000, bPort, new byte[] { 3 })))).Kind,
        "A-08 router: hairpin suplantado con MAC multicast descartado");
    var hairpin = router.Process(Down(Frame3(apMac, clientMac, 0x0800,
        Udp(ClientA, Ext, 52000, bPort, new byte[] { 3 }))));
    Check(hairpin.Kind == RouteDecisionKind.InjectDownstream
        && hairpin.Hairpin,
        "A-08 router: hairpin legitimo sigue funcionando");

    // Local intacto: DHCP, DNS a la gateway, cliente a cliente,
    // mDNS y SSDP se dejan a la pila local (no se inyecta nada).
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(Down(
        Frame3(Mac3("FF:FF:FF:FF:FF:FF"), clientMac, 0x0800,
            Udp("0.0.0.0", "255.255.255.255", 68, 67, new byte[] { 1 })))).Kind,
        "A-08 router: DHCP sigue local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(Down(
        Frame3(apMac, clientMac, 0x0800,
            Udp(ClientA, "192.168.138.1", 50001, 53, new byte[] { 1 })))).Kind,
        "A-08 router: DNS a la gateway sigue local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(Down(
        Frame3(clientBMac, clientMac, 0x0800,
            Udp(ClientA, ClientB, 50002, 50003, new byte[] { 1 })))).Kind,
        "A-08 router: cliente a cliente sigue local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(Down(
        Frame3(Mac3("01:00:5E:00:00:FB"), clientMac, 0x0800,
            Udp(ClientA, "224.0.0.251", 5353, 5353, new byte[] { 1 })))).Kind,
        "A-08 router: mDNS sigue local");
    Eq(RouteDecisionKind.IgnoreLocalTraffic, router.Process(Down(
        Frame3(Mac3("01:00:5E:7F:FF:FA"), clientMac, 0x0800,
            Udp(ClientA, "239.255.255.250", 1900, 1900, new byte[] { 1 })))).Kind,
        "A-08 router: SSDP sigue local");

    // Motor directo (segunda barrera): red/broadcast no son clientes.
    var engine = NewEngine();
    Eq(NatDropReason.SourceNotInternal,
        engine.TranslateOutbound(
            Udp("192.168.138.0", Server, 50000, 53, new byte[] { 1 })).DropReason,
        "A-08 motor: IP de red descartada en TranslateOutbound");
    Eq(NatDropReason.SourceNotInternal,
        engine.TranslateOutbound(
            Udp("192.168.138.255", Server, 50000, 53, new byte[] { 1 })).DropReason,
        "A-08 motor: IP broadcast descartada en TranslateOutbound");
    Eq(0, engine.Statistics.ActiveMappings,
        "A-08 motor: red/broadcast no crean mapeo");
    Eq(NatExplicitMappingResult.Invalid,
        engine.AddExplicitMapping(NatMappingProtocol.Udp,
            IPAddress.Parse("192.168.138.0"), 3074, 3074,
            TimeSpan.FromHours(1), "spoof", out _),
        "A-08 motor: mapeo explicito a la IP de red invalido");
    Eq(NatExplicitMappingResult.Invalid,
        engine.AddExplicitMapping(NatMappingProtocol.Udp,
            IPAddress.Parse("192.168.138.255"), 3074, 3074,
            TimeSpan.FromHours(1), "spoof", out _),
        "A-08 motor: mapeo explicito a la IP broadcast invalido");
    Check(engine.TranslateOutbound(
            Udp(ClientA, Server, 50000, 53, new byte[] { 1 })).Translated,
        "A-08 motor: cliente legitimo sigue traduciendo");
}

{
    // M-08: ping hairpin completo. B tiene mapeo ICMP; A hace ping
    // a la IP externa con el identificador externo de B; B responde
    // y A debe recibir el reply con SU identificador original, sin
    // que el reply cree un mapeo espurio del que responde.
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    var bEcho = nat.TranslateOutbound(
        IcmpEcho(ClientB, Server, 8, 0x1111, new byte[] { 1 }));
    int bExternalId = Get16(bEcho.Packet!, 24);
    Check(bEcho.Translated && bExternalId is >= 32768 and <= 49151,
        "M-08: B abre mapeo ICMP en el rango dedicado");

    var request = nat.TranslateOutbound(
        IcmpEcho(ClientA, Ext, 8, bExternalId, new byte[] { 2, 3 }));
    Check(request.Translated && request.Hairpin
        && GetIp(request.Packet!, 12) == Ext
        && GetIp(request.Packet!, 16) == ClientB
        && IpChecksumOk(request.Packet!) && L4ChecksumOk(request.Packet!),
        "M-08: echo request hairpin llega a B desde la IP externa");
    int aExternalId = Get16(request.Packet!, 24);
    Check(aExternalId != bExternalId,
        "M-08: a B le llega el identificador externo del emisor A");
    Eq(2, nat.Statistics.ActiveMappings,
        "M-08: dos mapeos tras el request (B y emisor A)");
    long createdBeforeReply = nat.Statistics.MappingsCreated;

    var reply = nat.TranslateOutbound(
        IcmpEcho(ClientB, Ext, 0, aExternalId, new byte[] { 2, 3 }));
    Check(reply.Translated && reply.Hairpin
        && reply.Packet![20] == 0
        && GetIp(reply.Packet!, 12) == Ext
        && GetIp(reply.Packet!, 16) == ClientA
        && IpChecksumOk(reply.Packet!) && L4ChecksumOk(reply.Packet!),
        "M-08: echo reply hairpin vuelve a A desde la IP externa");
    Eq(bExternalId, Get16(reply.Packet!, 24),
        "M-08: reply con el identificador original de A restaurado");
    Eq(2, nat.Statistics.ActiveMappings,
        "M-08: el reply no crea mapeo espurio");
    Eq(createdBeforeReply, nat.Statistics.MappingsCreated,
        "M-08: el reply no consume cuota de mapeos");

    // Un segundo reply identico tampoco crea mapeo.
    Check(nat.TranslateOutbound(
            IcmpEcho(ClientB, Ext, 0, aExternalId, new byte[] { 2, 3 }))
        .Translated
        && nat.Statistics.MappingsCreated == createdBeforeReply,
        "M-08: replies repetidos sin mapeos nuevos");

    // Echo reply hacia un servidor externo (no hairpin): reusa el
    // mapeo de B y sale por upstream con su identificador externo.
    var replyOut = nat.TranslateOutbound(
        IcmpEcho(ClientB, Server, 0, 0x1111, new byte[] { 1 }));
    Check(replyOut.Translated && !replyOut.Hairpin
        && GetIp(replyOut.Packet!, 12) == Ext
        && Get16(replyOut.Packet!, 24) == bExternalId,
        "M-08: echo reply a servidor externo no se trata como hairpin");
}
{
    // M-05: victima NO sembrada, solo aprendida por captura. Un
    // atacante con su IP y otra MAC no sobrescribe la tabla, no
    // crea mapeos a su nombre ni desvia respuestas/hairpin; solo
    // una concesion DHCP autoritativa (LearnClient) cambia la MAC.
    byte[] Mac4(string s) => s.Split(':').Select(x => Convert.ToByte(x, 16)).ToArray();
    byte[] Frame4(byte[] dst, byte[] src, ushort type, byte[] payload)
    {
        var f = new byte[14 + payload.Length];
        dst.CopyTo(f, 0); src.CopyTo(f, 6); Put16(f, 12, type);
        payload.CopyTo(f, 14);
        return f;
    }
    var apMac = Mac4("02:00:00:00:00:01");
    var upMac = Mac4("02:00:00:00:00:02");
    var victimMac = Mac4("02:00:00:00:00:0A");
    var clientBMac = Mac4("02:00:00:00:00:0B");
    var attackerMac = Mac4("02:00:00:00:00:66");
    var newOwnerMac = Mac4("02:00:00:00:00:0C");
    var gwMac = Mac4("02:00:00:00:00:FE");
    const string ClientC = "192.168.138.163";
    var nat = NewEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    var router = new NatFrameRouter(new NatRouterConfig
    {
        GatewayAddress = IPAddress.Parse("192.168.138.1"),
        InternalNetworkCidr = "192.168.138.0/24",
        ExternalAddress = IPAddress.Parse(Ext),
        UpstreamNetworkCidr = "192.168.1.0/24",
        UpstreamGateway = IPAddress.Parse("192.168.1.1"),
        DownstreamIfIndex = 10, DownstreamNetLuid = 100,
        DownstreamMac = apMac,
        UpstreamIfIndex = 20, UpstreamNetLuid = 200,
        UpstreamMac = upMac,
    }, nat, ip => ip.ToString() == "192.168.1.1" ? gwMac : null);
    CapturedFrame Down(byte[] f) => new(CapturedDirection.Rx, 10, 100, f);
    CapturedFrame Up(byte[] f) => new(CapturedDirection.Rx, 20, 200, f);

    // La victima sale sin sembrar: se aprende por captura.
    var legit = router.Process(Down(Frame4(apMac, victimMac, 0x0800,
        Udp(ClientA, Server, 50000, 53, new byte[] { 1 }))));
    Eq(RouteDecisionKind.InjectUpstream, legit.Kind,
        "M-05: victima no sembrada sale y se aprende por captura");
    int mapped = Get16(legit.FrameToInject!, 14 + 20);
    long createdBeforeAttack = nat.Statistics.MappingsCreated;

    // Atacante: misma IP, otra MAC, hacia fuera.
    Eq(RouteDecisionKind.DropMalformed, router.Process(Down(
        Frame4(apMac, attackerMac, 0x0800,
            Udp(ClientA, Server, 50001, 53, new byte[] { 1 })))).Kind,
        "M-05: salida suplantando IP aprendida no sembrada descartada");
    Eq(createdBeforeAttack, nat.Statistics.MappingsCreated,
        "M-05: el atacante no crea mapeo a nombre de la victima");

    // ARP poison del atacante para la IP de la victima.
    var arp = new byte[28];
    Put16(arp, 0, 1); Put16(arp, 2, 0x0800); arp[4] = 6; arp[5] = 4;
    Put16(arp, 6, 2); attackerMac.CopyTo(arp, 8);
    Ip(ClientA).CopyTo(arp, 14); Ip("192.168.138.1").CopyTo(arp, 24);
    router.Process(Down(Frame4(apMac, attackerMac, 0x0806, arp)));

    // La respuesta sigue yendo a la MAC de la victima.
    var inbound = router.Process(Up(Frame4(upMac, gwMac, 0x0800,
        Udp(Server, Ext, 53, mapped, new byte[] { 7 }))));
    Check(inbound.Kind == RouteDecisionKind.InjectDownstream
        && inbound.FrameToInject![..6].SequenceEqual(victimMac),
        "M-05: respuesta a la victima, sin desviar al atacante");

    // Hairpin suplantado contra el mapeo de B: descartado; el
    // legitimo de la victima sigue entrando.
    var bOut = router.Process(Down(Frame4(apMac, clientBMac, 0x0800,
        Udp(ClientB, Server, 51000, 53, new byte[] { 1 }))));
    int bPort = Get16(bOut.FrameToInject!, 14 + 20);
    Eq(RouteDecisionKind.DropMalformed, router.Process(Down(
        Frame4(apMac, attackerMac, 0x0800,
            Udp(ClientA, Ext, 52000, bPort, new byte[] { 3 })))).Kind,
        "M-05: hairpin suplantando IP aprendida descartado");
    var hairpin = router.Process(Down(Frame4(apMac, victimMac, 0x0800,
        Udp(ClientA, Ext, 52000, bPort, new byte[] { 3 }))));
    Check(hairpin.Kind == RouteDecisionKind.InjectDownstream
        && hairpin.Hairpin
        && hairpin.FrameToInject![..6].SequenceEqual(clientBMac),
        "M-05: hairpin legitimo de la victima sigue funcionando");

    // Solo DHCP autoritativo cambia la MAC: la IP se reasigna a
    // otro cliente y su trafico pasa; la MAC anterior ya no.
    router.LearnClient(IPAddress.Parse(ClientA), newOwnerMac);
    Eq(RouteDecisionKind.InjectUpstream, router.Process(Down(
        Frame4(apMac, newOwnerMac, 0x0800,
            Udp(ClientA, Server, 50002, 53, new byte[] { 1 })))).Kind,
        "M-05: tras concesion DHCP, el nuevo dueno de la IP sale");
    Eq(RouteDecisionKind.DropMalformed, router.Process(Down(
        Frame4(apMac, victimMac, 0x0800,
            Udp(ClientA, Server, 50003, 53, new byte[] { 1 })))).Kind,
        "M-05: la MAC anterior queda rechazada tras la reasignacion");
    var inbound2 = router.Process(Up(Frame4(upMac, gwMac, 0x0800,
        Udp(Server, Ext, 53, mapped, new byte[] { 7 }))));
    Check(inbound2.Kind == RouteDecisionKind.InjectDownstream
        && inbound2.FrameToInject![..6].SequenceEqual(newOwnerMac),
        "M-05: respuestas a la MAC sembrada por DHCP");

    // Siembra al arrancar con concesiones activas: aunque el
    // atacante se hubiera aprendido primero para una IP, la
    // siembra autoritativa manda y el atacante queda fuera.
    router.Process(Down(Frame4(apMac, attackerMac, 0x0800,
        Udp(ClientC, Server, 50000, 53, new byte[] { 1 }))));
    router.LearnClient(IPAddress.Parse(ClientC), victimMac);
    Eq(RouteDecisionKind.DropMalformed, router.Process(Down(
        Frame4(apMac, attackerMac, 0x0800,
            Udp(ClientC, Server, 50001, 53, new byte[] { 1 })))).Kind,
        "M-05: siembra DHCP al arrancar desplaza al atacante aprendido");
    Eq(RouteDecisionKind.InjectUpstream, router.Process(Down(
        Frame4(apMac, victimMac, 0x0800,
            Udp(ClientC, Server, 50002, 53, new byte[] { 1 })))).Kind,
        "M-05: el cliente sembrado al arrancar sale con normalidad");
}

Console.WriteLine($"NAT tests: {passed} pasados, {failed} fallados.");
return failed == 0 ? 0 : 1;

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
    now += TimeSpan.FromSeconds(119);
    Check(nat.TranslateInbound(Udp(Server, Ext, 53, 51000, new byte[] { 1 })).Translated,
        "UDP vivo a los 119 s");
    now += TimeSpan.FromSeconds(121); // la entrada anterior renovo el mapeo
    Eq(NatDropReason.NoMapping,
        nat.TranslateInbound(Udp(Server, Ext, 53, 51000, new byte[] { 1 })).DropReason,
        "UDP expirado tras 120 s sin trafico");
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
    now += TimeSpan.FromSeconds(121);
    Check(nat.TranslateOutbound(Udp(ClientA, Server, 1002, 53, new byte[] { 1 })).Translated,
        "limite: tras expiracion se acepta de nuevo");
    now = DateTimeOffset.UnixEpoch;
}

Console.WriteLine($"NAT tests: {passed} pasados, {failed} fallados.");
return failed == 0 ? 0 : 1;

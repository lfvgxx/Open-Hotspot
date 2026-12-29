// Tests sinteticos del servidor DHCP propio (nucleo TryHandlePacket,
// sin socket ni driver). Cubren en especial la regresion del escalon B
// del 2026-12-28: un cliente que viene de ICS pide su IP anterior
// (192.168.138.88, fuera del pool .100-.200) y recibia NAK en bucle
// sin aceptar nunca el OFFER; ahora esa IP libre en la subred se
// ofrece y se concede. Tambien: destino broadcast cuando el cliente
// no tiene IP o pide broadcast, unicast en renovacion con ciaddr, y
// NAK para IP de otra subred, del gateway o concedida a otro.

using System.Net;
using OpenHotspot.Core;

int passed = 0, failed = 0;

void Check(bool condition, string name)
{
    if (condition)
    {
        passed++;
        Console.WriteLine($"  OK   {name}");
    }
    else
    {
        failed++;
        Console.WriteLine($"  FALLO {name}");
    }
}

string tempDir = Path.Combine(
    Path.GetTempPath(), "oh-dhcp-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);

DhcpServer NewServer() => new(
    new DhcpServerOptions
    {
        ServerAddress = IPAddress.Parse("192.168.138.1"),
        SubnetMask = IPAddress.Parse("255.255.255.0"),
        PoolStart = IPAddress.Parse("192.168.138.100"),
        PoolEnd = IPAddress.Parse("192.168.138.200"),
        DnsServers = new[] { IPAddress.Parse("192.168.138.1") },
        DomainName = "home.arpa",
        LeaseStorePath = Path.Combine(tempDir, Guid.NewGuid() + ".json"),
    },
    new HotspotLogger(tempDir));

static byte[] ClientPacket(
    int messageType,
    string mac,
    bool broadcastFlag = true,
    string? requestedIp = null,
    string? serverId = null,
    string? ciaddr = null,
    uint xid = 0x12345678,
    byte[]? parameterRequestList = null,
    string? vendorClass = null,
    uint? requestedLeaseSeconds = null)
{
    var packet = new List<byte> { 1, 1, 6, 0 };
    packet.AddRange(BitConverter.GetBytes(xid).Reverse()); // xid BE
    packet.AddRange(new byte[] { 0, 0 });                  // secs
    ushort flags = broadcastFlag ? (ushort)0x8000 : (ushort)0;
    packet.Add((byte)(flags >> 8));
    packet.Add((byte)flags);
    packet.AddRange(IPAddress.Parse(ciaddr ?? "0.0.0.0").GetAddressBytes());
    packet.AddRange(new byte[4]); // yiaddr
    packet.AddRange(new byte[4]); // siaddr
    packet.AddRange(new byte[4]); // giaddr
    byte[] macBytes = mac.Split(':').Select(b => Convert.ToByte(b, 16)).ToArray();
    packet.AddRange(macBytes);
    packet.AddRange(new byte[10]);  // resto de chaddr
    packet.AddRange(new byte[64]);  // sname
    packet.AddRange(new byte[128]); // file
    packet.AddRange(new byte[] { 99, 130, 83, 99 });

    void Option(byte code, byte[] value)
    {
        packet.Add(code);
        packet.Add((byte)value.Length);
        packet.AddRange(value);
    }

    Option(53, new[] { (byte)messageType });
    if (requestedIp is not null)
        Option(50, IPAddress.Parse(requestedIp).GetAddressBytes());
    if (serverId is not null)
        Option(54, IPAddress.Parse(serverId).GetAddressBytes());
    if (requestedLeaseSeconds is { } lease)
        Option(51, BitConverter.GetBytes(lease).Reverse().ToArray());
    if (parameterRequestList is not null)
        Option(55, parameterRequestList);
    if (vendorClass is not null)
        Option(60, System.Text.Encoding.ASCII.GetBytes(vendorClass));
    Option(12, "Samsung-Galaxy-S21-Ultra-5G"u8.ToArray());
    packet.Add(255);
    return packet.ToArray();
}

static Dictionary<int, byte[]> OptionsOf(byte[] packet)
{
    var options = new Dictionary<int, byte[]>();
    int offset = 240;
    while (offset < packet.Length)
    {
        byte code = packet[offset++];
        if (code == 0) continue;
        if (code == 255) break;
        int length = packet[offset++];
        options[code] = packet.AsSpan(offset, length).ToArray();
        offset += length;
    }
    return options;
}

static string YiaddrOf(byte[] packet) =>
    new IPAddress(packet.AsSpan(16, 4)).ToString();

static int TypeOf(byte[] packet) => OptionsOf(packet)[53][0];

const string Phone = "FE:37:59:E7:B7:B9";
const string Other = "AA:BB:CC:DD:EE:FF";

// 1) DISCOVER con flag broadcast, sin IP pedida: OFFER broadcast del pool.
{
    using DhcpServer server = NewServer();
    bool ok = server.TryHandlePacket(
        ClientPacket(1, Phone, broadcastFlag: true), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(ok && response is not null, "DISCOVER broadcast -> hay OFFER");
    Check(response!.Destination.Equals(new IPEndPoint(IPAddress.Broadcast, 68)),
        "OFFER va a 255.255.255.255:68");
    Check(TypeOf(response.Data) == 2 && YiaddrOf(response.Data) == "192.168.138.100",
        "OFFER ofrece la primera IP del pool (.100)");
    Dictionary<int, byte[]> options = OptionsOf(response.Data);
    Check(options.ContainsKey(54) && options.ContainsKey(51)
          && options.ContainsKey(1) && options.ContainsKey(3)
          && options.ContainsKey(6),
        "OFFER lleva opciones 54/51/1/3/6");
    Check(response.Data[10] == 0x80 && response.Data[11] == 0x00,
        "OFFER ecoa el flag broadcast del cliente");
    Check(response.Data.Length >= 300, "OFFER tiene el minimo BOOTP de 300 bytes");
}

// 2) DISCOVER sin flag broadcast pero sin IP: tambien broadcast
//    (un cliente sin IP no puede recibir unicast de forma fiable).
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(1, Phone, broadcastFlag: false), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null
          && response.Destination.Address.Equals(IPAddress.Broadcast),
        "DISCOVER sin flag y sin IP -> OFFER broadcast igualmente");
}

// 3) DISCOVER pidiendo la IP de ICS (.88, fuera del pool): se ofrece esa.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(1, Phone, requestedIp: "192.168.138.88"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && YiaddrOf(response.Data) == "192.168.138.88",
        "DISCOVER pide .88 (fuera del pool, libre) -> OFFER .88");
}

// 4) REQUEST init-reboot pidiendo .88 sin opcion 54: ACK, no NAK.
//    Esta es la regresion exacta del escalon B.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.88"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && TypeOf(response.Data) == 5
          && YiaddrOf(response.Data) == "192.168.138.88",
        "REQUEST pide .88 libre fuera del pool -> ACK .88 (sin bucle NAK)");
    Check(server.GetActiveLeases().Count == 1,
        "la concesion .88 queda registrada");
}

// 5) REQUEST de otra subred: NAK broadcast.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.1.50"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && TypeOf(response.Data) == 6
          && response.Destination.Address.Equals(IPAddress.Broadcast),
        "REQUEST de otra subred -> NAK broadcast");
}

// 6) REQUEST de la IP del gateway: NAK.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.1"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && TypeOf(response.Data) == 6,
        "REQUEST de la IP del gateway -> NAK");
}

// 7) .88 concedida al telefono; otro cliente la pide: NAK.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.88"), null, 0, out _);
    server.TryHandlePacket(
        ClientPacket(3, Other, requestedIp: "192.168.138.88"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && TypeOf(response.Data) == 6,
        "REQUEST de IP concedida a otro -> NAK");
}

// 8) Renovacion con ciaddr y sin flag broadcast: ACK unicast a ciaddr.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.88"), null, 0, out _);
    server.TryHandlePacket(
        ClientPacket(3, Phone, broadcastFlag: false, ciaddr: "192.168.138.88"),
        null, 0, out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && TypeOf(response.Data) == 5
          && response.Destination.Equals(
              new IPEndPoint(IPAddress.Parse("192.168.138.88"), 68)),
        "renovacion con ciaddr sin flag -> ACK unicast a ciaddr");
}

// 9) DORA completo seleccionando este servidor.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(ClientPacket(1, Phone), null, 0,
        out DhcpServer.DhcpOutboundPacket? offer);
    string offered = YiaddrOf(offer!.Data);
    server.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: offered, serverId: "192.168.138.1"),
        null, 0, out DhcpServer.DhcpOutboundPacket? ack);
    Check(ack is not null && TypeOf(ack.Data) == 5
          && YiaddrOf(ack.Data) == offered
          && server.GetActiveLeases().Count == 1,
        "DORA completo -> ACK y concesion registrada");
}

// 10) DISCOVER pidiendo la IP del servidor: se ofrece pool, nunca .1.
{
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(1, Phone, requestedIp: "192.168.138.1"), null, 0,
        out DhcpServer.DhcpOutboundPacket? response);
    Check(response is not null && YiaddrOf(response.Data) == "192.168.138.100",
        "DISCOVER pide la IP del servidor -> OFFER del pool");
}

// 11) Interruptor UPnP persistente (ohctl upnp on|off): defecto
// activado, settings.json antiguo sin el campo carga activado, y
// off/on sobreviven a guardar/cargar.
{
    var log = new HotspotLogger();
    string path = Path.Combine(tempDir, "settings-upnp.json");

    Check(new HotspotSettings().UpnpEnabled,
        "UPnP: interruptor activado por defecto");

    File.WriteAllText(path,
        "{\"Ssid\":\"Open Hotspot\",\"Password\":\"clave-de-prueba\"}");
    Check(SettingsStore.Load(path, log).UpnpEnabled,
        "UPnP: settings.json antiguo sin el campo carga activado");

    var settings = new HotspotSettings
    {
        Ssid = "Open Hotspot",
        Password = "clave-de-prueba",
        UpnpEnabled = false,
    };
    SettingsStore.Save(settings, path, log);
    Check(!SettingsStore.Load(path, log).UpnpEnabled,
        "UPnP: off persiste tras guardar/cargar");
    Check(File.ReadAllText(path).Contains("\"UpnpEnabled\": false"),
        "UPnP: off queda escrito en settings.json");

    settings.UpnpEnabled = true;
    SettingsStore.Save(settings, path, log);
    Check(SettingsStore.Load(path, log).UpnpEnabled,
        "UPnP: on persiste tras guardar/cargar");
    Check(settings.Clone().UpnpEnabled,
        "UPnP: Clone conserva el interruptor");
}


// 12) DNS upstream automático: tras el DNS del upstream va la reserva
// 1.1.1.1/8.8.8.8 (regresión auditoría 2026-12-28: antes solo iba el
// del tethering y un timeout dejaba SERVFAIL sin segundo intento).
{
    var gateway = IPAddress.Parse("192.168.138.1");
    var auto = new HotspotSettings { DnsUpstreamAuto = true };

    var (servers, _) = HotspotValidation.ResolveDnsUpstreams(
        auto, new[] { IPAddress.Parse("192.168.224.187") }, gateway);
    Check(servers.Select(s => s.ToString()).SequenceEqual(
            new[] { "192.168.224.187", "1.1.1.1", "8.8.8.8" }),
        "DNS auto: upstream primero y reserva despues");

    var (none, _) = HotspotValidation.ResolveDnsUpstreams(
        auto, Array.Empty<IPAddress>(), gateway);
    Check(none.Select(s => s.ToString()).SequenceEqual(
            new[] { "1.1.1.1", "8.8.8.8" }),
        "DNS auto sin DNS upstream: solo reserva");

    var (dedup, _) = HotspotValidation.ResolveDnsUpstreams(
        auto,
        new[] { IPAddress.Parse("1.1.1.1"), gateway, IPAddress.Loopback },
        gateway);
    Check(dedup.Select(s => s.ToString()).SequenceEqual(
            new[] { "1.1.1.1", "8.8.8.8" }),
        "DNS auto: sin duplicados ni gateway/loopback");

    var manual = new HotspotSettings
    {
        DnsUpstreamAuto = false,
        DnsUpstreamServers = new() { "9.9.9.9" },
    };
    var (manualServers, _) = HotspotValidation.ResolveDnsUpstreams(
        manual, new[] { IPAddress.Parse("192.168.224.187") }, gateway);
    Check(manualServers.Select(s => s.ToString()).SequenceEqual(
            new[] { "9.9.9.9" }),
        "DNS manual: exactamente los de ajustes, sin reserva");
}

// 13) Reenvío DNS escalonado: un primer upstream lento no retrasa la
// respuesta hasta su timeout; gana el segundo. Y un SERVFAIL rápido
// del primero no tapa la respuesta buena del segundo.
{
    static byte[] DnsQuery(ushort id, string name)
    {
        var packet = new List<byte>
        {
            (byte)(id >> 8), (byte)id, 0x01, 0x00, // RD
            0, 1, 0, 0, 0, 0, 0, 0,
        };
        foreach (string label in name.Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        packet.Add(0);
        packet.AddRange(new byte[] { 0, 1, 0, 1 }); // A IN
        return packet.ToArray();
    }

    static byte[] DnsAnswer(byte[] query, string ip, int rcode = 0)
    {
        var response = new List<byte>(query);
        response[2] = 0x81;
        response[3] = (byte)(0x80 | rcode);
        if (rcode == 0)
        {
            response[6] = 0; response[7] = 1; // ANCOUNT=1
            response.AddRange(new byte[]
            {
                0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4,
            });
            response.AddRange(IPAddress.Parse(ip).GetAddressBytes());
        }
        return response.ToArray();
    }

    DnsServer NewDnsServer(
        Func<IPEndPoint, byte[], ushort, CancellationToken,
            Task<byte[]?>> upstreamQuery) =>
        new(new DnsServerOptions
        {
            ListenAddress = IPAddress.Loopback,
            ListenPort = 0,
            EnableTcp = false,
            BlockingEnabled = false,
            Upstreams = new[]
            {
                new IPEndPoint(IPAddress.Parse("10.9.0.1"), 53),
                new IPEndPoint(IPAddress.Parse("10.9.0.2"), 53),
            },
            UpstreamTimeout = TimeSpan.FromSeconds(2),
            HedgeDelay = TimeSpan.FromMilliseconds(300),
            UpstreamQueryOverride = upstreamQuery,
        });

    // Upstream lento (1,5 s) + rápido: debe ganar el rápido en <1,2 s.
    {
        using DnsServer server = NewDnsServer(
            async (upstream, forwarded, _, token) =>
            {
                bool slow = upstream.Address.ToString() == "10.9.0.1";
                await Task.Delay(slow ? 1500 : 0, token);
                return DnsAnswer(forwarded, slow ? "10.0.0.1" : "10.0.0.2");
            });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        byte[]? response = await server.HandleQueryForTestsAsync(
            DnsQuery(0x1111, "ejemplo.test"));
        watch.Stop();
        Check(response is not null
              && response[^4..].SequenceEqual(
                  IPAddress.Parse("10.0.0.2").GetAddressBytes())
              && watch.ElapsedMilliseconds < 1200,
            $"DNS escalonado: gana el upstream rapido " +
            $"({watch.ElapsedMilliseconds} ms, sin esperar al lento)");
    }

    // SERVFAIL rápido del primero + bueno el segundo: gana el bueno.
    {
        using DnsServer server = NewDnsServer(
            (upstream, forwarded, _, _) => Task.FromResult<byte[]?>(
                upstream.Address.ToString() == "10.9.0.1"
                    ? DnsAnswer(forwarded, "10.0.0.1", rcode: 2)
                    : DnsAnswer(forwarded, "10.0.0.3")));
        byte[]? response = await server.HandleQueryForTestsAsync(
            DnsQuery(0x2222, "ejemplo.test"));
        Check(response is not null
              && response[^4..].SequenceEqual(
                  IPAddress.Parse("10.0.0.3").GetAddressBytes()),
            "DNS escalonado: SERVFAIL del primero no tapa al segundo");
    }

    // Primero rápido y bueno: no se consulta al segundo.
    {
        int secondQueries = 0;
        using DnsServer server = NewDnsServer(
            (upstream, forwarded, _, _) =>
            {
                if (upstream.Address.ToString() == "10.9.0.2")
                    Interlocked.Increment(ref secondQueries);
                return Task.FromResult<byte[]?>(
                    DnsAnswer(forwarded, "10.0.0.4"));
            });
        byte[]? response = await server.HandleQueryForTestsAsync(
            DnsQuery(0x3333, "ejemplo.test"));
        Check(response is not null && secondQueries == 0,
            "DNS escalonado: el primero rapido no consulta al segundo");
    }
}


// 14) settings.json corrupto: Load no lo sobrescribe y deja .bak;
// enum numérico ("999") no se acepta como modo.
{
    var log = new HotspotLogger(tempDir);
    string path = Path.Combine(tempDir, "settings-corrupto.json");
    File.WriteAllText(path, "{ esto no es json");
    HotspotSettings loaded = SettingsStore.Load(path, log);
    Check(File.ReadAllText(path) == "{ esto no es json",
        "settings corrupto: Load no sobrescribe el archivo");
    Check(Directory.GetFiles(tempDir, "settings-corrupto.json.bak-*")
              .Length == 1,
        "settings corrupto: queda copia .bak con fecha");
    Check(loaded.Password.Length > 0,
        "settings corrupto: clave en memoria para poder arrancar");

    string enumPath = Path.Combine(tempDir, "settings-enum.json");
    File.WriteAllText(enumPath,
        "{\"Ssid\":\"Open Hotspot\",\"Password\":\"clave-de-prueba\"," +
        "\"NetworkMode\":\"999\",\"DnsBlockResponse\":\"999\"}");
    HotspotSettings enumLoaded = SettingsStore.Load(enumPath, log);
    Check(enumLoaded.NetworkMode == NetworkMode.Ics
          && enumLoaded.DnsBlockResponse == DnsBlockResponseMode.NxDomain,
        "settings: enum numerico 999 rechazado, quedan los defectos");

    string uncPath = Path.Combine(tempDir, "settings-unc.json");
    var uncSettings = new HotspotSettings
    {
        NetworkMode = NetworkMode.OwnNetwork,
        DnsBlocklistPath = @"\\servidor\share\lista.txt",
    };
    Check(HotspotValidation.ValidateOwnNetwork(uncSettings) is not null,
        "blocklist UNC rechazada en validacion");
}


// 15) Auditoria 2026-12-28: limite de clientes nuevos (rotar chaddr
// no agota el pool en 1 s) y renovaciones sin limite.
{
    using DhcpServer server = new(
        new DhcpServerOptions
        {
            ServerAddress = IPAddress.Parse("192.168.138.1"),
            SubnetMask = IPAddress.Parse("255.255.255.0"),
            PoolStart = IPAddress.Parse("192.168.138.100"),
            PoolEnd = IPAddress.Parse("192.168.138.200"),
            DnsServers = new[] { IPAddress.Parse("192.168.138.1") },
            LeaseStorePath = Path.Combine(tempDir, Guid.NewGuid() + ".json"),
            MaxNewClientsPerMinute = 2,
        },
        new HotspotLogger(tempDir));
    bool first = server.TryHandlePacket(
        ClientPacket(1, "02:00:00:00:00:01"), null, 0, out _);
    bool second = server.TryHandlePacket(
        ClientPacket(1, "02:00:00:00:00:02"), null, 0, out _);
    bool third = server.TryHandlePacket(
        ClientPacket(1, "02:00:00:00:00:03"), null, 0,
        out DhcpServer.DhcpOutboundPacket? thirdResponse);
    Check(first && second && !third && thirdResponse is null,
        "DHCP: tercer cliente nuevo en el minuto espera (anti starvation)");
    bool again = server.TryHandlePacket(
        ClientPacket(1, "02:00:00:00:00:01"), null, 0, out _);
    Check(again, "DHCP: cliente ya admitido repite DISCOVER sin gastar hueco");
}

// 16) Auditoria 2026-12-28: DNS solo subred de clientes, ANY
// rechazado sin reenviar y limite global.
{
    static byte[] Query(ushort id, ushort type)
    {
        var packet = new List<byte>
        {
            (byte)(id >> 8), (byte)id, 0x01, 0x00,
            0, 1, 0, 0, 0, 0, 0, 0,
        };
        foreach (string label in "ejemplo.test".Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        packet.Add(0);
        packet.Add((byte)(type >> 8)); packet.Add((byte)type);
        packet.AddRange(new byte[] { 0, 1 });
        return packet.ToArray();
    }

    int upstreamQueries = 0;
    using DnsServer server = new(new DnsServerOptions
    {
        ListenAddress = IPAddress.Parse("192.168.138.1"),
        ListenPort = 0,
        EnableTcp = false,
        BlockingEnabled = false,
        AllowedClientNetwork = "192.168.138.0/24",
        Upstreams = new[] { new IPEndPoint(IPAddress.Parse("10.9.0.1"), 53) },
        UpstreamQueryOverride = (upstream, forwarded, _, _) =>
        {
            Interlocked.Increment(ref upstreamQueries);
            var response = new List<byte>(forwarded);
            response[2] = 0x81; response[3] = 0x80;
            return Task.FromResult<byte[]?>(response.ToArray());
        },
    });

    byte[]? spoofed = await server.HandleQueryForTestsAsync(
        Query(0x4444, 1), IPAddress.Parse("192.168.224.50"));
    Check(spoofed is null && upstreamQueries == 0,
        "DNS: origen fuera de la subred descartado sin reenviar");

    byte[]? any = await server.HandleQueryForTestsAsync(
        Query(0x5555, 255), IPAddress.Parse("192.168.138.100"));
    Check(any is not null && (any[3] & 0x0F) == 5 && upstreamQueries == 0,
        "DNS: ANY respondido REFUSED sin reenviar (anti amplificacion)");

    byte[]? normal = await server.HandleQueryForTestsAsync(
        Query(0x6666, 1), IPAddress.Parse("192.168.138.100"));
    Check(normal is not null && upstreamQueries == 1,
        "DNS: cliente de la subred resuelve normal");
}


// ---------- clientes en tiempo real (eventos, no sondeo ARP) ----------
{
    var log = new HotspotLogger(tempDir);
    var history = new ClientHistoryStore(
        Path.Combine(tempDir, Guid.NewGuid() + ".json"), log);
    var tracker = new ClientTracker(history);
    DateTimeOffset t0 = new(2026, 12, 28, 21, 40, 59, TimeSpan.Zero);
    tracker.Clock = () => t0;
    const string mac = "FE:37:59:E7:B7:B9";

    HotspotClient? seen = tracker.NoteClientEvent(
        mac, null, "Samsung-Galaxy-S21-Ultra-5G",
        "asociacion Wi-Fi Direct", log);
    Check(seen is not null && seen.IsConnected && seen.IpAddress is null,
        "Clientes RT: asociacion crea el cliente al instante, sin IP aun");

    seen = tracker.NoteClientEvent(
        mac, "192.168.138.100", "Samsung-Galaxy-S21-Ultra-5G",
        "concesion DHCP", log);
    var snap = tracker.Snapshot(hotspotActive: true);
    Check(seen is null && snap.Count == 1 && snap[0].IsConnected
        && snap[0].IpAddress == "192.168.138.100",
        "Clientes RT: concesion DHCP pone la IP sin duplicar");

    t0 += TimeSpan.FromSeconds(19);
    Check(tracker.Snapshot(hotspotActive: true)[0].IsConnected,
        "Clientes RT: sigue conectado dentro de la ventana de 20 s");
    t0 += TimeSpan.FromSeconds(2);
    Check(!tracker.Snapshot(hotspotActive: true)[0].IsConnected,
        "Clientes RT: silencio >20 s = desconectado (antes 90 s + ARP)");

    tracker.NoteClientEvent(mac, "192.168.138.100", null,
        "renovacion DHCP", log);
    Check(tracker.Snapshot(hotspotActive: true)[0].IsConnected,
        "Clientes RT: renovacion DHCP lo marca conectado otra vez");

    tracker.NoteDisconnected(mac, "DHCP Released", log);
    Check(!tracker.Snapshot(hotspotActive: true)[0].IsConnected,
        "Clientes RT: RELEASE desconecta al instante, sin ventana");
}

// ---------- reaprovisionamiento Samsung 2026-12-28 ----------
// Contenido exacto del ACK, clasificacion de REQUEST y sondas DNS.
{
    static uint U32(byte[] bytes) =>
        ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16)
        | ((uint)bytes[2] << 8) | bytes[3];

    // ACK init-reboot estilo Android: ciaddr=0, opcion 50, flag
    // broadcast=no, PRL pidiendo tambien 26/42/114/160/252.
    using DhcpServer server = NewServer();
    server.TryHandlePacket(
        ClientPacket(3, Phone, broadcastFlag: false,
            requestedIp: "192.168.138.100",
            parameterRequestList: new byte[]
                { 1, 3, 6, 15, 26, 28, 42, 43, 51, 58, 59, 114, 160, 252 },
            vendorClass: "android-dhcp-15"),
        null, 0, out DhcpServer.DhcpOutboundPacket? ack);
    Check(ack is not null && TypeOf(ack.Data) == 5,
        "Samsung: REQUEST init-reboot -> ACK");
    Dictionary<int, byte[]> options = OptionsOf(ack!.Data);
    Check(options.Keys.Order().SequenceEqual(
            new[] { 1, 3, 6, 15, 28, 51, 53, 54, 58, 59 }),
        "ACK: opciones exactas 1/3/6/15/28/51/53/54/58/59, nada mas");
    Check(!options.ContainsKey(114) && !options.ContainsKey(160)
        && !options.ContainsKey(252) && !options.ContainsKey(42)
        && !options.ContainsKey(26) && !options.ContainsKey(43),
        "ACK: sin captive portal (114/160), WPAD (252), NTP ni MTU inventados");
    Check(U32(options[51]) == 86400 && U32(options[58]) == 43200
        && U32(options[59]) == 75600,
        "ACK: lease 24 h, T1 12 h, T2 21 h (no ~2 min)");
    Check(new IPAddress(options[1]).ToString() == "255.255.255.0"
        && new IPAddress(options[3]).ToString() == "192.168.138.1"
        && new IPAddress(options[6]).ToString() == "192.168.138.1"
        && new IPAddress(options[28]).ToString() == "192.168.138.255"
        && new IPAddress(options[54]).ToString() == "192.168.138.1"
        && System.Text.Encoding.ASCII.GetString(options[15]) == "home.arpa",
        "ACK: mascara/gateway/DNS/broadcast/servidor/dominio correctos");
    Check(YiaddrOf(ack.Data) == "192.168.138.100"
        && new IPAddress(ack.Data.AsSpan(20, 4)).ToString()
            == "192.168.138.1"
        && ack.Destination.Address.Equals(IPAddress.Broadcast),
        "ACK init-reboot: yiaddr .100, siaddr gateway, destino broadcast");
    Check(ack.Data[10] == 0 && ack.Data[11] == 0,
        "ACK init-reboot: flag broadcast ecoado en no, como pidio el cliente");

    // Clasificacion: el log debe distinguir renew de init-reboot.
    DhcpClientPacketParser.TryParse(
        ClientPacket(3, Phone, broadcastFlag: false,
            requestedIp: "192.168.138.100",
            parameterRequestList: new byte[] { 1, 3, 6, 51 },
            vendorClass: "android-dhcp-15"),
        out DhcpClientPacket? initReboot);
    Check(initReboot is not null
        && DhcpServer.ClassifyInboundState(initReboot)
            == "REQUEST init-reboot",
        "Diagnostico: ciaddr=0 + opcion 50 = init-reboot, no renovacion");
    string line = DhcpServer.DescribeInboundPacket(initReboot!);
    Check(line.Contains("ciaddr -") && line.Contains("IP pedida 192.168.138.100")
        && line.Contains("flag broadcast no")
        && line.Contains("opciones pedidas (55): 1,3,6,51")
        && line.Contains("android-dhcp-15"),
        "Diagnostico: la linea lleva ciaddr/IP pedida/flag/PRL/vendor");

    DhcpClientPacketParser.TryParse(
        ClientPacket(3, Phone, broadcastFlag: false,
            ciaddr: "192.168.138.100"),
        out DhcpClientPacket? renew);
    Check(renew is not null
        && DhcpServer.ClassifyInboundState(renew) == "REQUEST renew",
        "Diagnostico: ciaddr sin flag = renew (ACK unicast)");
    DhcpClientPacketParser.TryParse(
        ClientPacket(3, Phone, broadcastFlag: true,
            ciaddr: "192.168.138.100"),
        out DhcpClientPacket? rebind);
    Check(rebind is not null
        && DhcpServer.ClassifyInboundState(rebind) == "REQUEST rebind",
        "Diagnostico: ciaddr con flag broadcast = rebind");
    DhcpClientPacketParser.TryParse(
        ClientPacket(3, Phone, requestedIp: "192.168.138.100",
            serverId: "192.168.138.1"),
        out DhcpClientPacket? selecting);
    Check(selecting is not null
        && DhcpServer.ClassifyInboundState(selecting)
            == "REQUEST selecting",
        "Diagnostico: opcion 54 = selecting");
}

// IPC: el exito rutinario no se registra; el que cambia estado, si.
{
    Check(!IpcProtocol.ShouldLogSuccess("status")
        && !IpcProtocol.ShouldLogSuccess("clients")
        && !IpcProtocol.ShouldLogSuccess("leases")
        && !IpcProtocol.ShouldLogSuccess("dnsStats")
        && !IpcProtocol.ShouldLogSuccess("ping"),
        "IPC: lecturas rutinarias sin linea de exito en el log");
    Check(IpcProtocol.ShouldLogSuccess("start")
        && IpcProtocol.ShouldLogSuccess("stop")
        && IpcProtocol.ShouldLogSuccess("saveSettings")
        && IpcProtocol.ShouldLogSuccess("setUpnpEnabled"),
        "IPC: operaciones que cambian estado si se registran");
}

// DNS: la sonda de Android nunca cae en la blocklist; el resto, si.
{
    static byte[] Query(ushort id, string name)
    {
        var packet = new List<byte>
        {
            (byte)(id >> 8), (byte)id, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0,
        };
        foreach (string label in name.Split('.'))
        {
            packet.Add((byte)label.Length);
            packet.AddRange(System.Text.Encoding.ASCII.GetBytes(label));
        }
        packet.Add(0);
        packet.AddRange(new byte[] { 0, 1, 0, 1 });
        return packet.ToArray();
    }

    int upstreamQueries = 0;
    using DnsServer server = new(new DnsServerOptions
    {
        ListenAddress = IPAddress.Parse("192.168.138.1"),
        ListenPort = 0,
        EnableTcp = false,
        BlockingEnabled = true,
        BlockedDomains = new[]
            { "gstatic.com", "ejemplo-bloqueado.test" },
        Upstreams = new[] { new IPEndPoint(IPAddress.Parse("10.9.0.1"), 53) },
        UpstreamQueryOverride = (upstream, forwarded, _, _) =>
        {
            Interlocked.Increment(ref upstreamQueries);
            var response = new List<byte>(forwarded);
            response[2] = 0x81; response[3] = 0x80;
            response[6] = 0; response[7] = 1;
            response.AddRange(new byte[]
                { 0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 10, 0, 0, 9 });
            return Task.FromResult<byte[]?>(response.ToArray());
        },
    });

    byte[]? probe = await server.HandleQueryForTestsAsync(
        Query(0x7777, "connectivitycheck.gstatic.com"),
        IPAddress.Parse("192.168.138.100"));
    Check(probe is not null && (probe[3] & 0x0F) == 0
        && upstreamQueries == 1,
        "DNS: connectivitycheck.gstatic.com se reenvia aunque gstatic este en la lista");

    byte[]? blocked = await server.HandleQueryForTestsAsync(
        Query(0x7778, "ejemplo-bloqueado.test"),
        IPAddress.Parse("192.168.138.100"));
    Check(blocked is not null && (blocked[3] & 0x0F) == 3
        && upstreamQueries == 1,
        "DNS: el resto de la blocklist sigue bloqueando (NXDOMAIN)");
    Check(DnsServer.IsConnectivityProbeDomain("captive.apple.com")
        && DnsServer.IsConnectivityProbeDomain("www.msftconnecttest.com")
        && !DnsServer.IsConnectivityProbeDomain("ejemplo.test"),
        "DNS: sondas Apple/Windows tambien exentas, resto no");
}


// Fase 2 auditoria: autorizacion IPC, SIDs preservables, saneamiento.
{
    Check(SecurityPolicy.AuthorizeIpcMethod("getSettings", IpcCallerKind.Owner)
        && SecurityPolicy.AuthorizeIpcMethod("start", IpcCallerKind.Administrator)
        && SecurityPolicy.AuthorizeIpcMethod("stop", IpcCallerKind.System),
        "IPC auth: propietario/admin/SYSTEM pueden controlar");
    Check(!SecurityPolicy.AuthorizeIpcMethod("getSettings", IpcCallerKind.OtherInteractive)
        && !SecurityPolicy.AuthorizeIpcMethod("saveSettings", IpcCallerKind.OtherInteractive)
        && !SecurityPolicy.AuthorizeIpcMethod("start", IpcCallerKind.OtherInteractive)
        && !SecurityPolicy.AuthorizeIpcMethod("clients", IpcCallerKind.OtherInteractive)
        && SecurityPolicy.AuthorizeIpcMethod("ping", IpcCallerKind.OtherInteractive),
        "IPC auth: otro usuario interactivo solo ping, sin clave ni control");
    Check(!SecurityPolicy.AuthorizeIpcMethod("ping", IpcCallerKind.Unknown)
        && !SecurityPolicy.AuthorizeIpcMethod("metodoInventado", IpcCallerKind.Owner),
        "IPC auth: desconocido/metodo desconocido falla cerrado");
    Check(SecurityPolicy.CanSeeWifiPassword(IpcCallerKind.Owner)
        && !SecurityPolicy.CanSeeWifiPassword(IpcCallerKind.OtherInteractive)
        && !SecurityPolicy.CanSeeWifiPassword(IpcCallerKind.Unknown),
        "IPC auth: la clave solo sale a propietario/admin/SYSTEM");
    Check(SecurityPolicy.ClassifyIpcCaller(
            "S-1-5-21-1-2-3-1001", false, false,
            new[] { "S-1-5-21-1-2-3-1001" }) == IpcCallerKind.Owner
        && SecurityPolicy.ClassifyIpcCaller(
            "S-1-5-21-1-2-3-1002", false, false,
            new[] { "S-1-5-21-1-2-3-1001" }) == IpcCallerKind.OtherInteractive
        && SecurityPolicy.ClassifyIpcCaller(null, false, false,
            Array.Empty<string>()) == IpcCallerKind.Unknown
        && SecurityPolicy.ClassifyIpcCaller(
            "S-1-5-21-1-2-3-1002", false, true,
            Array.Empty<string>()) == IpcCallerKind.Administrator,
        "IPC auth: clasificacion propietario/otro/desconocido/admin");
    // Segunda regresion fase 2: propietario elevado rechazado porque el
    // cliente conectaba sin nivel de impersonacion (token anonimo).
    string ownerSid = "S-1-5-21-499848717-2311127186-3261802251-1001";
    Check(SecurityPolicy.ClassifyIpcCaller(
            ownerSid, false, true, new[] { ownerSid })
            == IpcCallerKind.Owner
        && SecurityPolicy.AuthorizeIpcMethod("start",
            SecurityPolicy.ClassifyIpcCaller(
                ownerSid, false, true, new[] { ownerSid })),
        "IPC auth: propietario elevado pasa como propietario");
    Check(SecurityPolicy.ClassifyIpcCaller(
            ownerSid, false, false, new[] { ownerSid })
            == IpcCallerKind.Owner
        && SecurityPolicy.AuthorizeIpcMethod("status",
            IpcCallerKind.Owner),
        "IPC auth: propietario no elevado pasa");
    Check(SecurityPolicy.ClassifyIpcCaller(
            "S-1-5-21-1-2-3-1002", false, true, new[] { ownerSid })
            == IpcCallerKind.Administrator
        && SecurityPolicy.AuthorizeIpcMethod("start",
            IpcCallerKind.Administrator),
        "IPC auth: administrador elevado no propietario pasa");
    Check(SecurityPolicy.ClassifyIpcCaller(
            "S-1-5-21-1-2-3-1002", false, false, new[] { ownerSid })
            == IpcCallerKind.OtherInteractive
        && !SecurityPolicy.AuthorizeIpcMethod("status",
            IpcCallerKind.OtherInteractive)
        && SecurityPolicy.AuthorizeIpcMethod("ping",
            IpcCallerKind.OtherInteractive),
        "IPC auth: otro usuario solo ping");
    Check(SecurityPolicy.ClassifyIpcCaller(
            SecurityPolicy.AnonymousLogonSid, false, false,
            new[] { ownerSid }) == IpcCallerKind.Unknown
        && !SecurityPolicy.AuthorizeIpcMethod("ping",
            IpcCallerKind.Unknown),
        "IPC auth: token anonimo (sin impersonacion) falla cerrado");
    IReadOnlyList<string> parsedOwners = SecurityPolicy.ParseOwnerSids(
        new[]
        {
            "\uFEFF  " + ownerSid + " \r",
            "",
            "no-es-un-sid",
            ownerSid.ToLowerInvariant(),
            "\tS-1-5-21-1-2-3-1002\t",
            "S-1-1-0",
        });
    Check(parsedOwners.Count == 2
        && parsedOwners[0] == ownerSid
        && SecurityPolicy.ClassifyIpcCaller(
            ownerSid, false, false, parsedOwners) == IpcCallerKind.Owner,
        "IPC auth: owner-sid con BOM/CRLF/espacios/duplicados se parsea");
    string denial = SecurityPolicy.DescribeIpcDenial(
        IpcCallerKind.OtherInteractive, "S-1-5-21-1-2-3-1002", false,
        new[] { ownerSid });
    Check(denial.Contains("S-1-5-21-1-2-3-1002")
        && denial.Contains(ownerSid)
        && denial.Contains("administrador elevado: no"),
        "IPC auth: el motivo de rechazo lleva SID cliente y propietario");
    Check(SecurityPolicy.IsPreservableUserSid("S-1-5-21-1-2-3-1001")
        && !SecurityPolicy.IsPreservableUserSid("S-1-1-0")
        && !SecurityPolicy.IsPreservableUserSid("S-1-5-11")
        && !SecurityPolicy.IsPreservableUserSid("S-1-5-32-545")
        && !SecurityPolicy.IsPreservableUserSid("S-1-5-4")
        && !SecurityPolicy.IsPreservableUserSid("S-1-5-18")
        && !SecurityPolicy.IsPreservableUserSid(null),
        "ACL: solo cuentas concretas se preservan, grupos amplios no");
    string saneado = SecurityPolicy.SanitizeLogText(
        "Red\r\n[2099-01-01] [INFO] linea falsa\u0007");
    Check(!saneado.Contains("\r") && saneado.Contains("\n    | ")
        && saneado.Contains("\\u0007"),
        "Log: saltos/controles no inyectan lineas falsas");
    Check(HotspotValidation.ValidateSsid("Red\nFalsa") is not null
        && HotspotValidation.ValidateSsid("Open Hotspot") is null
        && HotspotValidation.ValidatePassword("clave\u0001larga") is not null,
        "Validacion: SSID/clave con controles rechazados");
}

// Fase 2: blocklist por junction y settings gigante / DPAPI fail-closed.
{
    string listaReal = Path.Combine(tempDir, "lista-real.txt");
    File.WriteAllText(listaReal, "0.0.0.0 ads.ejemplo.test\n");
    Check(DnsBlocklist.TryLoad(listaReal, out DnsBlocklist cargada, out _)
        && cargada.IsBlocked("ads.ejemplo.test"),
        "Blocklist: archivo local real carga");
    string enlace = Path.Combine(tempDir, "lista-enlace.txt");
    try
    {
        File.CreateSymbolicLink(enlace, listaReal);
        Check(!DnsBlocklist.TryLoad(enlace, out _, out string? errorEnlace)
            && errorEnlace is not null,
            "Blocklist: symlink/junction rechazado (A-06)");
    }
    catch (Exception ex) when (
        ex is IOException or UnauthorizedAccessException
            or PlatformNotSupportedException)
    {
        Check(true, "Blocklist: symlink no creable en este entorno (omitido)");
    }

    string gigante = Path.Combine(tempDir, "settings-gigante.json");
    File.WriteAllText(gigante, new string('x', 300 * 1024));
    HotspotSettings defaults = SettingsStore.Load(gigante, new HotspotLogger(tempDir));
    Check(defaults.Ssid.Length > 0
        && new FileInfo(gigante).Length >= 300 * 1024,
        "Settings: archivo gigante no se lee ni se sobrescribe");
    {
        // Sin DPAPI Save debe fallar cerrado, nunca guardar la clave
        // en claro como plain-fallback.
        DpapiProtector.FailForTests = true;
        string destino = Path.Combine(tempDir, "settings-dpapi.json");
        bool lanzo = false;
        try
        {
            SettingsStore.Save(
                new HotspotSettings { Password = "clave-de-prueba" },
                destino, new HotspotLogger(tempDir));
        }
        catch (IOException)
        {
            lanzo = true;
        }
        DpapiProtector.FailForTests = false;
        Check(lanzo && !File.Exists(destino),
            "Settings: sin DPAPI no se guarda la clave en claro (M-01)");
    }
}

// Regresion fase 2 (2026-12-28): CreateNamedPipe y CreateFile se
// declararon con CharSet.Unicode + ExactSpelling=true y sin
// EntryPoint, asi que el runtime buscaba el nombre sin sufijo y
// lanzaba EntryPointNotFoundException en Windows (servicio RUNNING,
// IPC muerto). Sin Windows real no se puede cargar kernel32, pero si
// escanear las fuentes: todo DllImport Unicode+ExactSpelling debe
// fijar EntryPoint acabado en W, y las APIs conocidas con sufijo W
// deben declarar EntryPoint = nombre + "W" siempre.
{
    string? repoRoot = null;
    foreach (string start in new[]
        { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null && repoRoot is null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenHotspot.sln")))
                repoRoot = dir.FullName;
            dir = dir.Parent;
        }
    }
    Check(repoRoot is not null,
        "P/Invoke: se localiza la raiz del repo para escanear fuentes");
    if (repoRoot is not null)
    {
        var needsW = new HashSet<string>
        {
            "CreateNamedPipe", "CreateFile", "GetFinalPathNameByHandle",
            "ConvertSidToStringSid", "OpenSCManager", "OpenService",
            "QueryServiceConfig", "StartServiceCtrlDispatcher",
            "RegisterServiceCtrlHandlerEx",
        };
        var offenders = new List<string>();
        int scanned = 0;
        var pattern = new System.Text.RegularExpressions.Regex(
            @"\[DllImport\((?<attrs>.*?)\)\]\s*(?:\[[^\]]*\]\s*)?" +
            @"(?:private|internal|public|protected)\s+static\s+extern\s+" +
            @"[\w<>\.\[\]]+\s+(?<name>\w+)\s*\(",
            System.Text.RegularExpressions.RegexOptions.Singleline);
        foreach (string file in Directory.EnumerateFiles(
            Path.Combine(repoRoot, "src"), "*.cs",
            SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                continue;
            foreach (System.Text.RegularExpressions.Match m in
                pattern.Matches(File.ReadAllText(file)))
            {
                scanned++;
                string attrs = m.Groups["attrs"].Value;
                string name = m.Groups["name"].Value;
                var entry = System.Text.RegularExpressions.Regex.Match(
                    attrs, @"EntryPoint\s*=\s*""(?<ep>[^""]+)""");
                string? entryPoint = entry.Success
                    ? entry.Groups["ep"].Value : null;
                bool unicode = attrs.Contains("CharSet = CharSet.Unicode");
                bool exact = attrs.Contains("ExactSpelling = true");
                if (needsW.Contains(name) && entryPoint != name + "W")
                    offenders.Add(
                        $"{Path.GetFileName(file)}:{name} sin EntryPoint {name}W");
                else if (unicode && exact
                    && (entryPoint is null || !entryPoint.EndsWith('W')))
                    offenders.Add(
                        $"{Path.GetFileName(file)}:{name} Unicode+ExactSpelling sin EntryPoint W");
            }
        }
        Check(scanned >= 30,
            $"P/Invoke: escaneo de fuentes encuentra {scanned} DllImport");
        Check(offenders.Count == 0,
            "P/Invoke: ningun Unicode+ExactSpelling sin EntryPoint W"
            + (offenders.Count > 0
                ? " -> " + string.Join("; ", offenders) : ""));
        // Segunda regresion fase 2: el cliente IPC conectaba sin nivel
        // de impersonacion (None por defecto en .NET = token anonimo) y
        // el servidor no reconocia ni al propietario elevado.
        string ipcClientSource = File.ReadAllText(Path.Combine(
            repoRoot, "src", "OpenHotspot.Core", "HotspotIpcClient.cs"));
        Check(ipcClientSource.Contains(
                "TokenImpersonationLevel.Impersonation"),
            "IPC: el cliente concede impersonacion para autenticarse");
    }
}


// ---------- Fase 4 auditoria: M-17 prioridad de nombres ----------
// personalizado > DHCP > mDNS/NetBIOS/LLMNR > Wi-Fi Direct, en sesion
// e historial, sea cual sea el orden de llegada de los eventos.
{
    var log = new HotspotLogger(tempDir);
    const string mac = "02:11:22:33:44:55";

    // Wi-Fi Direct primero, DHCP despues: gana DHCP y ya no baja.
    var history = new ClientHistoryStore(
        Path.Combine(tempDir, Guid.NewGuid() + ".json"), log);
    var tracker = new ClientTracker(history);
    tracker.NoteClientEvent(mac, null, "Telefono-Wifi",
        "asociacion Wi-Fi Direct", log);
    Check(tracker.Snapshot(true)[0].DeviceName == "Telefono-Wifi",
        "M-17: sin nada mejor se muestra el nombre Wi-Fi Direct");
    tracker.NoteClientEvent(mac, "192.168.138.100", "Galaxy-DHCP",
        "concesion DHCP", log);
    Check(tracker.Snapshot(true)[0].DeviceName == "Galaxy-DHCP",
        "M-17: el hostname DHCP sustituye al Wi-Fi Direct");
    tracker.NoteClientEvent(mac, null, "Otro-Wifi",
        "asociacion Wi-Fi Direct", log);
    tracker.NoteName(mac, "Nombre-mDNS"); // resolvedor, sin overwrite
    Check(tracker.Snapshot(true)[0].DeviceName == "Galaxy-DHCP",
        "M-17: Wi-Fi Direct ni mDNS pisan despues al hostname DHCP");
    Check(history.Find(mac)?.DeviceName == "Galaxy-DHCP"
        && history.Find(mac)?.DeviceNamePriority
            == (int)ClientNamePriority.Dhcp,
        "M-17: el historial guarda el mismo nombre y su prioridad");
    tracker.Rename(mac, "Mi telefono", hotspotActive: true);
    var renamed = tracker.Snapshot(true)[0];
    Check(renamed.Name == "Mi telefono"
        && renamed.DeviceName == "Galaxy-DHCP",
        "M-17: el personalizado manda al mostrar, sin borrar el DHCP");
    // Sesion nueva: la asociacion Wi-Fi no tapa el DHCP del historial.
    tracker.ClearSession();
    tracker.NoteClientEvent(mac, null, "Otro-Wifi",
        "asociacion Wi-Fi Direct", log);
    Check(tracker.Snapshot(true)[0].DeviceName == "Galaxy-DHCP",
        "M-17: en sesion nueva el historial DHCP gana al Wi-Fi Direct");

    // DHCP primero: nada debil lo baja despues.
    var history2 = new ClientHistoryStore(
        Path.Combine(tempDir, Guid.NewGuid() + ".json"), log);
    var tracker2 = new ClientTracker(history2);
    tracker2.NoteClientEvent(mac, "192.168.138.101", "PC-DHCP",
        "concesion DHCP", log);
    tracker2.NoteClientEvent(mac, null, "PC-Wifi",
        "asociacion Wi-Fi Direct", log);
    tracker2.NoteName(mac, "PC-mDNS");
    Check(tracker2.Snapshot(true)[0].DeviceName == "PC-DHCP"
        && history2.Find(mac)?.DeviceName == "PC-DHCP",
        "M-17: DHCP primero resiste Wi-Fi Direct y mDNS posteriores");

    // Escalera completa: Wi-Fi -> resolvedor -> DHCP.
    var history3 = new ClientHistoryStore(
        Path.Combine(tempDir, Guid.NewGuid() + ".json"), log);
    var tracker3 = new ClientTracker(history3);
    tracker3.NoteClientEvent(mac, null, "Solo-Wifi",
        "asociacion Wi-Fi Direct", log);
    tracker3.NoteName(mac, "Nombre-Resolver");
    Check(tracker3.Snapshot(true)[0].DeviceName == "Nombre-Resolver",
        "M-17: mDNS/NetBIOS mejora el nombre Wi-Fi Direct");
    tracker3.NoteName(mac, "Nombre-DHCP", overwriteExisting: true);
    Check(tracker3.Snapshot(true)[0].DeviceName == "Nombre-DHCP"
        && history3.Find(mac)?.DeviceName == "Nombre-DHCP",
        "M-17: DHCP mejora el nombre del resolvedor");
}

// ---------- Fase 4 auditoria: M-12 historial acotado y E/S diferida ----------
{
    var log = new HotspotLogger(tempDir);
    string path = Path.Combine(tempDir, Guid.NewGuid() + ".json");
    var history = new ClientHistoryStore(path, log);
    DateTimeOffset t0 = DateTimeOffset.Now.AddDays(-2);

    // NoteSeen es memoria: sin PersistIfNeeded no hay archivo.
    history.NoteSeen("02:00:00:00:00:01", "192.168.138.100", true, t0);
    Check(!File.Exists(path),
        "M-12: NoteSeen no escribe en disco (E/S fuera del lock)");
    history.PersistIfNeeded();
    Check(File.Exists(path),
        "M-12: PersistIfNeeded escribe el historial diferido");

    // Cupo con poda: el renombrado antiguo se conserva, los demas
    // antiguos sin nombre personalizado salen, el reciente queda.
    const string renamedMac = "02:00:00:00:00:02";
    history.Rename(renamedMac, "Equipo de Leo");
    history.NoteSeen(renamedMac, "192.168.138.101", true, t0);
    string lastMac = "";
    for (int i = 0; i < ClientHistoryStore.MaxRecords + 100; i++)
    {
        lastMac = $"02:01:{i >> 16:X2}:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}:{(i * 7) & 0xFF:X2}";
        history.NoteSeen(
            lastMac, "192.168.138.102", true, t0.AddSeconds(i + 1));
    }
    var snapshot = history.Snapshot();
    Check(snapshot.Count <= ClientHistoryStore.MaxRecords,
        $"M-12: historial acotado a {ClientHistoryStore.MaxRecords} "
        + $"(quedan {snapshot.Count})");
    Check(history.Find(renamedMac)?.CustomName == "Equipo de Leo",
        "M-12: la poda conserva el registro con nombre personalizado");
    Check(history.Find(lastMac) is not null,
        "M-12: la poda conserva el cliente visto mas recientemente");
    Check(history.Find("02:01:00:00:00:00") is null,
        "M-12: la poda retira los antiguos sin nombre personalizado");
    history.Flush();
    var reloaded = new ClientHistoryStore(path, log);
    Check(reloaded.Snapshot().Count == snapshot.Count
        && reloaded.Find(renamedMac)?.CustomName == "Equipo de Leo",
        "M-12: el historial podado persiste y recarga igual");
}

// ---------- Fase 4 auditoria: M-12 retencion/rotacion de logs ----------
{
    string dir = Path.Combine(tempDir, "logs-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    var now = new DateTime(2026, 12, 28, 12, 0, 0);
    string current = Path.Combine(dir, "openhotspot-20261228.log");
    string old = Path.Combine(dir, "openhotspot-20260101.log");
    string recent = Path.Combine(dir, "openhotspot-20261220.log");
    File.WriteAllText(current, new string('c', 100));
    File.WriteAllText(old, new string('o', 100));
    File.WriteAllText(recent, new string('r', 100));

    int deleted = HotspotLogger.PruneLogs(
        dir, current, now, TimeSpan.FromDays(30), long.MaxValue);
    Check(deleted == 1 && !File.Exists(old)
        && File.Exists(recent) && File.Exists(current),
        "M-12: logs de mas de 30 dias borrados, recientes y actual quedan");

    string mid = Path.Combine(dir, "openhotspot-20261221.log");
    File.WriteAllText(mid, new string('m', 100));
    deleted = HotspotLogger.PruneLogs(
        dir, current, now, TimeSpan.FromDays(365), maxTotalBytes: 150);
    Check(deleted == 2 && File.Exists(current)
        && !File.Exists(recent) && !File.Exists(mid),
        "M-12: por tamano total salen los mas antiguos, nunca el actual");

    string big = Path.Combine(dir, "openhotspot-20261228.log");
    File.WriteAllText(big, new string('b', 2048));
    Check(HotspotLogger.RotateIfOversized(big, 1024, now)
        && !File.Exists(big)
        && Directory.GetFiles(dir, "openhotspot-20261228-*.log").Length == 1,
        "M-12: log del dia oversize rota con la hora");
    File.WriteAllText(big, "pequeno");
    Check(!HotspotLogger.RotateIfOversized(big, 1024, now)
        && File.Exists(big),
        "M-12: log del dia pequeno no rota");
}

// ---------- Fase 4 auditoria: B-01 hostnames DHCP acotados ----------
{
    // Cupo duro/LRU: rotar chaddr con hostname no crece sin fin.
    using DhcpServer server = new(
        new DhcpServerOptions
        {
            ServerAddress = IPAddress.Parse("192.168.138.1"),
            SubnetMask = IPAddress.Parse("255.255.255.0"),
            PoolStart = IPAddress.Parse("192.168.138.100"),
            PoolEnd = IPAddress.Parse("192.168.138.200"),
            DnsServers = new[] { IPAddress.Parse("192.168.138.1") },
            LeaseStorePath = Path.Combine(tempDir, Guid.NewGuid() + ".json"),
            MaxPacketsPerSecond = 10000,
            MaxNewClientsPerMinute = 0,
        },
        new HotspotLogger(tempDir));
    for (int i = 0; i < 600; i++)
    {
        string mac = $"02:02:{(i >> 16) & 0xFF:X2}:{(i >> 8) & 0xFF:X2}:{i & 0xFF:X2}:{(i * 13) & 0xFF:X2}";
        server.TryHandlePacket(ClientPacket(1, mac), null, 0, out _);
    }
    Check(server.TrackedHostnameCount <= 512,
        $"B-01: hostnames rastreados acotados ({server.TrackedHostnameCount} <= 512)");

    // Purga al expirar la concesion: el hostname se anuncia de nuevo
    // cuando el cliente vuelve, no queda retenido para siempre.
    DateTimeOffset now = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
    using DhcpServer expiring = new(
        new DhcpServerOptions
        {
            ServerAddress = IPAddress.Parse("192.168.138.1"),
            SubnetMask = IPAddress.Parse("255.255.255.0"),
            PoolStart = IPAddress.Parse("192.168.138.100"),
            PoolEnd = IPAddress.Parse("192.168.138.200"),
            DnsServers = new[] { IPAddress.Parse("192.168.138.1") },
            LeaseStorePath = Path.Combine(tempDir, Guid.NewGuid() + ".json"),
            LeaseTime = TimeSpan.FromMinutes(1),
            ExpiredLeaseRetention = TimeSpan.Zero,
        },
        new HotspotLogger(tempDir),
        () => now);
    int hostnameEvents = 0;
    expiring.HostnameDiscovered += (_, e) =>
    {
        if (e.MacAddress == Phone)
            hostnameEvents++;
    };
    expiring.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.100"),
        null, 0, out _);
    Check(hostnameEvents == 1 && expiring.TrackedHostnameCount == 1,
        "B-01: hostname anunciado una vez al conceder");
    now += TimeSpan.FromMinutes(2); // lease expirada + retencion 0
    expiring.TryHandlePacket(ClientPacket(1, Other), null, 0, out _);
    expiring.TryHandlePacket(
        ClientPacket(3, Phone, requestedIp: "192.168.138.100"),
        null, 0, out _);
    Check(hostnameEvents == 2,
        "B-01: tras expirar la concesion el hostname se purga y reanuncia");
}

// ---------- Fase 4 auditoria: B-11 timeout cooperativo del resolvedor ----------
{
    bool cancellationSeen = false;
    var watch = System.Diagnostics.Stopwatch.StartNew();
    ClientNameResolver.Result? slow = await ClientNameResolver.TryAsync(
        "test",
        async token =>
        {
            try
            {
                await Task.Delay(10000, token);
                return "tarde";
            }
            catch (OperationCanceledException)
            {
                cancellationSeen = true;
                throw;
            }
        },
        TimeSpan.FromMilliseconds(100));
    watch.Stop();
    Check(slow is null && watch.ElapsedMilliseconds < 2000,
        $"B-11: intento lento cortado por timeout ({watch.ElapsedMilliseconds} ms)");
    // La cancelacion llega al intento abandonado (no queda huerfano).
    for (int i = 0; i < 50 && !cancellationSeen; i++)
        await Task.Delay(20);
    Check(cancellationSeen,
        "B-11: el token del intento se cancela al vencer el timeout");

    // Intento que ignora el token y falla despues: TryAsync devuelve
    // ya y la excepcion queda observada por la continuacion.
    bool faulted = false;
    ClientNameResolver.Result? stubborn = await ClientNameResolver.TryAsync(
        "test",
        async _ =>
        {
            await Task.Delay(200);
            faulted = true;
            throw new InvalidOperationException("fallo tardio");
        },
        TimeSpan.FromMilliseconds(50));
    Check(stubborn is null,
        "B-11: intento que ignora el token no bloquea al llamante");
    for (int i = 0; i < 50 && !faulted; i++)
        await Task.Delay(20);
    await Task.Delay(100); // margen a la continuacion observadora
    Check(faulted, "B-11: la tarea abandonada termina observada");

    ClientNameResolver.Result? fast = await ClientNameResolver.TryAsync(
        "test", _ => Task.FromResult<string?>("Equipo.local"),
        TimeSpan.FromSeconds(1));
    Check(fast?.Name == "Equipo",
        "B-11: intento rapido devuelve el nombre saneado");
}


// B-02: oyente pasivo DHCP fail-closed por interfaz, dedupe y rate limit.
{
    var discovered = new List<(string Mac, string Name)>();
    using var listener = new DhcpNameListener(
        new HotspotLogger(tempDir),
        (mac, name) => { discovered.Add((mac, name)); return true; });
    var now = DateTimeOffset.UtcNow;
    listener.Clock = () => now;
    byte[] packet = ClientPacket(1, Phone);
    var scope = IPAddress.Parse("192.168.138.1");
    var source = new IPEndPoint(IPAddress.Parse("0.0.0.0"), 68);

    listener.HandlePacket(packet, source, 0, scope, 16);
    Check(discovered.Count == 0,
        "B-02: interfaz 0 con downstream conocido se descarta (fail-closed)");
    listener.HandlePacket(packet, source, 20, scope, 16);
    Check(discovered.Count == 0,
        "B-02: interfaz ajena se descarta");
    listener.HandlePacket(packet, source, 16, scope, 16);
    Check(discovered.Count == 1,
        "B-02: interfaz downstream anuncia el hostname");
    listener.HandlePacket(packet, source, 16, scope, 16);
    Check(discovered.Count == 1,
        "B-02: renovacion repetida dentro de 1 min se deduplica");
    now = now.AddMinutes(2);
    listener.HandlePacket(packet, source, 16, scope, 16);
    Check(discovered.Count == 2,
        "B-02: pasado el dedupe vuelve a anunciar");

    // Rate limit: 120 anuncios distintos por minuto como maximo.
    var many = new List<string>();
    using var limited = new DhcpNameListener(
        new HotspotLogger(tempDir),
        (mac, name) => { many.Add(mac); return true; });
    limited.Clock = () => now;
    for (int i = 0; i < 130; i++)
    {
        string mac = $"02:00:00:00:{i >> 8:X2}:{i & 0xFF:X2}";
        limited.HandlePacket(ClientPacket(1, mac), source, 16, scope, 16);
    }
    Check(many.Count == 120,
        $"B-02: rate limit 120/min (anunciados {many.Count})");
}

Console.WriteLine();
Console.WriteLine($"DHCP: {passed} pasados, {failed} fallados.");
return failed == 0 ? 0 : 1;

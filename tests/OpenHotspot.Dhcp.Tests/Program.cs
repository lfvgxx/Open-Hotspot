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
    uint xid = 0x12345678)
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

Console.WriteLine();
Console.WriteLine($"DHCP: {passed} pasados, {failed} fallados.");
return failed == 0 ? 0 : 1;

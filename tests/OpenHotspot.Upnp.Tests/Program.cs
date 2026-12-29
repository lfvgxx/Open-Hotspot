// Tests sinteticos del UPnP IGD (T012/T013). Sin NuGet: aserciones
// propias, mismo patron que Nat/Dhcp.Tests.
// Uso: dotnet run --project tests/OpenHotspot.Upnp.Tests -c Release

using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenHotspot.Nat;
using OpenHotspot.Upnp;

int passed = 0, failed = 0;
void Check(bool condition, string name)
{
    if (condition) { passed++; }
    else { failed++; Console.WriteLine($"FALLO: {name}"); }
}

const string Gateway = "192.168.138.1";
const string Xbox = "192.168.138.101";
const string Phone = "192.168.138.100";
const string Ext = "192.168.224.201";
DateTimeOffset now = DateTimeOffset.UnixEpoch;

(NatEngine Nat, UpnpIgdProtocol Igd) NewIgd(
    int maxPerClient = 32, int maxTotal = 256)
{
    var nat = new NatEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    }, () => now);
    var igd = new UpnpIgdProtocol(new UpnpIgdOptions
    {
        GatewayAddress = IPAddress.Parse(Gateway),
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "192.168.138.0/24",
        Nat = nat,
        DeviceUuid = "11111111-2222-3333-4444-555555555555",
        MaxMappingsPerClient = maxPerClient,
        MaxMappingsTotal = maxTotal,
        Clock = () => now,
    });
    return (nat, igd);
}

static byte[] SoapBody(string action, params (string Name, string Value)[] args)
{
    var sb = new StringBuilder();
    sb.Append("<?xml version=\"1.0\"?>");
    sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ");
    sb.Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">");
    sb.Append("<s:Body>");
    sb.Append($"<u:{action} xmlns:u=\"{UpnpIgdProtocol.ServiceTypeWanIpConnection}\">");
    foreach ((string name, string value) in args)
        sb.Append($"<{name}>{value}</{name}>");
    sb.Append($"</u:{action}></s:Body></s:Envelope>");
    return Encoding.UTF8.GetBytes(sb.ToString());
}

static string ActionHeader(string action) =>
    $"\"{UpnpIgdProtocol.ServiceTypeWanIpConnection}#{action}\"";

UpnpSoapResponse Add(UpnpIgdProtocol igd, string from, string proto,
    int external, int internalPort, string internalClient,
    long lease = 0, string description = "Xbox", string enabled = "1",
    string remoteHost = "") =>
    igd.HandleSoap(IPAddress.Parse(from), ActionHeader("AddPortMapping"),
        SoapBody("AddPortMapping",
            ("NewRemoteHost", remoteHost),
            ("NewExternalPort", external.ToString()),
            ("NewProtocol", proto),
            ("NewInternalPort", internalPort.ToString()),
            ("NewInternalClient", internalClient),
            ("NewEnabled", enabled),
            ("NewPortMappingDescription", description),
            ("NewLeaseDuration", lease.ToString())));

// ---------- SSDP ----------
{
    var (_, igd) = NewIgd();
    byte[] search = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\n" +
        "MAN: \"ssdp:discover\"\r\nMX: 3\r\n" +
        $"ST: {UpnpIgdProtocol.DeviceTypeIgd}\r\n\r\n");
    var responses = igd.HandleSsdpSearch(IPAddress.Parse(Xbox), search);
    Check(responses.Count == 1
        && responses[0].Contains($"ST: {UpnpIgdProtocol.DeviceTypeIgd}")
        && responses[0].Contains(
            $"LOCATION: http://{Gateway}:5000{UpnpIgdProtocol.DescriptionPath}"),
        "SSDP: M-SEARCH IGD responde con LOCATION de la gateway");

    byte[] all = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\nST: ssdp:all\r\n\r\n");
    Check(igd.HandleSsdpSearch(IPAddress.Parse(Xbox), all).Count == 6,
        "SSDP: ssdp:all responde los 6 objetivos");
    Check(igd.HandleSsdpSearch(IPAddress.Parse("192.168.224.187"), all).Count == 0,
        "SSDP: remitente fuera de la subred no recibe respuesta");
    Check(igd.HandleSsdpSearch(IPAddress.Parse(Xbox),
            Encoding.ASCII.GetBytes("basura sin sentido")).Count == 0,
        "SSDP: datagrama basura ignorado sin excepcion");
    var notify = igd.BuildNotify(alive: true);
    Check(notify.Count == 6 && notify.All(m => m.Contains("ssdp:alive")),
        "SSDP: NOTIFY alive para los 6 objetivos");
    Check(igd.BuildNotify(alive: false).All(m => m.Contains("ssdp:byebye")),
        "SSDP: NOTIFY byebye al parar");
}

// ---------- descripcion / SCPD ----------
{
    var (_, igd) = NewIgd();
    string desc = igd.BuildDescriptionXml();
    Check(desc.Contains(UpnpIgdProtocol.DeviceTypeIgd)
        && desc.Contains(UpnpIgdProtocol.ServiceTypeWanIpConnection)
        && desc.Contains(UpnpIgdProtocol.ControlPath),
        "descripcion XML con IGD y WANIPConnection");
    string scpd = igd.BuildScpdXml();
    Check(scpd.Contains("AddPortMapping")
        && scpd.Contains("GetExternalIPAddress")
        && scpd.Contains("GetGenericPortMappingEntry"),
        "SCPD con las acciones implementadas");
}

// ---------- AddPortMapping Xbox 3074 + trafico entrante ----------
{
    var (nat, igd) = NewIgd();
    var add = Add(igd, Xbox, "UDP", 3074, 3074, Xbox);
    Check(add.HttpStatusCode == 200, "UPnP: AddPortMapping UDP 3074 aceptado");
    var mappings = nat.ListExplicitMappings();
    Check(mappings.Count == 1 && mappings[0].ExternalPort == 3074
        && mappings[0].InternalAddress.ToString() == Xbox
        && mappings[0].Description == "Xbox",
        "UPnP: mapeo explicito en el motor NAT con descripcion");

    // Entrante desde una IP nunca contactada: el explicito salta el
    // filtrado dependiente de direccion.
    byte[] inbound = UdpPacket("198.51.100.7", Ext, 40000, 3074);
    var translated = nat.TranslateInbound(inbound);
    Check(translated.Translated
        && GetIp(translated.Packet!, 16) == Xbox
        && Get16(translated.Packet!, 22) == 3074,
        "UPnP: entrante sin contacto previo llega a la Xbox");

    // Saliente desde el mismo endpoint reusa el puerto explicito.
    byte[] outbound = UdpPacket(Xbox, "198.51.100.7", 3074, 40000);
    var outResult = nat.TranslateOutbound(outbound);
    Check(outResult.Translated && Get16(outResult.Packet!, 20) == 3074,
        "UPnP: saliente desde 3074 reusa el puerto externo 3074");

    // Renovacion del propio mapeo: OK y no duplica.
    Check(Add(igd, Xbox, "UDP", 3074, 3074, Xbox).HttpStatusCode == 200
        && nat.ListExplicitMappings().Count == 1,
        "UPnP: renovar el propio mapeo no duplica");

    // Conflicto: otro cliente pide el mismo puerto externo.
    var conflict = Add(igd, Phone, "UDP", 3074, 3074, Phone);
    Check(conflict.HttpStatusCode == 500
        && conflict.Xml.Contains("<errorCode>718</errorCode>"),
        "UPnP: conflicto de puerto externo -> 718");
    // TCP 3074 es otro mapeo: sin conflicto.
    Check(Add(igd, Xbox, "TCP", 3074, 3074, Xbox).HttpStatusCode == 200,
        "UPnP: TCP 3074 coexiste con UDP 3074");
}

// ---------- seguridad ----------
{
    var (nat, igd) = NewIgd();
    var toOther = Add(igd, Phone, "UDP", 40000, 40000, Xbox);
    Check(toOther.HttpStatusCode == 500
        && nat.ListExplicitMappings().Count == 0,
        "seguridad: mapear hacia otro cliente rechazado");
    var toGateway = Add(igd, Phone, "UDP", 40000, 80, Gateway);
    Check(toGateway.HttpStatusCode == 500,
        "seguridad: mapear hacia la gateway rechazado");
    Check(Add(igd, Phone, "UDP", 80, 8080, Phone).HttpStatusCode == 500,
        "seguridad: puerto externo privilegiado rechazado");
    Check(Add(igd, Phone, "UDP", 60000, 60000, Phone).HttpStatusCode == 500,
        "seguridad: puerto externo sobre 49151 rechazado");
    Check(Add(igd, Phone, "UDP", 40000, 0, Phone).Xml
            .Contains("<errorCode>732</errorCode>"),
        "seguridad: puerto interno 0 -> 732");
    Check(Add(igd, "192.168.224.187", "UDP", 40000, 40000,
            "192.168.224.187").HttpStatusCode == 500,
        "seguridad: remitente fuera de la subred rechazado");
    Check(Add(igd, Phone, "UDP", 40000, 40000, Phone,
            remoteHost: "198.51.100.7").HttpStatusCode == 500,
        "seguridad: NewRemoteHost no vacio rechazado");
    Check(Add(igd, Phone, "UDP", 40000, 40000, Phone,
            enabled: "0").HttpStatusCode == 500,
        "seguridad: NewEnabled=0 rechazado");
    Check(nat.ListExplicitMappings().Count == 0,
        "seguridad: ningun rechazo dejo mapeo");

    // Limite por cliente.
    var (_, igd2) = NewIgd(maxPerClient: 2);
    Add(igd2, Xbox, "UDP", 31000, 31000, Xbox);
    Add(igd2, Xbox, "UDP", 31001, 31001, Xbox);
    var overLimit = Add(igd2, Xbox, "UDP", 31002, 31002, Xbox);
    Check(overLimit.Xml.Contains("<errorCode>728</errorCode>"),
        "seguridad: limite de mapeos por cliente -> 728");
}

// ---------- consultas, borrado, expiracion ----------
{
    var (nat, igd) = NewIgd();
    Add(igd, Xbox, "UDP", 3074, 3074, Xbox, lease: 3600);
    Add(igd, Xbox, "TCP", 3074, 3074, Xbox, lease: 3600);

    var specific = igd.HandleSoap(IPAddress.Parse(Xbox),
        ActionHeader("GetSpecificPortMappingEntry"),
        SoapBody("GetSpecificPortMappingEntry",
            ("NewRemoteHost", ""), ("NewExternalPort", "3074"),
            ("NewProtocol", "UDP")));
    Check(specific.HttpStatusCode == 200
        && specific.Xml.Contains($"<NewInternalClient>{Xbox}</NewInternalClient>"),
        "GetSpecificPortMappingEntry devuelve el mapeo");
    var missing = igd.HandleSoap(IPAddress.Parse(Xbox),
        ActionHeader("GetSpecificPortMappingEntry"),
        SoapBody("GetSpecificPortMappingEntry",
            ("NewRemoteHost", ""), ("NewExternalPort", "39999"),
            ("NewProtocol", "UDP")));
    Check(missing.Xml.Contains("<errorCode>714</errorCode>"),
        "GetSpecificPortMappingEntry inexistente -> 714");

    var generic = igd.HandleSoap(IPAddress.Parse(Phone),
        ActionHeader("GetGenericPortMappingEntry"),
        SoapBody("GetGenericPortMappingEntry",
            ("NewPortMappingIndex", "0")));
    Check(generic.HttpStatusCode == 200
        && generic.Xml.Contains("<NewExternalPort>3074</NewExternalPort>"),
        "GetGenericPortMappingEntry indice 0");
    var genericOut = igd.HandleSoap(IPAddress.Parse(Phone),
        ActionHeader("GetGenericPortMappingEntry"),
        SoapBody("GetGenericPortMappingEntry",
            ("NewPortMappingIndex", "99")));
    Check(genericOut.Xml.Contains("<errorCode>713</errorCode>"),
        "GetGenericPortMappingEntry fuera de rango -> 713");

    var external = igd.HandleSoap(IPAddress.Parse(Xbox),
        ActionHeader("GetExternalIPAddress"),
        SoapBody("GetExternalIPAddress"));
    Check(external.Xml.Contains(
            $"<NewExternalIPAddress>{Ext}</NewExternalIPAddress>"),
        "GetExternalIPAddress devuelve la IP upstream");

    // Borrar el mapeo de otro: rechazado. El propio: OK.
    var deleteOther = igd.HandleSoap(IPAddress.Parse(Phone),
        ActionHeader("DeletePortMapping"),
        SoapBody("DeletePortMapping",
            ("NewRemoteHost", ""), ("NewExternalPort", "3074"),
            ("NewProtocol", "UDP")));
    Check(deleteOther.HttpStatusCode == 500
        && nat.ListExplicitMappings().Count == 2,
        "DeletePortMapping de otro cliente rechazado");
    var deleteOwn = igd.HandleSoap(IPAddress.Parse(Xbox),
        ActionHeader("DeletePortMapping"),
        SoapBody("DeletePortMapping",
            ("NewRemoteHost", ""), ("NewExternalPort", "3074"),
            ("NewProtocol", "UDP")));
    Check(deleteOwn.HttpStatusCode == 200
        && nat.ListExplicitMappings().Count == 1,
        "DeletePortMapping propio borra el mapeo");

    // Expiracion por lease (reloj falso): el TCP de 1 h muere solo.
    now += TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
    Check(nat.ListExplicitMappings().Count == 0,
        "lease: el mapeo expira al vencer");
    Check(!nat.TranslateInbound(UdpPacket("198.51.100.7", Ext, 40000, 3074))
            .Translated,
        "lease: tras expirar, el entrante ya no entra");
    now = DateTimeOffset.UnixEpoch;
}

// ---------- SOAP defensivo ----------
{
    var (_, igd) = NewIgd();
    Check(igd.HandleSoap(IPAddress.Parse(Xbox), null,
            SoapBody("GetExternalIPAddress")).HttpStatusCode == 500,
        "SOAP sin SOAPAction -> fault");
    Check(igd.HandleSoap(IPAddress.Parse(Xbox),
            ActionHeader("GetExternalIPAddress"),
            Encoding.UTF8.GetBytes("<xml sin cerrar")).HttpStatusCode == 500,
        "SOAP con XML roto -> fault sin excepcion");
    byte[] xxe = Encoding.UTF8.GetBytes(
        "<?xml version=\"1.0\"?><!DOCTYPE s [<!ENTITY x SYSTEM \"file:///etc/passwd\">]>" +
        "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\">" +
        "<s:Body><u:GetExternalIPAddress xmlns:u=\"" +
        UpnpIgdProtocol.ServiceTypeWanIpConnection + "\"/></s:Body></s:Envelope>");
    Check(igd.HandleSoap(IPAddress.Parse(Xbox),
            ActionHeader("GetExternalIPAddress"), xxe).HttpStatusCode == 500,
        "SOAP con DTD/entidades rechazado (sin XXE)");
}

// ---------- ciclo Xbox borrar/recrear + interruptor off ----------
// En hardware (2026-12-28) la Xbox borra el mapeo 3074 y lo recrea
// en cada prueba de NAT, y con UPnP dio estricta tras dar abierta
// sin UPnP. Este bloque fija el comportamiento del motor en ese
// ciclo: el explicito salta el filtrado, al borrarlo la salida
// recrea un dinamico en el rango dedicado (comportamiento sin
// UPnP, el que dio abierta) y al recrear el explicito el endpoint
// vuelve a 3074 sin conflicto.
{
    var (nat, igd) = NewIgd();
    const string Teredo = "198.51.100.7";
    const string Stranger = "203.0.113.9";

    Check(Add(igd, Xbox, "UDP", 3074, 3074, Xbox).HttpStatusCode == 200,
        "ciclo: AddPortMapping 3074 inicial");
    Check(nat.TranslateInbound(UdpPacket(Stranger, Ext, 40000, 3074))
            .Translated,
        "ciclo: explicito acepta entrante de IP nunca contactada");

    // La Xbox borra y la salida siguiente recrea mapeo dinamico en
    // el rango dedicado, no en 3074.
    Check(nat.DeleteExplicitMapping(NatMappingProtocol.Udp, 3074),
        "ciclo: DeletePortMapping borra el explicito");
    var outbound = nat.TranslateOutbound(UdpPacket(Xbox, Teredo, 3074, 40000));
    int dynamicPort = outbound.Translated
        ? Get16(outbound.Packet!, 20) : 0;
    Check(dynamicPort is >= 32768 and <= 49151,
        "ciclo: sin UPnP la salida usa el rango dedicado");
    Check(nat.TranslateInbound(
            UdpPacket(Teredo, Ext, 40000, dynamicPort)).Translated,
        "ciclo: dinamico acepta respuesta de IP contactada");
    Check(!nat.TranslateInbound(
            UdpPacket(Stranger, Ext, 40000, dynamicPort)).Translated,
        "ciclo: dinamico filtra IP nunca contactada");
    Check(!nat.TranslateInbound(UdpPacket(Teredo, Ext, 40000, 3074))
            .Translated,
        "ciclo: tras borrar, 3074 ya no entra");

    // Recrear el explicito mueve el endpoint a 3074 sin conflicto y
    // la salida pasa a usar 3074 (mismo endpoint que pide la Xbox).
    Check(Add(igd, Xbox, "UDP", 3074, 3074, Xbox).HttpStatusCode == 200,
        "ciclo: recrear el explicito no da conflicto");
    var outbound2 = nat.TranslateOutbound(UdpPacket(Xbox, Teredo, 3074, 40000));
    Check(outbound2.Translated && Get16(outbound2.Packet!, 20) == 3074,
        "ciclo: con explicito la salida reusa 3074");
}

// Parada del servidor (interruptor ohctl upnp off en caliente):
// borra los mapeos explicitos y avisa MappingsChanged para que el
// rango de consumo se restaure al instante.
{
    var nat = new NatEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    using var server = new UpnpIgdServer(new UpnpIgdOptions
    {
        GatewayAddress = IPAddress.Loopback,
        AllowGatewayAsClientForTests = true,
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        Nat = nat,
        HttpPort = FreeTcpPort(),
        SsdpPort = FreeUdpPort(),
    });
    int mappingEvents = 0;
    server.MappingsChanged += () => mappingEvents++;
    server.Start();
    Check(nat.AddExplicitMapping(
            NatMappingProtocol.Udp, IPAddress.Loopback, 3074, 3074,
            TimeSpan.FromHours(1), "Xbox", out _) ==
        NatExplicitMappingResult.Ok,
        "interruptor: mapeo explicito creado con el IGD en marcha");
    server.Stop();
    Check(nat.ListExplicitMappings().Count == 0,
        "interruptor: al parar el IGD los mapeos explicitos se borran");
    Check(mappingEvents > 0,
        "interruptor: al parar el IGD salta MappingsChanged (rango)");
    Check(!server.IsRunning,
        "interruptor: el IGD queda detenido");
}

// ---------- servidor real en loopback ----------
{
    var nat = new NatEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    int httpPort = FreeTcpPort();
    int ssdpPort = FreeUdpPort();
    using var server = new UpnpIgdServer(new UpnpIgdOptions
    {
        GatewayAddress = IPAddress.Loopback,
        AllowGatewayAsClientForTests = true,
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        Nat = nat,
        HttpPort = httpPort,
        SsdpPort = ssdpPort,
        LogWarn = message => Console.WriteLine($"[upnp-warn] {message}"),
        LogInfo = message => Console.WriteLine($"[upnp-info] {message}"),
    });
    server.Start();
    Check(server.IsRunning, "servidor: arranca en loopback");
    try
    {

    using var http = new HttpClient(
        new HttpClientHandler { UseProxy = false })
    { Timeout = TimeSpan.FromSeconds(5) };
    string desc = await http.GetStringAsync(
        $"http://127.0.0.1:{httpPort}{UpnpIgdProtocol.DescriptionPath}");
    Check(desc.Contains(UpnpIgdProtocol.DeviceTypeIgd),
        "servidor: descripcion XML por HTTP");

    using var request = new HttpRequestMessage(HttpMethod.Post,
        $"http://127.0.0.1:{httpPort}{UpnpIgdProtocol.ControlPath}");
    request.Headers.Add("SOAPACTION", ActionHeader("AddPortMapping"));
    request.Content = new ByteArrayContent(SoapBody("AddPortMapping",
        ("NewRemoteHost", ""), ("NewExternalPort", "3074"),
        ("NewProtocol", "UDP"), ("NewInternalPort", "3074"),
        ("NewInternalClient", "127.0.0.1"), ("NewEnabled", "1"),
        ("NewPortMappingDescription", "Xbox"), ("NewLeaseDuration", "0")));
    request.Content.Headers.ContentType =
        new System.Net.Http.Headers.MediaTypeHeaderValue("text/xml");
    using HttpResponseMessage response = await http.SendAsync(request);
    Check(response.IsSuccessStatusCode
        && nat.ListExplicitMappings().Count == 1,
        "servidor: AddPortMapping por HTTP crea el mapeo");

    // SSDP unicast al puerto del servidor (el multicast no se prueba
    // en loopback; el parseo ya esta cubierto arriba).
    using var udp = new UdpClient();
    byte[] search = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\n" +
        $"ST: {UpnpIgdProtocol.ServiceTypeWanIpConnection}\r\n\r\n");
    await udp.SendAsync(search, new IPEndPoint(IPAddress.Loopback, ssdpPort));
    using var receiveTimeout = new CancellationTokenSource(
        TimeSpan.FromSeconds(5));
    UdpReceiveResult reply = await udp.ReceiveAsync(receiveTimeout.Token);
    Check(Encoding.ASCII.GetString(reply.Buffer)
            .Contains(UpnpIgdProtocol.ServiceTypeWanIpConnection),
        "servidor: M-SEARCH respondido por UDP");

    }
    catch (HttpRequestException ex)
        when (ex.Message.Contains("Other TCP connections"))
    {
        // La VM de desarrollo bloquea TCP incluso a loopback por
        // politica; en la PC de Leo este tramo corre entero.
        Console.WriteLine(
            "AVISO: tramo de servidor en loopback saltado en esta VM " +
            "(politica de red); el protocolo ya quedo probado arriba.");
    }
    server.Stop();
    Check(!server.IsRunning,
        "servidor: al parar queda detenido");
}


// ---------- auditoria 2026-12-28: lease, puertos host, rate limit ----------
{
    var (nat, igd) = NewIgd();
    // Lease 0 = tope de 24 h (antes 7 dias: la IP podia cambiar de
    // dueno con el puerto abierto).
    Add(igd, Xbox, "UDP", 3074, 3074, Xbox, lease: 0);
    var mapping = nat.ListExplicitMappings()[0];
    Check(mapping.ExpiresAt - now <= TimeSpan.FromHours(24),
        "UPnP: lease con tope de 24 h");
    // Puerto de servicio del host: rechazado.
    var rdp = Add(igd, Phone, "TCP", 3389, 3389, Phone);
    Check(rdp.HttpStatusCode == 500
        && nat.ListExplicitMappings().Count == 1,
        "UPnP: mapear el RDP del host (3389) rechazado");
    var ownHttp = Add(igd, Phone, "TCP", 5000, 5000, Phone);
    Check(ownHttp.HttpStatusCode == 500,
        "UPnP: mapear el HTTP del IGD (5000) rechazado");
}
{
    // Rate limit de cambios: con reloj fijo, el cambio 61 en el
    // mismo minuto se rechaza.
    var (_, igd) = NewIgd();
    int okCount = 0;
    for (int i = 0; i < 70; i++)
    {
        var response = Add(igd, Xbox, "UDP", 31000 + (i % 10),
            31000 + (i % 10), Xbox);
        if (response.HttpStatusCode == 200)
            okCount++;
    }
    Check(okCount == 60,
        $"UPnP: rate limit de cambios de mapeo (ok={okCount}/70)");
}

{
    // A-09: un AddPortMapping en vuelo no sobrevive a Stop(). La
    // parada marca el protocolo parado y borra los mapeos bajo el
    // mismo lock que despacha SOAP; tras parar, SOAP nuevo se
    // rechaza; y el mismo servidor puede volver a arrancar
    // (ohctl upnp off -> on) y mapear de nuevo.
    var nat = new NatEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    using var server = new UpnpIgdServer(new UpnpIgdOptions
    {
        GatewayAddress = IPAddress.Loopback,
        AllowGatewayAsClientForTests = true,
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        Nat = nat,
        HttpPort = FreeTcpPort(),
        SsdpPort = FreeUdpPort(),
        MaxMappingChangesPerMinutePerClient = 0,
    });
    int mappingEvents = 0;
    server.MappingsChanged += () => Interlocked.Increment(ref mappingEvents);
    server.Start();
    Check(Add(server.Protocol, "127.0.0.1", "UDP", 3074, 3074,
            "127.0.0.1").HttpStatusCode == 200
        && nat.ListExplicitMappings().Count == 1,
        "A-09: AddPortMapping con el IGD en marcha crea el mapeo");
    int eventsBeforeStop = Volatile.Read(ref mappingEvents);
    server.Stop();
    Check(nat.ListExplicitMappings().Count == 0,
        "A-09: Stop() borra el mapeo creado por SOAP");
    Check(Volatile.Read(ref mappingEvents) > eventsBeforeStop,
        "A-09: Stop() avisa MappingsChanged (rango restaurado)");
    Check(server.Protocol.IsStopped,
        "A-09: el protocolo queda marcado parado");
    Check(Add(server.Protocol, "127.0.0.1", "UDP", 3074, 3074,
            "127.0.0.1").HttpStatusCode == 500
        && nat.ListExplicitMappings().Count == 0,
        "A-09: SOAP nuevo tras Stop() rechazado, sin mapeo");
    byte[] search = Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\nMAN: \"ssdp:discover\"\r\nST: ssdp:all\r\n\r\n");
    Check(server.Protocol.HandleSsdpSearch(
            IPAddress.Loopback, search).Count == 0,
        "A-09: M-SEARCH tras Stop() sin respuesta");

    // Reinicio del mismo servidor (upnp off -> on): vuelve a mapear
    // y la segunda parada tambien limpia.
    server.Start();
    Check(!server.Protocol.IsStopped
        && Add(server.Protocol, "127.0.0.1", "UDP", 3074, 3074,
            "127.0.0.1").HttpStatusCode == 200
        && nat.ListExplicitMappings().Count == 1,
        "A-09: tras reiniciar el IGD vuelve a aceptar mapeos");
    server.Stop();
    Check(nat.ListExplicitMappings().Count == 0 && !server.IsRunning,
        "A-09: la segunda parada tambien deja cero mapeos");
}
{
    // A-09 carrera: Adds en vuelo contra Stop(). Sea cual sea el
    // orden en que tomen el lock del protocolo, al retornar Stop()
    // no queda ningun mapeo explicito (y los Adds posteriores se
    // rechazan, asi que tampoco aparece ninguno despues).
    bool raceClean = true;
    for (int iteration = 0; iteration < 5 && raceClean; iteration++)
    {
        var nat = new NatEngine(new NatOptions
        {
            ExternalAddress = IPAddress.Parse(Ext),
            InternalNetworkCidr = "127.0.0.0/8",
            PreserveExternalPort = false,
            PortRangeStart = 32768,
            PortRangeEnd = 49151,
        });
        using var server = new UpnpIgdServer(new UpnpIgdOptions
        {
            GatewayAddress = IPAddress.Loopback,
            AllowGatewayAsClientForTests = true,
            ExternalAddress = IPAddress.Parse(Ext),
            InternalNetworkCidr = "127.0.0.0/8",
            Nat = nat,
            HttpPort = FreeTcpPort(),
            SsdpPort = FreeUdpPort(),
            MaxMappingChangesPerMinutePerClient = 0,
        });
        server.Start();
        bool keepAdding = true;
        Task[] adders = Enumerable.Range(0, 8).Select(worker =>
            Task.Run(() =>
            {
                int i = 0;
                while (Volatile.Read(ref keepAdding))
                {
                    int port = 31000 + worker * 16 + (i++ % 16);
                    Add(server.Protocol, "127.0.0.1", "UDP",
                        port, port, "127.0.0.1");
                }
            })).ToArray();
        Thread.Sleep(50); // Adds en vuelo de verdad
        server.Stop();
        raceClean = nat.ListExplicitMappings().Count == 0;
        Volatile.Write(ref keepAdding, false);
        Task.WaitAll(adders);
        raceClean = raceClean
            && nat.ListExplicitMappings().Count == 0
            && Add(server.Protocol, "127.0.0.1", "UDP", 3074, 3074,
                "127.0.0.1").HttpStatusCode == 500
            && nat.ListExplicitMappings().Count == 0;
    }
    Check(raceClean,
        "A-09: carrera AddPortMapping vs Stop() deja cero mapeos (5 vueltas)");
}

{
    // B-04: NewExternalPort=0 no revalidaba el puerto asignado.
    // El asignado debe cumplir rango/reservados/HTTP/SSDP igual
    // que uno pedido; si no, se rechaza y no queda mapeo.
    (NatEngine Nat, UpnpIgdProtocol Igd) NewCustom(
        ushort natStart = 32768, ushort natEnd = 49151,
        int httpPort = 5000, int ssdpPort = 1900,
        ushort minExternal = 1024, ushort maxExternal = 49151)
    {
        var nat = new NatEngine(new NatOptions
        {
            ExternalAddress = IPAddress.Parse(Ext),
            InternalNetworkCidr = "192.168.138.0/24",
            PreserveExternalPort = false,
            PortRangeStart = natStart,
            PortRangeEnd = natEnd,
        }, () => now);
        var igd = new UpnpIgdProtocol(new UpnpIgdOptions
        {
            GatewayAddress = IPAddress.Parse(Gateway),
            ExternalAddress = IPAddress.Parse(Ext),
            InternalNetworkCidr = "192.168.138.0/24",
            Nat = nat,
            DeviceUuid = "11111111-2222-3333-4444-555555555555",
            HttpPort = httpPort,
            SsdpPort = ssdpPort,
            MinExternalPort = minExternal,
            MaxExternalPort = maxExternal,
            Clock = () => now,
        });
        return (nat, igd);
    }

    // Asignado valido: interno 3074 fuera del rango NAT, el motor
    // asigna del rango dedicado y el mapeo queda.
    var (natOk, igdOk) = NewCustom();
    Check(Add(igdOk, Xbox, "UDP", 0, 3074, Xbox).HttpStatusCode == 200
        && natOk.ListExplicitMappings().Count == 1
        && natOk.ListExplicitMappings()[0].ExternalPort
            is >= 32768 and <= 49151,
        "B-04: external 0 con asignado valido crea el mapeo");
    // Y el 3074 explicito de la Xbox sigue intacto.
    Check(Add(igdOk, Xbox, "UDP", 3074, 3074, Xbox).HttpStatusCode == 200,
        "B-04: AddPortMapping UDP 3074 explicito sigue aceptado");

    // HttpPort personalizado dentro del rango NAT: interno =
    // HttpPort, el motor lo preserva como asignado -> rechazado.
    var (natHttp, igdHttp) = NewCustom(httpPort: 40000);
    var httpClash = Add(igdHttp, Xbox, "TCP", 0, 40000, Xbox);
    Check(httpClash.HttpStatusCode == 500
        && natHttp.ListExplicitMappings().Count == 0,
        "B-04: asignado = HttpPort personalizado rechazado sin mapeo");

    // SsdpPort personalizado dentro del rango NAT: idem.
    var (natSsdp, igdSsdp) = NewCustom(ssdpPort: 40001);
    Check(Add(igdSsdp, Xbox, "UDP", 0, 40001, Xbox).HttpStatusCode == 500
        && natSsdp.ListExplicitMappings().Count == 0,
        "B-04: asignado = SsdpPort personalizado rechazado sin mapeo");

    // Reservado del host: cursor del motor sobre 5000 (HTTP del
    // IGD/reservado) al asignar para un interno fuera de rango.
    var (natReserved, igdReserved) = NewCustom(natStart: 5000, natEnd: 5010);
    Check(Add(igdReserved, Xbox, "UDP", 0, 60000, Xbox)
            .HttpStatusCode == 500
        && natReserved.ListExplicitMappings().Count == 0,
        "B-04: asignado reservado (5000) rechazado sin mapeo");

    // Fuera del rango mapeable configurado: asignado preservado
    // por debajo de MinExternalPort / por encima de MaxExternalPort.
    var (natLow, igdLow) = NewCustom(minExternal: 40000);
    Check(Add(igdLow, Xbox, "UDP", 0, 35000, Xbox).HttpStatusCode == 500
        && natLow.ListExplicitMappings().Count == 0,
        "B-04: asignado bajo MinExternalPort rechazado sin mapeo");
    var (natHigh, igdHigh) = NewCustom(maxExternal: 40000);
    Check(Add(igdHigh, Xbox, "UDP", 0, 45000, Xbox).HttpStatusCode == 500
        && natHigh.ListExplicitMappings().Count == 0,
        "B-04: asignado sobre MaxExternalPort rechazado sin mapeo");
}
{
    // B-03: cuota HTTP simultanea por IP. Cuatro conexiones lentas
    // (cabecera incompleta) de una IP se admiten; la quinta se
    // cierra al aceptar sin ocupar hueco global, y al liberar una
    // el servidor vuelve a atender a esa IP.
    var nat = new NatEngine(new NatOptions
    {
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        PreserveExternalPort = false,
        PortRangeStart = 32768,
        PortRangeEnd = 49151,
    });
    int httpPort = FreeTcpPort();
    using var server = new UpnpIgdServer(new UpnpIgdOptions
    {
        GatewayAddress = IPAddress.Loopback,
        AllowGatewayAsClientForTests = true,
        ExternalAddress = IPAddress.Parse(Ext),
        InternalNetworkCidr = "127.0.0.0/8",
        Nat = nat,
        HttpPort = httpPort,
        SsdpPort = FreeUdpPort(),
    });
    server.Start();
    var slow = new List<TcpClient>();
    try
    {
        // Sonda: en la VM de desarrollo la politica de red bloquea
        // TCP incluso a loopback (ver tramo de servidor arriba);
        // ahi este bloque se salta con aviso. En la PC de Leo la
        // sonda responde y la cuota se prueba entera.
        using (var probe = new HttpClient(
                   new HttpClientHandler { UseProxy = false })
               { Timeout = TimeSpan.FromSeconds(5) })
        {
            await probe.GetStringAsync(
                $"http://127.0.0.1:{httpPort}" +
                UpnpIgdProtocol.DescriptionPath);
        }
        await Task.Delay(250); // que la sonda libere su cuota
        for (int i = 0; i < 4; i++)
        {
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, httpPort);
            // Cabecera incompleta: slowloris.
            await client.GetStream().WriteAsync(
                Encoding.ASCII.GetBytes("GET /upnp/desc.xml HTTP/1.1\r\n"));
            slow.Add(client);
        }
        using var fifth = new TcpClient();
        await fifth.ConnectAsync(IPAddress.Loopback, httpPort);
        // La quinta debe cerrarse por cuota: leer da 0 o reseteo.
        bool fifthClosed;
        try
        {
            using var readTimeout = new CancellationTokenSource(
                TimeSpan.FromSeconds(5));
            int read = await fifth.GetStream().ReadAsync(
                new byte[64], readTimeout.Token);
            fifthClosed = read == 0;
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            fifthClosed = true;
        }
        catch (OperationCanceledException)
        {
            fifthClosed = false; // sigue abierta pasado el plazo
        }
        Check(fifthClosed,
            "B-03: quinta conexion simultanea de la misma IP cerrada por cuota");
        Check(slow.All(c => !c.Client.Poll(0, SelectMode.SelectRead)
                || c.Client.Available > 0),
            "B-03: las cuatro conexiones dentro de cuota siguen abiertas");

        // Al cerrar las lentas, la IP recupera su cuota y el HTTP
        // responde con normalidad.
        foreach (TcpClient client in slow)
            client.Dispose();
        slow.Clear();
        string? desc = null;
        for (int attempt = 0; attempt < 20 && desc is null; attempt++)
        {
            try
            {
                using var http = new HttpClient(
                    new HttpClientHandler { UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(2) };
                desc = await http.GetStringAsync(
                    $"http://127.0.0.1:{httpPort}" +
                    UpnpIgdProtocol.DescriptionPath);
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100);
            }
        }
        Check(desc is not null
            && desc.Contains(UpnpIgdProtocol.DeviceTypeIgd),
            "B-03: liberada la cuota, el HTTP UPnP responde de nuevo");
    }
    catch (SocketException ex)
    {
        Console.WriteLine(
            "AVISO: tramo B-03 en loopback saltado en esta VM " +
            $"({ex.Message}); la cuota queda revisada en codigo.");
    }
    catch (HttpRequestException ex)
        when (ex.Message.Contains("Other TCP connections"))
    {
        Console.WriteLine(
            "AVISO: tramo B-03 en loopback saltado en esta VM " +
            "(politica de red); la cuota queda revisada en codigo.");
    }
    finally
    {
        foreach (TcpClient client in slow)
            client.Dispose();
        server.Stop();
    }
}

Console.WriteLine($"UPnP tests: {passed} pasados, {failed} fallados.");
return failed == 0 ? 0 : 1;

// ---------- helpers ----------

static int FreeTcpPort()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}

static int FreeUdpPort()
{
    using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
}

static void Put16(byte[] b, int off, int v)
{
    b[off] = (byte)(v >> 8);
    b[off + 1] = (byte)v;
}

static int Get16(byte[] b, int off) => b[off] << 8 | b[off + 1];

static string GetIp(byte[] b, int off) =>
    new IPAddress(b[off..(off + 4)]).ToString();

static ushort Sum16(IEnumerable<byte> data)
{
    int sum = 0;
    byte[] bytes = data.ToArray();
    for (int i = 0; i < bytes.Length; i += 2)
    {
        int word = bytes[i] << 8;
        if (i + 1 < bytes.Length) word |= bytes[i + 1];
        sum += word;
        sum = (sum & 0xFFFF) + (sum >> 16);
    }
    return (ushort)~sum;
}

static byte[] UdpPacket(string src, string dst, int sport, int dport)
{
    byte[] payload = { 1, 2, 3, 4 };
    var l4 = new byte[8 + payload.Length];
    Put16(l4, 0, sport);
    Put16(l4, 2, dport);
    Put16(l4, 4, l4.Length);
    payload.CopyTo(l4, 8);
    Put16(l4, 6, Sum16(IPAddress.Parse(src).GetAddressBytes()
        .Concat(IPAddress.Parse(dst).GetAddressBytes())
        .Concat(new byte[] { 0, 17, 0, (byte)l4.Length })
        .Concat(l4)));
    var packet = new byte[20 + l4.Length];
    packet[0] = 0x45;
    Put16(packet, 2, packet.Length);
    packet[8] = 64;
    packet[9] = 17;
    IPAddress.Parse(src).GetAddressBytes().CopyTo(packet, 12);
    IPAddress.Parse(dst).GetAddressBytes().CopyTo(packet, 16);
    l4.CopyTo(packet, 20);
    Put16(packet, 10, Sum16(packet[..20]));
    return packet;
}

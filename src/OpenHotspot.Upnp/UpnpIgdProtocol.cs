// OpenHotspot.Upnp — protocolo UPnP IGD puro (T012/T013): parseo y
// construccion SSDP, descripcion XML del dispositivo, SCPD de
// WANIPConnection y despacho SOAP sobre los mapeos explicitos del
// motor NAT. Sin sockets: quien integra (UpnpIgdServer) pone el
// transporte y pasa la IP remota de cada peticion, asi toda la
// logica de seguridad se prueba con tests sinteticos.
//
// Reglas de seguridad (docs/SEGURIDAD.md), aplicadas aqui y no en el
// transporte:
//  - Solo clientes de la subred del hotspot: cualquier otra IP
//    remota se rechaza (SSDP ni se contesta; SOAP devuelve 403).
//  - Un cliente solo puede mapear puertos hacia su propia IP
//    interna. Mapear hacia otro cliente o hacia la gateway/host se
//    rechaza y se registra.
//  - Puertos externos solo 1024-49151: por debajo son puertos del
//    host/servicios, por encima chocan con el rango efimero de
//    Windows y el driver no los consume (ver docs/UPNP.md).
//  - Lease con tope (defecto 24 h, como la concesion DHCP; 0 = el
//    tope, no permanente), puertos de servicios del host bloqueados,
//    limite de mapeos por cliente y total, descripcion truncada.
//  - NewRemoteHost debe venir vacio (no soportamos restriccion por
//    IP remota; el filtrado del mapeo explicito es abierto, como en
//    cualquier IGD domestico) y NewEnabled debe ser 1.
//
// Errores SOAP segun la especificacion IGD WANIPConnection:
// 402 Invalid Args, 501 Action Failed, 713 SpecifiedArrayIndexInvalid,
// 714 NoSuchEntryInArray, 716 WildCardNotPermittedInExtPort (no se
// usa: el 0 asigna), 718 ConflictInMappingEntry,
// 728 NoPortMapsAvailable, 732 WildCardNotPermittedInIntPort.

using System.Globalization;
using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using OpenHotspot.Nat;

namespace OpenHotspot.Upnp;

/// <summary>Configuracion del IGD. La IP gateway es la del hotspot.</summary>
public sealed class UpnpIgdOptions
{
    /// <summary>IP de la gateway en la red del hotspot (192.168.138.1).</summary>
    public required IPAddress GatewayAddress { get; init; }

    /// <summary>IP externa (upstream) que se anuncia y se traduce.</summary>
    public required IPAddress ExternalAddress { get; init; }

    /// <summary>Subred de clientes, p. ej. "192.168.138.0/24".</summary>
    public required string InternalNetworkCidr { get; init; }

    /// <summary>Motor NAT donde viven los mapeos explicitos.</summary>
    public required NatEngine Nat { get; init; }

    /// <summary>Puerto HTTP de descripcion/control (fijo: regla de firewall).</summary>
    public int HttpPort { get; init; } = 5000;

    /// <summary>Puerto SSDP (el estandar es 1900).</summary>
    public int SsdpPort { get; init; } = 1900;

    /// <summary>UUID del dispositivo (sin el prefijo "uuid:").</summary>
    public string DeviceUuid { get; init; } = Guid.NewGuid().ToString();

    /// <summary>Nombre visible del gateway en clientes UPnP.</summary>
    public string FriendlyName { get; init; } = "Open Hotspot";

    /// <summary>
    /// Tope de lease; 0 o mas que esto se recorta al tope. 24 h como
    /// la concesion DHCP: el mapeo va ligado solo a la IP, y con un
    /// lease de dias la IP podria cambiar de dueno con el puerto aun
    /// abierto hacia el nuevo. Quien lo usa renueva (la Xbox lo hace).
    /// </summary>
    public TimeSpan MaxLease { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Cambios de mapeo (Add/Delete) por cliente y minuto. Sin
    /// limite, un cliente en bucle genera log + IOCTL de consumo sin
    /// fin. 0 = sin limite.
    /// </summary>
    public int MaxMappingChangesPerMinutePerClient { get; init; } = 60;

    /// <summary>Busquedas SSDP por cliente y minuto. 0 = sin limite.</summary>
    public int MaxSsdpSearchesPerMinutePerClient { get; init; } = 60;

    /// <summary>Maximo de mapeos explicitos por cliente.</summary>
    public int MaxMappingsPerClient { get; init; } = 32;

    /// <summary>Maximo de mapeos explicitos en total.</summary>
    public int MaxMappingsTotal { get; init; } = 256;

    /// <summary>Rango de puertos externos mapeables por UPnP.</summary>
    public ushort MinExternalPort { get; init; } = 1024;
    public ushort MaxExternalPort { get; init; } = 49151;

    /// <summary>Reloj inyectable para tests.</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>Registro informativo (mapeos creados/borrados).</summary>
    public Action<string>? LogInfo { get; init; }

    /// <summary>Registro de avisos (rechazos abusivos, errores).</summary>
    public Action<string>? LogWarn { get; init; }

    /// <summary>
    /// SOLO tests en loopback: acepta la propia IP gateway como
    /// cliente (en loopback cliente y gateway comparten 127.0.0.1).
    /// Interno a proposito: el motor nunca lo activa.
    /// </summary>
    internal bool AllowGatewayAsClientForTests { get; init; }
}

/// <summary>Respuesta SOAP lista para enviar por HTTP.</summary>
public sealed record UpnpSoapResponse(int HttpStatusCode, string Xml);

/// <summary>
/// Logica IGD sin transporte. Seguro entre hilos (un lock propio
/// serializa Add/Delete/listados; el motor NAT tiene el suyo).
/// </summary>
public sealed class UpnpIgdProtocol
{
    public const string DeviceTypeIgd =
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1";
    public const string DeviceTypeWan =
        "urn:schemas-upnp-org:device:WANDevice:1";
    public const string DeviceTypeWanConnection =
        "urn:schemas-upnp-org:device:WANConnectionDevice:1";
    public const string ServiceTypeWanIpConnection =
        "urn:schemas-upnp-org:service:WANIPConnection:1";

    public const string DescriptionPath = "/upnp/desc.xml";
    public const string ScpdPath = "/upnp/WANIPConnection.xml";
    public const string ControlPath = "/upnp/control/WANIPConnection";
    public const string EventPath = "/upnp/event/WANIPConnection";

    private const int MaxSoapBytes = 64 * 1024;
    private const int MaxDescriptionLength = 128;

    // Puertos externos que nunca se mapean: servicios del propio PC
    // (la IP externa es la suya; mapear 3389 entregaria el RDP del
    // host a un cliente y ensancharia el consumo del driver a todo
    // el rango). Juegos/servidores legitimos (3074 Xbox, 25565,
    // 27015...) no estan en la lista.
    private static readonly HashSet<int> ReservedHostPorts = new()
    {
        1080, 1433, 1521, 1723, 1900, 2049, 2375, 2376, 3128, 3306,
        3389, 3702, 5000, 5353, 5355, 5357, 5432, 5900, 5985, 5986,
        6379, 9200, 11211, 27017,
    };

    private readonly UpnpIgdOptions _options;
    private readonly Func<DateTimeOffset> _clock;
    private readonly DateTimeOffset _startedAt;
    private readonly uint _internalNetwork;
    private readonly uint _internalMask;
    private readonly object _gate = new();

    private long _ssdpSearches;
    private long _soapActions;
    private long _rejected;
    // Apagado (auditoria A-09): bajo _gate, el mismo lock que
    // serializa el despacho SOAP. Un AddPortMapping en vuelo o bien
    // entra antes que el apagado (y el apagado borra su mapeo) o
    // bien entra despues y se rechaza; nunca sobrevive a Stop().
    // El protocolo nace en marcha (uso directo en tests sin
    // transporte); UpnpIgdServer lo para al parar y lo reanuda al
    // arrancar, asi un mismo servidor puede parar y volver a
    // arrancar.
    private bool _stopped;
    private readonly Dictionary<IPAddress, Queue<DateTimeOffset>>
        _mappingChangeTimes = new();
    private readonly Dictionary<IPAddress, Queue<DateTimeOffset>>
        _ssdpSearchTimes = new();

    /// <summary>Salta tras crear/borrar/expirar mapeos (rango de consumo).</summary>
    public event Action? MappingsChanged;

    /// <summary>
    /// Dispara MappingsChanged desde el transporte (parada del
    /// servidor, que borra los mapeos explicitos fuera del despacho
    /// SOAP). Sin esto el rango de consumo ensanchado por un mapeo
    /// bajo (Xbox 3074) sobreviviria hasta el refresco periodico.
    /// </summary>
    internal void RaiseMappingsChanged() => MappingsChanged?.Invoke();

    /// <summary>True tras el apagado y hasta el siguiente arranque.</summary>
    internal bool IsStopped
    {
        get { lock (_gate) return _stopped; }
    }

    /// <summary>
    /// Reanuda el despacho tras un apagado (arranque del servidor).
    /// Solo debe llamarse con el transporte ya enlazado y antes de
    /// aceptar peticiones.
    /// </summary>
    internal void MarkRunning()
    {
        lock (_gate) _stopped = false;
    }

    /// <summary>
    /// Apagado atomico: marca parado (los SOAP y M-SEARCH nuevos se
    /// rechazan) y borra todos los mapeos explicitos, todo bajo el
    /// mismo lock que serializa AddPortMapping. Devuelve cuantos
    /// mapeos se retiraron. Quien llama dispara MappingsChanged
    /// despues (fuera del lock) para restaurar el rango de consumo.
    /// </summary>
    internal int StopAndRemoveExplicitMappings()
    {
        lock (_gate)
        {
            _stopped = true;
            int removed = 0;
            foreach (NatExplicitMapping mapping
                     in _options.Nat.ListExplicitMappings())
            {
                if (_options.Nat.DeleteExplicitMapping(
                        mapping.Protocol, mapping.ExternalPort))
                    removed++;
            }
            return removed;
        }
    }

    public UpnpIgdProtocol(UpnpIgdOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _clock = options.Clock ?? (() => DateTimeOffset.UtcNow);
        _startedAt = _clock();
        (_internalNetwork, _internalMask) = ParseCidr(options.InternalNetworkCidr);
    }

    public UpnpIgdOptions Options => _options;
    public long SsdpSearches => Interlocked.Read(ref _ssdpSearches);
    public long SoapActions => Interlocked.Read(ref _soapActions);
    public long Rejected => Interlocked.Read(ref _rejected);

    public string LocationUrl =>
        $"http://{_options.GatewayAddress}:{_options.HttpPort}{DescriptionPath}";

    private string Udn => $"uuid:{_options.DeviceUuid}";

    /// <summary>True si la IP es de un cliente de la subred del hotspot.</summary>
    public bool IsInternalClient(IPAddress address)
    {
        if (address.AddressFamily
            != System.Net.Sockets.AddressFamily.InterNetwork)
            return false;
        uint ip = ToUInt(address);
        return (ip & _internalMask) == _internalNetwork
            && (ip != ToUInt(_options.GatewayAddress)
                || _options.AllowGatewayAsClientForTests)
            && ip != _internalNetwork
            && ip != (_internalNetwork | ~_internalMask);
    }

    // ------------------------------------------------------------------
    // SSDP
    // ------------------------------------------------------------------

    private IReadOnlyList<(string Nt, string Usn)> SsdpTargets =>
        new[]
        {
            ("upnp:rootdevice", $"{Udn}::upnp:rootdevice"),
            (Udn, Udn),
            (DeviceTypeIgd, $"{Udn}::{DeviceTypeIgd}"),
            (DeviceTypeWan, $"{Udn}::{DeviceTypeWan}"),
            (DeviceTypeWanConnection, $"{Udn}::{DeviceTypeWanConnection}"),
            (ServiceTypeWanIpConnection, $"{Udn}::{ServiceTypeWanIpConnection}"),
        };

    /// <summary>
    /// Procesa un datagrama M-SEARCH y devuelve las respuestas a
    /// enviar en unicast al remitente (vacio si no es para nosotros o
    /// el remitente no es un cliente del hotspot). Parser defensivo:
    /// cabeceras acotadas, sin excepciones ante basura.
    /// </summary>
    public IReadOnlyList<string> HandleSsdpSearch(
        IPAddress remoteAddress, ReadOnlySpan<byte> datagram)
    {
        if (!IsInternalClient(remoteAddress))
            return Array.Empty<string>();
        if (datagram.Length is 0 or > 8192)
            return Array.Empty<string>();
        lock (_gate)
        {
            if (_stopped)
                return Array.Empty<string>();
            if (!WithinRateLimitLocked(
                    _ssdpSearchTimes, remoteAddress,
                    _options.MaxSsdpSearchesPerMinutePerClient))
                return Array.Empty<string>();
        }

        string text = Encoding.ASCII.GetString(datagram);
        string[] lines = text.Split("\r\n");
        if (lines.Length == 0
            || !lines[0].StartsWith("M-SEARCH ", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<string>();

        string? searchTarget = null;
        string? man = null;
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();
            if (name.Equals("ST", StringComparison.OrdinalIgnoreCase))
                searchTarget = value;
            else if (name.Equals("MAN", StringComparison.OrdinalIgnoreCase))
                man = value;
        }
        if (searchTarget is null
            || man is null
            || !man.Contains("ssdp:discover", StringComparison.OrdinalIgnoreCase))
            return Array.Empty<string>();

        Interlocked.Increment(ref _ssdpSearches);
        var responses = new List<string>();
        foreach ((string nt, string usn) in SsdpTargets)
        {
            if (searchTarget.Equals("ssdp:all", StringComparison.OrdinalIgnoreCase)
                || searchTarget.Equals(nt, StringComparison.OrdinalIgnoreCase))
            {
                responses.Add(
                    "HTTP/1.1 200 OK\r\n" +
                    "CACHE-CONTROL: max-age=1800\r\n" +
                    $"DATE: {HttpDate(_clock())}\r\n" +
                    "EXT:\r\n" +
                    $"LOCATION: {LocationUrl}\r\n" +
                    "SERVER: OpenHotspot/0.1 UPnP/1.1\r\n" +
                    $"ST: {nt}\r\n" +
                    $"USN: {usn}\r\n" +
                    "\r\n");
            }
        }
        return responses;
    }

    /// <summary>Mensajes NOTIFY alive/byebye para el grupo multicast.</summary>
    public IReadOnlyList<string> BuildNotify(bool alive)
    {
        var messages = new List<string>();
        foreach ((string nt, string usn) in SsdpTargets)
        {
            var sb = new StringBuilder();
            sb.Append("NOTIFY * HTTP/1.1\r\n");
            sb.Append("HOST: 239.255.255.250:1900\r\n");
            if (alive)
            {
                sb.Append("CACHE-CONTROL: max-age=1800\r\n");
                sb.Append($"LOCATION: {LocationUrl}\r\n");
            }
            sb.Append($"NT: {nt}\r\n");
            sb.Append($"NTS: ssdp:{(alive ? "alive" : "byebye")}\r\n");
            sb.Append("SERVER: OpenHotspot/0.1 UPnP/1.1\r\n");
            sb.Append($"USN: {usn}\r\n");
            sb.Append("\r\n");
            messages.Add(sb.ToString());
        }
        return messages;
    }

    // ------------------------------------------------------------------
    // Descripcion XML + SCPD
    // ------------------------------------------------------------------

    public string BuildDescriptionXml()
    {
        string friendly = XmlEscape(_options.FriendlyName);
        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <specVersion><major>1</major><minor>0</minor></specVersion>
              <device>
                <deviceType>{DeviceTypeIgd}</deviceType>
                <friendlyName>{friendly}</friendlyName>
                <manufacturer>Open Hotspot</manufacturer>
                <manufacturerURL>https://github.com/lfvgxx/Open-Hotspot</manufacturerURL>
                <modelDescription>Hotspot Wi-Fi con NAT propio y UPnP IGD</modelDescription>
                <modelName>Open Hotspot</modelName>
                <modelNumber>0.1</modelNumber>
                <UDN>{Udn}</UDN>
                <deviceList>
                  <device>
                    <deviceType>{DeviceTypeWan}</deviceType>
                    <friendlyName>{friendly} WAN</friendlyName>
                    <manufacturer>Open Hotspot</manufacturer>
                    <modelName>Open Hotspot WAN</modelName>
                    <UDN>{Udn}-wan</UDN>
                    <deviceList>
                      <device>
                        <deviceType>{DeviceTypeWanConnection}</deviceType>
                        <friendlyName>{friendly} WAN Connection</friendlyName>
                        <manufacturer>Open Hotspot</manufacturer>
                        <modelName>Open Hotspot WAN Connection</modelName>
                        <UDN>{Udn}-wanconn</UDN>
                        <serviceList>
                          <service>
                            <serviceType>{ServiceTypeWanIpConnection}</serviceType>
                            <serviceId>urn:upnp-org:serviceId:WANIPConn1</serviceId>
                            <controlURL>{ControlPath}</controlURL>
                            <eventSubURL>{EventPath}</eventSubURL>
                            <SCPDURL>{ScpdPath}</SCPDURL>
                          </service>
                        </serviceList>
                      </device>
                    </deviceList>
                  </device>
                </deviceList>
                <presentationURL>http://{_options.GatewayAddress}/</presentationURL>
              </device>
            </root>
            """;
    }

    public string BuildScpdXml()
    {
        static string Arg(string name, string dir, string variable) =>
            $"<argument><name>{name}</name><direction>{dir}</direction>" +
            $"<relatedStateVariable>{variable}</relatedStateVariable></argument>";
        static string Action(string name, params string[] args) =>
            $"<action><name>{name}</name><argumentList>" +
            string.Concat(args) + "</argumentList></action>";
        static string Variable(string name, string type, bool events = false) =>
            $"<stateVariable sendEvents=\"{(events ? "yes" : "no")}\">" +
            $"<name>{name}</name><dataType>{type}</dataType></stateVariable>";

        string actions = string.Concat(
            Action("AddPortMapping",
                Arg("NewRemoteHost", "in", "RemoteHost"),
                Arg("NewExternalPort", "in", "ExternalPort"),
                Arg("NewProtocol", "in", "PortMappingProtocol"),
                Arg("NewInternalPort", "in", "InternalPort"),
                Arg("NewInternalClient", "in", "InternalClient"),
                Arg("NewEnabled", "in", "PortMappingEnabled"),
                Arg("NewPortMappingDescription", "in", "PortMappingDescription"),
                Arg("NewLeaseDuration", "in", "PortMappingLeaseDuration")),
            Action("DeletePortMapping",
                Arg("NewRemoteHost", "in", "RemoteHost"),
                Arg("NewExternalPort", "in", "ExternalPort"),
                Arg("NewProtocol", "in", "PortMappingProtocol")),
            Action("GetSpecificPortMappingEntry",
                Arg("NewRemoteHost", "in", "RemoteHost"),
                Arg("NewExternalPort", "in", "ExternalPort"),
                Arg("NewProtocol", "in", "PortMappingProtocol"),
                Arg("NewInternalPort", "out", "InternalPort"),
                Arg("NewInternalClient", "out", "InternalClient"),
                Arg("NewEnabled", "out", "PortMappingEnabled"),
                Arg("NewPortMappingDescription", "out", "PortMappingDescription"),
                Arg("NewLeaseDuration", "out", "PortMappingLeaseDuration")),
            Action("GetGenericPortMappingEntry",
                Arg("NewPortMappingIndex", "in", "PortMappingNumberOfEntries"),
                Arg("NewRemoteHost", "out", "RemoteHost"),
                Arg("NewExternalPort", "out", "ExternalPort"),
                Arg("NewProtocol", "out", "PortMappingProtocol"),
                Arg("NewInternalPort", "out", "InternalPort"),
                Arg("NewInternalClient", "out", "InternalClient"),
                Arg("NewEnabled", "out", "PortMappingEnabled"),
                Arg("NewPortMappingDescription", "out", "PortMappingDescription"),
                Arg("NewLeaseDuration", "out", "PortMappingLeaseDuration")),
            Action("GetExternalIPAddress",
                Arg("NewExternalIPAddress", "out", "ExternalIPAddress")),
            Action("GetStatusInfo",
                Arg("NewConnectionStatus", "out", "ConnectionStatus"),
                Arg("NewLastConnectionError", "out", "LastConnectionError"),
                Arg("NewUptime", "out", "Uptime")),
            Action("GetNATRSIPStatus",
                Arg("NewRSIPAvailable", "out", "RSIPAvailable"),
                Arg("NewNATEnabled", "out", "NATEnabled")),
            Action("GetConnectionTypeInfo",
                Arg("NewConnectionType", "out", "ConnectionType"),
                Arg("NewPossibleConnectionTypes", "out", "PossibleConnectionTypes")));

        string variables = string.Concat(
            Variable("ConnectionStatus", "string", events: true),
            Variable("LastConnectionError", "string"),
            Variable("Uptime", "ui4"),
            Variable("RSIPAvailable", "boolean"),
            Variable("NATEnabled", "boolean"),
            Variable("ExternalIPAddress", "string", events: true),
            Variable("RemoteHost", "string"),
            Variable("ExternalPort", "ui2"),
            Variable("InternalPort", "ui2"),
            Variable("PortMappingProtocol", "string"),
            Variable("InternalClient", "string"),
            Variable("PortMappingEnabled", "boolean"),
            Variable("PortMappingDescription", "string"),
            Variable("PortMappingLeaseDuration", "ui4"),
            Variable("PortMappingNumberOfEntries", "ui2", events: true),
            Variable("ConnectionType", "string"),
            Variable("PossibleConnectionTypes", "string"));

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <scpd xmlns="urn:schemas-upnp-org:service-1-0">
              <specVersion><major>1</major><minor>0</minor></specVersion>
              <actionList>{actions}</actionList>
              <serviceStateTable>{variables}</serviceStateTable>
            </scpd>
            """;
    }

    // ------------------------------------------------------------------
    // SOAP WANIPConnection
    // ------------------------------------------------------------------

    /// <summary>
    /// Despacha una accion SOAP. <paramref name="soapAction"/> es la
    /// cabecera SOAPAction tal cual (con o sin comillas); el cuerpo se
    /// parsea de forma defensiva (sin DTD, tamano acotado).
    /// </summary>
    public UpnpSoapResponse HandleSoap(
        IPAddress remoteAddress, string? soapAction, ReadOnlySpan<byte> body)
    {
        if (!IsInternalClient(remoteAddress))
        {
            Interlocked.Increment(ref _rejected);
            _options.LogWarn?.Invoke(
                $"UPnP: SOAP rechazado desde {remoteAddress}: no es un " +
                "cliente de la subred del hotspot.");
            return Fault(501, "Action Failed");
        }
        if (body.Length is 0 or > MaxSoapBytes)
            return Fault(402, "Invalid Args");

        string? action = ParseSoapAction(soapAction);
        Dictionary<string, string>? args = ParseSoapBody(body, action);
        if (action is null || args is null)
            return Fault(402, "Invalid Args");

        Interlocked.Increment(ref _soapActions);
        lock (_gate)
        {
            if (_stopped)
            {
                // SOAP que llego antes del apagado pero se despacha
                // despues (o nuevo tras parar): no crea mapeos ni
                // contesta como si el IGD siguiera en marcha.
                Interlocked.Increment(ref _rejected);
                return Fault(501, "Action Failed");
            }
            return action switch
            {
                "AddPortMapping" => AddPortMapping(remoteAddress, args),
                "DeletePortMapping" => DeletePortMapping(remoteAddress, args),
                "GetSpecificPortMappingEntry" =>
                    GetSpecificPortMappingEntry(args),
                "GetGenericPortMappingEntry" =>
                    GetGenericPortMappingEntry(args),
                "GetExternalIPAddress" => Ok(action,
                    ("NewExternalIPAddress", _options.ExternalAddress.ToString())),
                "GetStatusInfo" => Ok(action,
                    ("NewConnectionStatus", "Connected"),
                    ("NewLastConnectionError", "ERROR_NONE"),
                    ("NewUptime",
                        ((long)(_clock() - _startedAt).TotalSeconds)
                            .ToString(CultureInfo.InvariantCulture))),
                "GetNATRSIPStatus" => Ok(action,
                    ("NewRSIPAvailable", "0"),
                    ("NewNATEnabled", "1")),
                "GetConnectionTypeInfo" => Ok(action,
                    ("NewConnectionType", "IP_Routed"),
                    ("NewPossibleConnectionTypes", "IP_Routed")),
                _ => Fault(401, "Invalid Action"),
            };
        }
    }

    private UpnpSoapResponse AddPortMapping(
        IPAddress remoteAddress, Dictionary<string, string> args)
    {
        if (!WithinRateLimitLocked(
                _mappingChangeTimes, remoteAddress,
                _options.MaxMappingChangesPerMinutePerClient))
            return Fault(501, "Action Failed");
        string remoteHost = Get(args, "NewRemoteHost");
        if (!string.IsNullOrWhiteSpace(remoteHost))
            return Reject(remoteAddress, 501,
                "NewRemoteHost no vacio no soportado");
        if (!TryParseProtocol(Get(args, "NewProtocol"),
                out NatMappingProtocol protocol))
            return Fault(402, "Invalid Args");
        if (!TryParsePort(Get(args, "NewExternalPort"), out int externalPort)
            || !TryParsePort(Get(args, "NewInternalPort"), out int internalPort))
            return Fault(402, "Invalid Args");
        if (internalPort == 0)
            return Fault(732, "WildCardNotPermittedInIntPort");
        string enabled = Get(args, "NewEnabled");
        if (enabled is not ("" or "1" or "true" or "True"))
            return Reject(remoteAddress, 501,
                "mapeos deshabilitados (NewEnabled=0) no soportados");

        // Solo para uno mismo: NewInternalClient debe ser el remitente
        // (vacio se interpreta como el propio remitente).
        string internalClientText = Get(args, "NewInternalClient");
        IPAddress internalClient = remoteAddress;
        if (!string.IsNullOrWhiteSpace(internalClientText))
        {
            if (!IPAddress.TryParse(internalClientText.Trim(),
                    out IPAddress? parsed))
                return Fault(402, "Invalid Args");
            internalClient = parsed;
        }
        if (!internalClient.Equals(remoteAddress))
            return Reject(remoteAddress, 501,
                $"intento de mapear hacia otro cliente ({internalClient})");

        if (externalPort != 0 && !IsExternalPortAllowed(externalPort))
        {
            return Reject(remoteAddress, 501,
                $"puerto externo {externalPort} fuera del rango mapeable " +
                $"{_options.MinExternalPort}-{_options.MaxExternalPort} " +
                "o reservado a servicios del propio PC; no se mapea " +
                "hacia un cliente");
        }

        long leaseSeconds = 0;
        string leaseText = Get(args, "NewLeaseDuration");
        if (!string.IsNullOrWhiteSpace(leaseText)
            && (!long.TryParse(leaseText.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out leaseSeconds)
                || leaseSeconds < 0))
            return Fault(402, "Invalid Args");
        TimeSpan lease = leaseSeconds == 0
            || leaseSeconds > _options.MaxLease.TotalSeconds
            ? _options.MaxLease
            : TimeSpan.FromSeconds(leaseSeconds);

        string description = SanitizeDescription(
            Get(args, "NewPortMappingDescription"));

        // Limites por cliente y total (renovar el propio no cuenta).
        IReadOnlyList<NatExplicitMapping> current =
            _options.Nat.ListExplicitMappings();
        bool isRenewal = current.Any(m =>
            m.Protocol == protocol
            && m.InternalAddress.Equals(internalClient)
            && m.InternalPort == internalPort);
        if (!isRenewal)
        {
            if (current.Count >= _options.MaxMappingsTotal)
                return Fault(728, "NoPortMapsAvailable");
            if (current.Count(m => m.InternalAddress.Equals(internalClient))
                >= _options.MaxMappingsPerClient)
                return Fault(728, "NoPortMapsAvailable");
        }

        NatExplicitMappingResult result = _options.Nat.AddExplicitMapping(
            protocol, internalClient, (ushort)internalPort,
            (ushort)externalPort, lease, description,
            out ushort assigned);
        switch (result)
        {
            case NatExplicitMappingResult.Ok
                when !IsExternalPortAllowed(assigned):
                // B-04: con NewExternalPort=0 el motor asigna (el
                // interno si cae en su rango, o el cursor), y ese
                // puerto no habia pasado las comprobaciones de
                // arriba: con HttpPort/SsdpPort personalizados dentro
                // del rango, limites no estandar o un cursor sobre
                // un puerto reservado, el mapeo podia entregar un
                // servicio del host a un cliente. Fail-closed: se
                // borra el mapeo recien creado/movido y se rechaza.
                _options.Nat.DeleteExplicitMapping(protocol, assigned);
                MappingsChanged?.Invoke();
                return Reject(remoteAddress, 501,
                    $"puerto externo asignado {assigned} fuera del " +
                    $"rango mapeable {_options.MinExternalPort}-" +
                    $"{_options.MaxExternalPort} o reservado a " +
                    "servicios del propio PC; mapeo retirado");
            case NatExplicitMappingResult.Ok:
                _options.LogInfo?.Invoke(
                    $"UPnP: mapeo {protocol} {assigned} -> " +
                    $"{internalClient}:{internalPort} para {remoteAddress}" +
                    (description.Length > 0 ? $" («{description}»)" : "") +
                    $", lease {lease.TotalHours:0.#} h.");
                MappingsChanged?.Invoke();
                return Ok("AddPortMapping");
            case NatExplicitMappingResult.Conflict:
                return Fault(718, "ConflictInMappingEntry");
            case NatExplicitMappingResult.TableFull:
                return Fault(728, "NoPortMapsAvailable");
            default:
                return Fault(402, "Invalid Args");
        }
    }

    /// <summary>
    /// Puerto externo mapeable: dentro de
    /// MinExternalPort..MaxExternalPort y no reservado a servicios
    /// del host ni al HTTP/SSDP del propio IGD. Se aplica tanto al
    /// puerto pedido como al asignado cuando se pide 0 (B-04).
    /// </summary>
    private bool IsExternalPortAllowed(int externalPort) =>
        externalPort >= _options.MinExternalPort
        && externalPort <= _options.MaxExternalPort
        && !ReservedHostPorts.Contains(externalPort)
        && externalPort != _options.HttpPort
        && externalPort != _options.SsdpPort;

    private UpnpSoapResponse DeletePortMapping(
        IPAddress remoteAddress, Dictionary<string, string> args)
    {
        if (!WithinRateLimitLocked(
                _mappingChangeTimes, remoteAddress,
                _options.MaxMappingChangesPerMinutePerClient))
            return Fault(501, "Action Failed");
        if (!TryParseProtocol(Get(args, "NewProtocol"),
                out NatMappingProtocol protocol)
            || !TryParsePort(Get(args, "NewExternalPort"), out int externalPort)
            || externalPort == 0)
            return Fault(402, "Invalid Args");

        // Solo se puede borrar el mapeo propio.
        NatExplicitMapping? mapping = _options.Nat.ListExplicitMappings()
            .FirstOrDefault(m => m.Protocol == protocol
                && m.ExternalPort == externalPort);
        if (mapping is null)
            return Fault(714, "NoSuchEntryInArray");
        if (!mapping.InternalAddress.Equals(remoteAddress))
            return Reject(remoteAddress, 501,
                $"intento de borrar el mapeo de otro cliente " +
                $"({mapping.InternalAddress})");

        _options.Nat.DeleteExplicitMapping(protocol, (ushort)externalPort);
        _options.LogInfo?.Invoke(
            $"UPnP: mapeo {protocol} {externalPort} borrado por " +
            $"{remoteAddress}.");
        MappingsChanged?.Invoke();
        return Ok("DeletePortMapping");
    }

    private UpnpSoapResponse GetSpecificPortMappingEntry(
        Dictionary<string, string> args)
    {
        if (!TryParseProtocol(Get(args, "NewProtocol"),
                out NatMappingProtocol protocol)
            || !TryParsePort(Get(args, "NewExternalPort"), out int externalPort))
            return Fault(402, "Invalid Args");
        NatExplicitMapping? mapping = _options.Nat.ListExplicitMappings()
            .FirstOrDefault(m => m.Protocol == protocol
                && m.ExternalPort == externalPort);
        if (mapping is null)
            return Fault(714, "NoSuchEntryInArray");
        return Ok("GetSpecificPortMappingEntry",
            ("NewInternalPort", mapping.InternalPort.ToString(
                CultureInfo.InvariantCulture)),
            ("NewInternalClient", mapping.InternalAddress.ToString()),
            ("NewEnabled", "1"),
            ("NewPortMappingDescription", mapping.Description),
            ("NewLeaseDuration", RemainingLeaseSeconds(mapping)));
    }

    private UpnpSoapResponse GetGenericPortMappingEntry(
        Dictionary<string, string> args)
    {
        if (!int.TryParse(Get(args, "NewPortMappingIndex").Trim(),
                NumberStyles.Integer, CultureInfo.InvariantCulture,
                out int index)
            || index < 0)
            return Fault(402, "Invalid Args");
        IReadOnlyList<NatExplicitMapping> mappings =
            _options.Nat.ListExplicitMappings();
        if (index >= mappings.Count)
            return Fault(713, "SpecifiedArrayIndexInvalid");
        NatExplicitMapping m = mappings[index];
        return Ok("GetGenericPortMappingEntry",
            ("NewRemoteHost", ""),
            ("NewExternalPort", m.ExternalPort.ToString(
                CultureInfo.InvariantCulture)),
            ("NewProtocol", m.Protocol == NatMappingProtocol.Tcp
                ? "TCP" : "UDP"),
            ("NewInternalPort", m.InternalPort.ToString(
                CultureInfo.InvariantCulture)),
            ("NewInternalClient", m.InternalAddress.ToString()),
            ("NewEnabled", "1"),
            ("NewPortMappingDescription", m.Description),
            ("NewLeaseDuration", RemainingLeaseSeconds(m)));
    }

    private string RemainingLeaseSeconds(NatExplicitMapping mapping) =>
        Math.Max(0, (long)(mapping.ExpiresAt - _clock()).TotalSeconds)
            .ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Ventana deslizante de 1 minuto por cliente. Se llama con
    /// _gate tomado (SSDP lo toma solo para esto).
    /// </summary>
    private bool WithinRateLimitLocked(
        Dictionary<IPAddress, Queue<DateTimeOffset>> timesByClient,
        IPAddress client, int maxPerMinute)
    {
        if (maxPerMinute <= 0)
            return true;
        DateTimeOffset now = _clock();
        if (!timesByClient.TryGetValue(client, out Queue<DateTimeOffset>? times))
        {
            if (timesByClient.Count > 1024)
            {
                var stale = timesByClient
                    .Where(pair => pair.Value.Count == 0
                                   || now - pair.Value.Peek()
                                       >= TimeSpan.FromMinutes(1))
                    .Select(pair => pair.Key).ToList();
                foreach (IPAddress ip in stale)
                    timesByClient.Remove(ip);
            }
            times = new Queue<DateTimeOffset>();
            timesByClient[client] = times;
        }
        while (times.Count > 0
               && now - times.Peek() >= TimeSpan.FromMinutes(1))
            times.Dequeue();
        if (times.Count >= maxPerMinute)
        {
            Interlocked.Increment(ref _rejected);
            return false;
        }
        times.Enqueue(now);
        return true;
    }

    private UpnpSoapResponse Reject(
        IPAddress remoteAddress, int code, string reason)
    {
        Interlocked.Increment(ref _rejected);
        _options.LogWarn?.Invoke(
            $"UPnP: peticion rechazada de {remoteAddress}: {reason}.");
        return Fault(code, code == 501 ? "Action Failed" : "Invalid Args");
    }

    // ------------------------------------------------------------------
    // Parseo defensivo
    // ------------------------------------------------------------------

    private static string? ParseSoapAction(string? soapAction)
    {
        if (string.IsNullOrWhiteSpace(soapAction))
            return null;
        string value = soapAction.Trim().Trim('"');
        int hash = value.LastIndexOf('#');
        if (hash < 0 || hash == value.Length - 1)
            return null;
        string service = value[..hash];
        if (!service.Equals(ServiceTypeWanIpConnection,
                StringComparison.OrdinalIgnoreCase))
            return null;
        return value[(hash + 1)..];
    }

    private static Dictionary<string, string>? ParseSoapBody(
        ReadOnlySpan<byte> body, string? expectedAction)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxSoapBytes,
            };
            using var stream = new MemoryStream(body.ToArray());
            using XmlReader reader = XmlReader.Create(stream, settings);
            XDocument document = XDocument.Load(reader);
            XElement? actionElement = document.Descendants()
                .FirstOrDefault(e => expectedAction is null
                    || e.Name.LocalName == expectedAction);
            if (actionElement is null)
                return null;
            var args = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            foreach (XElement child in actionElement.Elements())
                args[child.Name.LocalName] = child.Value;
            return args;
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string Get(Dictionary<string, string> args, string name) =>
        args.TryGetValue(name, out string? value) ? value : "";

    private static bool TryParseProtocol(
        string text, out NatMappingProtocol protocol)
    {
        protocol = default;
        if (text.Trim().Equals("TCP", StringComparison.OrdinalIgnoreCase))
        {
            protocol = NatMappingProtocol.Tcp;
            return true;
        }
        if (text.Trim().Equals("UDP", StringComparison.OrdinalIgnoreCase))
        {
            protocol = NatMappingProtocol.Udp;
            return true;
        }
        return false;
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        return int.TryParse(text.Trim(), NumberStyles.Integer,
                   CultureInfo.InvariantCulture, out port)
               && port is >= 0 and <= 65535;
    }

    private static string SanitizeDescription(string text)
    {
        string clean = new(text
            .Where(c => !char.IsControl(c))
            .Take(MaxDescriptionLength)
            .ToArray());
        return clean.Trim();
    }

    // ------------------------------------------------------------------
    // Construccion de respuestas
    // ------------------------------------------------------------------

    private static UpnpSoapResponse Ok(
        string action, params (string Name, string Value)[] outputs)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ");
        sb.Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">");
        sb.Append("<s:Body>");
        sb.Append($"<u:{action}Response xmlns:u=\"{ServiceTypeWanIpConnection}\">");
        foreach ((string name, string value) in outputs)
            sb.Append($"<{name}>{XmlEscape(value)}</{name}>");
        sb.Append($"</u:{action}Response>");
        sb.Append("</s:Body></s:Envelope>");
        return new UpnpSoapResponse(200, sb.ToString());
    }

    private static UpnpSoapResponse Fault(int code, string description)
    {
        string xml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body><s:Fault>" +
            "<faultcode>s:Client</faultcode>" +
            "<faultstring>UPnPError</faultstring>" +
            "<detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\">" +
            $"<errorCode>{code}</errorCode>" +
            $"<errorDescription>{XmlEscape(description)}</errorDescription>" +
            "</UPnPError></detail></s:Fault></s:Body></s:Envelope>";
        return new UpnpSoapResponse(500, xml);
    }

    private static string XmlEscape(string text) => text
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;")
        .Replace("'", "&apos;");

    private static string HttpDate(DateTimeOffset when) =>
        when.UtcDateTime.ToString(
            "ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

    private static (uint Network, uint Mask) ParseCidr(string cidr)
    {
        string[] parts = cidr.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out IPAddress? net)
            || !int.TryParse(parts[1], out int bits) || bits is < 0 or > 32)
            throw new ArgumentException($"CIDR invalido: {cidr}", nameof(cidr));
        uint mask = bits == 0 ? 0u : 0xFFFFFFFFu << (32 - bits);
        return (ToUInt(net) & mask, mask);
    }

    private static uint ToUInt(IPAddress address)
    {
        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length != 4)
            throw new ArgumentException($"Solo IPv4: {address}", nameof(address));
        return (uint)(bytes[0] << 24 | bytes[1] << 16 | bytes[2] << 8 | bytes[3]);
    }
}

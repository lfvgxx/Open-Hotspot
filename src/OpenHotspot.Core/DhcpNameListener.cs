// Escucha pasiva DHCP para descubrir el nombre de los clientes.
//
// Por qué: Connectify muestra el nombre del dispositivo porque corre su
// PROPIO servidor DHCP y lee la opción 12 (hostname, RFC 2132) que el
// cliente envía en su DHCPDISCOVER/DHCPREQUEST. Nosotros delegamos el DHCP
// en Windows ICS, que no expone sus concesiones, y hay Android que no
// responden a mDNS/NetBIOS/LLMNR/DNS inverso (ClientNameResolver): para
// esos, la opción 12 es la única vía.
//
// Cómo sin sustituir a ICS: un socket UDP en el puerto 67 con
// SO_REUSEADDR recibe COPIAS de los DISCOVER/REQUEST broadcast de los
// clientes aunque ICS tenga el puerto. Nunca respondemos ni ofrecemos IP:
// solo leemos MAC (chaddr) + hostname (opción 12) y, como pista
// secundaria, vendor class (opción 60) y lista de parámetros pedidos
// (opción 55). El DHCP de ICS sigue siendo el único que reparte IPs.
//
// Filtro de interfaz: atar a 0.0.0.0 escucharía también el DHCP de otras
// redes (p. ej. clientes de la Wi-Fi upstream en modo repetidor). Por eso
// se pide IP_PKTINFO y se acepta solo lo que entra por la interfaz
// downstream (adaptador virtual Wi-Fi Direct) cuando su índice se conoce
// (fail-closed, B-02: si el paquete no trae interfaz verificable, 0, se
// descarta igual que en DhcpServer; antes se aceptaba). Si el índice no
// se puede resolver, se filtra por lo que el paquete declara
// (servidor elegido opción 54 = ScopeAddress de ICS, IP origen en la
// subred ICS). Atar el socket a la ScopeAddress en vez de a 0.0.0.0 no es
// fiable para recibir el broadcast limitado 255.255.255.255 en Windows,
// de ahí 0.0.0.0 + pktinfo.
//
// Todo es best-effort: si el puerto no se puede atar (otro proceso con
// SO_EXCLUSIVEADDRUSE, firewall, etc.) se registra y el hotspot sigue
// igual; el nombre es un extra, nunca un requisito. Solo se aprende
// cuando el cliente pide o renueva IP (al conectarse o reconectarse), y
// algún cliente puede no enviar hostname: entonces queda el renombrado
// manual. Con MAC aleatoria el nombre se asocia a esa MAC, como el resto
// del historial.
//
// Sin dependencias de Windows salvo el socket: el parseo BOOTP/DHCP es
// BCL pura y se verifica en VM con paquetes sintéticos.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenHotspot.Core;

/// <summary>
/// Oyente pasivo de DHCPDISCOVER/REQUEST/INFORM broadcast para extraer el
/// hostname (opción 12) por MAC. Ver el comentario de cabecera del archivo.
/// </summary>
internal sealed class DhcpNameListener : IDisposable
{
    private const int DhcpServerPort = 67;

    // SIO_UDP_CONNRESET: sin esto, un ICMP "puerto inalcanzable" puede
    // hacer que el siguiente ReceiveAsync lance WSAECONNRESET en Windows.
    private const int SioUdpConnReset = -1744830452;

    private readonly HotspotLogger _log;

    /// <summary>
    /// Se invoca por cada anuncio válido con hostname: (MAC normalizada,
    /// hostname limpio) y devuelve true si el nombre era nuevo o cambió
    /// (para registrarlo una vez y no en cada renovación).
    /// </summary>
    private readonly Func<string, string, bool> _onNameDiscovered;

    // B-02: limites del oyente. El trafico legitimo es un anuncio por
    // conexion/renovacion de cada cliente; de sobra con 120/min en
    // total, y el mismo MAC|hostname no se reprocesa mas de una vez
    // por minuto (renovaciones). El registro de vistos es un LRU
    // acotado: antes _loggedThisSession crecia sin cota con cada
    // MAC|hostname nuevo y cada uno disparaba callback + log.
    private const int MaxPacketsPerMinute = 120;
    private const int MaxTrackedAnnouncements = 512;
    private static readonly TimeSpan AnnouncementDedupeWindow =
        TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Queue<DateTimeOffset> _packetTimes = new();
    private readonly Dictionary<string, AnnouncementEntry> _announcements =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _announcementLru = new();
    private DateTimeOffset _lastRateLimitLog = DateTimeOffset.MinValue;

    private sealed class AnnouncementEntry
    {
        public required LinkedListNode<string> Node { get; init; }
        public DateTimeOffset LastProcessed { get; set; }
    }

    /// <summary>Reloj inyectable para tests.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } =
        () => DateTimeOffset.UtcNow;

    private Socket? _socket;
    private CancellationTokenSource? _cts;
    private volatile bool _stopping;

    public DhcpNameListener(
        HotspotLogger log, Func<string, string, bool> onNameDiscovered)
    {
        _log = log;
        _onNameDiscovered = onNameDiscovered;
    }

    /// <summary>
    /// Arranca la escucha. <paramref name="scopeAddress"/> es la dirección
    /// del hotspot en la subred de clientes (ScopeAddress de ICS) y
    /// <paramref name="downstreamInterfaceIndex"/> el índice IPv4 del
    /// adaptador virtual downstream si se conoce (filtro por pktinfo).
    /// Devuelve false si no se pudo atar el puerto; nunca lanza.
    /// </summary>
    public bool Start(IPAddress scopeAddress, int? downstreamInterfaceIndex)
    {
        lock (_gate)
        {
            if (_socket is not null)
                return true;

            try
            {
                var socket = new Socket(
                    AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

                // SO_REUSEADDR ANTES de Bind: es lo que permite compartir el
                // 67 con el DHCP de ICS y recibir copias del broadcast.
                socket.SetSocketOption(
                    SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                socket.EnableBroadcast = true;
                try
                {
                    socket.SetSocketOption(
                        SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
                }
                catch (SocketException)
                {
                    // Sin pktinfo se cae al filtro por contenido del paquete.
                }
                try
                {
                    socket.IOControl(SioUdpConnReset, new byte[] { 0 }, null);
                }
                catch (SocketException)
                {
                    // Solo Windows; en otros sistemas no aplica.
                }

                socket.Bind(new IPEndPoint(IPAddress.Any, DhcpServerPort));

                _stopping = false;
                _socket = socket;
                _cts = new CancellationTokenSource();
                CancellationToken token = _cts.Token;
                _ = Task.Run(
                    () => ReceiveLoopAsync(
                        socket, scopeAddress, downstreamInterfaceIndex, token),
                    CancellationToken.None);

                _log.Info(
                    "Escucha pasiva DHCP activa (UDP 67, solo lectura): se " +
                    "aprenderá el hostname (opción 12) de los clientes al " +
                    "conectarse, sin tocar el DHCP de ICS" +
                    (downstreamInterfaceIndex is { } index
                        ? $"; filtrando por la interfaz downstream (índice {index})."
                        : "; sin índice de interfaz downstream, filtrando por " +
                          "el contenido del paquete."));
                return true;
            }
            catch (Exception ex)
            {
                _log.Warn(
                    "No se pudo activar la escucha pasiva DHCP en UDP 67 " +
                    $"({ex.Message}); el hotspot sigue igual y el nombre de " +
                    "los clientes dependerá de mDNS/NetBIOS o del renombrado " +
                    "manual.");
                try { _socket?.Dispose(); } catch { /* best-effort */ }
                _socket = null;
                return false;
            }
        }
    }

    /// <summary>Para la escucha. Idempotente; nunca lanza.</summary>
    public void Stop()
    {
        Socket? socket;
        lock (_gate)
        {
            _stopping = true;
            socket = _socket;
            _socket = null;
            try { _cts?.Cancel(); } catch { /* best-effort */ }
            _cts = null;
            _packetTimes.Clear();
            _announcements.Clear();
            _announcementLru.Clear();
        }

        // Disponer el socket desbloquea el ReceiveAsync en curso.
        try { socket?.Dispose(); } catch { /* best-effort */ }
    }

    public void Dispose() => Stop();

    private async Task ReceiveLoopAsync(
        Socket socket, IPAddress scopeAddress, int? downstreamInterfaceIndex,
        CancellationToken token)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);

        while (!token.IsCancellationRequested && !_stopping)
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
                if (_stopping || token.IsCancellationRequested)
                    return;
                // Error transitorio de red: pequeña pausa y seguir; la
                // escucha es un extra y no debe girar en caliente.
                _log.Warn($"Escucha pasiva DHCP: error recibiendo ({ex.Message}); se sigue escuchando.");
                try { await Task.Delay(1000, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                HandlePacket(
                    buffer.AsSpan(0, result.ReceivedBytes),
                    result.RemoteEndPoint as IPEndPoint,
                    result.PacketInformation.Interface,
                    scopeAddress,
                    downstreamInterfaceIndex);
            }
            catch (Exception ex)
            {
                // Un paquete raro jamás debe matar el bucle.
                _log.Warn($"Escucha pasiva DHCP: paquete descartado ({ex.Message}).");
            }
        }
    }

    // Internal (no private) para poder ejercitarlo con paquetes
    // sinteticos sin socket; el bucle de recepcion es el unico
    // llamante en produccion.
    internal void HandlePacket(
        ReadOnlySpan<byte> packet, IPEndPoint? source, int receivedOnInterface,
        IPAddress scopeAddress, int? downstreamInterfaceIndex)
    {
        if (!DhcpPacketParser.TryParse(packet, out DhcpPacketParser.Announcement? announcement)
            || announcement is null
            || announcement.Hostname is null)
        {
            return;
        }

        // Filtro de interfaz fail-closed (B-02): conociendo el indice
        // downstream, lo que entra por otra red (upstream) o sin
        // interfaz verificable (0, sin pktinfo) no es un cliente
        // nuestro aunque anuncie hostname. Solo sin indice conocido
        // se cae al filtro por contenido del paquete.
        if (downstreamInterfaceIndex is { } expected)
        {
            if (receivedOnInterface != expected)
                return;
        }
        else if (!DhcpPacketParser.IsForScope(
                     announcement, source?.Address, scopeAddress))
        {
            return;
        }

        // Rate limit global + deduplicacion acotada (B-02), reservados
        // bajo _gate; el callback y el log van fuera.
        DateTimeOffset now = Clock();
        string key = announcement.MacAddress + "|" + announcement.Hostname;
        bool firstThisSession = false;
        bool rateLimited = false;
        bool logRateLimit = false;
        lock (_gate)
        {
            while (_packetTimes.Count > 0
                   && now - _packetTimes.Peek() >= TimeSpan.FromMinutes(1))
            {
                _packetTimes.Dequeue();
            }
            if (_packetTimes.Count >= MaxPacketsPerMinute)
            {
                rateLimited = true;
                logRateLimit =
                    now - _lastRateLimitLog >= TimeSpan.FromMinutes(1);
                if (logRateLimit)
                    _lastRateLimitLog = now;
            }
            else if (_announcements.TryGetValue(
                         key, out AnnouncementEntry? entry)
                     && now - entry.LastProcessed < AnnouncementDedupeWindow)
            {
                // Renovacion repetida del mismo anuncio: ni callback
                // ni log otra vez dentro de la ventana.
                return;
            }
            else
            {
                _packetTimes.Enqueue(now);
                firstThisSession = entry is null;
                if (entry is null)
                {
                    entry = new AnnouncementEntry
                    {
                        Node = _announcementLru.AddLast(key),
                    };
                    _announcements[key] = entry;
                    while (_announcements.Count > MaxTrackedAnnouncements
                           && _announcementLru.First is { } oldest)
                    {
                        _announcementLru.RemoveFirst();
                        _announcements.Remove(oldest.Value);
                    }
                }
                else
                {
                    _announcementLru.Remove(entry.Node);
                    _announcementLru.AddLast(entry.Node);
                }
                entry.LastProcessed = now;
            }
        }

        if (rateLimited)
        {
            if (logRateLimit)
            {
                _log.Warn(
                    "Escucha pasiva DHCP: limite de anuncios alcanzado " +
                    $"({MaxPacketsPerMinute}/min); se descartan anuncios " +
                    "hasta que baje el ritmo. Puede ser un cliente " +
                    "defectuoso o ruido en la red.");
            }
            return;
        }

        bool changed = false;
        try
        {
            changed = _onNameDiscovered(announcement.MacAddress, announcement.Hostname);
        }
        catch (Exception ex)
        {
            _log.Warn(
                $"No se pudo guardar el nombre DHCP de {announcement.MacAddress}: {ex.Message}");
            return;
        }

        // Registrar la primera vez por sesión (aunque ya se conociera de
        // antes: sirve para comprobar en el log que la vía funciona) y
        // callar en renovaciones repetidas.
        if (changed || firstThisSession)
        {
            _log.Info(
                $"Nombre de dispositivo descubierto para {announcement.MacAddress}: " +
                $"«{announcement.Hostname}» vía DHCP (opción 12, " +
                $"{DhcpPacketParser.MessageTypeName(announcement.MessageType)}" +
                (announcement.VendorClass is not null
                    ? $", vendor class «{announcement.VendorClass}»"
                    : "") +
                ").");
        }
    }

}

/// <summary>
/// Parseo defensivo de paquetes BOOTP/DHCP de cliente (RFC 2131/2132).
/// Solo interesa lo que anuncia identidad: MAC (chaddr), hostname
/// (opción 12), vendor class (60), parámetros pedidos (55), IP pedida
/// (50), servidor elegido (54) y ciaddr. Cualquier desviación del formato
/// devuelve false; nunca lanza con paquetes truncados o corruptos.
/// </summary>
internal static class DhcpPacketParser
{
    internal sealed record Announcement(
        string MacAddress,
        string? Hostname,
        string? VendorClass,
        byte[]? ParameterRequestList,
        int MessageType,
        IPAddress? RequestedIp,
        IPAddress? ServerId,
        IPAddress ClientIp);

    // BOOTP fijo: 236 bytes + magic cookie de 4 = opciones desde 240.
    private const int FixedLength = 236;
    private const int OptionsOffset = 240;

    public static bool TryParse(
        ReadOnlySpan<byte> packet, out Announcement? announcement)
    {
        announcement = null;

        if (packet.Length < OptionsOffset)
            return false;

        byte op = packet[0];        // 1 = BOOTREQUEST (cliente)
        byte htype = packet[1];     // 1 = Ethernet
        byte hlen = packet[2];      // 6 = MAC
        if (op != 1 || htype != 1 || hlen != 6)
            return false;

        // Magic cookie DHCP: 99.130.83.99. Sin él es BOOTP antiguo o ruido.
        if (packet[FixedLength] != 99 || packet[FixedLength + 1] != 130
            || packet[FixedLength + 2] != 83 || packet[FixedLength + 3] != 99)
        {
            return false;
        }

        ReadOnlySpan<byte> chaddr = packet.Slice(28, 6);
        bool allZero = true, allOnes = true;
        foreach (byte b in chaddr)
        {
            allZero &= b == 0;
            allOnes &= b == 0xFF;
        }
        if (allZero || allOnes || (chaddr[0] & 0x01) != 0)
            return false; // Sin MAC, broadcast o multicast: no es un cliente.

        string mac = string.Join(
            ":", chaddr.ToArray().Select(b => b.ToString("X2")));
        var clientIp = new IPAddress(packet.Slice(12, 4).ToArray());

        string? hostname = null;
        string? vendorClass = null;
        byte[]? parameterRequestList = null;
        IPAddress? requestedIp = null;
        IPAddress? serverId = null;
        int messageType = 0;

        int offset = OptionsOffset;
        while (offset < packet.Length)
        {
            byte code = packet[offset++];
            if (code == 0)
                continue;           // Pad
            if (code == 255)
                break;              // End

            if (offset >= packet.Length)
                return false;       // Opción sin byte de longitud
            int length = packet[offset++];
            if (offset + length > packet.Length)
                return false;       // Opción truncada

            ReadOnlySpan<byte> value = packet.Slice(offset, length);
            switch (code)
            {
                case 12:            // Hostname
                    hostname = DecodeText(value);
                    break;
                case 50 when length == 4:   // Requested IP
                    requestedIp = new IPAddress(value.ToArray());
                    break;
                case 53 when length >= 1:   // DHCP message type
                    messageType = value[0];
                    break;
                case 54 when length == 4:   // Server identifier
                    serverId = new IPAddress(value.ToArray());
                    break;
                case 55:            // Parameter request list
                    parameterRequestList = value.ToArray();
                    break;
                case 60:            // Vendor class identifier
                    vendorClass = DecodeText(value);
                    break;
            }

            offset += length;
        }

        // Solo mensajes de cliente que anuncian identidad al pedir IP:
        // DISCOVER (1), REQUEST (3) e INFORM (8). Sin opción 53 no es
        // DHCP moderno; DECLINE/RELEASE no aportan nombre nuevo.
        if (messageType is not (1 or 3 or 8))
            return false;

        announcement = new Announcement(
            MacAddress: mac,
            Hostname: ClientNameResolver.Sanitize(hostname),
            VendorClass: ClientNameResolver.Sanitize(vendorClass),
            ParameterRequestList: parameterRequestList,
            MessageType: messageType,
            RequestedIp: requestedIp,
            ServerId: serverId,
            ClientIp: clientIp);
        return true;
    }

    /// <summary>
    /// Filtro de reserva cuando no se conoce la interfaz de entrada: el
    /// paquete es para nuestro ICS si el servidor elegido (opción 54) es
    /// la ScopeAddress, o si la IP origen ya está en la subred ICS
    /// (renovación). Un DISCOVER broadcast desde 0.0.0.0 sin servidor
    /// elegido se acepta: no hay forma de distinguirlo del upstream sin
    /// pktinfo, y perder el nombre de un cliente real es peor que anotar
    /// el de un vecino que nunca se conectará (solo aparece en el
    /// historial, no como cliente conectado). La IP pedida (opción 50)
    /// NO se usa para filtrar: un cliente que viene de otra red puede
    /// pedir su IP anterior, fuera de la subred ICS, en su primer
    /// DISCOVER legítimo aquí.
    /// </summary>
    public static bool IsForScope(
        Announcement announcement, IPAddress? sourceAddress, IPAddress scopeAddress)
    {
        if (announcement.ServerId is not null)
            return announcement.ServerId.Equals(scopeAddress);

        if (sourceAddress is not null
            && !sourceAddress.Equals(IPAddress.Any)
            && !SameSlash24(sourceAddress, scopeAddress))
        {
            return false;
        }

        return true;
    }

    public static string MessageTypeName(int messageType) => messageType switch
    {
        1 => "DISCOVER",
        3 => "REQUEST",
        8 => "INFORM",
        _ => $"tipo {messageType}",
    };

    private static bool SameSlash24(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes();
        byte[] y = b.GetAddressBytes();
        return x.Length == 4 && y.Length == 4
               && x[0] == y[0] && x[1] == y[1] && x[2] == y[2];
    }

    /// <summary>
    /// Texto de una opción DHCP: UTF-8 (los hostname suelen ser ASCII;
    /// algunos Android mandan UTF-8), cortado en el primer NUL. La
    /// limpieza final (sufijos, longitud, genéricos) la hace
    /// ClientNameResolver.Sanitize, igual que en las demás vías.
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

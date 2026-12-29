// Validación de SSID, clave WPA2 y ajustes de la red propia.
// Devuelve null si todo está bien o el mensaje en español listo para
// mostrar junto al campo que falla. La validación de red propia se aplica
// al guardar/arrancar cuando el modo elegido es la red propia (un valor
// imposible guardado no debe bloquear el modo ICS estable; al cambiar a
// red propia la validación lo cazará con su mensaje) y siempre al crear
// una reserva, que es una acción explícita sobre esa subred.

using System.Net;
using System.Net.Sockets;

namespace OpenHotspot.Core;

public static class HotspotValidation
{
    /// <summary>Null si el SSID es válido (1-32 caracteres); si no, el motivo.</summary>
    public static string? ValidateSsid(string ssid)
    {
        if (string.IsNullOrEmpty(ssid))
            return "El nombre de la red (SSID) no puede estar vacío.";
        if (ssid.Length > 32)
            return $"El nombre de la red (SSID) tiene {ssid.Length} caracteres y el máximo es 32. Acórtalo un poco.";
        if (SecurityPolicy.ContainsControlCharacters(ssid))
            return "El nombre de la red (SSID) contiene caracteres de control no válidos.";
        return null;
    }

    /// <summary>Null si la clave es válida para WPA2 (8-63 caracteres); si no, el motivo.</summary>
    public static string? ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            return "La clave Wi-Fi no puede estar vacía: WPA2 pide entre 8 y 63 caracteres.";
        if (password.Length < 8)
            return $"La clave Wi-Fi tiene {password.Length} caracteres y WPA2 pide al menos 8.";
        if (password.Length > 63)
            return $"La clave Wi-Fi tiene {password.Length} caracteres y WPA2 permite como máximo 63.";
        if (SecurityPolicy.ContainsControlCharacters(password))
            return "La clave Wi-Fi contiene caracteres de control no válidos.";
        return null;
    }

    // ---- Red propia ----

    /// <summary>
    /// Normaliza en sitio los ajustes de red propia: recorta espacios,
    /// pasa cadenas vacías a null, canonicaliza IPs y MACs y pone el
    /// dominio local en minúsculas. No valida: lo que no se pueda
    /// canonicalizar se deja tal cual para que
    /// <see cref="ValidateOwnNetwork"/> lo explique.
    /// </summary>
    public static void NormalizeOwnNetwork(HotspotSettings settings)
    {
        settings.OwnNetworkGatewayAddress =
            CanonicalIp(settings.OwnNetworkGatewayAddress)
            ?? (settings.OwnNetworkGatewayAddress ?? "").Trim();
        settings.DhcpPoolStart = CanonicalIpOrNull(settings.DhcpPoolStart);
        settings.DhcpPoolEnd = CanonicalIpOrNull(settings.DhcpPoolEnd);
        settings.DnsBlocklistPath = NullIfBlank(settings.DnsBlocklistPath);
        string? domain = NullIfBlank(settings.LocalDomain);
        settings.LocalDomain = domain?.TrimEnd('.').ToLowerInvariant();

        settings.DnsUpstreamServers = (settings.DnsUpstreamServers ?? new())
            .Select(s => CanonicalIp(s) ?? (s ?? "").Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        settings.DhcpReservations = (settings.DhcpReservations ?? new())
            .Where(r => r is not null)
            .Select(r => new DhcpReservationSetting
            {
                MacAddress = MacAddressInfo.Normalize(r.MacAddress)
                             ?? (r.MacAddress ?? "").Trim(),
                IpAddress = CanonicalIp(r.IpAddress) ?? (r.IpAddress ?? "").Trim(),
                Name = NullIfBlank(r.Name),
            })
            .ToList();
    }

    /// <summary>
    /// Null si los ajustes de red propia son coherentes; si no, el primer
    /// problema en español.
    /// </summary>
    public static string? ValidateOwnNetwork(HotspotSettings settings)
    {
        if (!TryParseIPv4(settings.OwnNetworkGatewayAddress, out IPAddress gateway))
        {
            return $"La IP gateway de la red propia («{settings.OwnNetworkGatewayAddress}») " +
                   "no es una dirección IPv4 válida. Ejemplo: 192.168.138.1.";
        }
        if (!IsPrivateIPv4(gateway))
        {
            return $"La IP gateway de la red propia ({gateway}) debe ser privada " +
                   "(192.168.x.x, 10.x.x.x o 172.16-31.x.x): es la red interna de " +
                   "los clientes, no una IP de internet.";
        }
        byte host = gateway.GetAddressBytes()[3];
        if (host is 0 or 255)
        {
            return $"La IP gateway de la red propia ({gateway}) no puede terminar " +
                   "en .0 ni en .255: son la dirección de red y la de broadcast " +
                   "de la subred /24. Usa por ejemplo la .1.";
        }

        bool hasStart = !string.IsNullOrWhiteSpace(settings.DhcpPoolStart);
        bool hasEnd = !string.IsNullOrWhiteSpace(settings.DhcpPoolEnd);
        if (hasStart != hasEnd)
        {
            return "El pool DHCP necesita inicio y fin, o ninguno de los dos " +
                   "(automático .100–.200). Completa ambos campos o déjalos vacíos.";
        }
        if (hasStart)
        {
            if (!TryParseIPv4(settings.DhcpPoolStart, out IPAddress poolStart))
                return $"El inicio del pool DHCP («{settings.DhcpPoolStart}») no es una IPv4 válida.";
            if (!TryParseIPv4(settings.DhcpPoolEnd, out IPAddress poolEnd))
                return $"El fin del pool DHCP («{settings.DhcpPoolEnd}») no es una IPv4 válida.";
            string? poolError = ValidateClientIp(poolStart, gateway, "El inicio del pool DHCP")
                                ?? ValidateClientIp(poolEnd, gateway, "El fin del pool DHCP");
            if (poolError is not null)
                return poolError;
            if (poolStart.GetAddressBytes()[3] > poolEnd.GetAddressBytes()[3])
            {
                return $"El pool DHCP está al revés: empieza en {poolStart} y termina " +
                       $"en {poolEnd}. El inicio debe ser menor o igual que el fin.";
            }
        }

        var reservations = settings.DhcpReservations ?? new();
        if (reservations.Count > 256)
            return "Hay demasiadas reservas DHCP (máximo 256).";
        var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIps = new HashSet<string>(StringComparer.Ordinal);
        foreach (DhcpReservationSetting reservation in reservations)
        {
            string? mac = MacAddressInfo.Normalize(reservation.MacAddress);
            if (mac is null)
            {
                return $"La reserva con MAC «{reservation.MacAddress}» no es válida. " +
                       "Usa el formato AA:BB:CC:DD:EE:FF tal como aparece en la " +
                       "lista de clientes.";
            }
            if (!seenMacs.Add(mac))
                return $"Hay dos reservas para la misma MAC {mac}: deja solo una.";
            if (!TryParseIPv4(reservation.IpAddress, out IPAddress ip))
            {
                return $"La IP reservada para {mac} («{reservation.IpAddress}») " +
                       "no es una IPv4 válida.";
            }
            string? ipError = ValidateClientIp(ip, gateway, $"La IP reservada para {mac}");
            if (ipError is not null)
                return ipError;
            if (!seenIps.Add(ip.ToString()))
            {
                return $"La IP {ip} está reservada para dos dispositivos a la vez; " +
                       "cada reserva necesita su propia IP.";
            }
            if (reservation.Name is { Length: > 64 })
                return $"El nombre de la reserva de {mac} es demasiado largo (máximo 64 caracteres).";
            if (SecurityPolicy.ContainsControlCharacters(reservation.Name))
                return $"El nombre de la reserva de {mac} contiene caracteres de control no válidos.";
        }

        if (!settings.DnsUpstreamAuto)
        {
            var servers = settings.DnsUpstreamServers ?? new();
            if (servers.Count == 0)
            {
                return "El DNS upstream manual está vacío. Añade al menos un " +
                       "servidor (por ejemplo 1.1.1.1) o vuelve al modo automático.";
            }
            if (servers.Count > 4)
                return "Demasiados servidores DNS upstream (máximo 4).";
            foreach (string server in servers)
            {
                if (!TryParseIPv4(server, out IPAddress ip))
                    return $"El servidor DNS upstream «{server}» no es una IPv4 válida.";
                if (ip.Equals(IPAddress.Any) || ip.Equals(gateway))
                {
                    return $"El servidor DNS upstream {ip} no puede ser la propia " +
                           "gateway del hotspot: el DNS se preguntaría a sí mismo " +
                           "en bucle.";
                }
            }
        }

        if (settings.DnsBlocklistPath is { } path)
        {
            if (path.Length > 512)
                return "La ruta de la lista de bloqueo DNS es demasiado larga.";
            if (path.Any(char.IsControl))
                return "La ruta de la lista de bloqueo DNS contiene caracteres no válidos.";
            // El servicio corre como SYSTEM: una ruta UNC le haría
            // conectar a un servidor ajeno con la cuenta de máquina, y
            // un dispositivo/pipe podría bloquear la lectura. Solo
            // rutas locales con unidad o relativas.
            string trimmedPath = path.Trim();
            if (trimmedPath.StartsWith(@"\\", StringComparison.Ordinal)
                || trimmedPath.StartsWith("//", StringComparison.Ordinal)
                || trimmedPath.StartsWith(@"\\?\", StringComparison.Ordinal)
                || trimmedPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return "La ruta de la lista de bloqueo DNS debe ser un " +
                       "archivo local (no una ruta de red UNC ni un " +
                       "dispositivo). Copia la lista a este PC y apunta " +
                       "a esa copia.";
            }
            // Un junction en cualquier componente puede redirigir una
            // ruta local a un UNC ajeno: el servicio SYSTEM acabaria
            // conectando por SMB con la cuenta de maquina (A-06). La
            // comprobacion definitiva (destino real del handle) se hace
            // al cargar, en DnsBlocklist.TryLoad.
            if (DnsBlocklist.PathHasReparseComponent(trimmedPath))
            {
                return "La ruta de la lista de bloqueo DNS pasa por un " +
                       "enlace/junction y no se acepta: podria apuntar " +
                       "a una ruta de red. Apunta directamente al " +
                       "archivo local real.";
            }
        }

        if (settings.LocalDomain is { } domain
            && DnsName.Normalize(domain) is null)
        {
            return $"El dominio local («{domain}») no es un nombre válido. " +
                   "Ejemplo: home.arpa. Déjalo vacío si no quieres dominio local.";
        }

        return null;
    }

    /// <summary>Prefijo /24 de la gateway, p. ej. "192.168.138.0/24".</summary>
    public static string SubnetPrefix(IPAddress gateway)
    {
        byte[] b = gateway.GetAddressBytes();
        return $"{b[0]}.{b[1]}.{b[2]}.0/24";
    }

    /// <summary>True si la IP cae en la /24 de la gateway.</summary>
    public static bool InOwnSubnet(IPAddress ip, IPAddress gateway) =>
        Diagnostics.InSameSlash24(ip, gateway);

    /// <summary>DNS públicos de reserva tras los del upstream.</summary>
    public static readonly IReadOnlyList<IPAddress> FallbackDnsUpstreams =
        new[] { IPAddress.Parse("1.1.1.1"), IPAddress.Parse("8.8.8.8") };

    /// <summary>
    /// Resuelve los DNS upstream efectivos de la red propia.
    /// Manual: exactamente los de ajustes. Automático: los DNS de la
    /// conexión upstream y DESPUÉS la reserva pública 1.1.1.1/8.8.8.8,
    /// como ya anunciaban la CLI y los ajustes. Sin la reserva, un
    /// único DNS upstream lento (p. ej. el del teléfono en tethering,
    /// que a veces tarda más que el timeout de 2 s) dejaba cada
    /// consulta en SERVFAIL sin segundo intento, y la validación de
    /// conectividad de Android marcaba la red «sin internet».
    /// </summary>
    public static (IReadOnlyList<IPAddress> Servers, string Source)
        ResolveDnsUpstreams(
            HotspotSettings settings,
            IReadOnlyList<IPAddress>? upstreamDnsServers,
            IPAddress gateway)
    {
        if (!settings.DnsUpstreamAuto)
        {
            return (settings.DnsUpstreamServers
                        .Select(IPAddress.Parse)
                        .ToList(),
                    "manual (ajustes)");
        }

        var servers = (upstreamDnsServers ?? Array.Empty<IPAddress>())
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork
                         && !ip.Equals(IPAddress.Any)
                         && !ip.Equals(IPAddress.Loopback)
                         && !ip.Equals(gateway))
            .Distinct()
            .Take(4)
            .ToList();
        bool hadUpstreamDns = servers.Count > 0;
        foreach (IPAddress fallback in FallbackDnsUpstreams)
        {
            if (!servers.Contains(fallback))
                servers.Add(fallback);
        }

        return (servers, hadUpstreamDns
            ? "automático (DNS de la conexión upstream; " +
              "reserva 1.1.1.1/8.8.8.8)"
            : "automático de reserva (el upstream no anuncia DNS; " +
              "1.1.1.1 y 8.8.8.8)");
    }

    internal static bool TryParseIPv4(string? text, out IPAddress ip)
    {
        ip = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        // IPAddress.TryParse acepta formas cortas ("192.168.1" = 192.168.0.1)
        // que aquí serían una trampa: exigir los 4 octetos decimales.
        string trimmed = text.Trim();
        string[] parts = trimmed.Split('.');
        if (parts.Length != 4)
            return false;
        foreach (string part in parts)
        {
            if (part.Length is 0 or > 3
                || !part.All(char.IsAsciiDigit)
                || (part.Length > 1 && part[0] == '0'))
            {
                return false;
            }
        }
        if (!IPAddress.TryParse(trimmed, out IPAddress? parsed)
            || parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        ip = parsed;
        return true;
    }

    internal static bool IsPrivateIPv4(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] is >= 16 and <= 31)
               || (b[0] == 192 && b[1] == 168);
    }

    private static string? ValidateClientIp(IPAddress ip, IPAddress gateway, string what)
    {
        if (!InOwnSubnet(ip, gateway))
        {
            return $"{what} ({ip}) está fuera de la subred de la red propia " +
                   $"({SubnetPrefix(gateway)}). Debe compartir los tres primeros " +
                   $"números con la gateway {gateway}.";
        }
        byte host = ip.GetAddressBytes()[3];
        if (host is 0 or 255)
        {
            return $"{what} ({ip}) no puede terminar en .0 ni en .255 " +
                   "(red y broadcast de la subred).";
        }
        if (ip.Equals(gateway))
        {
            return $"{what} ({ip}) es la propia IP gateway del hotspot; " +
                   "elige otra IP para los clientes.";
        }
        return null;
    }

    private static string? CanonicalIp(string? text) =>
        TryParseIPv4(text, out IPAddress ip) ? ip.ToString() : null;

    private static string? CanonicalIpOrNull(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? null
            : CanonicalIp(text) ?? text.Trim();

    private static string? NullIfBlank(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>
/// Alta/baja de reservas DHCP sobre los ajustes, compartida por servicio,
/// app en modo directo y CLI. No guarda en disco: quien llama persiste con
/// SettingsStore (o vía IPC). Las reservas nuevas se aplican en el próximo
/// arranque del hotspot en modo red propia.
/// </summary>
public static class DhcpReservations
{
    /// <summary>
    /// Crea o actualiza la reserva de una MAC. Lanza HotspotException
    /// "InvalidReservation" con el motivo en español si no encaja con la
    /// subred configurada o choca con otra reserva.
    /// </summary>
    public static DhcpReservationSetting AddOrUpdate(
        HotspotSettings settings, string macAddress, string ipAddress, string? name = null)
    {
        string mac = MacAddressInfo.Normalize(macAddress)
            ?? throw new HotspotException(
                "InvalidReservation",
                $"«{macAddress}» no es una dirección MAC válida. Usa el formato " +
                "AA:BB:CC:DD:EE:FF tal como aparece en la lista de clientes.");

        var existing = settings.DhcpReservations.FirstOrDefault(
            r => string.Equals(r.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
        string? previousIp = existing?.IpAddress;
        string? previousName = existing?.Name;

        if (existing is null)
        {
            existing = new DhcpReservationSetting { MacAddress = mac };
            settings.DhcpReservations.Add(existing);
        }
        existing.IpAddress = ipAddress.Trim();
        if (name is not null)
            existing.Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();

        HotspotValidation.NormalizeOwnNetwork(settings);
        if (HotspotValidation.ValidateOwnNetwork(settings) is { } error)
        {
            // Revertir: los ajustes en memoria no deben quedar inválidos.
            // Ojo: NormalizeOwnNetwork sustituye la lista por objetos
            // nuevos, así que se busca por MAC, no por referencia.
            if (previousIp is null)
            {
                settings.DhcpReservations.RemoveAll(
                    r => string.Equals(r.MacAddress, mac,
                                       StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                DhcpReservationSetting? current = settings.DhcpReservations
                    .FirstOrDefault(r => string.Equals(
                        r.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
                if (current is not null)
                {
                    current.IpAddress = previousIp;
                    current.Name = previousName;
                }
            }
            throw new HotspotException("InvalidReservation", error);
        }

        return settings.DhcpReservations.First(
            r => string.Equals(r.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Quita la reserva de una MAC. True si existía.</summary>
    public static bool Remove(HotspotSettings settings, string macAddress)
    {
        string mac = MacAddressInfo.Normalize(macAddress)
            ?? throw new HotspotException(
                "InvalidReservation",
                $"«{macAddress}» no es una dirección MAC válida. Usa el formato " +
                "AA:BB:CC:DD:EE:FF.");
        return settings.DhcpReservations.RemoveAll(
            r => string.Equals(r.MacAddress, mac, StringComparison.OrdinalIgnoreCase)) > 0;
    }
}

// Persistencia de las concesiones del servidor DHCP propio
// (DhcpServer.cs) en %ProgramData%\OpenHotspot\dhcp-leases.json.
//
// Por qué persistir: si el servicio se reinicia, un cliente que renueva
// debe conservar su IP y el servidor no debe ofrecer a otro una IP que
// sigue concedida. También se guardan las IP en cuarentena (DECLINE:
// el cliente detectó que la IP ya estaba en uso en la red) para no
// volver a ofrecerlas tras un reinicio.
//
// Formato: JSON legible (versión + leases + cuarentenas), escritura
// atómica con ACL restrictiva vía RestrictedFileSecurity, igual que
// clients.json: MAC, hostname e IP son datos de los dispositivos que se
// conectan y no deben leerlos otros usuarios del PC.
//
// Todo es defensivo: archivo ausente = sin leases; archivo corrupto o
// ilegible = se empieza de cero con aviso en el log (el DHCP debe
// arrancar aunque se pierda el historial de concesiones; los clientes
// que renueven una IP libre de la subred la recuperan por la vía
// renew/rebind de DhcpServer). Guardar nunca lanza: si falla, se avisa
// y el estado en memoria sigue mandando.

using System.Net;
using System.Text.Json;

namespace OpenHotspot.Core;

/// <summary>
/// Concesión DHCP vigente o retenida tras expirar (para reofrecer la
/// misma IP al mismo cliente si vuelve). Tiempos en UTC.
/// </summary>
/// <param name="MacAddress">MAC normalizada "AA:BB:CC:DD:EE:FF".</param>
/// <param name="IpAddress">IP concedida.</param>
/// <param name="Hostname">Hostname opción 12 limpio, si el cliente lo envió.</param>
/// <param name="GrantedAt">Cuándo se concedió (las renovaciones no lo mueven).</param>
/// <param name="ExpiresAt">Cuándo expira si no se renueva.</param>
/// <param name="IsReservation">True si la IP viene de una reserva MAC→IP.</param>
public sealed record DhcpLeaseInfo(
    string MacAddress,
    IPAddress IpAddress,
    string? Hostname,
    DateTimeOffset GrantedAt,
    DateTimeOffset ExpiresAt,
    bool IsReservation)
{
    /// <summary>True si la concesión sigue vigente en <paramref name="now"/>.</summary>
    public bool IsActiveAt(DateTimeOffset now) => ExpiresAt > now;
}

/// <summary>
/// IP en cuarentena tras un DHCPDECLINE: no se ofrece a nadie hasta
/// <see cref="QuarantinedUntil"/> porque un cliente detectó que ya
/// estaba en uso (p. ej. un equipo con IP estática dentro del pool).
/// </summary>
public sealed record DhcpQuarantinedAddress(
    IPAddress IpAddress,
    string? MacAddress,
    DateTimeOffset QuarantinedUntil,
    string Reason);

/// <summary>
/// Lee/escribe dhcp-leases.json. Solo lo usa <see cref="DhcpServer"/>;
/// la ruta es inyectable para tests y por defecto es
/// %ProgramData%\OpenHotspot\dhcp-leases.json (ver DhcpServer).
/// </summary>
internal sealed class DhcpLeaseStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly HotspotLogger _log;

    public DhcpLeaseStore(string path, HotspotLogger log)
    {
        _path = path;
        _log = log;
    }

    /// <summary>Ruta del archivo de concesiones.</summary>
    public string FilePath => _path;

    /// <summary>
    /// Carga leases y cuarentenas. Nunca lanza: ante cualquier problema
    /// devuelve listas vacías (con aviso si había archivo y falló).
    /// Las entradas con MAC/IP inválidas se descartan una a una.
    /// </summary>
    public (List<DhcpLeaseInfo> Leases, List<DhcpQuarantinedAddress> Quarantined) Load()
    {
        var leases = new List<DhcpLeaseInfo>();
        var quarantined = new List<DhcpQuarantinedAddress>();

        try
        {
            if (!File.Exists(_path))
                return (leases, quarantined);

            var document = JsonSerializer.Deserialize<Document>(
                File.ReadAllText(_path), JsonOptions);
            if (document is null)
                return (leases, quarantined);

            foreach (LeaseDto dto in document.Leases ?? new List<LeaseDto>())
            {
                string? mac = MacAddressInfo.Normalize(dto.MacAddress);
                if (mac is null
                    || !IPAddress.TryParse(dto.IpAddress, out IPAddress? ip)
                    || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    continue;
                }

                leases.Add(new DhcpLeaseInfo(
                    MacAddress: mac,
                    IpAddress: ip,
                    Hostname: ClientNameResolver.Sanitize(dto.Hostname),
                    GrantedAt: dto.GrantedAt,
                    ExpiresAt: dto.ExpiresAt,
                    IsReservation: dto.IsReservation));
            }

            foreach (QuarantineDto dto in document.Quarantined ?? new List<QuarantineDto>())
            {
                if (!IPAddress.TryParse(dto.IpAddress, out IPAddress? ip)
                    || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    continue;
                }

                quarantined.Add(new DhcpQuarantinedAddress(
                    IpAddress: ip,
                    MacAddress: MacAddressInfo.Normalize(dto.MacAddress),
                    QuarantinedUntil: dto.QuarantinedUntil,
                    Reason: string.IsNullOrWhiteSpace(dto.Reason)
                        ? "DECLINE del cliente"
                        : dto.Reason));
            }
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            _log.Warn(
                $"No se pudieron leer las concesiones DHCP guardadas " +
                $"({Path.GetFileName(_path)}): {ex.Message} Se empieza sin " +
                "concesiones previas; el próximo guardado reescribirá el archivo.");
            leases.Clear();
            quarantined.Clear();
        }

        return (leases, quarantined);
    }

    /// <summary>
    /// Guarda el estado completo de forma atómica y con ACL restrictiva.
    /// Devuelve false (con aviso en el log) si no se pudo escribir; el
    /// servidor sigue funcionando con el estado en memoria.
    /// </summary>
    public bool Save(
        IReadOnlyCollection<DhcpLeaseInfo> leases,
        IReadOnlyCollection<DhcpQuarantinedAddress> quarantined)
    {
        try
        {
            var document = new Document
            {
                Version = 1,
                Leases = leases
                    .OrderBy(lease => lease.IpAddress.ToString(), StringComparer.Ordinal)
                    .Select(lease => new LeaseDto
                    {
                        MacAddress = lease.MacAddress,
                        IpAddress = lease.IpAddress.ToString(),
                        Hostname = lease.Hostname,
                        GrantedAt = lease.GrantedAt,
                        ExpiresAt = lease.ExpiresAt,
                        IsReservation = lease.IsReservation,
                    })
                    .ToList(),
                Quarantined = quarantined
                    .OrderBy(entry => entry.IpAddress.ToString(), StringComparer.Ordinal)
                    .Select(entry => new QuarantineDto
                    {
                        IpAddress = entry.IpAddress.ToString(),
                        MacAddress = entry.MacAddress,
                        QuarantinedUntil = entry.QuarantinedUntil,
                        Reason = entry.Reason,
                    })
                    .ToList(),
            };

            string json = JsonSerializer.Serialize(document, JsonOptions);
            RestrictedFileSecurity.WriteAllTextRestricted(_path, json, _log);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(
                $"No se pudieron guardar las concesiones DHCP en " +
                $"{Path.GetFileName(_path)}: {ex.Message} El servidor sigue " +
                "con el estado en memoria; si se reinicia, los clientes " +
                "podrían cambiar de IP.");
            return false;
        }
    }

    // DTOs del JSON en disco. Se desacoplan de los records públicos para
    // poder evolucionar el formato sin romper la API.
    private sealed class Document
    {
        public int Version { get; set; } = 1;
        public List<LeaseDto>? Leases { get; set; }
        public List<QuarantineDto>? Quarantined { get; set; }
    }

    private sealed class LeaseDto
    {
        public string MacAddress { get; set; } = "";
        public string IpAddress { get; set; } = "";
        public string? Hostname { get; set; }
        public DateTimeOffset GrantedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public bool IsReservation { get; set; }
    }

    private sealed class QuarantineDto
    {
        public string IpAddress { get; set; } = "";
        public string? MacAddress { get; set; }
        public DateTimeOffset QuarantinedUntil { get; set; }
        public string Reason { get; set; } = "";
    }
}

/// <summary>
/// Lectura de las concesiones persistidas para procesos que no alojan el
/// DHCP (ohctl en modo directo): foto de dhcp-leases.json, solo vigentes.
/// En modo servicio la vía en vivo es el IPC "leases".
/// </summary>
public static class DhcpLeaseFile
{
    public static IReadOnlyList<DhcpLeaseSnapshot> ReadActiveLeases(
        HotspotLogger? log = null)
    {
        var store = new DhcpLeaseStore(
            AppPaths.DhcpLeasesPath, log ?? new HotspotLogger());
        (List<DhcpLeaseInfo> leases, _) = store.Load();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        return leases
            .Where(lease => lease.IsActiveAt(now))
            .OrderBy(lease => lease.IpAddress.ToString(), StringComparer.Ordinal)
            .Select(lease => new DhcpLeaseSnapshot(
                lease.MacAddress,
                lease.IpAddress.ToString(),
                lease.Hostname,
                lease.GrantedAt,
                lease.ExpiresAt,
                lease.IsReservation))
            .ToList();
    }
}

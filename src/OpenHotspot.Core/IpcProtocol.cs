// Protocolo IPC servicio <-> app/CLI (fase 2 bloque 1).
//
// Transporte: named pipe de Windows "\\.\pipe\OpenHotspot.Service.v1"
// (nombre fijo, ver IpcProtocol.PipeName). Solo local: los named pipes con
// este nombre no se exponen a la red si el servidor no habilita acceso
// remoto, y la ACL del pipe restringe quién puede conectar (ver
// HotspotIpcServer: SYSTEM + Administradores + usuario interactivo local).
//
// Formato: JSON por líneas, UTF-8 sin BOM, una petición por línea y una
// respuesta por línea, en el mismo orden por conexión. Se pueden mandar
// varias peticiones por la misma conexión; el cliente de Core abre una
// conexión por llamada por simplicidad y robustez.
//
//   Petición:  {"id":"<texto o número>","method":"status","params":{...}}
//   Éxito:     {"id":"<mismo id>","ok":true,"result":{...}}
//   Error:     {"id":"<mismo id>","ok":false,
//               "error":{"code":"CodigoEstable","message":"Texto en español"}}
//
// "id" es opcional en la petición (se devuelve null si falta) y se refleja
// tal cual. "params" es opcional según el método. Límites: petición máxima
// 64 KiB, respuesta máxima 1 MiB; método desconocido, JSON inválido o
// parámetros inválidos devuelven error con código estable, sin cerrar la
// conexión (salvo mensaje demasiado grande, que sí la cierra).
//
// Métodos (versión 1 del protocolo):
//   ping             -> {protocolVersion, serviceVersion, processId, state}
//   status           -> HotspotStatusSnapshot (sin clave)
//   getSettings      -> HotspotSettings completo (incluye la clave; solo por
//                       este pipe con ACL, nunca se registra en logs)
//   saveSettings     params: HotspotSettings -> {settings}
//                       Rechaza cambiar SSID/clave/upstream con el hotspot
//                       activo (código HotspotActive); los autoarranques sí
//                       se pueden cambiar en caliente.
//   listConnections  -> {connections: [ConnectionInfo]}
//   start            params opcionales {ssid, password,
//                       upstreamConnectionName, forceSubnetConflict}:
//                       los overrides se guardan como ajustes y luego se
//                       arranca. Idempotente si ya está activo.
//                       -> HotspotStatusSnapshot
//   stop             -> HotspotStatusSnapshot (idempotente)
//   clients          params opcionales {includeHistory: bool}
//                       -> {hotspotActive, clients: [HotspotClient]}
//   diagnostics      params opcionales {upstreamConnectionName}
//                       -> {checks: [DiagnosticCheck],
//                           warnings: [DiagnosticWarning]}
//   renameClient     params {macAddress, name} (name null/vacío quita el
//                       nombre) -> {client: HotspotClient}
//   dnsStats         -> OwnNetworkDnsStatus (estadísticas del DNS propio;
//                       con el hotspot detenido, foto de la última sesión)
//   leases           -> {hotspotActive, networkMode, leases:
//                       [DhcpLeaseSnapshot], reservations: [...]}
//   reserveClient    params {macAddress, ipAddress?, name?}: crea/actualiza
//                       una reserva DHCP (sin ipAddress usa la IP actual del
//                       cliente). Se aplica en el próximo arranque en red
//                       propia. -> {reservations, appliesOnNextStart, message}
//   unreserveClient  params {macAddress} -> idem
//   reloadDnsBlocklist -> OwnNetworkDnsStatus (recarga la lista en caliente)
//   natStats         -> OwnNetworkNatStatus (NAT propio via driver;
//                       con el hotspot detenido, foto de la ultima sesion)
//   upnpStats        -> OwnNetworkUpnpStatus (UPnP IGD y sus mapeos;
//                       con el hotspot detenido, foto de la ultima sesion)
//   setUpnpEnabled   params {enabled: bool} -> OwnNetworkUpnpStatus
//                       Interruptor UPnP persistente, aplicado en
//                       caliente si la red propia esta activa.
//
// Los ajustes de red propia viajan dentro de HotspotSettings
// (getSettings/saveSettings/start), con campos aditivos: un cliente de la
// versión anterior simplemente no los manda y quedan los valores por
// defecto (modo ICS).
//
// Serialización: camelCase, enums como texto ("Activo", "Error", ...),
// fechas ISO 8601 con offset. Códigos de error: los de HotspotException
// (InvalidSsid, SubnetConflict, NoUpstream, NotAdministrator, ...) más
// InvalidRequest, UnknownMethod, InvalidParams, MessageTooLarge,
// HotspotActive, InternalError; en el cliente, además ServiceNotInstalled,
// ServiceNotRunning, ServiceNotResponding, ServiceAccessDenied y
// ServiceImpersonation.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenHotspot.Core;

public static class IpcProtocol
{
    /// <summary>
    /// Nombre fijo del named pipe (sin el prefijo \\.\pipe\).
    /// Ruta completa: \\.\pipe\OpenHotspot.Service.v1
    /// El sufijo de versión permite convivir con un protocolo futuro.
    /// </summary>
    public const string PipeName = "OpenHotspot.Service.v1";

    /// <summary>Versión del protocolo IPC.</summary>
    public const int ProtocolVersion = 1;

    /// <summary>Tamaño máximo de una petición (línea JSON), en bytes.</summary>
    public const int MaxRequestBytes = 64 * 1024;

    /// <summary>Tamaño máximo de una respuesta (línea JSON), en bytes.</summary>
    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>Métodos conocidos de la versión 1.</summary>
    public static readonly IReadOnlySet<string> Methods = new HashSet<string>
    {
        "ping", "status", "getSettings", "saveSettings", "listConnections",
        "start", "stop", "clients", "diagnostics", "renameClient",
        "dnsStats", "leases", "reserveClient", "unreserveClient",
        "reloadDnsBlocklist", "natStats", "upnpStats", "setUpnpEnabled",
    };

    /// <summary>
    /// Métodos que cambian estado. Solo estos dejan línea de éxito en
    /// el log del servicio: la app refresca status/clients/leases/
    /// dnsStats cada 1 s y registrar cada lectura rutinaria (más
    /// conectado/desconectado por conexión) tapaba el log entero
    /// (2026-12-28: 8-12 líneas IPC por segundo escondían la caída
    /// del teléfono). Los errores se registran siempre, sean del
    /// método que sean.
    /// </summary>
    public static readonly IReadOnlySet<string> StateChangingMethods =
        new HashSet<string>
        {
            "saveSettings", "start", "stop", "renameClient",
            "reserveClient", "unreserveClient", "reloadDnsBlocklist",
            "setUpnpEnabled",
        };

    /// <summary>True si el éxito de este método merece línea en el log.</summary>
    public static bool ShouldLogSuccess(string method) =>
        StateChangingMethods.Contains(method);

    /// <summary>Opciones JSON compartidas por servidor y cliente.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

/// <summary>Respuesta del método "ping".</summary>
public sealed record IpcPingResult(
    int ProtocolVersion,
    string ServiceVersion,
    int ProcessId,
    HotspotState State);

/// <summary>Respuesta del método "listConnections".</summary>
public sealed record IpcConnectionsResult(IReadOnlyList<ConnectionInfo> Connections);

/// <summary>Respuesta del método "clients".</summary>
public sealed record IpcClientsResult(
    bool HotspotActive,
    IReadOnlyList<HotspotClient> Clients);

/// <summary>Respuesta del método "diagnostics".</summary>
public sealed record IpcDiagnosticsResult(
    IReadOnlyList<DiagnosticCheck> Checks,
    IReadOnlyList<DiagnosticWarning> Warnings);

/// <summary>Respuesta de "saveSettings" y envoltorio de ajustes.</summary>
public sealed record IpcSettingsResult(HotspotSettings Settings);

/// <summary>Respuesta del método "renameClient".</summary>
public sealed record IpcClientResult(HotspotClient Client);

/// <summary>
/// Parámetros opcionales del método "start". Los campos no nulos pisan los
/// ajustes guardados (y se persisten) antes de arrancar.
/// </summary>
public sealed class IpcStartParams
{
    public string? Ssid { get; set; }
    public string? Password { get; set; }
    public string? UpstreamConnectionName { get; set; }
    public bool ForceSubnetConflict { get; set; }

    /// <summary>Modo de red a usar (se persiste como ajuste). Null = el guardado.</summary>
    public NetworkMode? NetworkMode { get; set; }
}

/// <summary>Parámetros del método "clients".</summary>
public sealed class IpcClientsParams
{
    /// <summary>True = historial completo; false = solo sesión actual.</summary>
    public bool IncludeHistory { get; set; }
}

/// <summary>Parámetros del método "diagnostics".</summary>
public sealed class IpcDiagnosticsParams
{
    public string? UpstreamConnectionName { get; set; }

    /// <summary>
    /// Modo de red a diagnosticar. Null = el de los ajustes guardados.
    /// Permite diagnosticar la red propia desde la UI antes de guardar.
    /// </summary>
    public NetworkMode? NetworkMode { get; set; }
}

/// <summary>Parámetros del método "renameClient".</summary>
public sealed class IpcRenameClientParams
{
    public string MacAddress { get; set; } = "";

    /// <summary>Nombre nuevo; null o vacío quita el nombre personalizado.</summary>
    public string? Name { get; set; }
}


/// <summary>Respuesta del método "leases".</summary>
public sealed record IpcLeasesResult(
    bool HotspotActive,
    NetworkMode NetworkMode,
    IReadOnlyList<DhcpLeaseSnapshot> Leases,
    IReadOnlyList<DhcpReservationSetting> Reservations);

/// <summary>Respuesta de "reserveClient"/"unreserveClient".</summary>
public sealed record IpcReservationsResult(
    IReadOnlyList<DhcpReservationSetting> Reservations,
    bool AppliesOnNextStart,
    string Message);

/// <summary>Parámetros del método "reserveClient".</summary>
public sealed class IpcReserveClientParams
{
    public string MacAddress { get; set; } = "";

    /// <summary>
    /// IP a reservar. Null = la IP que el cliente tiene ahora (concesión
    /// DHCP o tabla de clientes); si no se conoce, error accionable.
    /// </summary>
    public string? IpAddress { get; set; }

    /// <summary>Nombre opcional de la reserva.</summary>
    public string? Name { get; set; }
}

/// <summary>Parámetros del método "unreserveClient".</summary>
public sealed class IpcUnreserveClientParams
{
    public string MacAddress { get; set; } = "";
}

/// <summary>Parámetros del método "setUpnpEnabled".</summary>
public sealed class IpcSetUpnpEnabledParams
{
    public bool Enabled { get; set; }
}

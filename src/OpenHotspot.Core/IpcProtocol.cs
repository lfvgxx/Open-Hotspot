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
    };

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
}

/// <summary>Parámetros del método "renameClient".</summary>
public sealed class IpcRenameClientParams
{
    public string MacAddress { get; set; } = "";

    /// <summary>Nombre nuevo; null o vacío quita el nombre personalizado.</summary>
    public string? Name { get; set; }
}

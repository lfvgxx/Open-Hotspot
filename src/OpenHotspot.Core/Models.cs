// Tipos públicos del contrato de OpenHotspot.Core (fase 1 MVP).
// App y CLI programan contra estos nombres y firmas: no cambiarlos sin
// acordarlo con quien los consume.

namespace OpenHotspot.Core;

/// <summary>Estado del hotspot según el motor.</summary>
public enum HotspotState
{
    Detenido,
    Arrancando,
    Activo,
    Deteniendo,
    Error,
}

/// <summary>
/// Ajustes persistentes del hotspot. Se guardan con <see cref="SettingsStore"/>
/// en %ProgramData%\OpenHotspot\settings.json.
/// </summary>
public sealed class HotspotSettings
{
    /// <summary>Nombre de la red Wi-Fi que se anuncia (1-32 caracteres).</summary>
    public string Ssid { get; set; } = "OpenHotspot";

    /// <summary>
    /// Clave WPA2 (8-63 caracteres). Si está vacía al cargar los ajustes,
    /// <see cref="SettingsStore.Load"/> genera una y la guarda.
    /// </summary>
    public string Password { get; set; } = "";

    /// <summary>
    /// Nombre de la conexión upstream (la que tiene internet), tal como la
    /// nombra Windows, p. ej. "Wi-Fi" o "Ethernet 2". Null = elegir
    /// automáticamente la primera candidata con puerta de enlace.
    /// </summary>
    public string? UpstreamConnectionName { get; set; }

    /// <summary>Si la app debe arrancar el hotspot nada más abrirse.</summary>
    public bool AutoStartHotspot { get; set; }
}

/// <summary>
/// Una conexión de red de Windows tal como la ve ICS (INetSharingManager),
/// enriquecida con IPs y puertas de enlace de NetworkInterface.
/// </summary>
/// <param name="Name">Nombre de la conexión, p. ej. "Wi-Fi".</param>
/// <param name="DeviceName">Descripción del adaptador, p. ej.
/// "Microsoft Wi-Fi Direct Virtual Adapter".</param>
/// <param name="Guid">GUID de la conexión tal como lo da ICS.</param>
/// <param name="StatusText">Estado en español: "conectado", "desconectado", etc.</param>
/// <param name="IsConnected">True si la conexión está activa.</param>
/// <param name="IsWiFiDirectVirtual">True si es el adaptador virtual Wi-Fi
/// Direct (el downstream del hotspot cuando el AP está en marcha).</param>
/// <param name="IsUpstreamCandidate">True si está conectada, tiene puerta de
/// enlace IPv4 y no es el adaptador virtual: puede ser upstream.</param>
/// <param name="SharingEnabled">True si ICS está activo en esta conexión.</param>
/// <param name="IPv4Addresses">Direcciones IPv4 asignadas.</param>
/// <param name="IPv4Gateways">Puertas de enlace IPv4.</param>
public sealed record ConnectionInfo(
    string Name,
    string DeviceName,
    string Guid,
    string StatusText,
    bool IsConnected,
    bool IsWiFiDirectVirtual,
    bool IsUpstreamCandidate,
    bool SharingEnabled,
    IReadOnlyList<string> IPv4Addresses,
    IReadOnlyList<string> IPv4Gateways);

/// <summary>
/// Un cliente visto en la subred del hotspot (tabla ARP). En el MVP
/// <paramref name="Name"/> suele ser null: no hay resolución de nombres,
/// salvo que una petición Wi-Fi Direct identifique al cliente.
/// </summary>
public sealed record HotspotClient(
    string MacAddress,
    string? IpAddress,
    string? Name,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

/// <summary>
/// Aviso de diagnóstico. <paramref name="Code"/> es estable para programar
/// contra él ("SubnetConflict", "ForeignLwf", ...); <paramref name="Message"/>
/// es el texto accionable en español para mostrar al usuario.
/// <paramref name="IsBlocking"/> = true si impide arrancar tal cual.
/// </summary>
public sealed record DiagnosticWarning(
    string Code,
    string Message,
    bool IsBlocking);

/// <summary>
/// Error del hotspot con código estable y mensaje en español listo para
/// mostrar. La UI/CLI debería enseñar <see cref="Exception.Message"/> y,
/// si quiere, registrar <see cref="Code"/>.
/// </summary>
public sealed class HotspotException : Exception
{
    /// <summary>Código estable del error, p. ej. "NotAdministrator",
    /// "NoUpstream", "SubnetConflict", "IcsUnavailable".</summary>
    public string Code { get; }

    public HotspotException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>Opciones puntuales de arranque (no se persisten).</summary>
public sealed class StartOptions
{
    /// <summary>
    /// Intentar arrancar aunque la conexión upstream ya use la subred de ICS
    /// (conflicto de subred). Por defecto false: el motor se niega antes de
    /// tocar nada y explica cómo mover la subred de ICS en el registro.
    /// </summary>
    public bool ForceSubnetConflict { get; set; }
}

/// <summary>
/// Estado en caliente que el motor escribe en
/// %ProgramData%\OpenHotspot\runtime-state.json al quedar activo, para que
/// otro proceso (ohctl) sepa qué hay en marcha. Ver
/// <see cref="RuntimeStateStore"/>.
/// </summary>
public sealed record HotspotRuntimeState(
    int ProcessId,
    string Ssid,
    string? UpstreamConnectionName,
    string? DownstreamConnectionName,
    DateTimeOffset StartedAt,
    string State);

// Rutas compartidas bajo %ProgramData%\OpenHotspot: ajustes, historial de
// clientes, logs y el estado en caliente del modo directo (fase 1).
// Público desde la fase 2 para que App/CLI/servicio compartan las rutas sin
// duplicar literales.

namespace OpenHotspot.Core;

public static class AppPaths
{
    /// <summary>%ProgramData%\OpenHotspot (se crea al escribir, no al leer).</summary>
    public static string BaseDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OpenHotspot");

    /// <summary>settings.json (clave protegida con DPAPI, ver SettingsStore).</summary>
    public static string SettingsPath => Path.Combine(BaseDirectory, "settings.json");

    /// <summary>clients.json (historial de clientes, ver ClientHistoryStore).</summary>
    public static string ClientsPath => Path.Combine(BaseDirectory, "clients.json");

    /// <summary>Carpeta de logs diarios.</summary>
    public static string LogsDirectory => Path.Combine(BaseDirectory, "logs");

    public static string RuntimeStatePath => Path.Combine(BaseDirectory, "runtime-state.json");

    /// <summary>
    /// own-network-state.json: qué tocó el modo red propia (NAT WinNAT,
    /// IP gateway, forwarding previo, reglas de firewall, SharedAccess
    /// parado) para poder deshacerlo todo, también tras un reinicio del
    /// servicio. Ver WinNatManager.
    /// </summary>
    public static string OwnNetworkStatePath =>
        Path.Combine(BaseDirectory, "own-network-state.json");

    /// <summary>dhcp-leases.json (concesiones del DHCP propio).</summary>
    public static string DhcpLeasesPath =>
        Path.Combine(BaseDirectory, "dhcp-leases.json");

    public static string StopRequestPath => Path.Combine(BaseDirectory, "stop-request");

    /// <summary>
    /// owner-sid.txt: SID del usuario propietario (lo escribe el
    /// instalador del servicio; ver OwnerSidStore).
    /// </summary>
    public static string OwnerSidPath => Path.Combine(BaseDirectory, "owner-sid.txt");

    /// <summary>
    /// Crea la carpeta base si no existe y le aplica DACL restrictiva
    /// (SYSTEM + Administradores + propietario/usuario concreto, sin
    /// herencia de %ProgramData%). Puede lanzar si no hay permiso o si
    /// la ruta es un junction plantado.
    /// </summary>
    public static void EnsureBaseDirectory() =>
        OwnerSidStore.EnsureBaseDirectoryForOwners();
}

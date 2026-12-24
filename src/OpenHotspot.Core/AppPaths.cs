// Rutas compartidas bajo %ProgramData%\OpenHotspot: ajustes, logs y el
// estado en caliente que permite a ohctl hablar con el proceso del hotspot.

namespace OpenHotspot.Core;

internal static class AppPaths
{
    /// <summary>%ProgramData%\OpenHotspot (se crea al escribir, no al leer).</summary>
    public static string BaseDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "OpenHotspot");

    public static string SettingsPath => Path.Combine(BaseDirectory, "settings.json");

    public static string LogsDirectory => Path.Combine(BaseDirectory, "logs");

    public static string RuntimeStatePath => Path.Combine(BaseDirectory, "runtime-state.json");

    public static string StopRequestPath => Path.Combine(BaseDirectory, "stop-request");

    /// <summary>Crea la carpeta base si no existe. Puede lanzar si no hay permiso.</summary>
    public static void EnsureBaseDirectory() => Directory.CreateDirectory(BaseDirectory);
}

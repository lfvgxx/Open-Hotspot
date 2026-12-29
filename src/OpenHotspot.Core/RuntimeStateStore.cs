// Estado en caliente compartido entre procesos vía archivos en
// %ProgramData%\OpenHotspot:
//   runtime-state.json  lo escribe el motor al quedar activo (y lo borra al
//                       parar); ohctl lo lee para saber qué hay en marcha.
//   stop-request        lo crea quien quiere parar el hotspot desde otro
//                       proceso (ohctl stop); el motor lo vigila por polling
//                       y se detiene solo al verlo.

using System.Text.Json;

namespace OpenHotspot.Core;

public static class RuntimeStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// Lee runtime-state.json. Null si no existe, está corrupto o no se
    /// puede leer (es decir: no consta ningún hotspot en marcha).
    /// Ojo: el archivo puede quedar huérfano si el proceso murió de golpe;
    /// quien lo consuma puede comprobar si ProcessId sigue vivo.
    /// </summary>
    public static HotspotRuntimeState? TryRead()
    {
        try
        {
            var info = new FileInfo(AppPaths.RuntimeStatePath);
            if (!info.Exists)
                return null;
            // Un runtime-state gigante plantado no debe agotar memoria.
            if (info.Length > 64 * 1024)
                return null;
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;

            string json = File.ReadAllText(AppPaths.RuntimeStatePath);
            return JsonSerializer.Deserialize<HotspotRuntimeState>(json, JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Pide al proceso que tenga el hotspot activo que se detenga, creando
    /// el archivo stop-request. No espera a que pare: quien llama puede
    /// vigilar con <see cref="TryRead"/> hasta que devuelva null.
    /// </summary>
    public static void RequestStop()
    {
        // Con DACL restrictiva: solo propietario/SYSTEM/Administradores
        // pueden pedir la parada creando este archivo (A-05).
        RestrictedFileSecurity.WriteAllTextRestricted(
            AppPaths.StopRequestPath,
            DateTimeOffset.Now.ToString("o"));
    }

    /// <summary>True si existe una petición de parada pendiente.</summary>
    public static bool StopRequested => File.Exists(AppPaths.StopRequestPath);

    // ---- Uso interno del motor ----

    internal static void WriteState(HotspotRuntimeState state)
    {
        RestrictedFileSecurity.WriteAllTextRestricted(
            AppPaths.RuntimeStatePath,
            JsonSerializer.Serialize(state, JsonOptions));
    }

    internal static void DeleteState() => TryDelete(AppPaths.RuntimeStatePath);

    internal static void DeleteStopRequest() => TryDelete(AppPaths.StopRequestPath);

    internal static void ClearAll()
    {
        DeleteState();
        DeleteStopRequest();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort: un archivo residual no debe impedir parar.
            // TryRead/StopRequested toleran estados raros y el próximo
            // arranque sobrescribe runtime-state y borra stop-request.
        }
    }
}

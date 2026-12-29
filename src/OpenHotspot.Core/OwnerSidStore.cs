// Propietario registrado del hotspot (fase 2, A-02/A-05).
//
// Modelo: Open Hotspot es de un usuario. Ese usuario (Leo) controla el
// servicio por IPC sin elevar y lee/escribe los datos de
// %ProgramData%\OpenHotspot; otros usuarios interactivos locales no.
// El SID propietario se conoce por, en orden:
//   1. owner-sid.txt, que escribe el instalador del servicio con el SID
//      del usuario que lo instala (scripts/instalar-servicio.ps1), y
//   2. las ACE de usuario concreto ya presentes en settings.json (si Leo
//      creo los ajustes desde la app antes de que existiera el archivo).
// Si no hay ninguno (instalacion anterior a esta fase sin reinstalar),
// el primer cliente interactivo autenticado que guarda ajustes o
// arranca el hotspot reclama la propiedad y queda registrada; a partir
// de ahi los demas quedan fuera. Reinstalar el servicio con
// instalar-servicio.ps1 fija el propietario sin reclamacion.

namespace OpenHotspot.Core;

internal static class OwnerSidStore
{
    private static readonly object Gate = new();

    /// <summary>SIDs propietarios conocidos (puede ser vacio).</summary>
    public static IReadOnlyList<string> ReadOwnerSids(HotspotLogger? log = null)
    {
        var sids = new List<string>();
        try
        {
            if (File.Exists(AppPaths.OwnerSidPath))
            {
                foreach (string line in File.ReadLines(AppPaths.OwnerSidPath))
                {
                    string sid = line.Trim();
                    if (SecurityPolicy.IsPreservableUserSid(sid)
                        && !sids.Contains(sid, StringComparer.OrdinalIgnoreCase))
                    {
                        sids.Add(sid);
                    }
                }
            }
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException)
        {
            log?.Warn($"No se pudo leer owner-sid.txt: {ex.Message}");
        }

        foreach (string sid in RestrictedFileSecurity
                     .ReadExplicitUserSidValues(AppPaths.SettingsPath))
        {
            if (!sids.Contains(sid, StringComparer.OrdinalIgnoreCase))
                sids.Add(sid);
        }
        return sids;
    }

    /// <summary>
    /// Registra el SID como propietario si aun no hay ninguno. True si
    /// este SID es (o pasa a ser) propietario.
    /// </summary>
    public static bool TryClaimOwner(string? userSid, HotspotLogger? log = null)
    {
        if (!SecurityPolicy.IsPreservableUserSid(userSid))
            return false;
        lock (Gate)
        {
            IReadOnlyList<string> current = ReadOwnerSids(log);
            if (current.Count > 0)
            {
                return current.Contains(
                    userSid!, StringComparer.OrdinalIgnoreCase);
            }
            try
            {
                RestrictedFileSecurity.WriteAllTextRestricted(
                    AppPaths.OwnerSidPath, userSid!.Trim() + "\n", log);
                log?.Info(
                    "Propietario del hotspot registrado para el control " +
                    "IPC sin elevar (primer usuario autenticado; " +
                    "reinstala el servicio para fijarlo a otro usuario).");
                return true;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException)
            {
                log?.Warn(
                    $"No se pudo registrar el propietario IPC: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Asegura la carpeta base con DACL restrictiva concediendo tambien
    /// a los propietarios conocidos (para que el servicio SYSTEM no deje
    /// a Leo fuera de su propia carpeta de datos).
    /// </summary>
    public static void EnsureBaseDirectoryForOwners(HotspotLogger? log = null)
    {
        RestrictedFileSecurity.EnsureRestrictedDirectory(
            AppPaths.BaseDirectory, grantCurrentUser: true, log,
            extraUserSids: ReadOwnerSids(log));
    }
}

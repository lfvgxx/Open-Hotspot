// ACL restrictiva para archivos sensibles en %ProgramData%\OpenHotspot
// (settings.json con la clave DPAPI, clients.json con MAC/nombres).
//
// %ProgramData% por defecto deja leer a cualquier usuario local, y DPAPI
// ámbito máquina no distingue usuarios: sin ACL, otro usuario del PC podría
// leer el blob y descifrarlo. Por eso estos archivos se dejan con acceso
// solo para:
//   - SYSTEM (el servicio OpenHotspot),
//   - Administradores (modo directo elevado de la fase 1, mantenimiento),
//   - el usuario actual que escribe el archivo (la app/CLI de Leo), y
//   - los usuarios que ya tuvieran acceso en la versión anterior del
//     archivo (se preservan al reescribir: si Leo creó settings.json desde
//     la app y luego el servicio lo reescribe, Leo no pierde acceso).
//
// Es best-effort: si aplicar la ACL falla (sistema de archivos sin ACL,
// permisos raros), se registra y se sigue; el archivo ya está escrito y
// DPAPI sigue protegiendo frente a copia a otra máquina. Nunca se concede
// acceso a Usuarios/Autenticados ni se quita SYSTEM/Administradores, así
// que el servicio y un administrador siempre pueden recuperar el archivo.

using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenHotspot.Core;

internal static class RestrictedFileSecurity
{
    /// <summary>
    /// Escribe <paramref name="contents"/> en <paramref name="path"/> de
    /// forma atómica (temporal en la misma carpeta + reemplazo) aplicando la
    /// ACL restrictiva antes del reemplazo, para que el archivo final nunca
    /// exista con la ACL permisiva por defecto. Lanza IOException/
    /// UnauthorizedAccessException si no puede escribir.
    /// </summary>
    public static void WriteAllTextRestricted(string path, string contents, HotspotLogger? log = null)
    {
        string directory = Path.GetDirectoryName(path) ?? ".";
        Directory.CreateDirectory(directory);

        // Usuarios con acceso en el archivo actual, para preservarlos.
        List<SecurityIdentifier> preserved = ReadExplicitUserSids(path);

        string tempPath = Path.Combine(
            directory, $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, contents);
            TryApplyAcl(tempPath, preserved, log);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Temporal residual inofensivo; el próximo guardado lo pisa.
            }
        }
    }

    private static List<SecurityIdentifier> ReadExplicitUserSids(string path)
    {
        var sids = new List<SecurityIdentifier>();
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
            return sids;

        try
        {
            FileSecurity security = new FileInfo(path).GetAccessControl();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(
                         includeExplicit: true, includeInherited: false,
                         typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow
                    && rule.IdentityReference is SecurityIdentifier sid
                    && !IsWellKnownPrivileged(sid))
                {
                    sids.Add(sid);
                }
            }
        }
        catch
        {
            // Sin permiso para leer la ACL: se aplica la restrictiva base.
        }
        return sids;
    }

    private static void TryApplyAcl(
        string path, List<SecurityIdentifier> preservedUserSids, HotspotLogger? log)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var security = new FileSecurity();
            // Sin herencia: fuera el acceso por defecto de %ProgramData%.
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            AddFullControl(security, WellKnownSidType.LocalSystemSid);
            AddFullControl(security, WellKnownSidType.BuiltinAdministratorsSid);

            var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SecurityIdentifier sid in preservedUserSids)
            {
                if (granted.Add(sid.Value))
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        sid, FileSystemRights.FullControl, AccessControlType.Allow));
                }
            }

            // El usuario que escribe ahora (app/CLI de Leo; si es el
            // servicio, SYSTEM, ya concedido arriba).
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is { } current
                && !IsWellKnownPrivileged(current)
                && granted.Add(current.Value))
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    current, FileSystemRights.FullControl, AccessControlType.Allow));
            }

            new FileInfo(path).SetAccessControl(security);
        }
        catch (Exception ex)
        {
            log?.Warn(
                $"No se pudo restringir la ACL de {Path.GetFileName(path)}: " +
                $"{ex.GetType().Name}: {ex.Message} El archivo queda con la ACL " +
                "por defecto de la carpeta; la clave sigue protegida con DPAPI.");
        }
    }

    private static void AddFullControl(FileSecurity security, WellKnownSidType type)
    {
        var sid = new SecurityIdentifier(type, null);
        security.AddAccessRule(new FileSystemAccessRule(
            sid, FileSystemRights.FullControl, AccessControlType.Allow));
    }

    private static bool IsWellKnownPrivileged(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
        || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
}

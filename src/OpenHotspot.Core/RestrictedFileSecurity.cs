// ACL restrictiva para archivos sensibles en %ProgramData%\OpenHotspot
// (settings.json con la clave DPAPI, clients.json, estado de red propia,
// logs, runtime-state, stop-request, owner-sid).
//
// Fase 2 de la auditoria 2026-12-28 (A-04, A-05, M-02, M-04). Antes:
//  - el temporal se creaba con la ACL heredada de %ProgramData% (legible
//    por cualquier usuario local) y solo despues se restringia: ventana
//    en la que el blob DPAPI era legible/descifrable por otros;
//  - si aplicar la ACL fallaba se seguia adelante (fail-open);
//  - se preservaba cualquier SID explicito anterior, incluidos grupos
//    amplios como Everyone/Authenticated Users si el archivo los traia.
// Ahora:
//  - el temporal se crea ya con la DACL restrictiva puesta (FileStream
//    con FileSecurity), sin ventana heredada;
//  - si la ACL no se puede aplicar/verificar en Windows, la escritura
//    FALLA y no se reemplaza el archivo (fail-closed);
//  - solo se preservan cuentas de usuario concretas
//    (SecurityPolicy.IsPreservableUserSid), nunca grupos amplios;
//  - la carpeta base y la de logs reciben DACL protegida propia
//    (SYSTEM + Administradores + usuario propietario concreto) y se
//    rechaza operar si la ruta es un reparse point (junction/symlink
//    plantado por otro usuario apuntando fuera).
//
// Quien recibe acceso: SYSTEM, Administradores y, salvo que el llamante
// pida lo contrario (estado de red propia), el usuario concreto que
// escribe y los usuarios concretos que ya tuvieran acceso. Asi la app/CLI
// de Leo sin elevar sigue leyendo sus ajustes y el servicio SYSTEM no le
// quita el acceso al reescribirlos, pero ningun otro usuario local entra.

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace OpenHotspot.Core;

internal static class RestrictedFileSecurity
{
    /// <summary>
    /// Escribe <paramref name="contents"/> de forma atomica (temporal en
    /// la misma carpeta creado ya con DACL restrictiva + reemplazo).
    /// En Windows, si la ACL no se puede aplicar, lanza y el archivo
    /// destino queda como estaba. Fuera de Windows (tests) escribe tal
    /// cual.
    /// </summary>
    public static void WriteAllTextRestricted(
        string path, string contents, HotspotLogger? log = null,
        bool grantCurrentUser = true)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        EnsureRestrictedDirectory(directory, grantCurrentUser, log);
        RejectReparsePoint(path);

        List<SecurityIdentifier> preserved = ReadExplicitUserSids(path);
        string tempPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(contents);
            using (FileStream stream = CreateRestrictedFile(
                       tempPath, preserved, grantCurrentUser))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            // Verificar antes del reemplazo: si la DACL no quedo como se
            // pidio (o trae un grupo amplio), no se publica el archivo.
            VerifyRestrictedAcl(tempPath);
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
                // Temporal residual con ACL restrictiva; inofensivo.
            }
        }
    }

    /// <summary>
    /// Copia un archivo a destino creado ya con DACL restrictiva (copias
    /// .bak de settings.json). Poda las copias antiguas del mismo origen
    /// dejando como mucho <paramref name="keepNewest"/>.
    /// </summary>
    public static void CopyRestricted(
        string sourcePath, string destinationPath, HotspotLogger? log = null,
        int keepNewest = 3)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(destinationPath))!;
        EnsureRestrictedDirectory(directory, grantCurrentUser: true, log);
        RejectReparsePoint(destinationPath);
        List<SecurityIdentifier> preserved = ReadExplicitUserSids(sourcePath);
        using (FileStream destination = CreateRestrictedFile(
                   destinationPath, preserved, grantCurrentUser: true))
        using (FileStream source = new(
                   sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            source.CopyTo(destination);
            destination.Flush(flushToDisk: true);
        }
        VerifyRestrictedAcl(destinationPath);

        // Poda: sin esto cada arranque con settings corrupto dejaba una
        // copia nueva para siempre (M-01).
        try
        {
            string prefix = Path.GetFileName(sourcePath) + ".bak-";
            var backups = new DirectoryInfo(directory)
                .EnumerateFiles(prefix + "*")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(Math.Max(keepNewest, 0))
                .ToList();
            foreach (FileInfo old in backups)
            {
                try { old.Delete(); } catch { /* best-effort */ }
            }
        }
        catch
        {
            // La poda nunca debe tumbar la copia recien hecha.
        }
    }

    /// <summary>
    /// Crea la carpeta si falta y le pone DACL protegida (sin herencia de
    /// %ProgramData%): SYSTEM + Administradores + usuarios concretos ya
    /// presentes y, si se pide, el usuario actual concreto. Si la carpeta
    /// es un reparse point, lanza: no se escribe a traves de un junction
    /// plantado por otro usuario. Si la DACL no se puede aplicar en
    /// Windows, lanza (fail-closed) salvo que ya sea restrictiva.
    /// </summary>
    public static void EnsureRestrictedDirectory(
        string directory, bool grantCurrentUser = true, HotspotLogger? log = null,
        IEnumerable<string>? extraUserSids = null)
    {
        Directory.CreateDirectory(directory);
        RejectReparsePoint(directory);
        if (!OperatingSystem.IsWindows())
            return;

        List<SecurityIdentifier> preserved = ReadExplicitUserSids(directory);
        var security = BuildDirectorySecurity(preserved, grantCurrentUser, extraUserSids);
        try
        {
            new DirectoryInfo(directory).SetAccessControl(security);
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or IOException
                or InvalidOperationException or PlatformNotSupportedException)
        {
            // Puede ser que la carpeta la creara el servicio (SYSTEM) y el
            // usuario actual no pueda cambiar su DACL, pero ya sea
            // restrictiva y le deje escribir: eso vale. Si trae grupos
            // amplios o no se puede ni leer, fail-closed.
            if (HasOnlyRestrictedAccess(directory))
            {
                log?.Warn(
                    $"No se pudo reaplicar la ACL de {directory} " +
                    $"({ex.GetType().Name}), pero ya era restrictiva; se sigue.");
                return;
            }
            throw new IOException(
                $"No se pudo restringir la ACL de la carpeta {directory} y " +
                "no consta que ya fuera restrictiva. Por seguridad no se " +
                "escribe ahi. Revisa el propietario y los permisos de la " +
                "carpeta (deben ser solo SYSTEM, Administradores y tu " +
                "usuario).", ex);
        }
    }

    /// <summary>
    /// SID de usuario concreto con acceso explicito a un archivo/carpeta
    /// (para descubrir al propietario registrado en settings.json).
    /// </summary>
    public static IReadOnlyList<string> ReadExplicitUserSidValues(string path) =>
        ReadExplicitUserSids(path).Select(sid => sid.Value).ToList();

    /// <summary>
    /// Aplica la DACL restrictiva a un archivo ya existente (logs creados
    /// por append). Fail-closed igual que la escritura restringida.
    /// </summary>
    public static void ApplyRestrictedAclToExistingFile(
        string path, HotspotLogger? log = null)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
            return;
        RejectReparsePoint(path);
        List<SecurityIdentifier> preserved = ReadExplicitUserSids(path);
        FileSecurity security = BuildFileSecurity(preserved, grantCurrentUser: true);
        new FileInfo(path).SetAccessControl(security);
        VerifyRestrictedAcl(path);
    }

    private static FileStream CreateRestrictedFile(
        string path, List<SecurityIdentifier> preserved, bool grantCurrentUser)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FileStream(
                path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        // El propietario registrado siempre conserva acceso a sus datos
        // aunque el archivo lo cree primero el servicio SYSTEM.
        IEnumerable<string>? owners = grantCurrentUser
            ? OwnerSidStore.ReadOwnerSids()
            : null;
        FileSecurity security = BuildFileSecurity(
            preserved, grantCurrentUser, owners);
        // CreateFileW con SECURITY_ATTRIBUTES: el archivo nace con la
        // DACL puesta, sin ventana con la ACL heredada de la carpeta.
        // (FileStreamAcl.Create exigiria un paquete NuGet; el proyecto
        // no usa paquetes externos.)
        byte[] descriptor = security.GetSecurityDescriptorBinaryForm();
        IntPtr descriptorPtr = Marshal.AllocHGlobal(descriptor.Length);
        try
        {
            Marshal.Copy(descriptor, 0, descriptorPtr, descriptor.Length);
            var attributes = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = descriptorPtr,
                InheritHandle = false,
            };
            const uint genericWrite = 0x40000000;
            const uint createNew = 1;
            Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFile(
                path, genericWrite, 0, ref attributes, createNew, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new IOException(
                    $"No se pudo crear {Path.GetFileName(path)} con ACL " +
                    $"restrictiva (error Win32 {error}). No se escribe " +
                    "sin la DACL puesta.");
            }
            return new FileStream(handle, FileAccess.Write);
        }
        finally
        {
            Marshal.FreeHGlobal(descriptorPtr);
        }
    }

    private static FileSecurity BuildFileSecurity(
        List<SecurityIdentifier> preserved, bool grantCurrentUser,
        IEnumerable<string>? extraUserSids = null)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        AddFullControl(security, WellKnownSidType.LocalSystemSid);
        AddFullControl(security, WellKnownSidType.BuiltinAdministratorsSid);
        foreach (SecurityIdentifier sid in GrantableSids(
                     preserved, grantCurrentUser, extraUserSids))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, AccessControlType.Allow));
        }
        return security;
    }

    private static DirectorySecurity BuildDirectorySecurity(
        List<SecurityIdentifier> preserved, bool grantCurrentUser,
        IEnumerable<string>? extraUserSids = null)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit =
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None,
            AccessControlType.Allow));
        foreach (SecurityIdentifier sid in GrantableSids(preserved, grantCurrentUser, extraUserSids))
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl, inherit,
                PropagationFlags.None, AccessControlType.Allow));
        }
        return security;
    }

    private static IEnumerable<SecurityIdentifier> GrantableSids(
        List<SecurityIdentifier> preserved, bool grantCurrentUser,
        IEnumerable<string>? extraUserSids = null)
    {
        var granted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string extra in extraUserSids ?? Array.Empty<string>())
        {
            if (SecurityPolicy.IsPreservableUserSid(extra)
                && granted.Add(extra.Trim()))
            {
                SecurityIdentifier? parsed = null;
                try { parsed = new SecurityIdentifier(extra.Trim()); }
                catch { /* SID ilegible: se ignora */ }
                if (parsed is not null)
                    yield return parsed;
            }
        }
        foreach (SecurityIdentifier sid in preserved)
        {
            if (SecurityPolicy.IsPreservableUserSid(sid.Value)
                && granted.Add(sid.Value))
            {
                yield return sid;
            }
        }

        if (!grantCurrentUser || !OperatingSystem.IsWindows())
            yield break;

        SecurityIdentifier? current = null;
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            current = identity.User;
        }
        catch
        {
            // Sin identidad legible: quedan SYSTEM/Administradores.
        }
        if (current is not null
            && SecurityPolicy.IsPreservableUserSid(current.Value)
            && granted.Add(current.Value))
        {
            yield return current;
        }
    }

    private static List<SecurityIdentifier> ReadExplicitUserSids(string path)
    {
        var sids = new List<SecurityIdentifier>();
        if (!OperatingSystem.IsWindows())
            return sids;
        bool isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path))
            return sids;

        try
        {
            AuthorizationRuleCollection rules = isDirectory
                ? new DirectoryInfo(path).GetAccessControl()
                    .GetAccessRules(true, false, typeof(SecurityIdentifier))
                : new FileInfo(path).GetAccessControl()
                    .GetAccessRules(true, false, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType == AccessControlType.Allow
                    && rule.IdentityReference is SecurityIdentifier sid
                    && SecurityPolicy.IsPreservableUserSid(sid.Value)
                    && sids.All(s => s.Value != sid.Value))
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

    /// <summary>
    /// True si la DACL explicita+heredada solo concede a SYSTEM,
    /// Administradores o usuarios concretos (sin grupos amplios).
    /// </summary>
    private static bool HasOnlyRestrictedAccess(string path)
    {
        try
        {
            bool isDirectory = Directory.Exists(path);
            AuthorizationRuleCollection rules = isDirectory
                ? new DirectoryInfo(path).GetAccessControl()
                    .GetAccessRules(true, true, typeof(SecurityIdentifier))
                : new FileInfo(path).GetAccessControl()
                    .GetAccessRules(true, true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                    continue;
                if (rule.IdentityReference is not SecurityIdentifier sid)
                    return false;
                if (sid.IsWellKnown(WellKnownSidType.LocalSystemSid)
                    || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                    || SecurityPolicy.IsPreservableUserSid(sid.Value))
                {
                    continue;
                }
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void VerifyRestrictedAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
            return;
        if (!HasOnlyRestrictedAccess(path))
        {
            throw new IOException(
                $"La ACL de {Path.GetFileName(path)} no quedo restrictiva " +
                "(concede acceso a un grupo amplio). Por seguridad no se " +
                "publica el archivo.");
        }
    }

    private static void RejectReparsePoint(string path)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException(
                    $"La ruta {path} es un enlace/junction (reparse point) y " +
                    "Open Hotspot no escribe a traves de enlaces en su " +
                    "carpeta de datos. Quita el enlace y deja una carpeta/" +
                    "archivo real.");
            }
        }
        catch (FileNotFoundException)
        {
            // Aun no existe: nada que rechazar.
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    // OJO: el export real es CreateFileW; sin EntryPoint y con
    // ExactSpelling=true se buscaria "CreateFile" y lanzaria
    // EntryPointNotFoundException (mismo bug que CreateNamedPipe,
    // regresion fase 2, 2026-12-28).
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW",
        SetLastError = true, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode,
        ref SecurityAttributes securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    private static void AddFullControl(FileSecurity security, WellKnownSidType type)
    {
        var sid = new SecurityIdentifier(type, null);
        security.AddAccessRule(new FileSystemAccessRule(
            sid, FileSystemRights.FullControl, AccessControlType.Allow));
    }
}

// Sustitutos minimos de las piezas de OpenHotspot.Core que dependen de
// Windows y que las fuentes DHCP enlazadas referencian. Solo para que
// los tests compilen y corran en net10.0 pelado (Windows y Linux); el
// comportamiento probado no depende de ellos.

using System.Net;

namespace OpenHotspot.Core;

/// <summary>
/// Solo el helper puro que HotspotValidation usa; el resto de
/// Diagnostics.cs es WMI/registro de Windows.
/// </summary>
internal static class Diagnostics
{
    public static bool InSameSlash24(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes();
        byte[] y = b.GetAddressBytes();
        return x.Length == 4 && y.Length == 4
               && x[0] == y[0] && x[1] == y[1] && x[2] == y[2];
    }
}

/// <summary>
/// En produccion escribe con ACL restrictiva (solo SYSTEM/administradores);
/// en tests basta escribir el archivo tal cual.
/// </summary>
public static class RestrictedFileSecurity
{
    public static void WriteAllTextRestricted(
        string path, string contents, HotspotLogger? log = null,
        bool grantCurrentUser = true)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, contents);
    }

    public static void CopyRestricted(
        string sourcePath, string destinationPath, HotspotLogger? log = null,
        int keepNewest = 3) =>
        File.Copy(sourcePath, destinationPath, overwrite: true);

    public static void EnsureRestrictedDirectory(
        string directory, bool grantCurrentUser = true,
        HotspotLogger? log = null, IEnumerable<string>? extraUserSids = null) =>
        Directory.CreateDirectory(directory);

    public static void ApplyRestrictedAclToExistingFile(
        string path, HotspotLogger? log = null)
    {
    }

    public static IReadOnlyList<string> ReadExplicitUserSidValues(string path) =>
        Array.Empty<string>();
}

/// <summary>
/// Doble de DPAPI para tests en Linux: "protege" con base64 reversible.
/// FailForTests simula que DPAPI no puede proteger (M-01 fail-closed).
/// </summary>
internal static class DpapiProtector
{
    public static bool FailForTests { get; set; }

    public static bool TryProtect(string plaintext, out string? base64Blob)
    {
        if (FailForTests)
        {
            base64Blob = null;
            return false;
        }
        base64Blob = Convert.ToBase64String(
            System.Text.Encoding.UTF8.GetBytes("test:" + plaintext));
        return true;
    }

    public static bool TryUnprotect(string base64Blob, out string? plaintext)
    {
        plaintext = null;
        if (FailForTests)
            return false;
        try
        {
            string decoded = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(base64Blob));
            if (!decoded.StartsWith("test:", StringComparison.Ordinal))
                return false;
            plaintext = decoded[5..];
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

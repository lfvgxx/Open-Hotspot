// Sustitutos minimos de las piezas de OpenHotspot.Core que dependen de
// Windows y que las fuentes DHCP enlazadas referencian. Solo para que
// los tests compilen y corran en net10.0 pelado (Windows y Linux); el
// comportamiento probado no depende de ellos.

namespace OpenHotspot.Core;

/// <summary>Misma forma que la de Models.cs (codigo estable + mensaje).</summary>
public sealed class HotspotException : Exception
{
    public string Code { get; }

    public HotspotException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}

/// <summary>Misma forma que la de Models.cs (foto serializable de una concesion).</summary>
public sealed record DhcpLeaseSnapshot(
    string MacAddress,
    string IpAddress,
    string? Hostname,
    DateTimeOffset GrantedAt,
    DateTimeOffset ExpiresAt,
    bool IsReservation);

/// <summary>
/// En produccion escribe con ACL restrictiva (solo SYSTEM/administradores);
/// en tests basta escribir el archivo tal cual.
/// </summary>
public static class RestrictedFileSecurity
{
    public static void WriteAllTextRestricted(
        string path, string contents, HotspotLogger? log = null)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(path, contents);
    }
}

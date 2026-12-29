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

/// <summary>Misma forma que la de DnsServer.cs (Models.cs la referencia).</summary>
public enum DnsBlockResponseMode
{
    NxDomain,
    ZeroAddress,
}

/// <summary>Misma forma que la de DnsServer.cs (Models.cs la referencia).</summary>
public sealed record DnsServerStatistics(
    long Queries,
    long Blocked,
    long CacheHits,
    long NegativeCacheHits,
    long Forwarded,
    long UpstreamAttempts,
    long StaticHostAnswers,
    long ServFail,
    long Errors,
    long Malformed,
    long Dropped,
    long TcpQueries);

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

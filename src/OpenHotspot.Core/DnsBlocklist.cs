// Lista de bloqueo DNS (formato hosts) y utilidades de nombres de dominio.
//
// Formato aceptado, una entrada por línea:
//   0.0.0.0 ads.ejemplo.test        (estilo hosts de bloqueo)
//   127.0.0.1 tracker.ejemplo.test  (ídem, variante clásica)
//   ::1 ads.ejemplo.test            (ídem, IPv6)
//   ads.ejemplo.test                (dominio a secas)
//   *.ads.ejemplo.test              (el *. inicial se ignora)
// Comentarios con # o ; (línea entera o tras la entrada). Las líneas con
// una IP que no sea de bloqueo (p. ej. "192.168.1.10 mi-pc") se ignoran:
// son entradas hosts reales, no bloqueos, y bloquearlas sería un error.
//
// Semántica: bloquear un dominio bloquea también todos sus subdominios
// (ads.ejemplo.test bloquea x.y.ads.ejemplo.test). La comprobación sube
// por los sufijos del nombre consultado, O(nº de etiquetas), sin recorrer
// la lista: vale para listas grandes (cientos de miles de dominios).
//
// Inmutable tras la carga: DnsServer recarga creando una instancia nueva y
// intercambiando la referencia, así las consultas en curso nunca ven una
// lista a medio cargar y un error de recarga conserva la anterior.

using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace OpenHotspot.Core;

/// <summary>
/// Conjunto inmutable de dominios bloqueados con coincidencia por sufijo
/// (dominio y subdominios). Ver cabecera del archivo para el formato.
/// </summary>
public sealed class DnsBlocklist
{
    /// <summary>
    /// Tope de dominios cargados. Una lista mayor casi seguro es un error
    /// (archivo equivocado) y no debe agotar la memoria del servicio.
    /// </summary>
    public const int MaxDomains = 2_000_000;

    /// <summary>Tope de tamaño de archivo leído (64 MiB).</summary>
    public const long MaxFileBytes = 64L * 1024 * 1024;

    private readonly HashSet<string> _domains;

    private DnsBlocklist(HashSet<string> domains) => _domains = domains;

    /// <summary>Lista vacía (sin bloqueo efectivo).</summary>
    public static DnsBlocklist Empty { get; } =
        new(new HashSet<string>(StringComparer.Ordinal));

    /// <summary>Número de dominios bloqueados (sin contar subdominios).</summary>
    public int Count => _domains.Count;

    /// <summary>
    /// True si <paramref name="domain"/> o alguno de sus dominios padre
    /// está en la lista. Insensible a mayúsculas y al punto final.
    /// </summary>
    public bool IsBlocked(string domain)
    {
        if (_domains.Count == 0 || string.IsNullOrWhiteSpace(domain))
            return false;

        string name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        while (name.Length > 0)
        {
            if (_domains.Contains(name))
                return true;

            int dot = name.IndexOf('.');
            if (dot < 0)
                return false;
            name = name[(dot + 1)..];
        }

        return false;
    }

    /// <summary>
    /// Construye la lista desde líneas en formato hosts/dominio.
    /// <paramref name="skippedLines"/> cuenta líneas con contenido que no
    /// se pudieron aprovechar (dominio inválido, IP no de bloqueo, etc.),
    /// para poder avisar en el log si el archivo no es lo que se esperaba.
    /// </summary>
    public static DnsBlocklist Parse(
        IEnumerable<string> lines, out int skippedLines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var domains = new HashSet<string>(StringComparer.Ordinal);
        skippedLines = 0;

        foreach (string rawLine in lines)
        {
            if (domains.Count >= MaxDomains)
                break;

            string line = StripComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            string[] tokens = line.Split(
                (char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                continue;

            if (IPAddress.TryParse(tokens[0], out IPAddress? address))
            {
                // Línea hosts: solo bloquea si la IP es de descarte.
                if (!IsDiscardAddress(address) || tokens.Length < 2)
                {
                    skippedLines++;
                    continue;
                }

                bool any = false;
                for (int i = 1; i < tokens.Length; i++)
                    any |= TryAdd(domains, tokens[i]);
                if (!any)
                    skippedLines++;
            }
            else
            {
                // Dominio a secas (tokens extra se ignoran: hay listas que
                // añaden categorías tras el dominio).
                if (!TryAdd(domains, tokens[0]))
                    skippedLines++;
            }
        }

        return new DnsBlocklist(domains);
    }

    /// <summary>
    /// Carga la lista desde <paramref name="path"/>. Devuelve false y un
    /// mensaje accionable en <paramref name="error"/> si el archivo no
    /// existe, es demasiado grande o no se puede leer; nunca lanza por
    /// problemas del archivo (el llamante decide si sigue sin bloqueo o
    /// conserva la lista anterior).
    /// </summary>
    public static bool TryLoad(
        string path, out DnsBlocklist blocklist, out string? error)
    {
        blocklist = Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "La ruta de la lista de bloqueo DNS está vacía.";
            return false;
        }

        try
        {
            // A-06: el servicio corre como SYSTEM. Una ruta local con un
            // junction a \\atacante\share le haria conectar por SMB con
            // la cuenta de maquina (fuga Net-NTLM) aunque el texto de la
            // ruta pareciera local. Se rechaza cualquier componente
            // reparse, unidad de red y destino final UNC/dispositivo, y
            // se lee del handle ya abierto (no reabrir por ruta).
            if (PathHasReparseComponent(path))
            {
                error =
                    $"La lista de bloqueo DNS \"{path}\" pasa por un " +
                    "enlace/junction y no se carga: podria apuntar a una " +
                    "ruta de red. Apunta directamente al archivo local real.";
                return false;
            }

            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxFileBytes)
            {
                error =
                    $"La lista de bloqueo DNS \"{path}\" ocupa " +
                    $"{stream.Length / (1024 * 1024)} MiB y supera el máximo " +
                    $"de {MaxFileBytes / (1024 * 1024)} MiB; no se carga. " +
                    "Revisa que sea el archivo correcto.";
                return false;
            }
            if (!IsSafeLocalFinalPath(stream, path, out string? unsafeReason))
            {
                error =
                    $"La lista de bloqueo DNS \"{path}\" no se carga: " +
                    unsafeReason;
                return false;
            }

            using var reader = new StreamReader(stream);
            var lines = new List<string>();
            while (reader.ReadLine() is { } line)
                lines.Add(line);
            blocklist = Parse(lines, out int skipped);
            if (blocklist.Count == 0)
            {
                error =
                    $"La lista de bloqueo DNS \"{path}\" no contiene ningún " +
                    $"dominio válido ({skipped} líneas descartadas). " +
                    "Formato esperado: \"0.0.0.0 dominio\" o \"dominio\", " +
                    "una entrada por línea.";
                blocklist = Empty;
                return false;
            }

            if (skipped > 0)
            {
                // No es error: se carga lo válido y se avisa de lo demás.
                error =
                    $"Lista de bloqueo DNS \"{path}\": {blocklist.Count} " +
                    $"dominios cargados, {skipped} líneas descartadas " +
                    "(inválidas o con IP que no es de bloqueo).";
            }

            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
        {
            error =
                $"No se pudo leer la lista de bloqueo DNS \"{path}\": " +
                $"{ex.GetType().Name}: {ex.Message} Revisa que el archivo " +
                "exista y que el servicio pueda leerlo.";
            blocklist = Empty;
            return false;
        }
    }


    /// <summary>
    /// True si algun componente existente de la ruta (carpetas o el
    /// propio archivo) es un reparse point: junction o symlink. Un
    /// usuario estandar puede crear junctions sin elevar, asi que una
    /// ruta "local" puede redirigir a un UNC ajeno (A-06).
    /// </summary>
    internal static bool PathHasReparseComponent(string path)
    {
        try
        {
            string full = Path.GetFullPath(path.Trim());
            string? current = Path.GetPathRoot(full);
            if (current is null)
                return true;
            string rest = full[current.Length..];
            foreach (string part in rest.Split(
                         Path.DirectorySeparatorChar,
                         Path.AltDirectorySeparatorChar))
            {
                if (part.Length == 0)
                    continue;
                current = Path.Combine(current, part);
                if (!File.Exists(current) && !Directory.Exists(current))
                    return false; // no existe: TryLoad dara el error de siempre
                if ((File.GetAttributes(current)
                     & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return true; // ante la duda, no cargar
        }
    }

    /// <summary>
    /// Destino real del handle abierto: debe ser un archivo en una
    /// unidad local fija/extraible, nunca UNC (\\?\UNC\...), dispositivo
    /// (\\.\...) ni unidad de red mapeada.
    /// </summary>
    private static bool IsSafeLocalFinalPath(
        FileStream stream, string requestedPath, out string? reason)
    {
        reason = null;
        if (!OperatingSystem.IsWindows())
            return true;

        var buffer = new StringBuilder(1024);
        uint length = GetFinalPathNameByHandle(
            stream.SafeFileHandle.DangerousGetHandle(),
            buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity)
        {
            reason = "no se pudo verificar el destino real del archivo.";
            return false;
        }
        string final = buffer.ToString();
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
            || final.StartsWith(@"\\.\", StringComparison.Ordinal)
            || final.StartsWith(@"\\\\", StringComparison.Ordinal))
        {
            reason = "el destino real es una ruta de red o dispositivo.";
            return false;
        }
        string local = final.StartsWith(@"\\?\", StringComparison.Ordinal)
            ? final[4..]
            : final;
        string? root = Path.GetPathRoot(local);
        if (root is null || root.Length < 2 || root[1] != ':')
        {
            reason = "el destino real no esta en una unidad local.";
            return false;
        }
        try
        {
            var drive = new DriveInfo(root);
            if (drive.DriveType == DriveType.Network)
            {
                reason = "el destino real esta en una unidad de red.";
                return false;
            }
        }
        catch
        {
            reason = "no se pudo verificar el tipo de unidad del destino.";
            return false;
        }
        _ = requestedPath;
        return true;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW",
        SetLastError = true, CharSet = CharSet.Unicode,
        ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandle(
        IntPtr file, StringBuilder filePath, uint filePathLength, uint flags);

    private static bool TryAdd(HashSet<string> domains, string candidate)
    {
        string? normalized = DnsName.Normalize(candidate);
        if (normalized is null || IsNeverBlock(normalized))
            return false;

        domains.Add(normalized);
        return true;
    }

    private static string StripComment(string line)
    {
        // # y ; inician comentario si van al principio o tras un espacio;
        // dentro de un token no aparecen en dominios válidos.
        for (int i = 0; i < line.Length; i++)
        {
            if ((line[i] == '#' || line[i] == ';')
                && (i == 0 || char.IsWhiteSpace(line[i - 1])))
            {
                return line[..i];
            }
        }

        return line;
    }

    private static bool IsDiscardAddress(IPAddress address)
    {
        if (address.Equals(IPAddress.Any)          // 0.0.0.0
            || address.Equals(IPAddress.Loopback)  // 127.0.0.1
            || address.Equals(IPAddress.IPv6Any)   // ::
            || address.Equals(IPAddress.IPv6Loopback)) // ::1
        {
            return true;
        }

        // Rango 127.0.0.0/8 completo: hay listas que usan 127.0.0.2 etc.
        return address.AddressFamily == AddressFamily.InterNetwork
               && address.GetAddressBytes()[0] == 127;
    }

    /// <summary>
    /// Nombres que jamás se bloquean aunque vengan en la lista: romperían
    /// la resolución local de los clientes (las listas hosts clásicas los
    /// incluyen como entradas normales).
    /// </summary>
    private static bool IsNeverBlock(string domain) =>
        domain is "localhost" or "broadcasthost" or "localdomain"
            or "ip6-localhost" or "ip6-loopback" or "ip6-localnet"
            or "ip6-mcastprefix" or "ip6-allnodes" or "ip6-allrouters"
            or "ip6-allhosts";
}

/// <summary>
/// Normalización y validación de nombres de dominio compartida por la
/// lista de bloqueo, los hosts estáticos y el parser de consultas.
/// Solo ASCII: los clientes envían IDN ya en punycode (xn--...).
/// </summary>
internal static class DnsName
{
    /// <summary>
    /// Deja el nombre en minúsculas, sin punto final ni "*." inicial.
    /// Null si no es un dominio válido (etiquetas LDH con guión bajo
    /// permitido para nombres tipo _dmarc, longitud total ≤ 253).
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string name = raw.Trim().TrimEnd('.');
        if (name.StartsWith("*.", StringComparison.Ordinal))
            name = name[2..];
        name = name.ToLowerInvariant();

        return IsValid(name) ? name : null;
    }

    public static bool IsValid(string name)
    {
        if (name.Length is 0 or > 253)
            return false;

        // Una IP no es un dominio bloqueable ni un host estático.
        if (IPAddress.TryParse(name, out _))
            return false;

        foreach (string label in name.Split('.'))
        {
            if (label.Length is 0 or > 63)
                return false;
            if (label[0] == '-' || label[^1] == '-')
                return false;

            foreach (char c in label)
            {
                bool ok = c is >= 'a' and <= 'z'
                    or >= '0' and <= '9'
                    or '-' or '_';
                if (!ok)
                    return false;
            }
        }

        return true;
    }
}

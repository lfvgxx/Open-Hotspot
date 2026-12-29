// Descubrimiento automático del nombre de host de un cliente del hotspot.
//
// Por qué hace falta: los clientes se detectan por la tabla ARP (MAC/IP) y
// Windows ICS no expone las concesiones DHCP ni los nombres que los
// dispositivos anuncian al pedir IP, así que sin esto la lista solo puede
// mostrar fabricante/MAC salvo renombrado manual.
//
// Métodos, en orden de preferencia del resultado (se lanzan en paralelo con
// timeouts cortos y gana el de mayor prioridad que responda):
//   1. mDNS inverso (PTR a 224.0.0.251:5353 con bit QU): nombre amistoso
//      de Apple y de algunos Android/Windows modernos ("iPhone de Leo").
//   2. NetBIOS NBSTAT (UDP 137 unicast al cliente): nombre de equipo de
//      clientes Windows y Android que aún responden NetBIOS.
//   3. LLMNR inverso (PTR a 224.0.0.252:5355): clientes Windows con
//      NetBIOS desactivado.
//   4. DNS inverso (Dns.GetHostEntryAsync): por si el DNS de ICS o el
//      resolver de Windows conoce un PTR para esa IP privada. Es el menos
//      probable, pero es gratis.
//
// Todo es best-effort y defensivo: cualquier fallo devuelve null y el
// cliente queda como estaba (fabricante/MAC o nombre manual). Ningún
// método bloquea: cada uno tiene su timeout (~1,5 s) y el llamante
// (ClientTracker) lo ejecuta en segundo plano con reintentos espaciados.
//
// Sin dependencias de Windows: solo BCL de red, para poder verificar el
// parseo de paquetes con un arnés en cualquier sistema.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenHotspot.Core;

internal static class ClientNameResolver
{
    private static readonly TimeSpan MethodTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>Resultado de una resolución: nombre limpio y método que lo dio.</summary>
    internal sealed record Result(string Name, string Method);

    /// <summary>
    /// Intenta descubrir el nombre de host de <paramref name="ipAddress"/>.
    /// <paramref name="localAddress"/> es la dirección del hotspot en la
    /// subred de clientes (ScopeAddress de ICS): los multicast se atan a
    /// ella para salir por el adaptador virtual y no por el upstream.
    /// Devuelve null si ningún método responde a tiempo. Nunca lanza.
    /// </summary>
    public static async Task<Result?> ResolveAsync(
        IPAddress ipAddress, IPAddress? localAddress = null)
    {
        Task<Result?>[] attempts =
        {
            TryAsync("mDNS", token => QueryPtrMulticastAsync(
                ipAddress, IPAddress.Parse("224.0.0.251"), 5353,
                unicastResponse: true, localAddress, token)),
            TryAsync("NetBIOS", token => QueryNetBiosAsync(ipAddress, token)),
            TryAsync("LLMNR", token => QueryPtrMulticastAsync(
                ipAddress, IPAddress.Parse("224.0.0.252"), 5355,
                unicastResponse: false, localAddress, token)),
            TryAsync("DNS inverso",
                token => QueryReverseDnsAsync(ipAddress, token)),
        };

        // Esperar a todos: corren en paralelo y cada uno está acotado por
        // MethodTimeout, así que el total también. Ganar por prioridad y no
        // por velocidad evita que un PTR genérico tape el nombre amistoso.
        Result?[] results = await Task.WhenAll(attempts).ConfigureAwait(false);
        return results.FirstOrDefault(r => r is not null);
    }

    private static Task<Result?> TryAsync(
        string method, Func<CancellationToken, Task<string?>> attempt) =>
        TryAsync(method, attempt, MethodTimeout);

    /// <summary>
    /// Un intento con timeout cooperativo (B-11): CTS enlazado por
    /// intento que se pasa al método (socket/DNS lo observan) y
    /// WaitAsync(timeout, token). Antes era WhenAny con un Task.Delay
    /// sin token: la tarea perdedora quedaba abandonada sin cancelar
    /// ni observar (excepciones no observadas y timers vivos). Si aun
    /// así el método ignora el token, la tarea abandonada se observa
    /// en una continuación que traga su excepción y dispone el CTS
    /// cuando por fin termina. Nunca lanza.
    /// </summary>
    internal static async Task<Result?> TryAsync(
        string method, Func<CancellationToken, Task<string?>> attempt,
        TimeSpan timeout)
    {
        var cts = new CancellationTokenSource();
        cts.CancelAfter(timeout);
        Task<string?>? task = null;
        try
        {
            task = attempt(cts.Token);
            string? name = Sanitize(
                await task.WaitAsync(timeout, cts.Token)
                    .ConfigureAwait(false));
            return name is null ? null : new Result(name, method);
        }
        catch (Exception ex) when (
            ex is TimeoutException or OperationCanceledException)
        {
            // Timeout propio: cancelar el intento y observar la tarea
            // abandonada hasta que termine (sin bloquear al llamante).
            try { cts.Cancel(); } catch { /* best-effort */ }
            if (task is not null && !task.IsCompleted)
            {
                _ = task.ContinueWith(
                    static (finished, state) =>
                    {
                        _ = finished.Exception; // observada, no unobserved
                        ((CancellationTokenSource)state!).Dispose();
                    },
                    cts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                cts = null!; // lo dispone la continuación
            }
            return null;
        }
        catch
        {
            // Red caída, ICMP puerto inalcanzable, parseo imposible: el
            // nombre es un extra, jamás un error del hotspot.
            return null;
        }
        finally
        {
            cts?.Dispose();
        }
    }

    // ---- DNS inverso del sistema -------------------------------------------

    private static async Task<string?> QueryReverseDnsAsync(
        IPAddress ipAddress, CancellationToken token)
    {
        IPHostEntry entry = await Dns.GetHostEntryAsync(
                ipAddress.ToString(), AddressFamily.InterNetwork, token)
            .ConfigureAwait(false);
        string host = entry.HostName;

        // Sin PTR, el resolver devuelve la propia IP: eso no es un nombre.
        if (string.IsNullOrWhiteSpace(host)
            || IPAddress.TryParse(host, out _)
            || string.Equals(host, ipAddress.ToString(), StringComparison.Ordinal))
        {
            return null;
        }

        return host;
    }

    // ---- PTR por multicast (mDNS / LLMNR) -----------------------------------

    private static async Task<string?> QueryPtrMulticastAsync(
        IPAddress ipAddress, IPAddress group, int port, bool unicastResponse,
        IPAddress? localAddress, CancellationToken token)
    {
        byte[] query = BuildPtrQuery(ipAddress, unicastResponse);
        using var udp = localAddress is null
            ? new UdpClient(AddressFamily.InterNetwork)
            : new UdpClient(new IPEndPoint(localAddress, 0));
        udp.Client.ReceiveTimeout = (int)MethodTimeout.TotalMilliseconds;

        // Atado a la dirección del hotspot en la subred de clientes, el
        // multicast sale por el adaptador virtual aunque la ruta por
        // defecto sea el upstream (p. ej. USB tethering). La respuesta
        // unicast (bit QU en mDNS, unicast siempre en LLMNR) vuelve a este
        // puerto efímero.
        await udp.SendAsync(query, new IPEndPoint(group, port), token)
            .ConfigureAwait(false);

        while (true)
        {
            UdpReceiveResult received = await udp.ReceiveAsync(token)
                .ConfigureAwait(false);
            string? name = ParsePtrResponse(received.Buffer);
            if (name is not null)
                return name;
            // Respuesta de otro dispositivo/servicio: seguir escuchando
            // hasta que salte el timeout del llamante.
        }
    }

    /// <summary>
    /// Consulta PTR inversa estándar: d.c.b.a.in-addr.arpa. En mDNS se pone
    /// el bit QU (0x8000 en QCLASS) para pedir respuesta unicast y no tener
    /// que unirse al grupo ni pelear por el puerto 5353 con Windows.
    /// </summary>
    internal static byte[] BuildPtrQuery(IPAddress ipAddress, bool unicastResponse)
    {
        byte[] octets = ipAddress.GetAddressBytes();
        string[] labels =
        {
            octets[3].ToString(), octets[2].ToString(),
            octets[1].ToString(), octets[0].ToString(),
            "in-addr", "arpa",
        };

        using var stream = new MemoryStream();
        WriteUInt16(stream, 0);          // ID: 0 en mDNS; LLMNR lo ignora en la práctica
        WriteUInt16(stream, 0);          // Flags: consulta estándar
        WriteUInt16(stream, 1);          // QDCOUNT
        WriteUInt16(stream, 0);          // ANCOUNT
        WriteUInt16(stream, 0);          // NSCOUNT
        WriteUInt16(stream, 0);          // ARCOUNT
        foreach (string label in labels)
        {
            byte[] bytes = Encoding.ASCII.GetBytes(label);
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }
        stream.WriteByte(0);
        WriteUInt16(stream, 12);         // QTYPE = PTR
        WriteUInt16(stream, (ushort)(unicastResponse ? 0x8001 : 0x0001)); // QCLASS IN (+QU)
        return stream.ToArray();
    }

    /// <summary>
    /// Extrae el destino del primer registro PTR de una respuesta DNS/mDNS/
    /// LLMNR. Parseo defensivo con punteros de compresión acotados; null si
    /// el paquete no es una respuesta PTR válida.
    /// </summary>
    internal static string? ParsePtrResponse(byte[] packet)
    {
        if (packet.Length < 12)
            return null;

        int flags = ReadUInt16(packet, 2);
        if ((flags & 0x8000) == 0)
            return null; // No es respuesta.

        int questions = ReadUInt16(packet, 4);
        int answers = ReadUInt16(packet, 6);
        int offset = 12;

        for (int i = 0; i < questions; i++)
        {
            if (!SkipName(packet, ref offset) || offset + 4 > packet.Length)
                return null;
            offset += 4; // QTYPE + QCLASS
        }

        for (int i = 0; i < answers; i++)
        {
            if (!SkipName(packet, ref offset) || offset + 10 > packet.Length)
                return null;
            int type = ReadUInt16(packet, offset);
            int rdLength = ReadUInt16(packet, offset + 8);
            int rdata = offset + 10;
            if (rdata + rdLength > packet.Length)
                return null;

            if (type == 12) // PTR: RDATA es un nombre (posible compresión)
            {
                int nameOffset = rdata;
                string? target = ReadName(packet, ref nameOffset);
                if (target is not null)
                    return target;
            }

            offset = rdata + rdLength;
        }

        return null;
    }

    // ---- NetBIOS NBSTAT ------------------------------------------------------

    private static async Task<string?> QueryNetBiosAsync(
        IPAddress ipAddress, CancellationToken token)
    {
        byte[] query = BuildNbstatQuery();
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.Connect(ipAddress, 137);
        await udp.SendAsync(query, token).ConfigureAwait(false);

        UdpReceiveResult received = await udp.ReceiveAsync(token)
            .ConfigureAwait(false);
        return ParseNbstatResponse(received.Buffer);
    }

    /// <summary>
    /// Consulta NBSTAT (node status) estándar: nombre "*" codificado en
    /// primer nivel NetBIOS (cada nibble + 'A'), QTYPE 0x0021, QCLASS IN.
    /// </summary>
    internal static byte[] BuildNbstatQuery()
    {
        using var stream = new MemoryStream();
        WriteUInt16(stream, 0x4F48);     // ID arbitrario ("OH")
        WriteUInt16(stream, 0);          // Flags
        WriteUInt16(stream, 1);          // QDCOUNT
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);
        WriteUInt16(stream, 0);

        // Nombre NetBIOS de 16 bytes: '*' + 15 espacios, codificado.
        var rawName = new byte[16];
        rawName[0] = (byte)'*';
        for (int i = 1; i < rawName.Length; i++)
            rawName[i] = (byte)' ';

        stream.WriteByte(0x20);          // 32 caracteres codificados
        foreach (byte b in rawName)
        {
            stream.WriteByte((byte)('A' + (b >> 4)));
            stream.WriteByte((byte)('A' + (b & 0x0F)));
        }
        stream.WriteByte(0);
        WriteUInt16(stream, 0x0021);     // QTYPE = NBSTAT
        WriteUInt16(stream, 0x0001);     // QCLASS = IN
        return stream.ToArray();
    }

    /// <summary>
    /// Extrae el nombre de equipo de una respuesta NBSTAT: tabla de nombres
    /// de 18 bytes (15 de nombre + sufijo + 2 de flags). Se prefiere el
    /// nombre único con sufijo 0x00 (workstation); si no, el 0x20 (file
    /// server). Los nombres de grupo (bit 0x8000) y __MSBROWSE__ se
    /// descartan. Null si el paquete no vale.
    /// </summary>
    internal static string? ParseNbstatResponse(byte[] packet)
    {
        if (packet.Length < 12)
            return null;

        int flags = ReadUInt16(packet, 2);
        if ((flags & 0x8000) == 0)
            return null;

        int questions = ReadUInt16(packet, 4);
        int answers = ReadUInt16(packet, 6);
        int offset = 12;

        for (int i = 0; i < questions; i++)
        {
            if (!SkipName(packet, ref offset) || offset + 4 > packet.Length)
                return null;
            offset += 4;
        }

        for (int i = 0; i < answers; i++)
        {
            if (!SkipName(packet, ref offset) || offset + 10 > packet.Length)
                return null;
            int type = ReadUInt16(packet, offset);
            int rdLength = ReadUInt16(packet, offset + 8);
            int rdata = offset + 10;
            if (rdata + rdLength > packet.Length)
                return null;

            if (type == 0x0021 && rdLength >= 1)
            {
                int nameCount = packet[rdata];
                int table = rdata + 1;
                string? fallback = null;

                for (int n = 0; n < nameCount; n++)
                {
                    int entry = table + n * 18;
                    if (entry + 18 > rdata + rdLength)
                        break;

                    string name = Encoding.ASCII
                        .GetString(packet, entry, 15)
                        .TrimEnd(' ', '\0');
                    byte suffix = packet[entry + 15];
                    int nameFlags = ReadUInt16(packet, entry + 16);
                    bool isGroup = (nameFlags & 0x8000) != 0;

                    if (isGroup || name.Length == 0
                        || name.StartsWith("__", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (suffix == 0x00)
                        return name;
                    if (suffix == 0x20)
                        fallback ??= name;
                }

                if (fallback is not null)
                    return fallback;
            }

            offset = rdata + rdLength;
        }

        return null;
    }

    // ---- Limpieza del nombre -------------------------------------------------

    /// <summary>
    /// Deja el nombre listo para mostrar: sin sufijos de dominio locales
    /// (.local/.lan/.home/.home.arpa), sin FQDN (solo la primera etiqueta),
    /// sin caracteres de control, máximo 64 caracteres. Null si no queda
    /// nada aprovechable o si es un genérico que no identifica ("localhost",
    /// una IP, etc.).
    /// </summary>
    internal static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string name = UnescapeDnsName(raw.Trim().TrimEnd('.'));

        string[] localSuffixes = { ".home.arpa", ".local", ".lan", ".home", ".internal" };
        foreach (string suffix in localSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        // FQDN que no era local (p. ej. PTR de un router): quedarse con la
        // primera etiqueta, que es el nombre del equipo. Los nombres con
        // espacios (mDNS amistoso, NetBIOS) no llevan puntos de dominio.
        int dot = name.IndexOf('.');
        if (dot > 0 && !name.Contains(' '))
            name = name[..dot];

        var builder = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (!char.IsControl(c))
                builder.Append(c);
        }
        name = builder.ToString().Trim();

        if (name.Length == 0 || IPAddress.TryParse(name, out _))
            return null;
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("unknown", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return name.Length <= 64 ? name : name[..64].TrimEnd();
    }

    /// <summary>Deshace escapes DNS tipo \032 (espacio) y \. en una etiqueta.</summary>
    private static string UnescapeDnsName(string name)
    {
        if (!name.Contains('\\'))
            return name;

        var builder = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '\\' && i + 1 < name.Length)
            {
                if (i + 3 < name.Length
                    && char.IsDigit(name[i + 1])
                    && char.IsDigit(name[i + 2])
                    && char.IsDigit(name[i + 3]))
                {
                    int code = (name[i + 1] - '0') * 100
                               + (name[i + 2] - '0') * 10
                               + (name[i + 3] - '0');
                    if (code is > 0 and < 256)
                    {
                        builder.Append((char)code);
                        i += 3;
                        continue;
                    }
                }

                builder.Append(name[i + 1]);
                i++;
                continue;
            }

            builder.Append(name[i]);
        }

        return builder.ToString();
    }

    // ---- Utilidades de paquete DNS -------------------------------------------

    private static int ReadUInt16(byte[] packet, int offset) =>
        (packet[offset] << 8) | packet[offset + 1];

    private static void WriteUInt16(Stream stream, ushort value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    /// <summary>Salta un nombre DNS (etiquetas o puntero) en offset.</summary>
    private static bool SkipName(byte[] packet, ref int offset)
    {
        int guard = 0;
        while (true)
        {
            if (offset >= packet.Length || ++guard > 128)
                return false;

            byte length = packet[offset];
            if (length == 0)
            {
                offset++;
                return true;
            }

            if ((length & 0xC0) == 0xC0)
            {
                // Puntero de compresión: 2 bytes y fin del nombre aquí.
                if (offset + 1 >= packet.Length)
                    return false;
                offset += 2;
                return true;
            }

            if ((length & 0xC0) != 0)
                return false;

            offset += 1 + length;
        }
    }

    /// <summary>
    /// Lee un nombre DNS siguiendo punteros de compresión, uniendo etiquetas
    /// con puntos y decodificando UTF-8 (los nombres mDNS amistosos pueden
    /// llevar acentos). Null si el paquete está corrupto.
    /// </summary>
    private static string? ReadName(byte[] packet, ref int offset)
    {
        var labels = new List<string>();
        int jumps = 0;
        int nextOffset = -1;

        while (true)
        {
            if (offset >= packet.Length)
                return null;

            byte length = packet[offset];
            if (length == 0)
            {
                offset++;
                break;
            }

            if ((length & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length || ++jumps > 16)
                    return null;
                int pointer = ((length & 0x3F) << 8) | packet[offset + 1];
                if (nextOffset < 0)
                    nextOffset = offset + 2;
                offset = pointer;
                continue;
            }

            if ((length & 0xC0) != 0 || offset + 1 + length > packet.Length)
                return null;

            labels.Add(Encoding.UTF8.GetString(packet, offset + 1, length));
            offset += 1 + length;
        }

        if (nextOffset >= 0)
            offset = nextOffset;

        return labels.Count == 0 ? null : string.Join(".", labels);
    }
}

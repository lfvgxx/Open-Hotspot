// Codificador QR propio, acotado y sin paquetes NuGet, para el QR de unión
// Wi-Fi ("WIFI:T:WPA;S:<ssid>;P:<clave>;;").
//
// Alcance deliberado:
//  - Modo byte (UTF-8), corrección de errores nivel M, versiones 1-10.
//  - Capacidad máxima: 213 bytes de payload (versión 10-M).
//  - El payload Wi-Fi máximo en ASCII cabe siempre: SSID de 32 caracteres
//    todos escapables (64 bytes) + clave de 63 todos escapables (126) +
//    envoltura (18) = 208 <= 213. Solo un SSID/clave con muchos caracteres
//    multibyte UTF-8 puede pasarse; entonces se lanza HotspotException
//    "QrPayloadTooLarge" con mensaje claro en vez de generar un QR inválido.
//  - Se elige la versión mínima que cabe y la máscara con menor penalización
//    según las reglas del estándar (ISO/IEC 18004).
//
// La matriz devuelta NO incluye la zona tranquila (quiet zone): quien la
// pinte debe añadir 4 módulos claros alrededor, o los lectores pueden no
// reconocerla. Modules[fila, columna], true = módulo oscuro.
//
// Implementación original a partir de la especificación pública del formato
// QR (patrones de función, BCH de formato/versión, Reed-Solomon sobre
// GF(256) con polinomio 0x11D, entrelazado de bloques). Verificado en la VM
// extrayendo los codewords de la matriz, comprobando síndromes RS a cero y
// decodificando el payload (ver docs/FASE2-BLOQUE1.md).

using System.Text;

namespace OpenHotspot.Core;

/// <summary>Matriz de módulos de un código QR ya codificado.</summary>
public sealed class QrCodeMatrix
{
    internal QrCodeMatrix(int version, string payload, bool[,] modules)
    {
        Version = version;
        Payload = payload;
        Modules = modules;
    }

    /// <summary>Versión QR (1-10 en este codificador).</summary>
    public int Version { get; }

    /// <summary>Texto codificado (el payload, p. ej. WIFI:...).</summary>
    public string Payload { get; }

    /// <summary>Lado de la matriz en módulos (sin zona tranquila).</summary>
    public int Size => Modules.GetLength(0);

    /// <summary>
    /// Módulos como [fila, columna]; true = oscuro. Tratar como solo
    /// lectura. Añadir 4 módulos claros alrededor al pintar.
    /// </summary>
    public bool[,] Modules { get; }

    /// <summary>True si el módulo (x=columna, y=fila) es oscuro.</summary>
    public bool IsDark(int x, int y) => Modules[y, x];

    /// <summary>Filas como texto ("#" oscuro, "." claro), para depurar/tests.</summary>
    public string[] ToRows(char dark = '#', char light = '.')
    {
        var rows = new string[Size];
        for (int y = 0; y < Size; y++)
        {
            var chars = new char[Size];
            for (int x = 0; x < Size; x++)
                chars[x] = Modules[y, x] ? dark : light;
            rows[y] = new string(chars);
        }
        return rows;
    }
}

/// <summary>Construcción del payload QR de unión Wi-Fi con escape correcto.</summary>
public static class WifiQrPayload
{
    /// <summary>
    /// Payload "WIFI:T:WPA;S:&lt;ssid&gt;;P:&lt;clave&gt;;;" con escape de
    /// \ ; , : y comillas dobles (se antepone barra invertida), tal como
    /// esperan Android/iOS al escanear. Valida SSID y clave antes.
    /// </summary>
    public static string Build(string ssid, string password)
    {
        if (HotspotValidation.ValidateSsid(ssid) is { } ssidError)
            throw new HotspotException("InvalidSsid", ssidError);
        if (HotspotValidation.ValidatePassword(password) is { } passwordError)
            throw new HotspotException("InvalidPassword", passwordError);

        return $"WIFI:T:WPA;S:{Escape(ssid)};P:{Escape(password)};;";
    }

    /// <summary>Escapa los caracteres especiales del formato WIFI: \ ; , : "</summary>
    public static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is '\\' or ';' or ',' or ':' or '"')
                builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString();
    }
}

/// <summary>QR de unión Wi-Fi listo para pintar en la app.</summary>
public static class WifiQrCode
{
    /// <summary>
    /// Genera la matriz QR para unirse a la red indicada. Lanza
    /// HotspotException si SSID/clave no son válidos o el payload supera la
    /// capacidad soportada (213 bytes UTF-8).
    /// </summary>
    public static QrCodeMatrix Create(string ssid, string password) =>
        QrCodeEncoder.EncodeText(WifiQrPayload.Build(ssid, password));
}

/// <summary>
/// Codificador QR acotado: modo byte UTF-8, nivel M, versiones 1-10
/// (máximo 213 bytes). Ver comentario de cabecera del archivo.
/// </summary>
public static class QrCodeEncoder
{
    /// <summary>Capacidad máxima en bytes (versión 10, nivel M, modo byte).</summary>
    public const int MaxPayloadBytes = 213;

    // Tabla nivel M, versiones 1-10:
    // (codewords EC por bloque, bloques grupo 1, codewords de datos por
    //  bloque grupo 1, bloques grupo 2, codewords de datos por bloque
    //  grupo 2, bits de resto, centros de patrones de alineación)
    private sealed record VersionInfo(
        int EcPerBlock,
        int Group1Blocks, int Group1DataCodewords,
        int Group2Blocks, int Group2DataCodewords,
        int RemainderBits,
        int[] AlignmentCenters)
    {
        public int DataCodewords =>
            Group1Blocks * Group1DataCodewords + Group2Blocks * Group2DataCodewords;
        public int BlockCount => Group1Blocks + Group2Blocks;
        public int TotalCodewords => DataCodewords + EcPerBlock * BlockCount;
    }

    private static readonly VersionInfo[] Versions =
    {
        new(10, 1, 16, 0, 0, 0, Array.Empty<int>()),                 // V1
        new(16, 1, 28, 0, 0, 7, new[] { 6, 18 }),                   // V2
        new(26, 1, 44, 0, 0, 7, new[] { 6, 22 }),                   // V3
        new(18, 2, 32, 0, 0, 7, new[] { 6, 26 }),                   // V4
        new(24, 2, 43, 0, 0, 7, new[] { 6, 30 }),                   // V5
        new(16, 4, 27, 0, 0, 7, new[] { 6, 34 }),                   // V6
        new(18, 4, 31, 0, 0, 0, new[] { 6, 22, 38 }),               // V7
        new(22, 2, 38, 2, 39, 0, new[] { 6, 24, 42 }),              // V8
        new(22, 3, 36, 2, 37, 0, new[] { 6, 26, 46 }),              // V9
        new(26, 4, 43, 1, 44, 0, new[] { 6, 28, 50 }),              // V10
    };

    /// <summary>
    /// Codifica texto como QR (byte UTF-8, nivel M, versión mínima 1-10).
    /// Lanza HotspotException "QrPayloadTooLarge" si supera 213 bytes.
    /// </summary>
    public static QrCodeMatrix EncodeText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        byte[] data = Encoding.UTF8.GetBytes(text);

        int version = 0;
        VersionInfo? info = null;
        for (int v = 1; v <= Versions.Length; v++)
        {
            VersionInfo candidate = Versions[v - 1];
            int lengthBits = v <= 9 ? 8 : 16;
            int capacityBytes = (candidate.DataCodewords * 8 - 4 - lengthBits) / 8;
            if (data.Length <= capacityBytes)
            {
                version = v;
                info = candidate;
                break;
            }
        }

        if (info is null)
        {
            throw new HotspotException(
                "QrPayloadTooLarge",
                $"El contenido del QR ocupa {data.Length} bytes y el máximo " +
                $"soportado es {MaxPayloadBytes} (versión 10, corrección M). " +
                "Acorta el nombre de la red (SSID) o la clave, sobre todo si " +
                "tienen caracteres especiales o acentos, y vuelve a intentarlo.");
        }

        byte[] dataCodewords = BuildDataCodewords(data, version, info);
        List<bool> bits = InterleaveWithErrorCorrection(dataCodewords, info);
        bool[,] modules = DrawMatrix(version, info, bits);
        return new QrCodeMatrix(version, text, modules);
    }

    // ---- Codewords de datos ----

    private static byte[] BuildDataCodewords(byte[] data, int version, VersionInfo info)
    {
        var bits = new List<bool>(info.DataCodewords * 8);

        AppendBits(bits, 0b0100, 4);                       // modo byte
        AppendBits(bits, data.Length, version <= 9 ? 8 : 16);
        foreach (byte b in data)
            AppendBits(bits, b, 8);

        int capacityBits = info.DataCodewords * 8;
        // Terminador (hasta 4 ceros) y relleno a múltiplo de byte.
        AppendBits(bits, 0, Math.Min(4, capacityBits - bits.Count));
        AppendBits(bits, 0, (8 - bits.Count % 8) % 8);
        // Bytes de relleno alternos 0xEC, 0x11.
        for (int pad = 0xEC; bits.Count < capacityBits; pad ^= 0xEC ^ 0x11)
            AppendBits(bits, pad, 8);

        var codewords = new byte[info.DataCodewords];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i])
                codewords[i / 8] |= (byte)(1 << (7 - i % 8));
        }
        return codewords;
    }

    private static void AppendBits(List<bool> bits, int value, int count)
    {
        for (int i = count - 1; i >= 0; i--)
            bits.Add(((value >> i) & 1) != 0);
    }

    // ---- Reed-Solomon y entrelazado ----

    private static List<bool> InterleaveWithErrorCorrection(
        byte[] dataCodewords, VersionInfo info)
    {
        // Dividir en bloques grupo 1 y grupo 2, EC por bloque.
        var blocks = new List<byte[]>();
        var ecBlocks = new List<byte[]>();
        int offset = 0;
        void AddBlocks(int count, int dataLength)
        {
            for (int i = 0; i < count; i++)
            {
                var block = new byte[dataLength];
                Array.Copy(dataCodewords, offset, block, 0, dataLength);
                offset += dataLength;
                blocks.Add(block);
                ecBlocks.Add(ReedSolomonRemainder(block, info.EcPerBlock));
            }
        }
        AddBlocks(info.Group1Blocks, info.Group1DataCodewords);
        AddBlocks(info.Group2Blocks, info.Group2DataCodewords);

        var bits = new List<bool>(info.TotalCodewords * 8 + info.RemainderBits);

        int maxDataLength = blocks.Max(b => b.Length);
        for (int i = 0; i < maxDataLength; i++)
        {
            foreach (byte[] block in blocks)
            {
                if (i < block.Length)
                    AppendBits(bits, block[i], 8);
            }
        }
        for (int i = 0; i < info.EcPerBlock; i++)
        {
            foreach (byte[] ec in ecBlocks)
                AppendBits(bits, ec[i], 8);
        }
        AppendBits(bits, 0, info.RemainderBits);
        return bits;
    }

    private static byte[] ReedSolomonRemainder(byte[] data, int ecLength)
    {
        // Polinomio generador: producto de (x - 2^i) para i=0..ecLength-1.
        byte[] generator = new byte[ecLength];
        generator[ecLength - 1] = 1;
        int root = 1;
        for (int i = 0; i < ecLength; i++)
        {
            for (int j = 0; j < generator.Length; j++)
            {
                generator[j] = ReedSolomonMultiply(generator[j], (byte)root);
                if (j + 1 < generator.Length)
                    generator[j] ^= generator[j + 1];
            }
            root = ReedSolomonMultiply((byte)root, 0x02);
        }

        var remainder = new byte[ecLength];
        foreach (byte b in data)
        {
            int factor = b ^ remainder[0];
            Array.Copy(remainder, 1, remainder, 0, remainder.Length - 1);
            remainder[^1] = 0;
            for (int i = 0; i < remainder.Length; i++)
                remainder[i] ^= ReedSolomonMultiply(generator[i], (byte)factor);
        }
        return remainder;
    }

    private static byte ReedSolomonMultiply(byte x, byte y)
    {
        // Multiplicación en GF(256) con polinomio primitivo x^8+x^4+x^3+x^2+1.
        int z = 0;
        for (int i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            if (((y >> i) & 1) != 0)
                z ^= x;
        }
        return (byte)z;
    }

    // ---- Matriz ----

    private static bool[,] DrawMatrix(int version, VersionInfo info, List<bool> dataBits)
    {
        int size = version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        void SetFunction(int x, int y, bool dark)
        {
            modules[y, x] = dark;
            isFunction[y, x] = true;
        }

        // Patrones de temporización (los buscadores/alineación pisan encima).
        for (int i = 0; i < size; i++)
        {
            SetFunction(i, 6, i % 2 == 0);
            SetFunction(6, i, i % 2 == 0);
        }

        // Buscadores con separadores en tres esquinas.
        DrawFinder(3, 3);
        DrawFinder(size - 4, 3);
        DrawFinder(3, size - 4);

        void DrawFinder(int cx, int cy)
        {
            for (int dy = -4; dy <= 4; dy++)
            {
                for (int dx = -4; dx <= 4; dx++)
                {
                    int x = cx + dx;
                    int y = cy + dy;
                    if (x < 0 || x >= size || y < 0 || y >= size)
                        continue;
                    int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    SetFunction(x, y, dist != 2 && dist != 4);
                }
            }
        }

        // Patrones de alineación (salvo los que solapan con buscadores).
        int[] centers = info.AlignmentCenters;
        for (int i = 0; i < centers.Length; i++)
        {
            for (int j = 0; j < centers.Length; j++)
            {
                bool corner = (i == 0 && j == 0)
                              || (i == 0 && j == centers.Length - 1)
                              || (i == centers.Length - 1 && j == 0);
                if (corner)
                    continue;

                int cx = centers[j];
                int cy = centers[i];
                for (int dy = -2; dy <= 2; dy++)
                {
                    for (int dx = -2; dx <= 2; dx++)
                    {
                        int dist = Math.Max(Math.Abs(dx), Math.Abs(dy));
                        SetFunction(cx + dx, cy + dy, dist != 1);
                    }
                }
            }
        }

        // Reservar áreas de formato (valor provisional) y de versión.
        DrawFormatBits(modules, isFunction, size, mask: 0);
        if (version >= 7)
            DrawVersionBits(modules, isFunction, size, version);

        // Colocar los bits de datos en zigzag desde abajo a la derecha,
        // saltando la columna de temporización (6).
        int bitIndex = 0;
        for (int right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6)
                right = 5;
            bool upward = ((right + 1) & 2) == 0;
            for (int vert = 0; vert < size; vert++)
            {
                for (int j = 0; j < 2; j++)
                {
                    int x = right - j;
                    int y = upward ? size - 1 - vert : vert;
                    if (!isFunction[y, x])
                    {
                        modules[y, x] = bitIndex < dataBits.Count && dataBits[bitIndex];
                        bitIndex++;
                    }
                }
            }
        }

        // Probar las 8 máscaras y quedarse con la de menor penalización.
        bool[,]? best = null;
        int bestPenalty = int.MaxValue;
        for (int mask = 0; mask < 8; mask++)
        {
            var candidate = (bool[,])modules.Clone();
            ApplyMask(candidate, isFunction, size, mask);
            DrawFormatBits(candidate, isFunction, size, mask);
            int penalty = PenaltyScore(candidate, size);
            if (penalty < bestPenalty)
            {
                bestPenalty = penalty;
                best = candidate;
            }
        }
        return best!;
    }

    private static void DrawFormatBits(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        // Nivel M = bits de formato 00. BCH(15,5) con generador 0x537 y
        // máscara 0x5412.
        int data = (0b00 << 3) | mask;
        int rem = data;
        for (int i = 0; i < 10; i++)
            rem = (rem << 1) ^ ((rem >> 9) * 0x537);
        int bits = ((data << 10) | rem) ^ 0x5412;

        void Set(int x, int y, int bitIndex)
        {
            modules[y, x] = ((bits >> bitIndex) & 1) != 0;
            isFunction[y, x] = true;
        }

        // Primera copia, alrededor del buscador superior izquierdo.
        for (int i = 0; i <= 5; i++)
            Set(8, i, i);
        Set(8, 7, 6);
        Set(8, 8, 7);
        Set(7, 8, 8);
        for (int i = 9; i < 15; i++)
            Set(14 - i, 8, i);

        // Segunda copia, partida entre las otras dos esquinas.
        for (int i = 0; i < 8; i++)
            Set(size - 1 - i, 8, i);
        for (int i = 8; i < 15; i++)
            Set(8, size - 15 + i, i);

        // Módulo oscuro fijo.
        modules[size - 8, 8] = true;
        isFunction[size - 8, 8] = true;
    }

    private static void DrawVersionBits(bool[,] modules, bool[,] isFunction, int size, int version)
    {
        // BCH(18,6) con generador 0x1F25, solo versiones >= 7.
        int rem = version;
        for (int i = 0; i < 12; i++)
            rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
        int bits = (version << 12) | rem;

        for (int i = 0; i < 18; i++)
        {
            bool dark = ((bits >> i) & 1) != 0;
            int a = size - 11 + i % 3;
            int b = i / 3;
            modules[b, a] = dark;
            isFunction[b, a] = true;
            modules[a, b] = dark;
            isFunction[a, b] = true;
        }
    }

    private static void ApplyMask(bool[,] modules, bool[,] isFunction, int size, int mask)
    {
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (isFunction[y, x])
                    continue;
                bool invert = mask switch
                {
                    0 => (y + x) % 2 == 0,
                    1 => y % 2 == 0,
                    2 => x % 3 == 0,
                    3 => (y + x) % 3 == 0,
                    4 => (y / 2 + x / 3) % 2 == 0,
                    5 => (y * x) % 2 + (y * x) % 3 == 0,
                    6 => ((y * x) % 2 + (y * x) % 3) % 2 == 0,
                    7 => ((y + x) % 2 + (y * x) % 3) % 2 == 0,
                    _ => false,
                };
                if (invert)
                    modules[y, x] = !modules[y, x];
            }
        }
    }

    // Penalización según las cuatro reglas del estándar. Solo decide la
    // máscara; cualquier máscara produce un QR válido.
    private static int PenaltyScore(bool[,] modules, int size)
    {
        int score = 0;

        // Regla 1: rachas de >=5 módulos iguales en filas y columnas.
        for (int y = 0; y < size; y++)
        {
            score += RunPenalty(size, x => modules[y, x]);
            score += RunPenalty(size, x => modules[x, y]);
        }

        // Regla 2: bloques 2x2 del mismo color.
        for (int y = 0; y < size - 1; y++)
        {
            for (int x = 0; x < size - 1; x++)
            {
                bool color = modules[y, x];
                if (modules[y, x + 1] == color
                    && modules[y + 1, x] == color
                    && modules[y + 1, x + 1] == color)
                {
                    score += 3;
                }
            }
        }

        // Regla 3: patrón tipo buscador con 4 claros a un lado
        // (10111010000 o 00001011101) en filas y columnas.
        for (int y = 0; y < size; y++)
        {
            score += FinderLikePenalty(size, x => modules[y, x]);
            score += FinderLikePenalty(size, x => modules[x, y]);
        }

        // Regla 4: proporción de módulos oscuros lejos del 50%.
        int dark = 0;
        foreach (bool module in modules)
        {
            if (module)
                dark++;
        }
        int total = size * size;
        int k = (int)Math.Ceiling(Math.Abs(dark * 20L - total * 10L) / (double)total) - 1;
        score += Math.Max(k, 0) * 10;

        return score;
    }

    private static int RunPenalty(int size, Func<int, bool> get)
    {
        int score = 0;
        int runLength = 1;
        for (int i = 1; i < size; i++)
        {
            if (get(i) == get(i - 1))
            {
                runLength++;
            }
            else
            {
                if (runLength >= 5)
                    score += 3 + (runLength - 5);
                runLength = 1;
            }
        }
        if (runLength >= 5)
            score += 3 + (runLength - 5);
        return score;
    }

    private static int FinderLikePenalty(int size, Func<int, bool> get)
    {
        // Ventana de 11 módulos comparada con los dos patrones.
        const int patternA = 0b10111010000;
        const int patternB = 0b00001011101;
        int score = 0;
        int window = 0;
        for (int i = 0; i < size; i++)
        {
            window = ((window << 1) | (get(i) ? 1 : 0)) & 0x7FF;
            if (i >= 10 && (window == patternA || window == patternB))
                score += 40;
        }
        return score;
    }
}

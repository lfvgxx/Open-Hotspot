// Log diario en %ProgramData%\OpenHotspot\logs\openhotspot-YYYYMMDD.log.
// Pensado para diagnosticar en el PC de Leo sin consola: el motor registra
// cada paso relevante (upstream/downstream elegidos, reparaciones de ICS,
// errores con código). Nunca lanza: si no puede escribir, se calla.
//
// Retención (auditoría 2026-12-28, M-12): antes los logs diarios se
// acumulaban para siempre. Ahora, al construir el logger y de forma
// periódica al escribir, se borran los de más de 30 días y los más
// antiguos hasta que la carpeta baja de 50 MiB; si el archivo del día
// pasa de 16 MiB se rota renombrándolo con la hora y se empieza uno
// nuevo (la rotación diaria por nombre sigue). El archivo en curso
// nunca se borra por antigüedad/tamaño total, solo rota por tamaño.
// La carpeta y cada archivo llevan DACL restrictiva (MAC/IP/nombres).

namespace OpenHotspot.Core;

public sealed class HotspotLogger
{
    internal const int MaxLogAgeDays = 30;
    internal const long MaxTotalLogBytes = 50L * 1024 * 1024;
    internal const long MaxLogFileBytes = 16L * 1024 * 1024;

    // Revisar retención como mucho cada minuto o cada MiB escrito por
    // este proceso: ni un stat por línea ni un archivo desbocado entre
    // revisiones si hay una inundación de eventos.
    private static readonly TimeSpan PruneCheckInterval = TimeSpan.FromMinutes(1);
    private const long PruneCheckBytes = 1024 * 1024;

    private readonly string _directory;
    private readonly object _gate = new();
    private string? _aclAppliedForPath;
    private DateTime _lastPruneCheck = DateTime.MinValue;
    private long _bytesSincePruneCheck;

    /// <param name="directory">Carpeta de logs. Null = la de por defecto,
    /// %ProgramData%\OpenHotspot\logs.</param>
    public HotspotLogger(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory)
            ? AppPaths.LogsDirectory
            : directory;

        try
        {
            RestrictedFileSecurity.EnsureRestrictedDirectory(_directory);
            lock (_gate)
                PruneAndRotateLocked();
        }
        catch
        {
            // Nunca lanzar desde el logger; Write reintentará y también
            // tragará el fallo si la carpeta sigue sin ser escribible.
        }
    }

    /// <summary>
    /// Ruta del archivo de log de hoy. Cambia sola al cambiar el día
    /// (rotación diaria por nombre, sin renombrar nada).
    /// </summary>
    public string LogFilePath =>
        Path.Combine(_directory, $"openhotspot-{DateTime.Now:yyyyMMdd}.log");

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    public void Error(string message, Exception exception)
    {
        if (exception is null)
        {
            Write("ERROR", message);
            return;
        }

        string detail = exception is HotspotException hotspot
            ? $"{message} [{hotspot.Code}] {exception.Message}"
            : $"{message} | {exception.GetType().Name}: {exception.Message} " +
              $"(HResult 0x{exception.HResult:X8})";

        if (exception.StackTrace is { Length: > 0 } stack)
            detail += Environment.NewLine + stack;

        Write("ERROR", detail);
    }

    private void Write(string level, string message)
    {
        try
        {
            // Sin caracteres de control ni saltos que inyecten lineas
            // falsas (SSID/nombres de cliente vienen de fuera).
            string safe = SecurityPolicy.SanitizeLogText(message);
            string line =
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {safe}" +
                Environment.NewLine;

            lock (_gate)
            {
                RestrictedFileSecurity.EnsureRestrictedDirectory(_directory);
                if (DateTime.Now - _lastPruneCheck >= PruneCheckInterval
                    || _bytesSincePruneCheck >= PruneCheckBytes)
                {
                    PruneAndRotateLocked();
                }

                string path = LogFilePath;
                bool existed = File.Exists(path);
                File.AppendAllText(path, line);
                _bytesSincePruneCheck += line.Length;
                if (!existed || _aclAppliedForPath != path)
                {
                    // El log trae MAC/IP/nombres: DACL restrictiva como
                    // el resto de datos (M-04). Una vez por archivo y
                    // proceso basta; la carpeta ya es restrictiva.
                    RestrictedFileSecurity.ApplyRestrictedAclToExistingFile(path);
                    _aclAppliedForPath = path;
                }
            }
        }
        catch
        {
            // El log jamás debe tumbar el hotspot.
        }
    }

    /// <summary>
    /// Retención + rotación por tamaño del archivo del día. Best-effort
    /// y con _gate adquirido: un fallo aquí no impide escribir la línea.
    /// </summary>
    private void PruneAndRotateLocked()
    {
        _lastPruneCheck = DateTime.Now;
        _bytesSincePruneCheck = 0;
        try
        {
            string current = LogFilePath;
            RotateIfOversized(current, MaxLogFileBytes, DateTime.Now);
            PruneLogs(
                _directory, current, DateTime.Now,
                TimeSpan.FromDays(MaxLogAgeDays), MaxTotalLogBytes);
        }
        catch
        {
            // Best-effort: la próxima revisión lo reintenta.
        }
    }

    /// <summary>
    /// Si el archivo del día supera <paramref name="maxBytes"/> lo
    /// renombra a openhotspot-YYYYMMDD-HHmmss.log (con sufijo único si
    /// hace falta) para que la siguiente escritura empiece uno nuevo.
    /// AppendAllText abre y cierra por línea, así que renombrar entre
    /// escrituras no rompe a otros procesos que escriban por ruta.
    /// Devuelve true si rotó. Nunca lanza.
    /// </summary>
    internal static bool RotateIfOversized(
        string path, long maxBytes, DateTime now)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= maxBytes
                || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            string directory = Path.GetDirectoryName(path) ?? "";
            string stem = Path.GetFileNameWithoutExtension(path);
            string rotated = Path.Combine(
                directory, $"{stem}-{now:HHmmss}.log");
            if (File.Exists(rotated))
            {
                rotated = Path.Combine(
                    directory,
                    $"{stem}-{now:HHmmss}-{Guid.NewGuid():N}"[..^24] + ".log");
            }
            File.Move(path, rotated);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Borra logs openhotspot-*.log de más de <paramref name="maxAge"/>
    /// (por la fecha del nombre; si no parsea, por mtime) y después los
    /// más antiguos hasta bajar de <paramref name="maxTotalBytes"/>.
    /// Nunca borra <paramref name="currentPath"/> ni enlaces/junctions.
    /// Devuelve cuántos archivos borró. Nunca lanza.
    /// </summary>
    internal static int PruneLogs(
        string directory, string currentPath, DateTime now,
        TimeSpan maxAge, long maxTotalBytes)
    {
        int deleted = 0;
        try
        {
            if (!Directory.Exists(directory))
                return 0;

            var files = new List<(string Path, DateTime Date, long Length)>();
            foreach (string path in Directory.EnumerateFiles(
                         directory, "openhotspot-*.log"))
            {
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    DateTime date = TryParseLogDate(
                        Path.GetFileName(path), out DateTime parsed)
                        ? parsed
                        : info.LastWriteTime;
                    files.Add((path, date, info.Length));
                }
                catch
                {
                    // Archivo que desaparece a mitad: se ignora.
                }
            }

            files.Sort((a, b) => a.Date.CompareTo(b.Date));
            long total = files.Sum(f => f.Length);
            foreach ((string path, DateTime date, long length) in files)
            {
                bool isCurrent = string.Equals(
                    path, currentPath, StringComparison.OrdinalIgnoreCase);
                if (isCurrent)
                    continue;
                if (now - date <= maxAge && total <= maxTotalBytes)
                    continue;
                try
                {
                    File.Delete(path);
                    total -= length;
                    deleted++;
                }
                catch
                {
                    // En uso por otro proceso o sin permiso: quedará
                    // para la próxima revisión.
                }
            }
        }
        catch
        {
            // Best-effort.
        }
        return deleted;
    }

    /// <summary>Fecha de openhotspot-YYYYMMDD[-HHmmss].log.</summary>
    internal static bool TryParseLogDate(string fileName, out DateTime date)
    {
        date = default;
        const string prefix = "openhotspot-";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || fileName.Length < prefix.Length + 8)
        {
            return false;
        }
        return DateTime.TryParseExact(
            fileName.AsSpan(prefix.Length, 8), "yyyyMMdd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out date);
    }
}

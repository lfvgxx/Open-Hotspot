// Log diario en %ProgramData%\OpenHotspot\logs\openhotspot-YYYYMMDD.log.
// Pensado para diagnosticar en el PC de Leo sin consola: el motor registra
// cada paso relevante (upstream/downstream elegidos, reparaciones de ICS,
// errores con código). Nunca lanza: si no puede escribir, se calla.

namespace OpenHotspot.Core;

public sealed class HotspotLogger
{
    private readonly string _directory;
    private readonly object _gate = new();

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

    private string? _aclAppliedForPath;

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
                string path = LogFilePath;
                bool existed = File.Exists(path);
                File.AppendAllText(path, line);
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
}

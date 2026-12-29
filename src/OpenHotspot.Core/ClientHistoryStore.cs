// Historial persistente de clientes en %ProgramData%\OpenHotspot\clients.json:
// por MAC, nombre personalizado (renombrar), nombre de dispositivo detectado,
// última IP, primera/última vez visto en la historia y cuántas sesiones del
// hotspot lo han visto. Sobrevive a reiniciar app/servicio/PC.
//
// Escritura atómica con ACL restrictiva (MAC y nombres son datos personales
// de los dispositivos que se conectan; no deben leerlos otros usuarios del
// PC). Guardado con throttle: la tabla ARP se relee cada pocos segundos y
// no tiene sentido reescribir el archivo en cada pasada; se guarda al
// aparecer un cliente nuevo, al renombrar y como mucho cada 30 s para
// actualizar "última vez visto". Flush() fuerza el guardado (parada del
// hotspot/servicio).
//
// Auditoría 2026-12-28 (M-12/M-17):
// - Cupo duro de registros con poda de los más antiguos sin nombre
//   personalizado (las MAC aleatorias rotan y el historial crecía sin
//   cota, reescribiendo un archivo cada vez mayor).
// - Las mutaciones (NoteSeen/NoteDeviceName) son solo memoria: la E/S la
//   hace PersistIfNeeded fuera del lock del historial y del tracker
//   (snapshot bajo lock, serializar/escribir fuera), para que un disco
//   lento no bloquee el sondeo de clientes ni el IPC. El llamante
//   (ClientTracker) invoca PersistIfNeeded tras soltar su lock;
//   Rename y Flush persisten ellos mismos.
// - El nombre de dispositivo lleva la prioridad de su fuente
//   (ClientNamePriority): una fuente débil (Wi-Fi Direct) nunca pisa a
//   una fuerte (DHCP), ni en sesión ni en historial. El personalizado
//   va aparte y siempre manda al mostrar.
//
// Si el archivo está corrupto se empieza de cero (con aviso en el log): el
// historial es memoria útil, no debe impedir arrancar el hotspot.

using System.Text.Json;

namespace OpenHotspot.Core;

/// <summary>
/// Fiabilidad de la fuente de un nombre de dispositivo (M-17). El nombre
/// personalizado no entra aquí: vive en CustomName y siempre se muestra
/// por encima del detectado. Orden: DHCP (opción 12, lo anuncia el
/// propio cliente) &gt; mDNS/NetBIOS/LLMNR/DNS inverso &gt; petición de
/// asociación Wi-Fi Direct (nombre del dispositivo, a veces genérico).
/// </summary>
internal enum ClientNamePriority
{
    None = 0,
    WifiDirect = 1,
    Resolver = 2,
    Dhcp = 3,
}

/// <summary>Registro histórico de un cliente, tal como se guarda en clients.json.</summary>
public sealed class ClientHistoryRecord
{
    public string MacAddress { get; set; } = "";
    public string? CustomName { get; set; }
    public string? DeviceName { get; set; }

    /// <summary>
    /// Prioridad de la fuente de <see cref="DeviceName"/>
    /// (ClientNamePriority). 0 en archivos anteriores a la auditoría
    /// 2026-12-28: al cargar se interpreta como Resolver, para que una
    /// asociación Wi-Fi Direct no pise un nombre ya conocido pero el
    /// DHCP sí pueda actualizarlo.
    /// </summary>
    public int DeviceNamePriority { get; set; }

    public string? LastIpAddress { get; set; }
    public DateTimeOffset FirstSeenEver { get; set; }
    public DateTimeOffset LastSeenEver { get; set; }

    /// <summary>Sesiones del hotspot en las que se le ha visto.</summary>
    public int TimesSeen { get; set; }
}

public sealed class ClientHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private static readonly TimeSpan SaveThrottle = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Cupo de registros históricos (M-12). Una subred /24 admite como
    /// mucho ~253 clientes a la vez; 512 deja margen de sobra para
    /// dispositivos que van y vienen sin que las MAC aleatorias hagan
    /// crecer clients.json sin fin.
    /// </summary>
    internal const int MaxRecords = 512;

    // Un clients.json plantado gigante no debe agotar memoria al cargar
    // (512 registros legítimos ocupan muy por debajo de esto).
    private const long MaxHistoryFileBytes = 8 * 1024 * 1024;

    private readonly string _path;
    private readonly HotspotLogger _log;

    // _gate protege solo el estado en memoria (nunca E/S dentro).
    private readonly object _gate = new();
    // _saveGate serializa las escrituras entre sí; se adquiere sin
    // _gate y la E/S ocurre con él tomado pero sin _gate, así las
    // lecturas/mutaciones en memoria no esperan al disco.
    private readonly object _saveGate = new();
    private readonly Dictionary<string, ClientHistoryRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _loaded;
    private string? _loadWarning;
    private bool _dirty;
    private bool _forcePending;
    private long _version;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public ClientHistoryStore(HotspotLogger? logger = null)
        : this(AppPaths.ClientsPath, logger ?? new HotspotLogger())
    {
    }

    internal ClientHistoryStore(string path, HotspotLogger log)
    {
        _path = path;
        _log = log;

        // Carga ansiosa: leer el archivo aquí (sin locks ajenos tomados)
        // evita que la primera lectura ocurra luego bajo el lock del
        // tracker (Enrich/ShouldResolveName llaman a Find con él).
        string? loadWarning;
        lock (_gate)
        {
            EnsureLoadedLocked();
            loadWarning = _loadWarning;
            _loadWarning = null;
        }
        if (loadWarning is not null)
            _log.Warn(loadWarning);
        PersistIfNeeded();
    }

    /// <summary>Ruta de clients.json.</summary>
    public string HistoryPath => _path;

    /// <summary>Todos los registros históricos conocidos (copias).</summary>
    public IReadOnlyList<ClientHistoryRecord> Snapshot()
    {
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _records.Values
                .OrderBy(r => r.FirstSeenEver)
                .Select(Clone)
                .ToList();
        }
    }

    /// <summary>Registro de una MAC, o null si nunca se ha visto ni renombrado.</summary>
    public ClientHistoryRecord? Find(string macAddress)
    {
        string? normalized = MacAddressInfo.Normalize(macAddress);
        if (normalized is null)
            return null;
        lock (_gate)
        {
            EnsureLoadedLocked();
            return _records.TryGetValue(normalized, out ClientHistoryRecord? record)
                ? Clone(record)
                : null;
        }
    }

    /// <summary>
    /// Anota que un cliente está presente ahora. Devuelve true si es la
    /// primera vez en la historia. <paramref name="newSession"/> suma una
    /// sesión (primera aparición en esta sesión del hotspot).
    /// Solo memoria (M-12): el llamante debe invocar
    /// <see cref="PersistIfNeeded"/> tras soltar sus locks; un cliente
    /// nuevo marca guardado forzado para no perderlo si el proceso muere.
    /// </summary>
    internal bool NoteSeen(string macAddress, string? ipAddress, bool newSession, DateTimeOffset now)
    {
        string? normalized = MacAddressInfo.Normalize(macAddress);
        if (normalized is null)
            return false;

        lock (_gate)
        {
            EnsureLoadedLocked();
            bool isNew = !_records.TryGetValue(normalized, out ClientHistoryRecord? record);
            if (isNew)
            {
                record = new ClientHistoryRecord
                {
                    MacAddress = normalized,
                    FirstSeenEver = now,
                    LastSeenEver = now,
                    TimesSeen = 0,
                };
                _records[normalized] = record;
            }

            record!.LastSeenEver = now;
            if (!string.IsNullOrWhiteSpace(ipAddress))
                record.LastIpAddress = ipAddress;
            if (newSession)
                record.TimesSeen++;

            PruneLocked(protectMac: normalized);
            MarkDirtyLocked(force: isNew);
            return isNew;
        }
    }

    /// <summary>
    /// Pone (o quita, con null/vacío) el nombre personalizado de una MAC.
    /// Crea el registro si no existía, para poder nombrar un dispositivo
    /// antes de que se conecte. Guarda inmediatamente (fuera del lock).
    /// Lanza HotspotException "InvalidMacAddress" o "InvalidClientName".
    /// </summary>
    public ClientHistoryRecord Rename(string macAddress, string? customName)
    {
        string normalized = MacAddressInfo.Normalize(macAddress)
            ?? throw new HotspotException(
                "InvalidMacAddress",
                $"«{macAddress}» no es una dirección MAC válida. Usa el formato " +
                "AA:BB:CC:DD:EE:FF tal como aparece en la lista de clientes.");

        string? name = string.IsNullOrWhiteSpace(customName)
            ? null
            : customName.Trim();
        if (name is { Length: > 64 })
        {
            throw new HotspotException(
                "InvalidClientName",
                $"El nombre del cliente tiene {name.Length} caracteres y el " +
                "máximo es 64. Acórtalo un poco.");
        }
        if (SecurityPolicy.ContainsControlCharacters(name))
        {
            throw new HotspotException(
                "InvalidClientName",
                "El nombre del cliente contiene caracteres de control " +
                "no válidos.");
        }

        ClientHistoryRecord result;
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_records.TryGetValue(normalized, out ClientHistoryRecord? record))
            {
                DateTimeOffset now = DateTimeOffset.Now;
                record = new ClientHistoryRecord
                {
                    MacAddress = normalized,
                    FirstSeenEver = now,
                    LastSeenEver = now,
                    TimesSeen = 0,
                };
                _records[normalized] = record;
            }

            record.CustomName = name;
            PruneLocked(protectMac: normalized);
            MarkDirtyLocked(force: true);
            result = Clone(record);
        }

        PersistIfNeeded(force: true);
        _log.Info(name is null
            ? $"Nombre personalizado retirado para el cliente {normalized}."
            : $"Cliente {normalized} renombrado a «{name}».");
        return result;
    }

    /// <summary>Guarda si hay cambios pendientes (parada limpia).</summary>
    public void Flush() => PersistIfNeeded(force: true);

    /// <summary>
    /// Anota el nombre de dispositivo detectado para una MAC según la
    /// prioridad de su fuente (M-17): solo sustituye al guardado si la
    /// fuente es igual o más fiable (DHCP actualiza a mDNS/Wi-Fi
    /// Direct y a un DHCP anterior si el hostname cambió; Wi-Fi Direct
    /// jamás pisa a DHCP). Crea el registro si no existía: el hostname
    /// DHCP (opción 12) llega en el DISCOVER, antes de que el cliente
    /// tenga IP y aparezca en ARP, y perderlo sería perder la única
    /// vía en Android que no responden a mDNS/NetBIOS. Nunca toca el
    /// nombre personalizado. Devuelve true si el nombre era nuevo o
    /// cambió. Solo memoria: ver <see cref="PersistIfNeeded"/>.
    /// </summary>
    internal bool NoteDeviceName(
        string macAddress, string deviceName, ClientNamePriority priority)
    {
        string? normalized = MacAddressInfo.Normalize(macAddress);
        if (normalized is null || string.IsNullOrWhiteSpace(deviceName)
            || priority == ClientNamePriority.None)
        {
            return false;
        }

        string name = deviceName.Trim();
        lock (_gate)
        {
            EnsureLoadedLocked();
            if (!_records.TryGetValue(normalized, out ClientHistoryRecord? record))
            {
                DateTimeOffset now = DateTimeOffset.Now;
                record = new ClientHistoryRecord
                {
                    MacAddress = normalized,
                    FirstSeenEver = now,
                    LastSeenEver = now,
                    TimesSeen = 0,
                };
                _records[normalized] = record;
            }

            bool hasName = !string.IsNullOrWhiteSpace(record.DeviceName);
            if (hasName
                && ((int)priority < record.DeviceNamePriority
                    || string.Equals(
                        record.DeviceName, name, StringComparison.Ordinal)))
            {
                // Fuente más débil que la guardada, o el mismo nombre:
                // nada que cambiar (y no se degrada la prioridad si el
                // nombre coincide pero viene de una fuente débil).
                if (string.Equals(
                        record.DeviceName, name, StringComparison.Ordinal)
                    && (int)priority > record.DeviceNamePriority)
                {
                    record.DeviceNamePriority = (int)priority;
                    MarkDirtyLocked(force: false);
                }
                return false;
            }

            record.DeviceName = name;
            record.DeviceNamePriority = (int)priority;
            PruneLocked(protectMac: normalized);
            // Evento raro (descubrir el nombre una vez): guardar ya,
            // sin esperar al throttle de "última vez visto".
            MarkDirtyLocked(force: true);
            return true;
        }
    }

    /// <summary>
    /// Escribe clients.json si hay cambios y toca (forzado, marcado
    /// forzado por un evento raro, o vencido el throttle de 30 s).
    /// Snapshot bajo _gate; serializar y escribir fuera de él (M-12),
    /// serializado entre escritores por _saveGate para que un snapshot
    /// viejo nunca pise a uno nuevo. Nunca lanza por E/S: sin permiso
    /// el historial en memoria sigue funcionando y se reintenta en la
    /// próxima llamada.
    /// </summary>
    internal void PersistIfNeeded(bool force = false)
    {
        string? failure = null;
        lock (_saveGate)
        {
            List<ClientHistoryRecord> snapshot;
            long capturedVersion;
            DateTimeOffset now = DateTimeOffset.Now;
            lock (_gate)
            {
                if (!_loaded || !_dirty)
                    return;
                if (!force && !_forcePending
                    && now - _lastSave < SaveThrottle)
                {
                    return;
                }
                snapshot = _records.Values
                    .OrderBy(r => r.FirstSeenEver)
                    .Select(Clone)
                    .ToList();
                capturedVersion = _version;
            }

            try
            {
                string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                RestrictedFileSecurity.WriteAllTextRestricted(_path, json, _log);
                lock (_gate)
                {
                    _lastSave = now;
                    // Si hubo mutaciones mientras se escribía, quedan
                    // pendientes para la próxima pasada.
                    if (_version == capturedVersion)
                    {
                        _dirty = false;
                        _forcePending = false;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException
                                           or UnauthorizedAccessException)
            {
                // Sin permiso (p. ej. modo directo sin elevar y archivo
                // del servicio): el historial en memoria sigue vivo.
                failure = ex.Message;
            }
        }

        if (failure is not null)
            _log.Warn($"No se pudo guardar el historial de clientes: {failure}");
    }

    private void MarkDirtyLocked(bool force)
    {
        _dirty = true;
        _forcePending |= force;
        _version++;
    }

    /// <summary>
    /// Poda hasta <see cref="MaxRecords"/> (M-12): salen primero los
    /// registros sin nombre personalizado vistos hace más tiempo (un
    /// cliente conectado se acaba de ver, así que no es de los
    /// antiguos); si todos tienen nombre personalizado, los más
    /// antiguos igualmente, porque el cupo es duro. Nunca sale
    /// <paramref name="protectMac"/> (el que se acaba de tocar).
    /// Llamar con _gate adquirido.
    /// </summary>
    private void PruneLocked(string? protectMac)
    {
        if (_records.Count <= MaxRecords)
            return;

        List<ClientHistoryRecord> candidates = _records.Values
            .Where(r => !string.Equals(
                r.MacAddress, protectMac, StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => string.IsNullOrWhiteSpace(r.CustomName) ? 0 : 1)
            .ThenBy(r => r.LastSeenEver)
            .ToList();

        int excess = _records.Count - MaxRecords;
        foreach (ClientHistoryRecord victim in candidates.Take(excess))
            _records.Remove(victim.MacAddress);
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded)
            return;
        _loaded = true;

        try
        {
            var info = new FileInfo(_path);
            if (!info.Exists)
                return;
            if (info.Length > MaxHistoryFileBytes)
            {
                // Sin E/S bajo _gate (M-12): el aviso lo emite el
                // constructor al soltarlo.
                _loadWarning =
                    $"El historial de clientes ({Path.GetFileName(_path)}) " +
                    $"ocupa {info.Length} bytes, más del máximo razonable " +
                    $"({MaxHistoryFileBytes}); se ignora y el próximo " +
                    "guardado lo reescribirá acotado.";
                return;
            }

            var records = JsonSerializer.Deserialize<List<ClientHistoryRecord>>(
                File.ReadAllText(_path), JsonOptions);
            if (records is null)
                return;

            foreach (ClientHistoryRecord? record in records)
            {
                if (record is null)
                    continue;
                string? normalized = MacAddressInfo.Normalize(record.MacAddress);
                if (normalized is null)
                    continue;
                record.MacAddress = normalized;
                record.CustomName = TrimTo(record.CustomName, 64);
                record.DeviceName = TrimTo(record.DeviceName, 64);
                record.LastIpAddress = TrimTo(record.LastIpAddress, 45);
                if (record.DeviceName is not null
                    && record.DeviceNamePriority
                        is < (int)ClientNamePriority.WifiDirect
                        or > (int)ClientNamePriority.Dhcp)
                {
                    // Archivo anterior a M-17 (o prioridad corrupta):
                    // nombre conocido de fuente desconocida.
                    record.DeviceNamePriority =
                        (int)ClientNamePriority.Resolver;
                }
                _records[normalized] = record;
            }

            int before = _records.Count;
            PruneLocked(protectMac: null);
            if (_records.Count != before)
                MarkDirtyLocked(force: true);
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            _loadWarning =
                $"No se pudo leer el historial de clientes ({Path.GetFileName(_path)}): " +
                $"{ex.Message} Se empieza con historial vacío; el próximo guardado " +
                "reescribirá el archivo.";
        }
    }

    private static string? TrimTo(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static ClientHistoryRecord Clone(ClientHistoryRecord record) => new()
    {
        MacAddress = record.MacAddress,
        CustomName = record.CustomName,
        DeviceName = record.DeviceName,
        DeviceNamePriority = record.DeviceNamePriority,
        LastIpAddress = record.LastIpAddress,
        FirstSeenEver = record.FirstSeenEver,
        LastSeenEver = record.LastSeenEver,
        TimesSeen = record.TimesSeen,
    };
}

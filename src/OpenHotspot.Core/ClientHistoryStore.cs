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
// Si el archivo está corrupto se empieza de cero (con aviso en el log): el
// historial es memoria útil, no debe impedir arrancar el hotspot.

using System.Text.Json;

namespace OpenHotspot.Core;

/// <summary>Registro histórico de un cliente, tal como se guarda en clients.json.</summary>
public sealed class ClientHistoryRecord
{
    public string MacAddress { get; set; } = "";
    public string? CustomName { get; set; }
    public string? DeviceName { get; set; }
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

    private readonly string _path;
    private readonly HotspotLogger _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, ClientHistoryRecord> _records =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _loaded;
    private bool _dirty;
    private DateTimeOffset _lastSave = DateTimeOffset.MinValue;

    public ClientHistoryStore(HotspotLogger? logger = null)
        : this(AppPaths.ClientsPath, logger ?? new HotspotLogger())
    {
    }

    internal ClientHistoryStore(string path, HotspotLogger log)
    {
        _path = path;
        _log = log;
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

            _dirty = true;
            SaveLocked(force: isNew);
            return isNew;
        }
    }

    /// <summary>
    /// Pone (o quita, con null/vacío) el nombre personalizado de una MAC.
    /// Crea el registro si no existía, para poder nombrar un dispositivo
    /// antes de que se conecte. Guarda inmediatamente.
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
            _dirty = true;
            SaveLocked(force: true);
            _log.Info(name is null
                ? $"Nombre personalizado retirado para el cliente {normalized}."
                : $"Cliente {normalized} renombrado a «{name}».");
            return Clone(record);
        }
    }

    /// <summary>Guarda si hay cambios pendientes (parada limpia).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            if (_loaded)
                SaveLocked(force: true);
        }
    }

    /// <summary>
    /// Anota el nombre de dispositivo detectado para una MAC. Crea el
    /// registro si no existía: el hostname DHCP (opción 12) llega en el
    /// DISCOVER, antes de que el cliente tenga IP y aparezca en ARP, y
    /// perderlo sería perder la única vía en Android que no responden a
    /// mDNS/NetBIOS. Sin <paramref name="overwriteExisting"/> solo rellena
    /// si no había nombre; con él (DHCP, la fuente más fiable) actualiza
    /// si cambió. Nunca toca el nombre personalizado. Devuelve true si el
    /// nombre era nuevo o cambió.
    /// </summary>
    internal bool NoteDeviceName(
        string macAddress, string deviceName, bool overwriteExisting = false)
    {
        string? normalized = MacAddressInfo.Normalize(macAddress);
        if (normalized is null || string.IsNullOrWhiteSpace(deviceName))
            return false;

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

            if (!string.IsNullOrWhiteSpace(record.DeviceName)
                && (!overwriteExisting
                    || string.Equals(
                        record.DeviceName, name, StringComparison.Ordinal)))
            {
                return false;
            }

            record.DeviceName = name;
            _dirty = true;
            // Evento raro (descubrir el nombre una vez): guardar ya,
            // sin esperar al throttle de "última vez visto".
            SaveLocked(force: true);
            return true;
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded)
            return;
        _loaded = true;

        try
        {
            if (!File.Exists(_path))
                return;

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
                _records[normalized] = record;
            }
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            _log.Warn(
                $"No se pudo leer el historial de clientes ({Path.GetFileName(_path)}): " +
                $"{ex.Message} Se empieza con historial vacío; el próximo guardado " +
                "reescribirá el archivo.");
        }
    }

    private void SaveLocked(bool force)
    {
        if (!_dirty)
            return;

        DateTimeOffset now = DateTimeOffset.Now;
        if (!force && now - _lastSave < SaveThrottle)
            return;

        try
        {
            string json = JsonSerializer.Serialize(
                _records.Values.OrderBy(r => r.FirstSeenEver).ToList(), JsonOptions);
            RestrictedFileSecurity.WriteAllTextRestricted(_path, json, _log);
            _dirty = false;
            _lastSave = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sin permiso (p. ej. modo directo sin elevar y archivo del
            // servicio): el historial en memoria sigue funcionando.
            _log.Warn($"No se pudo guardar el historial de clientes: {ex.Message}");
        }
    }

    private static ClientHistoryRecord Clone(ClientHistoryRecord record) => new()
    {
        MacAddress = record.MacAddress,
        CustomName = record.CustomName,
        DeviceName = record.DeviceName,
        LastIpAddress = record.LastIpAddress,
        FirstSeenEver = record.FirstSeenEver,
        LastSeenEver = record.LastSeenEver,
        TimesSeen = record.TimesSeen,
    };
}

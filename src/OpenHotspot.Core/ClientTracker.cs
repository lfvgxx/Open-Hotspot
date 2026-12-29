// Clientes del hotspot a partir de la tabla de vecinos IPv4 (ARP) de
// Windows, vía P/Invoke GetIpNetTable2 (iphlpapi.dll, MIB_IPNET_TABLE2).
// Se filtra a la subred /24 de ICS (ScopeAddress) excluyendo la propia
// dirección del hotspot, broadcast/multicast y entradas incompletas.
//
// Fase 2: cada cliente se enriquece con fabricante por OUI, detección de
// MAC aleatoria, nombre personalizado/dispositivo e historial persistente
// (ClientHistoryStore). La sesión actual (desde que arrancó el hotspot) se
// mantiene en memoria; el historial sobrevive en clients.json.
//
// Nombre de dispositivo automático: ICS no expone las concesiones DHCP.
// La vía principal es la escucha pasiva DHCP (DhcpNameListener): el
// hostname de la opción 12 que el cliente anuncia al pedir IP, igual que
// lo lee Connectify con su DHCP propio. Como complemento, al ver un
// cliente sin nombre se lanza en segundo plano ClientNameResolver
// (mDNS/NetBIOS/LLMNR/DNS inverso) con reintentos espaciados. Todo se
// persiste vía NoteName/NoteDeviceName y nunca pisa el nombre
// personalizado (CustomName manda en Enrich).
//
// Tiempo real (2026-12-28, pedido de Leo): la lista se alimenta por
// eventos —petición de asociación Wi-Fi Direct y concesión/renovación/
// liberación DHCP crean o actualizan la entrada al instante— y ARP queda
// como red de seguridad: solo las entradas Reachable/Permanent refrescan
// "visto", y a quien lleva unos segundos sin verse se le manda una sonda
// ARP activa (SendARP). IsConnected = visto hace menos de 20 s y sin
// evento de desconexión. Latencia típica: asociación/IP <1 s por evento,
// desconexión silenciosa ~20 s (ventana) en vez de los 90 s + expiración
// de la tabla ARP de antes. Wi-Fi Direct legacy no avisa de la
// desasociación: sin RELEASE DHCP, el silencio es la única señal.

using System.Net;
using System.Runtime.InteropServices;

namespace OpenHotspot.Core;

internal sealed class ClientTracker
{
    /// <summary>Visto hace menos de esto = se considera conectado.</summary>
    private static readonly TimeSpan ConnectedWindow = TimeSpan.FromSeconds(20);

    /// <summary>Hueco sin verse tras el que se cuenta como reconexión nueva.</summary>
    private static readonly TimeSpan ReconnectGap = TimeSpan.FromMinutes(3);

    private sealed class SessionEntry
    {
        public required string MacAddress { get; init; }
        public string? IpAddress { get; set; }
        public string? DeviceName { get; set; }
        // Prioridad de la fuente de DeviceName (M-17): una fuente
        // debil (Wi-Fi Direct) no pisa a una fuerte (DHCP).
        public ClientNamePriority DeviceNamePriority { get; set; }
        public DateTimeOffset FirstSeen { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public DateTimeOffset ConnectedSince { get; set; }
        // True si ya se registro que dejo de verse en ARP (para no
        // repetir la linea en cada refresco).
        public bool GoneLogged { get; set; }
        // Evento explicito de desconexion (RELEASE/DECLINE DHCP): manda
        // sobre la ventana de silencio hasta que un evento o sonda lo
        // vuelva a ver.
        public bool Disconnected { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, SessionEntry> _session =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ClientHistoryStore _history;

    // Estado del descubrimiento de nombre por MAC: evita duplicar consultas
    // en vuelo y martillar a un cliente que no responde.
    private readonly HashSet<string> _resolvingNames =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, NameAttempt> _nameAttempts =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed class NameAttempt
    {
        public required string IpAddress { get; set; }
        public DateTimeOffset LastAttempt { get; set; }
        public int Attempts { get; set; }
        public bool FailureLogged { get; set; }
    }

    public ClientTracker(ClientHistoryStore history)
    {
        _history = history;
    }

    public ClientHistoryStore History => _history;

    /// <summary>Reloj inyectable para tests.</summary>
    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    // Sondas ARP activas en vuelo / ultimo intento por MAC.
    private readonly HashSet<string> _probing = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastProbe =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Clientes de la sesión actual, por orden de primera vez.</summary>
    public IReadOnlyList<HotspotClient> Snapshot(bool hotspotActive)
    {
        DateTimeOffset now = Clock();
        lock (_gate)
        {
            return _session.Values
                .OrderBy(e => e.FirstSeen)
                .Select(e => Enrich(e, now, hotspotActive))
                .ToList();
        }
    }

    /// <summary>
    /// Historial completo: todos los clientes conocidos alguna vez, con los
    /// de la sesión actual marcados como conectados si procede.
    /// </summary>
    public IReadOnlyList<HotspotClient> HistorySnapshot(bool hotspotActive)
    {
        DateTimeOffset now = Clock();
        IReadOnlyList<ClientHistoryRecord> records = _history.Snapshot();
        lock (_gate)
        {
            var result = new List<HotspotClient>(records.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ClientHistoryRecord record in records)
            {
                seen.Add(record.MacAddress);
                result.Add(_session.TryGetValue(record.MacAddress, out SessionEntry? entry)
                    ? Enrich(entry, now, hotspotActive, record)
                    : FromHistory(record));
            }

            // Sesión sin registro histórico (no debería pasar: NoteSeen crea
            // el registro, pero si el guardado falló por permisos sí puede).
            foreach (SessionEntry entry in _session.Values)
            {
                if (!seen.Contains(entry.MacAddress))
                    result.Add(Enrich(entry, now, hotspotActive));
            }

            return result
                .OrderByDescending(c => c.HistoryLastSeen ?? c.LastSeen)
                .ToList();
        }
    }

    /// <summary>Empieza sesión nueva (arranque del hotspot); el historial queda.</summary>
    public void ClearSession()
    {
        lock (_gate)
        {
            _session.Clear();
            // Sesión nueva: quien siga sin nombre merece un intento inmediato.
            _nameAttempts.Clear();
            // M-12: sin esto _lastProbe acumulaba una entrada por MAC
            // para siempre entre sesiones. Las sondas en vuelo
            // (_probing) se retiran solas al terminar.
            _lastProbe.Clear();
        }
    }

    /// <summary>Guarda el historial pendiente (parada del hotspot).</summary>
    public void FlushHistory() => _history.Flush();

    /// <summary>
    /// Relee la tabla ARP, actualiza sesión e historial y devuelve los
    /// clientes vistos por primera vez en esta sesión (para ClientSeen).
    /// Si el P/Invoke falla, registra y devuelve vacío: se conserva lo
    /// conocido.
    /// </summary>
    public IReadOnlyList<HotspotClient> Refresh(IPAddress scopeAddress, HotspotLogger log)
    {
        List<(string Mac, string Ip, bool Fresh)> entries;
        try
        {
            entries = ReadArpTable(scopeAddress);
        }
        catch (Exception ex)
        {
            log.Error("No se pudo leer la tabla ARP de clientes; se devuelve lo conocido.", ex);
            return Array.Empty<HotspotClient>();
        }

        var newClients = new List<HotspotClient>();
        var toResolve = new List<(string Mac, string Ip)>();
        // M-12: ni log ni escritura de historial bajo _gate; se
        // recogen aqui y se emiten al soltarlo.
        var logLines = new List<string>();
        DateTimeOffset now = Clock();

        lock (_gate)
        {
            foreach ((string mac, string ip, bool fresh) in entries)
            {
                if (_session.TryGetValue(mac, out SessionEntry? existing))
                {
                    TimeSpan gap = now - existing.LastSeen;
                    bool reconnected = fresh && gap > ReconnectGap;
                    if (reconnected)
                        existing.ConnectedSince = now;
                    // Reaparicion tras dejar de verse: queda en el log
                    // con el hueco, para diagnosticar desconexiones
                    // (p. ej. el telefono que se cae solo del hotspot).
                    if (fresh && existing.GoneLogged)
                    {
                        logLines.Add(
                            $"Cliente {mac} ({ip}) vuelve a verse en el " +
                            $"hotspot tras {gap.TotalSeconds:0} s sin verse " +
                            "en ARP.");
                        existing.GoneLogged = false;
                    }
                    existing.IpAddress = ip;
                    // Una entrada ARP Stale/Delay/Probe puede sobrevivir
                    // minutos a la desasociacion: no refresca "visto".
                    // Solo Reachable/Permanent (o la sonda activa de
                    // abajo) prueba presencia ahora.
                    if (fresh)
                    {
                        existing.LastSeen = now;
                        existing.Disconnected = false;
                        _history.NoteSeen(mac, ip, newSession: reconnected, now);
                    }
                }
                else
                {
                    var entry = new SessionEntry
                    {
                        MacAddress = mac,
                        IpAddress = ip,
                        FirstSeen = now,
                        LastSeen = now,
                        ConnectedSince = now,
                    };
                    _session[mac] = entry;
                    bool firstEver = _history.NoteSeen(mac, ip, newSession: true, now);
                    HotspotClient client = Enrich(entry, now, hotspotActive: true);
                    newClients.Add(client);
                    logLines.Add(
                        $"Cliente {(firstEver ? "nuevo" : "conocido")} en el hotspot: " +
                        $"{client.MacAddress} ({client.IpAddress})" +
                        (client.Vendor is not null ? $", fabricante {client.Vendor}" : "") +
                        (client.IsRandomizedMac ? ", MAC aleatoria" : "") +
                        (client.Name is not null ? $", «{client.Name}»" : "") + ".");
                }

                if (ShouldResolveName(mac, ip, now))
                    toResolve.Add((mac, ip));
            }

            // Desapariciones: quien lleva mas que la ventana de
            // "conectado" sin verse en ARP se registra una vez. ARP
            // puede tardar en expirar entradas, asi que esto marca el
            // "dejo de verse", no el instante exacto de desasociacion;
            // combinado con DHCP (RELEASE/renovacion) y el AP en el
            // log, permite reconstruir una desconexion.
            foreach (SessionEntry entry in _session.Values)
            {
                if (!entry.GoneLogged
                    && now - entry.LastSeen > ConnectedWindow)
                {
                    entry.GoneLogged = true;
                    logLines.Add(
                        $"Cliente {entry.MacAddress} ({entry.IpAddress}) " +
                        $"deja de verse en el hotspot (ultima vez en ARP " +
                        $"hace {(now - entry.LastSeen).TotalSeconds:0} s; " +
                        "puede ser desasociacion, suspension Wi-Fi del " +
                        "dispositivo o que cambio de red).");
                }
            }
        }

        foreach (string line in logLines)
            log.Info(line);
        // Escritura del historial fuera de _gate (M-12): NoteSeen solo
        // toco memoria dentro del lock.
        _history.PersistIfNeeded();

        // Sondas ARP activas a quien lleva unos segundos sin verse:
        // convierte la expiracion pasiva de la tabla de Windows en una
        // respuesta en ~1 s si el cliente sigue ahi.
        LaunchProbes(log, now);

        // Fuera del lock y en segundo plano: descubrir el nombre jamás
        // debe retrasar el refresco de clientes ni la UI.
        foreach ((string mac, string ip) in toResolve)
            _ = ResolveNameInBackgroundAsync(mac, ip, scopeAddress, log);

        return newClients;
    }

    /// <summary>
    /// True si toca intentar descubrir el nombre de este cliente: no tiene
    /// nombre de dispositivo (ni en sesión ni en historial), no hay otra
    /// consulta en vuelo para su MAC y ha pasado el tiempo de espera desde
    /// el último intento (inmediato la primera vez o si cambió de IP,
    /// después 30 s y luego cada 60 s). Llamar con _gate adquirido; marca
    /// la MAC como en vuelo si devuelve true.
    /// </summary>
    private bool ShouldResolveName(string mac, string ip, DateTimeOffset now)
    {
        if (_resolvingNames.Contains(mac))
            return false;

        // Solo un nombre de prioridad Resolver o superior cierra la
        // busqueda (M-17): si solo hay nombre Wi-Fi Direct, mDNS/
        // NetBIOS/LLMNR aun pueden mejorarlo.
        ClientHistoryRecord? record = _history.Find(mac);
        bool hasName =
            (_session.TryGetValue(mac, out SessionEntry? entry)
                && !string.IsNullOrWhiteSpace(entry.DeviceName)
                && entry.DeviceNamePriority >= ClientNamePriority.Resolver)
            || (!string.IsNullOrWhiteSpace(record?.DeviceName)
                && record!.DeviceNamePriority
                    >= (int)ClientNamePriority.Resolver);
        if (hasName)
            return false;

        if (_nameAttempts.TryGetValue(mac, out NameAttempt? attempt)
            && string.Equals(attempt.IpAddress, ip, StringComparison.Ordinal))
        {
            TimeSpan wait = attempt.Attempts <= 1
                ? TimeSpan.FromSeconds(30)
                : TimeSpan.FromSeconds(60);
            if (now - attempt.LastAttempt < wait)
                return false;
        }

        _resolvingNames.Add(mac);
        return true;
    }

    private async Task ResolveNameInBackgroundAsync(
        string mac, string ip, IPAddress scopeAddress, HotspotLogger log)
    {
        try
        {
            ClientNameResolver.Result? result = IPAddress.TryParse(ip, out IPAddress? address)
                ? await ClientNameResolver.ResolveAsync(address, scopeAddress)
                    .ConfigureAwait(false)
                : null;

            bool logFailure = false;
            lock (_gate)
            {
                if (!_nameAttempts.TryGetValue(mac, out NameAttempt? attempt)
                    || !string.Equals(attempt.IpAddress, ip, StringComparison.Ordinal))
                {
                    attempt = new NameAttempt { IpAddress = ip };
                    _nameAttempts[mac] = attempt;
                }
                attempt.LastAttempt = DateTimeOffset.Now;
                attempt.Attempts++;
                if (result is null && !attempt.FailureLogged)
                {
                    attempt.FailureLogged = true;
                    logFailure = true;
                }
            }

            if (result is not null)
            {
                NoteName(mac, result.Name, ClientNamePriority.Resolver);
                log.Info(
                    $"Nombre de dispositivo descubierto para {mac} ({ip}): " +
                    $"«{result.Name}» vía {result.Method}.");
            }
            else if (logFailure)
            {
                log.Info(
                    $"Sin nombre de dispositivo para {mac} ({ip}): no respondió " +
                    "a mDNS/NetBIOS/LLMNR/DNS inverso; si anuncia hostname por " +
                    "DHCP (opción 12) se aprenderá al reconectarse, y siempre " +
                    "se puede renombrar a mano.");
            }
        }
        catch (Exception ex)
        {
            // El resolvedor ya traga sus fallos; esto es solo red de seguridad.
            log.Warn($"Falló el descubrimiento de nombre de {mac} ({ip}): {ex.Message}");
        }
        finally
        {
            lock (_gate)
                _resolvingNames.Remove(mac);
        }
    }

    /// <summary>
    /// Evento en tiempo real de presencia: asociacion Wi-Fi Direct o
    /// concesion/renovacion DHCP. Crea la entrada de sesion al instante
    /// (sin esperar al sondeo ARP) o la refresca. Devuelve el cliente si
    /// es nuevo en la sesion, para que el motor dispare ClientSeen.
    /// </summary>
    public HotspotClient? NoteClientEvent(
        string macAddress, string? ipAddress, string? deviceName,
        string source, HotspotLogger log)
    {
        string? mac = MacAddressInfo.Normalize(macAddress);
        if (mac is null)
            return null;

        // Prioridad de la fuente del nombre (M-17): el motor pasa
        // "concesion/renovacion DHCP" (hostname opcion 12, la fuente
        // mas fiable) o "asociacion Wi-Fi Direct" (la mas debil, no
        // debe pisar al hostname DHCP/mDNS ya conocido).
        ClientNamePriority priority =
            source.Contains("DHCP", StringComparison.OrdinalIgnoreCase)
                ? ClientNamePriority.Dhcp
                : source.Contains("Wi-Fi Direct", StringComparison.OrdinalIgnoreCase)
                    ? ClientNamePriority.WifiDirect
                    : ClientNamePriority.Resolver;

        DateTimeOffset now = Clock();
        HotspotClient? result = null;
        string? logLine = null;
        lock (_gate)
        {
            if (_session.TryGetValue(mac, out SessionEntry? existing))
            {
                TimeSpan gap = now - existing.LastSeen;
                if (existing.GoneLogged || existing.Disconnected)
                {
                    logLine =
                        $"Cliente {mac} ({ipAddress ?? existing.IpAddress}) " +
                        $"vuelve a verse en el hotspot tras " +
                        $"{gap.TotalSeconds:0} s sin verse (evento {source}).";
                    if (gap > ReconnectGap)
                        existing.ConnectedSince = now;
                }
                existing.GoneLogged = false;
                existing.Disconnected = false;
                existing.LastSeen = now;
                if (!string.IsNullOrWhiteSpace(ipAddress))
                    existing.IpAddress = ipAddress;
                ApplySessionNameLocked(existing, deviceName, priority);
                _history.NoteSeen(mac, existing.IpAddress,
                    newSession: gap > ReconnectGap, now);
                if (!string.IsNullOrWhiteSpace(deviceName))
                    _history.NoteDeviceName(mac, deviceName, priority);
            }
            else
            {
                var entry = new SessionEntry
                {
                    MacAddress = mac,
                    IpAddress = ipAddress,
                    FirstSeen = now,
                    LastSeen = now,
                    ConnectedSince = now,
                };
                ApplySessionNameLocked(entry, deviceName, priority);
                _session[mac] = entry;
                bool firstEver = _history.NoteSeen(mac, ipAddress,
                    newSession: true, now);
                if (!string.IsNullOrWhiteSpace(deviceName))
                    _history.NoteDeviceName(mac, deviceName, priority);
                HotspotClient client = Enrich(entry, now, hotspotActive: true);
                logLine =
                    $"Cliente {(firstEver ? "nuevo" : "conocido")} en el hotspot: " +
                    $"{client.MacAddress} ({client.IpAddress ?? "sin IP aun"})" +
                    (client.Name is not null ? $", «{client.Name}»" : "") +
                    $" (evento {source}, tiempo real).";
                result = client;
            }
        }

        // M-12: log y escritura de historial fuera de _gate.
        if (logLine is not null)
            log.Info(logLine);
        _history.PersistIfNeeded();
        return result;
    }

    /// <summary>
    /// Aplica un nombre a la entrada de sesion solo si su fuente es
    /// igual o mas fiable que la del nombre actual (M-17). Llamar con
    /// _gate adquirido.
    /// </summary>
    private static void ApplySessionNameLocked(
        SessionEntry entry, string? deviceName, ClientNamePriority priority)
    {
        if (string.IsNullOrWhiteSpace(deviceName)
            || priority == ClientNamePriority.None)
        {
            return;
        }
        string trimmed = deviceName.Trim();
        if (!string.IsNullOrWhiteSpace(entry.DeviceName)
            && priority < entry.DeviceNamePriority)
        {
            return;
        }
        entry.DeviceName = trimmed;
        entry.DeviceNamePriority = priority;
    }

    /// <summary>
    /// Evento explicito de desconexion (RELEASE/DECLINE DHCP): el
    /// cliente pasa a desconectado ya, sin esperar a la ventana de
    /// silencio. Wi-Fi Direct legacy no avisa de la desasociacion, asi
    /// que sin este evento manda la sonda ARP + ventana de 20 s.
    /// </summary>
    public void NoteDisconnected(
        string macAddress, string reason, HotspotLogger log)
    {
        string? mac = MacAddressInfo.Normalize(macAddress);
        if (mac is null)
            return;
        string? logLine = null;
        lock (_gate)
        {
            if (_session.TryGetValue(mac, out SessionEntry? entry)
                && !entry.Disconnected)
            {
                entry.Disconnected = true;
                entry.GoneLogged = true;
                logLine =
                    $"Cliente {mac} ({entry.IpAddress}) desconectado " +
                    $"({reason}, evento en tiempo real).";
            }
        }
        if (logLine is not null)
            log.Info(logLine);
    }

    /// <summary>
    /// Sonda ARP activa (SendARP) a clientes de sesion sin verse hace
    /// mas de 4 s, como mucho una por cliente cada 4 s y en segundo
    /// plano. Si responde, refresca "visto" y registra la reaparicion;
    /// si no, la ventana de 20 s lo marcara desconectado en el proximo
    /// refresco. Asi la desconexion silenciosa se detecta en ~20 s y
    /// no cuando Windows expire la entrada ARP (minutos).
    /// </summary>
    private void LaunchProbes(HotspotLogger log, DateTimeOffset now)
    {
        var targets = new List<(string Mac, string Ip)>();
        lock (_gate)
        {
            foreach (SessionEntry entry in _session.Values)
            {
                if (entry.Disconnected || entry.IpAddress is null)
                    continue;
                if (now - entry.LastSeen < TimeSpan.FromSeconds(4))
                    continue;
                if (_probing.Contains(entry.MacAddress))
                    continue;
                if (_lastProbe.TryGetValue(entry.MacAddress, out var last)
                    && now - last < TimeSpan.FromSeconds(4))
                    continue;
                _probing.Add(entry.MacAddress);
                _lastProbe[entry.MacAddress] = now;
                targets.Add((entry.MacAddress, entry.IpAddress));
            }
        }

        foreach ((string mac, string ip) in targets)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    if (!ProbeArp(ip))
                        return;
                    DateTimeOffset seenAt = Clock();
                    string? logLine = null;
                    lock (_gate)
                    {
                        if (_session.TryGetValue(mac, out SessionEntry? entry))
                        {
                            TimeSpan gap = seenAt - entry.LastSeen;
                            if (entry.GoneLogged)
                            {
                                logLine =
                                    $"Cliente {mac} ({ip}) vuelve a verse en el " +
                                    $"hotspot tras {gap.TotalSeconds:0} s sin " +
                                    "verse (sonda ARP).";
                                entry.GoneLogged = false;
                            }
                            entry.LastSeen = seenAt;
                        }
                    }
                    if (logLine is not null)
                        log.Info(logLine);
                }
                catch
                {
                    // Sonda best-effort: el silencio ya es la senal.
                }
                finally
                {
                    lock (_gate)
                        _probing.Remove(mac);
                }
            });
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint SendARP(
        uint destIp, uint srcIp, byte[] macAddress, ref uint macLength);

    private static bool ProbeArp(string ipAddress)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        if (!IPAddress.TryParse(ipAddress, out IPAddress? ip))
            return false;
        var mac = new byte[6];
        uint length = (uint)mac.Length;
        uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
        return SendARP(dest, 0, mac, ref length) == 0 && length == 6;
    }

    /// <summary>
    /// Pone nombre de dispositivo a un cliente (petición Wi-Fi Direct con
    /// MAC identificable, resolución mDNS/NetBIOS o hostname DHCP opción
    /// 12). No crea clientes de sesión nuevos: anunciar nombre no garantiza
    /// que el dispositivo llegara a unirse por la clave WPA2; aparecerá en
    /// sesión cuando ARP lo vea, ya con nombre desde el historial. El
    /// historial sí crea el registro si faltaba, porque el DISCOVER DHCP
    /// llega antes que la IP/ARP. La prioridad de la fuente manda
    /// (M-17): <paramref name="overwriteExisting"/> equivale a fuente
    /// DHCP (la más fiable, sustituye a mDNS/Wi-Fi Direct); sin él, a
    /// mDNS/NetBIOS/LLMNR, que no pisa un hostname DHCP. El
    /// personalizado nunca se toca. Devuelve true si el nombre era
    /// nuevo o cambió.
    /// </summary>
    public bool NoteName(
        string macAddress, string name, bool overwriteExisting = false) =>
        NoteName(
            macAddress, name,
            overwriteExisting
                ? ClientNamePriority.Dhcp
                : ClientNamePriority.Resolver);

    /// <summary>NoteName con prioridad de fuente explícita (M-17).</summary>
    internal bool NoteName(
        string macAddress, string name, ClientNamePriority priority)
    {
        if (string.IsNullOrWhiteSpace(name)
            || priority == ClientNamePriority.None)
        {
            return false;
        }

        string? normalized = MacAddressInfo.Normalize(macAddress);
        if (normalized is null)
            return false;

        string trimmed = name.Trim();
        bool sessionChanged = false;
        lock (_gate)
        {
            if (_session.TryGetValue(normalized, out SessionEntry? existing))
            {
                string? before = existing.DeviceName;
                ApplySessionNameLocked(existing, trimmed, priority);
                sessionChanged = !string.Equals(
                    before, existing.DeviceName, StringComparison.Ordinal);
            }
        }
        bool historyChanged = _history.NoteDeviceName(
            normalized, trimmed, priority);
        // M-12: la escritura, fuera de _gate (NoteDeviceName es memoria).
        _history.PersistIfNeeded();
        return sessionChanged || historyChanged;
    }

    /// <summary>
    /// Renombra un cliente por MAC (persistente). Devuelve el cliente
    /// enriquecido resultante, esté o no en la sesión actual.
    /// </summary>
    public HotspotClient Rename(string macAddress, string? customName, bool hotspotActive)
    {
        ClientHistoryRecord record = _history.Rename(macAddress, customName);
        DateTimeOffset now = Clock();
        lock (_gate)
        {
            return _session.TryGetValue(record.MacAddress, out SessionEntry? entry)
                ? Enrich(entry, now, hotspotActive, record)
                : FromHistory(record);
        }
    }

    private HotspotClient Enrich(
        SessionEntry entry, DateTimeOffset now, bool hotspotActive,
        ClientHistoryRecord? record = null)
    {
        record ??= _history.Find(entry.MacAddress);
        bool isConnected = hotspotActive && !entry.Disconnected
            && now - entry.LastSeen <= ConnectedWindow;
        DateTimeOffset sessionEnd = isConnected ? now : entry.LastSeen;
        string? customName = record?.CustomName;
        // M-17: entre el nombre de sesion y el del historial gana el de
        // fuente mas fiable (una asociacion Wi-Fi Direct de esta sesion
        // no tapa el hostname DHCP guardado); a igual prioridad, el de
        // sesion, que es el mas reciente.
        string? deviceName =
            string.IsNullOrWhiteSpace(entry.DeviceName)
                ? record?.DeviceName
                : string.IsNullOrWhiteSpace(record?.DeviceName)
                    || (int)entry.DeviceNamePriority
                        >= record!.DeviceNamePriority
                    ? entry.DeviceName
                    : record.DeviceName;

        return new HotspotClient(
            MacAddress: entry.MacAddress,
            IpAddress: entry.IpAddress,
            Name: customName ?? deviceName,
            FirstSeen: entry.FirstSeen,
            LastSeen: entry.LastSeen,
            Vendor: MacAddressInfo.VendorFor(entry.MacAddress),
            IsRandomizedMac: MacAddressInfo.IsRandomized(entry.MacAddress),
            CustomName: customName,
            DeviceName: deviceName,
            HistoryFirstSeen: record?.FirstSeenEver ?? entry.FirstSeen,
            HistoryLastSeen: record?.LastSeenEver ?? entry.LastSeen,
            ConnectedSince: entry.ConnectedSince,
            IsConnected: isConnected,
            SessionSeconds: Math.Max(0, (sessionEnd - entry.ConnectedSince).TotalSeconds),
            TimesSeen: record?.TimesSeen ?? 1);
    }

    private static HotspotClient FromHistory(ClientHistoryRecord record) => new(
        MacAddress: record.MacAddress,
        IpAddress: record.LastIpAddress,
        Name: record.CustomName ?? record.DeviceName,
        FirstSeen: record.FirstSeenEver,
        LastSeen: record.LastSeenEver,
        Vendor: MacAddressInfo.VendorFor(record.MacAddress),
        IsRandomizedMac: MacAddressInfo.IsRandomized(record.MacAddress),
        CustomName: record.CustomName,
        DeviceName: record.DeviceName,
        HistoryFirstSeen: record.FirstSeenEver,
        HistoryLastSeen: record.LastSeenEver,
        ConnectedSince: null,
        IsConnected: false,
        SessionSeconds: 0,
        TimesSeen: record.TimesSeen);

    // ---- Tabla ARP vía GetIpNetTable2 ----

    private const ushort AfInet = 2;

    // NL_NEIGHBOR_STATE
    private const int NeighborUnreachable = 0;
    private const int NeighborIncomplete = 1;
    // NL_NEIGHBOR_STATE: Probe=2, Delay=3, Stale=4, Reachable=5,
    // Permanent=6. Solo Reachable/Permanent prueban presencia ahora.

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetIpNetTable2(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern void FreeMibTable(IntPtr memory);

    /// <summary>
    /// MIB_IPNET_ROW2 con layout explícito (x64). Solo se declaran los
    /// campos que se leen; el tamaño total (88 bytes) y los offsets son los
    /// de la estructura nativa:
    ///   0   SOCKADDR_INET Address (28 bytes; familia en 0, IPv4 en 4)
    ///   32  NET_LUID InterfaceLuid (tras InterfaceIndex en 28)
    ///   40  UCHAR PhysicalAddress[32]
    ///   72  ULONG PhysicalAddressLength
    ///   76  NL_NEIGHBOR_STATE State
    ///   80  Flags, 84 ULONG ReachabilityTime
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = 88)]
    private struct MibIpNetRow2
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(4)] public byte Ip0;
        [FieldOffset(5)] public byte Ip1;
        [FieldOffset(6)] public byte Ip2;
        [FieldOffset(7)] public byte Ip3;
        [FieldOffset(40)] public byte Mac0;
        [FieldOffset(41)] public byte Mac1;
        [FieldOffset(42)] public byte Mac2;
        [FieldOffset(43)] public byte Mac3;
        [FieldOffset(44)] public byte Mac4;
        [FieldOffset(45)] public byte Mac5;
        [FieldOffset(72)] public uint PhysicalAddressLength;
        [FieldOffset(76)] public int State;
    }

    private static List<(string Mac, string Ip, bool Fresh)> ReadArpTable(IPAddress scopeAddress)
    {
        var result = new List<(string, string, bool)>();
        byte[] scope = scopeAddress.GetAddressBytes();

        uint error = GetIpNetTable2(AfInet, out IntPtr table);
        if (error != 0)
        {
            throw new InvalidOperationException(
                $"GetIpNetTable2 falló con código {error}.");
        }

        try
        {
            // MIB_IPNET_TABLE2: ULONG NumEntries + relleno de alineación,
            // las filas empiezan en el offset 8.
            int count = Marshal.ReadInt32(table);
            int rowSize = Marshal.SizeOf<MibIpNetRow2>();
            IntPtr rows = table + 8;

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow2>(rows + i * rowSize);

                if (row.Family != AfInet)
                    continue;

                // Solo la subred /24 de ICS, sin la propia dirección del
                // hotspot, ni la dirección de red ni broadcast.
                if (row.Ip0 != scope[0] || row.Ip1 != scope[1] || row.Ip2 != scope[2])
                    continue;
                if (row.Ip3 == scope[3] || row.Ip3 == 0 || row.Ip3 == 255)
                    continue;

                // Entradas incompletas/inaccesibles: aún no hay cliente ahí.
                if (row.State is NeighborIncomplete or NeighborUnreachable)
                    continue;

                if (row.PhysicalAddressLength != 6)
                    continue;

                byte[] mac = { row.Mac0, row.Mac1, row.Mac2, row.Mac3, row.Mac4, row.Mac5 };

                bool allZero = mac.All(b => b == 0);
                bool broadcast = mac.All(b => b == 0xFF);
                bool multicast = (mac[0] & 0x01) != 0;
                if (allZero || broadcast || multicast)
                    continue;

                // Las permanentes de broadcast ya quedaron fuera arriba;
                // una permanente normal (raro) sí puede ser un cliente real.
                string macText = string.Join(":", mac.Select(b => b.ToString("X2")));
                string ipText = $"{row.Ip0}.{row.Ip1}.{row.Ip2}.{row.Ip3}";
                result.Add((macText, ipText, row.State is 5 or 6));
            }
        }
        finally
        {
            FreeMibTable(table);
        }

        return result;
    }
}

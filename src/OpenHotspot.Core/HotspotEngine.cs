// Motor del hotspot: orquesta AP Wi-Fi Direct + ICS en el orden probado en
// la fase 0 (primero el AP, después localizar el adaptador virtual,
// después activar ICS) y revierte en orden inverso si algo falla.
//
// Notas para quien consume (App/CLI):
//  - StartAsync/StopAsync están serializados internamente; llamarlos a la
//    vez desde varios hilos es seguro (se ponen en cola).
//  - Los eventos pueden dispararse desde hilos de fondo: la UI debe
//    marshallar a su hilo (Invoke/BeginInvoke o equivalente).
//  - ListConnections/CheckDiagnostics son síncronos y hacen COM/WMI:
//    pueden tardar un poco; no llamarlos en el hilo de UI si se puede evitar.
//  - Al quedar activo, el motor escribe runtime-state.json y vigila el
//    archivo stop-request (~1 s) para que `ohctl stop` desde otro proceso
//    detenga el hotspot.

using System.Net;
using System.Net.NetworkInformation;
using System.Security.Principal;

namespace OpenHotspot.Core;

public sealed class HotspotEngine : IDisposable
{
    private readonly HotspotLogger _log;
    private readonly ClientTracker _clientTracker;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private volatile HotspotState _state = HotspotState.Detenido;
    private volatile string? _upstreamConnectionName;
    private volatile string? _downstreamConnectionName;
    private volatile IPAddress? _scopeAddress;
    private volatile string? _currentSsid;
    private volatile bool _disposed;
    private DateTimeOffset? _startedAt;

    // Solo se tocan con _gate adquirido (salvo lectura de estado).
    private WifiDirectAp? _wifiAp;
    private IcsActivation? _icsActivation;
    private DhcpNameListener? _dhcpNameListener;
    private bool _ownsRuntimeState;
    private CancellationTokenSource? _stopWatcherCts;
    private CancellationTokenSource? _clientPollerCts;

    public HotspotEngine(
        HotspotLogger? logger = null, ClientHistoryStore? clientHistory = null)
    {
        _log = logger ?? new HotspotLogger();
        _clientTracker = new ClientTracker(
            clientHistory ?? new ClientHistoryStore(_log));
    }

    public HotspotState State => _state;

    /// <summary>Nombre de la conexión downstream (virtual Wi-Fi Direct)
    /// cuando el hotspot está en marcha; null en caso contrario.</summary>
    public string? DownstreamConnectionName => _downstreamConnectionName;

    /// <summary>Nombre de la conexión upstream elegida cuando el hotspot
    /// está en marcha; null en caso contrario.</summary>
    public string? UpstreamConnectionName => _upstreamConnectionName;

    /// <summary>SSID en marcha cuando el hotspot está activo; null si no.</summary>
    public string? CurrentSsid => _currentSsid;

    /// <summary>Cuándo quedó activo el hotspot; null si está detenido.</summary>
    public DateTimeOffset? StartedAt => _startedAt;

    /// <summary>Historial persistente de clientes que usa este motor.</summary>
    public ClientHistoryStore ClientHistory => _clientTracker.History;

    public event EventHandler<HotspotState>? StateChanged;

    /// <summary>Avisos no bloqueantes (o bloqueantes forzados) durante el
    /// arranque: filtros LWF ajenos, conflicto de subred forzado, etc.</summary>
    public event EventHandler<DiagnosticWarning>? WarningRaised;

    /// <summary>Un cliente nuevo apareció en la subred del hotspot
    /// (detectado al llamar a <see cref="GetClients"/>).</summary>
    public event EventHandler<HotspotClient>? ClientSeen;

    /// <summary>
    /// Lista las conexiones de red que conoce ICS.
    /// Lanza HotspotException "IcsUnavailable" si ICS no está disponible
    /// (normalmente: falta ejecutar como administrador).
    /// </summary>
    public IReadOnlyList<ConnectionInfo> ListConnections()
    {
        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
                throw IcsManager.IcsUnavailableException();

            return manager.Enumerate()
                .Select(c => c.Info)
                .ToList();
        }
        catch (HotspotException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HotspotException(
                "ListConnectionsFailed",
                "No se pudieron listar las conexiones de red: " + ex.Message +
                " Prueba a ejecutar como administrador.",
                ex);
        }
    }

    /// <summary>
    /// Diagnósticos previos sin tocar nada: conflicto de subred con la
    /// upstream indicada (o la automática), filtros LWF ajenos e ICS activo
    /// en otra conexión. Nunca lanza: los problemas salen como avisos
    /// bloqueantes en la lista.
    /// </summary>
    public IReadOnlyList<DiagnosticWarning> CheckDiagnostics(string? upstreamConnectionName)
    {
        var warnings = new List<DiagnosticWarning>();

        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
            {
                warnings.Add(new DiagnosticWarning(
                    "IcsUnavailable",
                    IcsManager.IcsUnavailableException().Message,
                    IsBlocking: true));
                return warnings;
            }

            List<IcsConnection> connections = manager.Enumerate();
            List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();
            IPAddress scope = Diagnostics.ScopeAddress();

            (ConnectionInfo? upstream, DiagnosticWarning? problem) =
                Diagnostics.ResolveUpstream(infos, upstreamConnectionName, scope);

            if (problem is not null)
                warnings.Add(problem);

            var lwfAdapters = new List<ConnectionInfo>();
            if (upstream is not null)
            {
                if (Diagnostics.HasSubnetConflict(upstream, scope))
                    warnings.Add(Diagnostics.SubnetConflictWarning(upstream, scope));

                List<IcsConnection> elsewhere = IcsManager.FindSharingElsewhere(
                    connections, upstream.Guid, downstreamGuid: null);
                if (elsewhere.Count > 0)
                {
                    warnings.Add(new DiagnosticWarning(
                        "IcsInUseElsewhere",
                        Diagnostics.IcsInUseElsewhereMessage(elsewhere),
                        IsBlocking: true));
                }

                lwfAdapters.Add(upstream);
            }

            lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));
            warnings.AddRange(Diagnostics.FindForeignLwfWarnings(lwfAdapters, _log));
        }
        catch (HotspotException ex)
        {
            warnings.Add(new DiagnosticWarning(ex.Code, ex.Message, IsBlocking: true));
        }
        catch (Exception ex)
        {
            _log.Error("Fallaron los diagnósticos previos.", ex);
            warnings.Add(new DiagnosticWarning(
                "DiagnosticsFailed",
                "No se pudieron completar los diagnósticos previos: " + ex.Message +
                " Prueba a ejecutar como administrador.",
                IsBlocking: true));
        }

        return warnings;
    }

    /// <summary>
    /// Diagnóstico integrado estructurado (fase 2): adaptador Wi-Fi,
    /// servicio, ICS, upstream con puerta de enlace, conflicto de subred,
    /// ICS en otra conexión y filtros LWF ajenos, cada uno con severidad y
    /// mensaje accionable. Nunca lanza. Ver <see cref="HotspotDiagnostics"/>.
    /// </summary>
    public IReadOnlyList<DiagnosticCheck> RunDiagnostics(
        string? upstreamConnectionName, bool runningInsideService = false) =>
        HotspotDiagnostics.RunAll(upstreamConnectionName, _log, runningInsideService);

    /// <summary>
    /// Arranca el hotspot: valida, comprueba administrador y diagnósticos,
    /// levanta el AP Wi-Fi Direct, localiza el adaptador virtual y activa
    /// ICS. Si ya está activo, no hace nada. Ante un fallo revierte lo que
    /// hubiera arrancado y lanza HotspotException con código y mensaje
    /// accionable en español. El estado queda en Error si el fallo fue tras
    /// arrancar el AP, y en Detenido si fue antes (validación, permisos,
    /// preflight).
    /// </summary>
    public async Task StartAsync(
        HotspotSettings settings,
        StartOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);
        options ??= new StartOptions();

        if (_state == HotspotState.Activo)
            return;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        bool apStarted = false;
        try
        {
            if (_state == HotspotState.Activo)
                return;

            if (HotspotValidation.ValidateSsid(settings.Ssid) is { } ssidError)
                throw new HotspotException("InvalidSsid", ssidError);
            if (HotspotValidation.ValidatePassword(settings.Password) is { } passwordError)
                throw new HotspotException("InvalidPassword", passwordError);

            if (!IsAdministrator())
            {
                throw new HotspotException(
                    "NotAdministrator",
                    "Open Hotspot necesita ejecutarse como administrador para crear el " +
                    "punto de acceso y compartir internet con ICS. Cierra el programa, " +
                    "haz clic derecho sobre él y elige «Ejecutar como administrador» " +
                    "(o acepta el aviso de UAC si te lo pide al abrirlo).");
            }

            SetState(HotspotState.Arrancando);
            _clientTracker.ClearSession();
            _log.Info(
                $"Arranque solicitado: SSID «{settings.Ssid}», upstream " +
                (string.IsNullOrWhiteSpace(settings.UpstreamConnectionName)
                    ? "(automático)"
                    : $"«{settings.UpstreamConnectionName}»") +
                (options.ForceSubnetConflict ? ", forzando conflicto de subred si lo hay." : "."));

            // Preflight COM/WMI fuera del hilo llamante (puede ser el de UI).
            PreflightResult preflight = await Task.Run(
                () => Preflight(settings), cancellationToken).ConfigureAwait(false);

            _scopeAddress = preflight.Scope;
            _upstreamConnectionName = preflight.Upstream.Name;
            _log.Info(
                $"Upstream elegido: «{preflight.Upstream.Name}» " +
                $"({preflight.Upstream.DeviceName}), IP " +
                $"{string.Join(", ", preflight.Upstream.IPv4Addresses)}, puerta " +
                $"{string.Join(", ", preflight.Upstream.IPv4Gateways)}. " +
                $"ICS usará la subred de {preflight.Scope}/24 para los clientes.");

            foreach (DiagnosticWarning warning in preflight.Warnings)
            {
                _log.Warn($"[{warning.Code}] {warning.Message}");
                RaiseWarning(warning);
            }

            if (preflight.SubnetConflict is not null && !options.ForceSubnetConflict)
            {
                // Antes de arrancar el AP: no se ha tocado nada.
                throw new HotspotException(
                    "SubnetConflict", preflight.SubnetConflict.Message);
            }

            // 1) AP Wi-Fi Direct legacy (orden probado en la fase 0).
            var ap = new WifiDirectAp(_log);
            ap.ConnectionRequested += OnWifiConnectionRequested;
            _wifiAp = ap;
            await ap.StartAsync(settings.Ssid, settings.Password, cancellationToken)
                .ConfigureAwait(false);
            apStarted = true;

            // 2) Localizar el adaptador virtual Wi-Fi Direct conectado.
            ConnectionInfo downstream = await Task.Run(
                () => FindDownstream(preflight.Upstream.Guid, cancellationToken),
                CancellationToken.None).ConfigureAwait(false);
            _downstreamConnectionName = downstream.Name;
            _log.Info(
                $"Downstream localizado: «{downstream.Name}» ({downstream.DeviceName}).");

            // Filtro LWF en el downstream si no se comprobó en el preflight
            // (el adaptador virtual puede no existir hasta que el AP arranca).
            if (!preflight.LwfCheckedAdapterNames.Contains(downstream.Name))
            {
                List<DiagnosticWarning> lwfWarnings = await Task.Run(
                    () => Diagnostics.FindForeignLwfWarnings(
                        new[] { downstream }, _log),
                    CancellationToken.None).ConfigureAwait(false);
                foreach (DiagnosticWarning warning in lwfWarnings)
                {
                    _log.Warn($"[{warning.Code}] {warning.Message}");
                    RaiseWarning(warning);
                }
            }

            // Escucha pasiva DHCP (hostname opción 12) antes de activar
            // ICS: así ya está oyendo cuando los clientes pidan IP. Es
            // best-effort y nunca bloquea el arranque (ver
            // DhcpNameListener); el DHCP que reparte IPs sigue siendo ICS.
            StartDhcpNameListener(preflight.Scope, downstream.Guid);

            // 3) Activar ICS: upstream pública, downstream privada.
            IcsActivation activation = await Task.Run(
                () => IcsManager.EnablePair(
                    preflight.Upstream.Name, preflight.Upstream.Guid,
                    downstream.Name, downstream.Guid, _log),
                CancellationToken.None).ConfigureAwait(false);
            _icsActivation = activation;
            _upstreamConnectionName = activation.UpstreamName;
            _downstreamConnectionName = activation.DownstreamName;

            cancellationToken.ThrowIfCancellationRequested();

            // Estado en caliente para ohctl + vigilante de stop-request.
            // Se borra primero cualquier stop-request viejo para no
            // auto-detenernos nada más arrancar.
            RuntimeStateStore.DeleteStopRequest();
            RuntimeStateStore.WriteState(new HotspotRuntimeState(
                ProcessId: Environment.ProcessId,
                Ssid: settings.Ssid,
                UpstreamConnectionName: _upstreamConnectionName,
                DownstreamConnectionName: _downstreamConnectionName,
                StartedAt: DateTimeOffset.Now,
                State: "Activo"));
            _ownsRuntimeState = true;
            _currentSsid = settings.Ssid;
            _startedAt = DateTimeOffset.Now;

            SetState(HotspotState.Activo);
            StartStopWatcher();
            StartClientPoller();
            _log.Info(
                $"Hotspot activo: SSID «{settings.Ssid}», upstream " +
                $"«{_upstreamConnectionName}» -> downstream «{_downstreamConnectionName}», " +
                $"clientes en la subred de {_scopeAddress}/24.");
        }
        catch (OperationCanceledException)
        {
            _log.Warn("Arranque cancelado; revirtiendo lo que hubiera arrancado.");
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(HotspotState.Detenido);
            throw;
        }
        catch (HotspotException ex)
        {
            _log.Error("El arranque del hotspot falló.", ex);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw;
        }
        catch (Exception ex)
        {
            var wrapped = new HotspotException(
                "StartFailed",
                "No se pudo arrancar el hotspot: " + ex.Message +
                " Revisa el log de Open Hotspot para el detalle y vuelve a intentarlo " +
                "como administrador.",
                ex);
            _log.Error("El arranque del hotspot falló.", wrapped);
            await CleanupAfterFailedStartAsync().ConfigureAwait(false);
            SetState(apStarted ? HotspotState.Error : HotspotState.Detenido);
            throw wrapped;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Detiene el hotspot: desactiva ICS solo en el par que activamos o
    /// reutilizamos, para el AP y limpia runtime-state/stop-request.
    /// Idempotente y no lanza: los fallos parciales se registran y se
    /// avisan por <see cref="WarningRaised"/>.
    /// </summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == HotspotState.Detenido
                && _wifiAp is null
                && _icsActivation is null)
            {
                return;
            }

            SetState(HotspotState.Deteniendo);
            _log.Info("Deteniendo el hotspot...");
            StopWatcher();
            StopDhcpNameListener();

            if (_icsActivation is not null)
            {
                IcsActivation activation = _icsActivation;
                _icsActivation = null;
                try
                {
                    await Task.Run(() => IcsManager.DisablePair(
                        activation.UpstreamName, activation.UpstreamGuid,
                        activation.DownstreamName, activation.DownstreamGuid,
                        _log)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error("No se pudo desactivar ICS del todo al parar.", ex);
                    RaiseWarning(new DiagnosticWarning(
                        "IcsDisableFailed", ex.Message, IsBlocking: false));
                }
            }

            if (_wifiAp is not null)
            {
                _wifiAp.ConnectionRequested -= OnWifiConnectionRequested;
                _wifiAp.Stop();
                _wifiAp = null;
            }

            if (_ownsRuntimeState)
            {
                RuntimeStateStore.ClearAll();
                _ownsRuntimeState = false;
            }

            _upstreamConnectionName = null;
            _downstreamConnectionName = null;
            _currentSsid = null;
            _startedAt = null;
            _clientTracker.FlushHistory();
            SetState(HotspotState.Detenido);
            _log.Info("Hotspot detenido.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Clientes conocidos del hotspot. Si está activo, relee la tabla ARP
    /// de la subred ICS (disparando <see cref="ClientSeen"/> por cada MAC
    /// nueva); si no, devuelve lo último conocido.
    /// </summary>
    public IReadOnlyList<HotspotClient> GetClients()
    {
        if (_state == HotspotState.Activo)
        {
            IPAddress scope = _scopeAddress ?? Diagnostics.ScopeAddress();
            IReadOnlyList<HotspotClient> newClients =
                _clientTracker.Refresh(scope, _log);

            foreach (HotspotClient client in newClients)
            {
                try
                {
                    ClientSeen?.Invoke(this, client);
                }
                catch (Exception ex)
                {
                    _log.Error("Un suscriptor de ClientSeen lanzó una excepción.", ex);
                }
            }
        }

        return _clientTracker.Snapshot(hotspotActive: _state == HotspotState.Activo);
    }

    /// <summary>
    /// Historial completo de clientes conocidos (clients.json), con los de
    /// la sesión actual enriquecidos y marcados como conectados si procede.
    /// Si el hotspot está activo, antes relee la tabla ARP como
    /// <see cref="GetClients"/>.
    /// </summary>
    public IReadOnlyList<HotspotClient> GetClientHistory()
    {
        if (_state == HotspotState.Activo)
            GetClients();
        return _clientTracker.HistorySnapshot(
            hotspotActive: _state == HotspotState.Activo);
    }

    /// <summary>
    /// Renombra un cliente por MAC de forma persistente (nombre vacío o
    /// null lo quita). Funciona esté o no conectado, e incluso antes de que
    /// se conecte por primera vez. Lanza HotspotException
    /// "InvalidMacAddress"/"InvalidClientName" si los datos no valen.
    /// </summary>
    public HotspotClient RenameClient(string macAddress, string? customName) =>
        _clientTracker.Rename(
            macAddress, customName, hotspotActive: _state == HotspotState.Activo);

    /// <summary>
    /// Detiene el hotspot si estaba en marcha (best-effort, con espera
    /// acotada) y libera el motor. No llamarlo desde un handler de eventos
    /// del propio motor durante un arranque/parada en curso.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        StopWatcher();
        StopDhcpNameListener();

        bool stopped = true;
        if (_state is HotspotState.Activo or HotspotState.Arrancando
            or HotspotState.Deteniendo or HotspotState.Error)
        {
            try
            {
                stopped = StopAsync().Wait(TimeSpan.FromSeconds(15));
                if (!stopped)
                    _log.Warn("Dispose: la parada del hotspot no terminó en 15 s.");
            }
            catch (Exception ex)
            {
                _log.Error("Dispose: falló la parada del hotspot.", ex);
            }
        }

        // Si la parada sigue en curso, no disponer el semáforo que está
        // usando; lo recogerá el GC cuando termine.
        if (stopped)
            _gate.Dispose();
    }

    // ---- Internos ----

    private sealed record PreflightResult(
        ConnectionInfo Upstream,
        IPAddress Scope,
        DiagnosticWarning? SubnetConflict,
        List<DiagnosticWarning> Warnings,
        HashSet<string> LwfCheckedAdapterNames);

    /// <summary>
    /// Comprobaciones previas a tocar nada. Lanza HotspotException si ICS
    /// no está disponible, no hay upstream o ICS está activo en otra
    /// conexión ajena. El conflicto de subred y los LWF salen como avisos:
    /// decide el llamante (forzar o no) antes de arrancar el AP.
    /// </summary>
    private PreflightResult Preflight(HotspotSettings settings)
    {
        using var manager = new IcsManager();
        if (!manager.SharingInstalled)
            throw IcsManager.IcsUnavailableException();

        List<IcsConnection> connections = manager.Enumerate();
        List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();
        IPAddress scope = Diagnostics.ScopeAddress();

        (ConnectionInfo? upstream, DiagnosticWarning? problem) = Diagnostics.ResolveUpstream(
            infos, settings.UpstreamConnectionName, scope);
        if (upstream is null)
        {
            // problem nunca es null si upstream lo es.
            throw new HotspotException(
                problem?.Code ?? "NoUpstream",
                problem?.Message ?? "No se encontró una conexión upstream.");
        }

        if (!upstream.IsUpstreamCandidate)
        {
            _log.Warn(
                $"La upstream elegida «{upstream.Name}» no parece tener internet " +
                $"(estado {upstream.StatusText}, puerta " +
                $"{(upstream.IPv4Gateways.Count > 0 ? string.Join(", ", upstream.IPv4Gateways) : "ninguna")}); " +
                "se intenta igualmente porque fue elección explícita o la única opción.");
        }

        List<IcsConnection> elsewhere = IcsManager.FindSharingElsewhere(
            connections, upstream.Guid, downstreamGuid: null);
        if (elsewhere.Count > 0)
        {
            throw new HotspotException(
                "IcsInUseElsewhere",
                Diagnostics.IcsInUseElsewhereMessage(elsewhere));
        }

        var warnings = new List<DiagnosticWarning>();
        DiagnosticWarning? subnetConflict = null;
        if (Diagnostics.HasSubnetConflict(upstream, scope))
        {
            subnetConflict = Diagnostics.SubnetConflictWarning(upstream, scope);
            warnings.Add(subnetConflict);
        }

        var lwfAdapters = new List<ConnectionInfo> { upstream };
        lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));
        warnings.AddRange(Diagnostics.FindForeignLwfWarnings(lwfAdapters, _log));

        return new PreflightResult(
            upstream,
            scope,
            subnetConflict,
            warnings,
            new HashSet<string>(
                lwfAdapters.Select(a => a.Name), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Busca el adaptador virtual Wi-Fi Direct conectado tras arrancar el
    /// AP, con reintentos durante ~10 s (Windows tarda un poco en crearlo
    /// o en marcarlo conectado).
    /// </summary>
    private ConnectionInfo FindDownstream(string upstreamGuid, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        string? seenButDisconnected = null;
        bool loggedWaiting = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using (var manager = new IcsManager())
            {
                if (!manager.SharingInstalled)
                    throw IcsManager.IcsUnavailableException();

                List<ConnectionInfo> infos = manager.Enumerate()
                    .Select(c => c.Info)
                    .ToList();

                List<ConnectionInfo> virtuals = infos
                    .Where(c => c.IsWiFiDirectVirtual
                                && IcsManager.NormalizeGuid(c.Guid)
                                    != IcsManager.NormalizeGuid(upstreamGuid))
                    .ToList();

                ConnectionInfo? connected = virtuals
                    .Where(c => c.IsConnected)
                    // Si hubiera varios, preferir el que ya comparte como
                    // privada (reutilización de un ICS anterior).
                    .OrderByDescending(c => c.SharingEnabled)
                    .FirstOrDefault();
                if (connected is not null)
                    return connected;

                seenButDisconnected = virtuals.FirstOrDefault()?.Name
                                      ?? seenButDisconnected;
            }

            if (DateTime.UtcNow >= deadline)
                break;

            if (!loggedWaiting)
            {
                _log.Info("Esperando a que aparezca el adaptador virtual Wi-Fi Direct conectado...");
                loggedWaiting = true;
            }
            Thread.Sleep(500);
        }

        throw new HotspotException(
            "NoDownstream",
            seenButDisconnected is not null
                ? $"El AP arrancó pero el adaptador virtual Wi-Fi Direct «{seenButDisconnected}» " +
                  "no llegó a marcarse como conectado en 10 segundos, así que no se puede " +
                  "compartir internet hacia él. Apaga y enciende el Wi-Fi, cierra cualquier " +
                  "otro hotspot y reintenta."
                : "El AP arrancó pero no apareció ningún adaptador virtual Wi-Fi Direct " +
                  "conectado en 10 segundos, así que no se puede compartir internet hacia " +
                  "los clientes. Comprueba que el adaptador Wi-Fi soporta Wi-Fi Direct, " +
                  "apaga y enciende el Wi-Fi y reintenta.");
    }

    /// <summary>
    /// Reversión tras un arranque fallido, en orden inverso: ICS off si se
    /// activó, AP stop, limpieza de estado. Asume _gate adquirido.
    /// </summary>
    private async Task CleanupAfterFailedStartAsync()
    {
        StopWatcher();
        StopDhcpNameListener();

        if (_icsActivation is not null)
        {
            IcsActivation activation = _icsActivation;
            _icsActivation = null;
            try
            {
                await Task.Run(() => IcsManager.DisablePair(
                    activation.UpstreamName, activation.UpstreamGuid,
                    activation.DownstreamName, activation.DownstreamGuid,
                    _log)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Error("No se pudo revertir ICS tras el arranque fallido.", ex);
            }
        }

        if (_wifiAp is not null)
        {
            _wifiAp.ConnectionRequested -= OnWifiConnectionRequested;
            _wifiAp.Stop();
            _wifiAp = null;
        }

        if (_ownsRuntimeState)
        {
            RuntimeStateStore.ClearAll();
            _ownsRuntimeState = false;
        }

        _upstreamConnectionName = null;
        _downstreamConnectionName = null;
        _currentSsid = null;
        _startedAt = null;
        _clientTracker.FlushHistory();
    }

    /// <summary>
    /// Vigila la aparición de stop-request para que `ohctl stop` desde otro
    /// proceso detenga este hotspot. Polling de ~1 s; al detectarlo llama a
    /// StopAsync sin esperarlo (StopAsync cancela este vigilante: esperarlo
    /// aquí sería reentrancia).
    /// </summary>
    private void StartStopWatcher()
    {
        StopWatcher();
        var cts = new CancellationTokenSource();
        _stopWatcherCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(1000, cts.Token).ConfigureAwait(false);

                    if (_state != HotspotState.Activo)
                        return;

                    if (RuntimeStateStore.StopRequested)
                    {
                        _log.Info(
                            "Detectada petición de parada externa (stop-request, " +
                            "p. ej. ohctl stop); deteniendo el hotspot.");
                        _ = StopAsync();
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Parada normal del vigilante.
            }
            catch (Exception ex)
            {
                _log.Error("Falló el vigilante de stop-request.", ex);
            }
        });
    }

    private void StopWatcher()
    {
        // No se dispone el CTS: el vigilante puede estar consultando su
        // token; sin temporizadores asociados, dejarlo al GC es seguro.
        try { _stopWatcherCts?.Cancel(); }
        catch { /* best-effort */ }
        _stopWatcherCts = null;

        try { _clientPollerCts?.Cancel(); }
        catch { /* best-effort */ }
        _clientPollerCts = null;
    }

    /// <summary>
    /// Mientras el hotspot está activo, relee los clientes cada 5 s aunque
    /// nadie pregunte: así ClientSeen salta en el servicio/CLI sin UI que
    /// refresque, y el historial (última vez visto, sesiones) se mantiene
    /// al día. GetClients ya es seguro desde varios hilos.
    /// </summary>
    private void StartClientPoller()
    {
        var cts = new CancellationTokenSource();
        _clientPollerCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cts.Token)
                        .ConfigureAwait(false);
                    if (_state != HotspotState.Activo)
                        return;
                    GetClients();
                }
            }
            catch (OperationCanceledException)
            {
                // Parada normal.
            }
            catch (Exception ex)
            {
                _log.Error("Falló el refresco periódico de clientes.", ex);
            }
        });
    }

    /// <summary>
    /// Arranca la escucha pasiva DHCP para aprender el hostname (opción
    /// 12) de los clientes al pedir IP, como hace Connectify con su DHCP
    /// propio pero sin sustituir al de ICS. Best-effort: si no se puede
    /// atar UDP 67, DhcpNameListener lo registra y el hotspot sigue.
    /// Asume _gate adquirido.
    /// </summary>
    private void StartDhcpNameListener(IPAddress scope, string downstreamGuid)
    {
        StopDhcpNameListener();
        var listener = new DhcpNameListener(
            _log,
            (mac, hostname) => _clientTracker.NoteName(
                mac, hostname, overwriteExisting: true));
        if (listener.Start(scope, ResolveInterfaceIndex(downstreamGuid)))
            _dhcpNameListener = listener;
        else
            listener.Dispose();
    }

    private void StopDhcpNameListener()
    {
        try { _dhcpNameListener?.Stop(); }
        catch { /* best-effort: parar el hotspot manda */ }
        _dhcpNameListener = null;
    }

    /// <summary>
    /// Índice IPv4 de la interfaz downstream a partir de su GUID de
    /// conexión ICS, para que la escucha DHCP filtre por pktinfo lo que
    /// entra por el adaptador virtual y no por el upstream. Null si no se
    /// puede resolver (el oyente cae a filtrar por contenido).
    /// </summary>
    private int? ResolveInterfaceIndex(string connectionGuid)
    {
        try
        {
            string wanted = IcsManager.NormalizeGuid(connectionGuid);
            foreach (NetworkInterface nic in
                     NetworkInterface.GetAllNetworkInterfaces())
            {
                if (IcsManager.NormalizeGuid(nic.Id) != wanted)
                    continue;
                return nic.GetIPProperties().GetIPv4Properties()?.Index;
            }
        }
        catch (Exception ex)
        {
            _log.Warn(
                "No se pudo resolver el índice de la interfaz downstream " +
                $"para la escucha DHCP ({ex.Message}); se filtrará por el " +
                "contenido del paquete.");
        }

        return null;
    }

    private void OnWifiConnectionRequested(string name, string deviceId)
    {
        // Fusionar solo el nombre si la MAC ya es un cliente conocido.
        string? mac = WifiDirectAp.TryExtractMac(deviceId);
        if (mac is not null)
            _clientTracker.NoteName(mac, name);
    }

    private void SetState(HotspotState state)
    {
        if (_state == state)
            return;
        _state = state;
        _log.Info($"Estado del hotspot: {state}.");
        try
        {
            StateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            _log.Error("Un suscriptor de StateChanged lanzó una excepción.", ex);
        }
    }

    private void RaiseWarning(DiagnosticWarning warning)
    {
        try
        {
            WarningRaised?.Invoke(this, warning);
        }
        catch (Exception ex)
        {
            _log.Error("Un suscriptor de WarningRaised lanzó una excepción.", ex);
        }
    }

    private static bool IsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            // El servicio corre como LocalSystem: privilegio de sobra para
            // ICS/AP aunque IsInRole no lo refleje en todos los tokens.
            if (identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true)
                return true;
            return new WindowsPrincipal(identity)
                .IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

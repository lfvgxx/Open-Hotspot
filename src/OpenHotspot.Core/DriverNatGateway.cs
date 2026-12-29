// Puerta NAT propia sobre el driver ohfilter 0.4+ (integracion
// captura -> NAT -> inyeccion, T010/T011): el bucle que, en modo red
// propia, drena la cola de captura del driver, clasifica/traduce con
// OpenHotspot.Nat (NatFrameRouter + NatEngine) e inyecta el
// resultado. Sin ICS ni WinNAT: funciona en el MiniOS de Leo.
//
// Orden de arranque/parada (fail-open en todo momento):
//  - Arrancar: captura ON primero y consumo ON despues, para que
//    ningun original consumido se pierda sin copia en la cola.
//  - Parar: consumo OFF primero (el trafico vuelve a pass-through al
//    instante), drenaje breve, captura OFF y cierre del handle. Si
//    el proceso muere sin parar, el driver apaga ambos solo al
//    cerrarse el ultimo handle.
//  - Si el bucle muere por cualquier error (IOCTL o inesperado),
//    apaga consumo/captura, registra el error con detalle y avisa
//    al motor para que detenga el hotspot limpio: ninguna excepcion
//    del hilo del bucle puede escapar y matar el servicio, y nunca
//    queda la red a medias en silencio. El rollback a ICS es un
//    comando (ohctl rollback-ics).
//
// Rendimiento honesto de este escalon: un IOCTL por trama inyectada y
// drenaje por polling (1 ms con resolucion de temporizador subida).
// Suficiente para navegar/jugar por el upstream domestico de Leo;
// los contadores de descarte de captura dicen si un dia hace falta
// inyeccion por lotes. La cola del driver es acotada (512) y el
// bucle no asigna sin limite: lote reutilizado, caches acotadas.

using System.Net;
using System.Runtime.InteropServices;
using OpenHotspot.Nat;

namespace OpenHotspot.Core;

/// <summary>Datos ya resueltos para arrancar la puerta NAT.</summary>
internal sealed record DriverNatConfig(
    IPAddress Gateway,
    IPAddress ExternalAddress,
    string UpstreamNetworkCidr,
    IPAddress? UpstreamGateway,
    FilterAdapterInfo Downstream,
    FilterAdapterInfo Upstream,
    int UpstreamMtu);

internal sealed class DriverNatGateway : IDisposable
{
    public const ushort PortRangeStart = 32768;
    public const ushort PortRangeEnd = 49151;

    private readonly HotspotLogger _log;
    private readonly Action<string> _onFatalError;
    private readonly object _neighborGate = new();
    private readonly Dictionary<string, (byte[] Mac, DateTimeOffset ExpiresAt)>
        _neighborCache = new();
    private readonly Dictionary<string, DateTimeOffset> _neighborAttempts = new();

    private FilterDriverClient? _driver;
    private NatFrameRouter? _router;
    private DriverNatConfig? _config;
    private Thread? _thread;
    private volatile bool _running;
    private DateTimeOffset? _startedAt;
    private string? _lastError;
    private long _injectFailures;
    private long _captureDroppedBaseline;
    private long _consumedClientBaseline;
    private long _consumedUpstreamBaseline;
    private FilterCaptureStatus? _lastCaptureStatus;
    private FilterConsumeStatus? _lastConsumeStatus;
    private OwnNetworkNatStatus? _lastStatus;

    public DriverNatGateway(HotspotLogger log, Action<string> onFatalError)
    {
        _log = log;
        _onFatalError = onFatalError;
    }

    public bool IsRunning => _running;

    /// <summary>
    /// Motor NAT en marcha (para los mapeos explicitos UPnP) o null.
    /// </summary>
    public NatEngine? NatEngineOrNull => _running ? _router?.Nat : null;

    /// <summary>IP externa de la sesion en marcha o null.</summary>
    public IPAddress? ExternalAddressOrNull =>
        _running ? _config?.ExternalAddress : null;

    private ushort _consumePortRangeStart = PortRangeStart;

    /// <summary>
    /// Reconfigura el rango de consumo del driver y la clasificacion
    /// entrante del router para cubrir los mapeos explicitos UPnP por
    /// debajo del rango dedicado (p. ej. Xbox 3074). Sin mapeos bajos
    /// el rango vuelve a 32768-49151: el precio de ensancharlo (un
    /// programa del PC escuchando en ese rango en el upstream deja de
    /// recibir conexiones entrantes) solo se paga mientras un cliente
    /// tiene un mapeo UPnP bajo vivo. Idempotente; se llama al cambiar
    /// los mapeos y en el refresco periodico de contadores.
    /// </summary>
    public void RefreshConsumeRange()
    {
        if (!_running || _driver is null || _router is null
            || _config is null)
            return;
        ushort start = PortRangeStart;
        foreach (NatExplicitMapping mapping
                 in _router.Nat.ListExplicitMappings())
        {
            if (mapping.ExternalPort < start)
                start = mapping.ExternalPort;
        }
        if (start == _consumePortRangeStart)
            return;
        try
        {
            _lastConsumeStatus = _driver.SetConsume(
                enabled: true,
                downstreamIfIndex: _config.Downstream.IfIndex,
                downstreamNetLuid: _config.Downstream.NetLuid,
                upstreamIfIndex: _config.Upstream.IfIndex,
                upstreamNetLuid: _config.Upstream.NetLuid,
                internalNetwork: NetworkAddress(_config.Gateway),
                internalMask: IPAddress.Parse("255.255.255.0"),
                gateway: _config.Gateway,
                external: _config.ExternalAddress,
                portRangeStart: start,
                portRangeEnd: PortRangeEnd);
            _router.UpdateInboundPortRange(start, PortRangeEnd);
            _log.Info(
                $"NAT propio: rango de consumo entrante ajustado a " +
                $"{start}-{PortRangeEnd} (mapeos UPnP explicitos).");
            _consumePortRangeStart = start;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                       or IOException)
        {
            _log.Warn(
                $"NAT propio: no se pudo ajustar el rango de consumo a " +
                $"{start}-{PortRangeEnd} ({ex.Message}); los mapeos UPnP " +
                "por debajo de 32768 podrian no recibir trafico entrante " +
                "hasta el proximo refresco.");
        }
    }

    /// <summary>
    /// Arranca captura+consumo+bucle. Lanza HotspotException con
    /// mensaje accionable si algo falla; en ese caso no queda nada
    /// encendido (consumo/captura apagados y handle cerrado).
    /// </summary>
    public void Start(FilterDriverClient driver, DriverNatConfig config)
    {
        if (_running)
            throw new InvalidOperationException("La puerta NAT ya esta en marcha.");
        _driver = driver;
        _config = config;
        _consumePortRangeStart = PortRangeStart;
        _lastError = null;
        _injectFailures = 0;

        try
        {
            if (config.Downstream.MacAddress is not { Length: 6 }
                || config.Upstream.MacAddress is not { Length: 6 })
            {
                throw new HotspotException(
                    "DriverNatNoMac",
                    "El driver aun no conoce la MAC de uno de los adaptadores " +
                    $"(downstream «{config.Downstream.DisplayName}», upstream " +
                    $"«{config.Upstream.DisplayName}»), asi que no se puede " +
                    "construir la trama a inyectar. Espera unos segundos tras " +
                    "arrancar el AP y reintenta; o usa el modo ICS.");
            }

            // MAC del siguiente salto principal antes de consumir
            // nada: sin ella todo el trafico de cliente se perderia.
            if (config.UpstreamGateway is { } gateway)
            {
                byte[]? gatewayMac = ResolveNeighborNow(gateway);
                if (gatewayMac is null)
                {
                    throw new HotspotException(
                        "DriverNatNoGatewayMac",
                        $"No se pudo resolver por ARP la MAC de la puerta de " +
                        $"enlace upstream {gateway}. Sin ella el NAT no puede " +
                        "entregar paquetes a internet. Comprueba que la " +
                        "conexion upstream tiene internet de verdad y " +
                        "reintenta; o usa el modo ICS.");
                }
                CacheNeighbor(gateway, gatewayMac);
                _log.Info(
                    $"NAT propio: puerta upstream {gateway} en " +
                    $"{FormatMac(gatewayMac)}.");
            }

            ushort? maxMss = config.UpstreamMtu is > 0 and < 1500
                ? (ushort)Math.Max(536, config.UpstreamMtu - 40)
                : null;
            var nat = new NatEngine(new NatOptions
            {
                ExternalAddress = config.ExternalAddress,
                InternalNetworkCidr = InternalCidr(config.Gateway),
                PreserveExternalPort = false,
                PortRangeStart = PortRangeStart,
                PortRangeEnd = PortRangeEnd,
                MaxTcpMss = maxMss,
            });
            _router = new NatFrameRouter(new NatRouterConfig
            {
                GatewayAddress = config.Gateway,
                InternalNetworkCidr = InternalCidr(config.Gateway),
                ExternalAddress = config.ExternalAddress,
                UpstreamNetworkCidr = config.UpstreamNetworkCidr,
                UpstreamGateway = config.UpstreamGateway,
                DownstreamIfIndex = config.Downstream.IfIndex,
                DownstreamNetLuid = config.Downstream.NetLuid,
                DownstreamMac = config.Downstream.MacAddress,
                UpstreamIfIndex = config.Upstream.IfIndex,
                UpstreamNetLuid = config.Upstream.NetLuid,
                UpstreamMac = config.Upstream.MacAddress,
                PortRangeStart = PortRangeStart,
                PortRangeEnd = PortRangeEnd,
            }, nat, ResolveNeighborCached);

            // 1) Captura ON. 2) Consumo ON. Nunca al reves.
            FilterCaptureStatus capture = driver.SetCapture(true);
            _captureDroppedBaseline = (long)capture.Dropped;
            _lastCaptureStatus = capture;
            FilterConsumeStatus consume = driver.SetConsume(
                enabled: true,
                downstreamIfIndex: config.Downstream.IfIndex,
                downstreamNetLuid: config.Downstream.NetLuid,
                upstreamIfIndex: config.Upstream.IfIndex,
                upstreamNetLuid: config.Upstream.NetLuid,
                internalNetwork: NetworkAddress(config.Gateway),
                internalMask: IPAddress.Parse("255.255.255.0"),
                gateway: config.Gateway,
                external: config.ExternalAddress,
                portRangeStart: PortRangeStart,
                portRangeEnd: PortRangeEnd);
            if (!consume.Enabled)
                throw new IOException("El driver no confirmo el consumo NAT.");
            _consumedClientBaseline = (long)consume.ConsumedClient;
            _consumedUpstreamBaseline = (long)consume.ConsumedUpstream;
            _lastConsumeStatus = consume;

            _running = true;
            _startedAt = DateTimeOffset.Now;
            _thread = new Thread(Loop)
            {
                Name = "OpenHotspot.DriverNat",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal,
            };
            _thread.Start();
            _log.Info(
                $"NAT propio en marcha (driver {driver.DriverMajor}." +
                $"{driver.DriverMinor}, captura+consumo): clientes " +
                $"{InternalCidr(config.Gateway)} -> {config.ExternalAddress} " +
                $"por «{config.Upstream.DisplayName}», puertos " +
                $"{PortRangeStart}-{PortRangeEnd}" +
                (maxMss is { } mss ? $", MSS clamp {mss}" : "") + ".");
        }
        catch
        {
            StopInternal();
            throw;
        }
    }

    /// <summary>Siembra la MAC de un cliente desde su concesion DHCP.</summary>
    public void LearnClient(IPAddress ip, byte[] mac) =>
        _router?.LearnClient(ip, mac);

    /// <summary>Para el bucle y apaga consumo/captura (idempotente).</summary>
    public void Stop()
    {
        StopInternal();
    }

    private void StopInternal()
    {
        bool wasRunning = _running;
        _running = false;
        Thread? thread = _thread;
        _thread = null;
        if (thread is not null && thread != Thread.CurrentThread)
            thread.Join(TimeSpan.FromSeconds(5));

        FilterDriverClient? driver = _driver;
        _driver = null;
        if (driver is not null)
        {
            // Consumo OFF primero: pass-through inmediato. Despues
            // captura OFF y cierre (el cierre tambien apagaria todo).
            try { _lastConsumeStatus = driver.SetConsume(false); }
            catch (Exception ex)
            {
                _log.Warn($"NAT propio: no se pudo apagar el consumo ({ex.Message}); " +
                          "el cierre del handle lo apagara en el driver.");
            }
            try { _lastCaptureStatus = driver.SetCapture(false); }
            catch (Exception ex)
            {
                _log.Warn($"NAT propio: no se pudo apagar la captura ({ex.Message}).");
            }
            driver.Dispose();
        }
        if (wasRunning)
        {
            _lastStatus = BuildStatus(running: false);
            _log.Info("NAT propio detenido (consumo y captura apagados).");
        }
        _router = null;
        _startedAt = null;
    }

    public OwnNetworkNatStatus GetStatus()
    {
        if (_running && _router is not null && _config is not null)
            return BuildStatus(running: true);
        return _lastStatus ?? new OwnNetworkNatStatus(
            Running: false, Backend: "Ninguno", ExternalAddress: null,
            UpstreamConnectionName: null, DownstreamConnectionName: null,
            StartedAt: null, ActiveMappings: 0, MappingsCreated: 0,
            PacketsOutTranslated: 0, PacketsInTranslated: 0,
            HairpinPackets: 0, NatDrops: 0, InjectedUpstream: 0,
            InjectedDownstream: 0, InjectFailures: 0, CaptureDropped: 0,
            ConsumedClient: 0, ConsumedUpstream: 0,
            DroppedNeighborUnknown: 0, DroppedMalformed: 0,
            LastError: _lastError);
    }

    private OwnNetworkNatStatus BuildStatus(bool running)
    {
        NatRouterStatistics router = _router!.Statistics;
        NatStatistics nat = _router.Nat.Statistics;
        return new OwnNetworkNatStatus(
            Running: running,
            Backend: "DriverNat",
            ExternalAddress: _config?.ExternalAddress.ToString(),
            UpstreamConnectionName: _config?.Upstream.DisplayName,
            DownstreamConnectionName: _config?.Downstream.DisplayName,
            StartedAt: _startedAt,
            ActiveMappings: nat.ActiveMappings,
            MappingsCreated: nat.MappingsCreated,
            PacketsOutTranslated: nat.PacketsOutTranslated,
            PacketsInTranslated: nat.PacketsInTranslated,
            HairpinPackets: nat.HairpinPackets,
            NatDrops: nat.TotalDrops,
            InjectedUpstream: router.InjectedUpstream,
            InjectedDownstream: router.InjectedDownstream,
            InjectFailures: Interlocked.Read(ref _injectFailures),
            CaptureDropped: _lastCaptureStatus is { } capture
                ? (long)capture.Dropped - _captureDroppedBaseline
                : 0,
            ConsumedClient: _lastConsumeStatus is { } consume
                ? (long)consume.ConsumedClient - _consumedClientBaseline
                : 0,
            ConsumedUpstream: _lastConsumeStatus is { } consume2
                ? (long)consume2.ConsumedUpstream - _consumedUpstreamBaseline
                : 0,
            DroppedNeighborUnknown: router.DroppedNeighborUnknown,
            DroppedMalformed: router.DroppedMalformed,
            LastError: _lastError);
    }

    private void Loop()
    {
        var batch = new List<CapturedFrame>(512);
        DateTimeOffset nextExpire = DateTimeOffset.UtcNow.AddSeconds(10);
        DateTimeOffset nextStats = DateTimeOffset.UtcNow.AddSeconds(15);
        bool timerRaised = false;
        // NINGUNA excepcion de este hilo puede escapar: una excepcion
        // no controlada en un hilo termina el proceso entero (paso el
        // 2026-12-28: EntryPointNotFoundException de winmm mato el
        // servicio a los 3 s de arrancar la red propia, sin dejar
        // rastro en el log propio). Todo fallo va a Fatal(): log con
        // detalle, consumo/captura apagados (fail-open) y aviso al
        // motor para que detenga el hotspot limpio.
        try
        {
            // Resolucion de temporizador a 1 ms para que Sleep(1) no
            // duerma 15 ms (latencia y cola de captura llena). Si
            // winmm no responde, se sigue sin ella: polling mas
            // grueso, pero NAT funcionando.
            timerRaised = TryRaiseTimerResolution();
            while (_running)
            {
                FilterCaptureStatus status;
                try
                {
                    status = _driver!.ReadCapture(batch);
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                               or IOException)
                {
                    // Si ya nos estan parando, el fallo puede ser el
                    // handle cerrandose: salir en silencio.
                    if (!_running)
                        return;
                    Fatal($"error leyendo la captura del driver: {ex.Message}", ex);
                    return;
                }
                _lastCaptureStatus = status;

                foreach (CapturedFrame frame in batch)
                {
                    RouteDecision decision = _router!.Process(frame);
                    if (decision.Kind is RouteDecisionKind.InjectUpstream
                        or RouteDecisionKind.InjectDownstream)
                    {
                        Inject(decision);
                    }
                }

                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (now >= nextExpire)
                {
                    _router!.Nat.ExpireMappings();
                    nextExpire = now.AddSeconds(10);
                }
                if (now >= nextStats)
                {
                    RefreshConsumeStatus();
                    LogStats();
                    nextStats = now.AddSeconds(15);
                }

                if (batch.Count == 0)
                    Thread.Sleep(1);
            }
        }
        catch (Exception ex)
        {
            if (_running)
            {
                Fatal(
                    $"error inesperado en el bucle NAT " +
                    $"({ex.GetType().Name}: {ex.Message})", ex);
            }
            else
            {
                _log.Warn(
                    $"NAT propio: el bucle termino con un error durante " +
                    $"la parada ({ex.GetType().Name}: {ex.Message}); se " +
                    "ignora porque el hotspot ya se estaba deteniendo.");
            }
        }
        finally
        {
            if (timerRaised)
            {
                try { TimeEndPeriod(1); }
                catch (Exception ex) when (ex is EntryPointNotFoundException
                                               or DllNotFoundException)
                {
                    // La resolucion vuelve sola al salir el proceso.
                }
            }
        }
    }

    private bool TryRaiseTimerResolution()
    {
        try
        {
            return TimeBeginPeriod(1) == 0;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException
                                       or DllNotFoundException)
        {
            _log.Warn(
                $"NAT propio: no se pudo subir la resolucion del " +
                $"temporizador ({ex.Message}); el drenaje por polling " +
                "sera mas grueso y puede anadir latencia.");
            return false;
        }
    }

    private void Inject(RouteDecision decision)
    {
        bool upstream = decision.Kind == RouteDecisionKind.InjectUpstream;
        FilterAdapterInfo target = upstream
            ? _config!.Upstream
            : _config!.Downstream;
        try
        {
            _driver!.InjectDown(target.IfIndex, target.NetLuid,
                                decision.FrameToInject!);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                       or IOException
                                       or ArgumentException)
        {
            long failures = Interlocked.Increment(ref _injectFailures);
            if (failures == 1 || failures % 1000 == 0)
            {
                _log.Warn(
                    $"NAT propio: fallo inyectando por «{target.DisplayName}» " +
                    $"({ex.Message}); fallos acumulados: {failures}.");
            }
        }
    }

    private void RefreshConsumeStatus()
    {
        // El rango puede haberse quedado ancho tras expirar un mapeo
        // UPnP bajo: reajustarlo aqui lo estrecha solo.
        RefreshConsumeRange();
        // SET_CONSUME con la misma configuracion es idempotente y
        // devuelve los contadores; no hay IOCTL de solo lectura.
        try
        {
            _lastConsumeStatus = _driver!.SetConsume(
                enabled: true,
                downstreamIfIndex: _config!.Downstream.IfIndex,
                downstreamNetLuid: _config.Downstream.NetLuid,
                upstreamIfIndex: _config.Upstream.IfIndex,
                upstreamNetLuid: _config.Upstream.NetLuid,
                internalNetwork: NetworkAddress(_config.Gateway),
                internalMask: IPAddress.Parse("255.255.255.0"),
                gateway: _config.Gateway,
                external: _config.ExternalAddress,
                portRangeStart: _consumePortRangeStart,
                portRangeEnd: PortRangeEnd);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                                       or IOException)
        {
            _log.Warn($"NAT propio: no se pudieron leer los contadores " +
                      $"de consumo ({ex.Message}).");
        }
    }

    private void LogStats()
    {
        OwnNetworkNatStatus s = BuildStatus(running: true);
        _log.Info(
            $"NAT propio: mapeos {s.ActiveMappings} (creados " +
            $"{s.MappingsCreated}), traducidos sal {s.PacketsOutTranslated} / " +
            $"ent {s.PacketsInTranslated}, inyectados up {s.InjectedUpstream} / " +
            $"down {s.InjectedDownstream}, consumidos cliente " +
            $"{s.ConsumedClient} / upstream {s.ConsumedUpstream}, descartes " +
            $"NAT {s.NatDrops}, captura perdida {s.CaptureDropped}, vecino " +
            $"desconocido {s.DroppedNeighborUnknown}, inyeccion fallida " +
            $"{s.InjectFailures}.");
        if (s.CaptureDropped > 0)
        {
            _log.Warn(
                "NAT propio: la cola de captura del driver se lleno alguna " +
                "vez y se perdieron paquetes ya consumidos (TCP reintentara; " +
                "si pasa mucho, el bucle no drena bastante rapido para esta " +
                "carga y toca inyeccion/drenaje por lotes).");
        }
    }

    private void Fatal(string message, Exception? exception = null)
    {
        _lastError = message;
        string text =
            $"NAT propio: {message}. Apagando consumo/captura (fail-open) y " +
            "avisando al motor para detener el hotspot limpio; vuelve a ICS " +
            "con «ohctl rollback-ics».";
        if (exception is not null)
            _log.Error(text, exception);
        else
            _log.Error(text);
        // Apagar consumo/captura sin unirnos a nosotros mismos; el
        // motor detendra el hotspot y llamara a Stop() (idempotente).
        FilterDriverClient? driver = _driver;
        if (driver is not null)
        {
            try { driver.SetConsume(false); } catch { /* fail-open al cerrar */ }
            try { driver.SetCapture(false); } catch { /* idem */ }
        }
        _running = false;
        try
        {
            _onFatalError(message);
        }
        catch (Exception ex)
        {
            // Ni el aviso puede matar el servicio: consumo/captura ya
            // estan apagados (fail-open) y el error queda en el log y
            // en «ohctl nat» (LastError).
            _log.Error(
                "NAT propio: fallo avisando al motor del error fatal; " +
                "el consumo/captura ya estan apagados.", ex);
        }
    }

    // ---- vecinos (ARP) ----

    private byte[]? ResolveNeighborCached(IPAddress ip)
    {
        string key = ip.ToString();
        lock (_neighborGate)
        {
            if (_neighborCache.TryGetValue(key, out var entry)
                && entry.ExpiresAt > DateTimeOffset.UtcNow)
                return entry.Mac;
            // Sin MAC fresca: resolver en segundo plano (con limite
            // de intentos) y descartar este paquete contado; el
            // cliente reintentara en milisegundos.
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (_neighborAttempts.TryGetValue(key, out DateTimeOffset last)
                && now - last < TimeSpan.FromSeconds(2))
                return null;
            _neighborAttempts[key] = now;
        }
        _ = Task.Run(() =>
        {
            try
            {
                byte[]? mac = ResolveNeighborNow(ip);
                if (mac is not null)
                    CacheNeighbor(ip, mac);
            }
            catch (Exception ex)
            {
                _log.Warn(
                    $"NAT propio: no se pudo resolver por ARP el vecino " +
                    $"{ip} ({ex.Message}).");
            }
        });
        return null;
    }

    private void CacheNeighbor(IPAddress ip, byte[] mac)
    {
        lock (_neighborGate)
        {
            if (_neighborCache.Count > 256)
                _neighborCache.Clear();
            _neighborCache[ip.ToString()] =
                (mac, DateTimeOffset.UtcNow.AddMinutes(5));
        }
    }

    private static byte[]? ResolveNeighborNow(IPAddress ip)
    {
        var mac = new byte[6];
        int length = mac.Length;
        uint dest = BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
        int result = SendARP(dest, 0, mac, ref length);
        return result == 0 && length == 6 ? mac : null;
    }

    private static string FormatMac(byte[] mac) =>
        string.Join(":", mac.Select(b => b.ToString("X2")));

    private static string InternalCidr(IPAddress gateway)
    {
        byte[] b = gateway.GetAddressBytes();
        return $"{b[0]}.{b[1]}.{b[2]}.0/24";
    }

    private static IPAddress NetworkAddress(IPAddress gateway)
    {
        byte[] b = gateway.GetAddressBytes();
        return new IPAddress(new[] { b[0], b[1], b[2], (byte)0 });
    }

    public void Dispose() => StopInternal();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern int SendARP(
        uint destIp, uint srcIp, byte[] macAddress, ref int macAddressLength);

    // OJO: las exportaciones reales de winmm.dll empiezan en
    // minuscula (timeBeginPeriod/timeEndPeriod). Declararlas con
    // mayuscula compila, pero en ejecucion lanza
    // EntryPointNotFoundException: fue el fallo del 2026-12-28 que
    // mato el servicio en el primer escalon B. EntryPoint +
    // ExactSpelling fijan el nombre real.
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod",
               ExactSpelling = true)]
    private static extern uint TimeBeginPeriod(uint period);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod",
               ExactSpelling = true)]
    private static extern uint TimeEndPeriod(uint period);
}

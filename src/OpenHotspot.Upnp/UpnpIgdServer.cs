// OpenHotspot.Upnp — transporte del IGD (T012): socket SSDP unido al
// grupo multicast SOLO por la interfaz del hotspot (bind a la IP
// gateway + membresia multicast con esa interfaz: nada se anuncia ni
// se escucha en el upstream) y servidor HTTP minimo en la gateway
// para descripcion/SCPD/SOAP. Toda la logica y la seguridad viven en
// UpnpIgdProtocol; aqui solo hay sockets acotados (tamanos, tiempos,
// concurrencia) y el ciclo de vida anunciar/retirar (NOTIFY
// alive/byebye).
//
// Fallo suave por diseno: si el puerto HTTP o el SSDP estan ocupados
// (p. ej. el servicio SSDP de Windows en MiniOS), Start lanza y quien
// integra decide; el motor lo registra y el hotspot sigue sin UPnP
// antes que tumbar la red propia entera.

using System.Net;
using System.Net.Sockets;
using System.Text;
using OpenHotspot.Nat;

namespace OpenHotspot.Upnp;

/// <summary>Foto del estado UPnP para IPC/CLI.</summary>
public sealed record UpnpIgdStatus(
    bool Running,
    string? GatewayAddress,
    string? ExternalAddress,
    int HttpPort,
    IReadOnlyList<NatExplicitMapping> Mappings,
    long SsdpSearches,
    long SoapActions,
    long Rejected);

public sealed class UpnpIgdServer : IDisposable
{
    private static readonly IPAddress SsdpMulticast =
        IPAddress.Parse("239.255.255.250");
    private const int MaxHttpHeaderBytes = 16 * 1024;
    private const int MaxHttpBodyBytes = 64 * 1024;
    // Slowloris (B-03): ademas del tope global, cuota simultanea
    // por IP y plazo absoluto de cabecera. Sin cuota, un solo
    // cliente ocupaba los 32 huecos con cabeceras incompletas y
    // bloqueaba el HTTP UPnP de todos (la Xbox incluida) hasta el
    // timeout total. 4 por IP sobra para descripcion+SOAP en
    // paralelo de un cliente legitimo.
    private const int MaxHttpClientsPerIp = 4;
    private static readonly TimeSpan HttpHeaderTimeout =
        TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HttpTotalTimeout =
        TimeSpan.FromSeconds(10);
    private static readonly TimeSpan NotifyInterval = TimeSpan.FromMinutes(10);

    private readonly UpnpIgdProtocol _protocol;
    private readonly object _gate = new();
    // Serializa Start/Stop enteros (no solo el flag): un arranque no
    // puede intercalarse con la limpieza de una parada en curso.
    private readonly object _lifecycleGate = new();
    // Tope de clientes HTTP simultáneos: sin él, una ráfaga de
    // conexiones (o clientes que no envían) agota hilos/sockets.
    private readonly SemaphoreSlim _httpSlots = new(32, 32);
    // Conexiones HTTP vivas por IP remota (cuota B-03), bajo _gate:
    // se incrementa al aceptar y se decrementa al terminar el
    // handler, en el mismo lock que registra el handler.
    private readonly Dictionary<IPAddress, int> _httpClientsByIp = new();
    // Handlers HTTP en vuelo, para esperarlos al parar (A-09). Se
    // registran bajo _gate solo si el servidor sigue en marcha, asi
    // la foto que toma Stop() los incluye todos.
    private readonly HashSet<Task> _httpHandlers = new();
    private CancellationTokenSource? _cts;
    private Socket? _ssdpSocket;
    private TcpListener? _httpListener;
    private bool _running;

    public UpnpIgdServer(UpnpIgdOptions options)
    {
        _protocol = new UpnpIgdProtocol(options);
    }

    public UpnpIgdProtocol Protocol => _protocol;
    public bool IsRunning { get { lock (_gate) return _running; } }

    /// <summary>Salta tras crear/borrar mapeos (rango de consumo).</summary>
    public event Action? MappingsChanged
    {
        add => _protocol.MappingsChanged += value;
        remove => _protocol.MappingsChanged -= value;
    }

    /// <summary>
    /// Arranca SSDP + HTTP y anuncia el dispositivo. Lanza
    /// SocketException si un puerto esta ocupado; en ese caso no
    /// queda nada abierto.
    /// </summary>
    public void Start()
    {
        lock (_lifecycleGate)
        lock (_gate)
        {
            if (_running)
                throw new InvalidOperationException("UPnP ya esta en marcha.");
            UpnpIgdOptions options = _protocol.Options;
            var cts = new CancellationTokenSource();
            Socket? ssdp = null;
            TcpListener? http = null;
            try
            {
                // SSDP: bind a la IP gateway (solo downstream) y
                // membresia multicast por esa misma interfaz.
                ssdp = new Socket(
                    AddressFamily.InterNetwork, SocketType.Dgram,
                    ProtocolType.Udp);
                ssdp.SetSocketOption(
                    SocketOptionLevel.Socket, SocketOptionName.ReuseAddress,
                    true);
                ssdp.Bind(new IPEndPoint(
                    options.GatewayAddress, options.SsdpPort));
                ssdp.SetSocketOption(
                    SocketOptionLevel.IP, SocketOptionName.AddMembership,
                    new MulticastOption(SsdpMulticast, options.GatewayAddress));
                ssdp.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.MulticastInterface,
                    options.GatewayAddress.GetAddressBytes());
                ssdp.SetSocketOption(
                    SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive,
                    2);

                http = new TcpListener(options.GatewayAddress, options.HttpPort);
                http.Start();

                _cts = cts;
                _ssdpSocket = ssdp;
                _httpListener = http;
                _running = true;
                // Reanudar el protocolo solo con los sockets ya
                // enlazados: si el bind falla, un servidor parado
                // sigue parado y no acepta SOAP sin transporte.
                _protocol.MarkRunning();
            }
            catch
            {
                try { ssdp?.Dispose(); } catch { /* best-effort */ }
                try { http?.Stop(); } catch { /* best-effort */ }
                cts.Dispose();
                throw;
            }

            _ = Task.Run(() => SsdpLoopAsync(cts.Token));
            _ = Task.Run(() => HttpLoopAsync(cts.Token));
            _ = Task.Run(() => NotifyLoopAsync(cts.Token));
            options.LogInfo?.Invoke(
                $"UPnP IGD en marcha en {options.GatewayAddress} " +
                $"(SSDP {options.SsdpPort}/udp, HTTP {options.HttpPort}/tcp, " +
                $"solo interfaz del hotspot; IP externa anunciada " +
                $"{options.ExternalAddress}).");
        }
    }

    /// <summary>
    /// Retira el anuncio (byebye), cierra sockets, espera/cancela los
    /// handlers HTTP en vuelo y borra los mapeos explicitos del motor
    /// NAT bajo el lock del protocolo. Al retornar no queda ningun
    /// mapeo explicito ni se acepta SOAP nuevo: un AddPortMapping en
    /// vuelo o se creo antes del apagado (y se borra aqui) o se
    /// rechaza despues (auditoria A-09). Idempotente y nunca lanza.
    /// </summary>
    public void Stop()
    {
        lock (_lifecycleGate)
        {
            CancellationTokenSource? cts;
            Socket? ssdp;
            TcpListener? http;
            Task[] handlers;
            lock (_gate)
            {
                if (!_running)
                    return;
                _running = false;
                cts = _cts;
                ssdp = _ssdpSocket;
                http = _httpListener;
                handlers = _httpHandlers.ToArray();
                _cts = null;
                _ssdpSocket = null;
                _httpListener = null;
            }

            // Byebye antes de cerrar (best-effort, con el socket aun
            // vivo). Un Add que entre mientras tanto lo borra el
            // apagado atomico de abajo; no sobrevive a Stop().
            if (ssdp is not null)
            {
                try { SendNotify(ssdp, alive: false); }
                catch { /* el cliente expirara el anuncio solo */ }
            }
            try { cts?.Cancel(); } catch { /* best-effort */ }
            try { http?.Stop(); } catch { /* best-effort */ }
            try { ssdp?.Dispose(); } catch { /* best-effort */ }

            // Esperar a los handlers en vuelo con deadline: la
            // cancelacion corta sus lecturas/escrituras, asi que lo
            // normal es que drenen en milisegundos. Si alguno se
            // queda colgado (p. ej. un callback de log), no se bloquea
            // la parada del hotspot: el apagado atomico del protocolo
            // garantiza igualmente que su SOAP se rechaza y que
            // ningun mapeo sobrevive.
            bool drained = true;
            if (handlers.Length > 0)
            {
                try
                {
                    drained = Task.WhenAll(handlers)
                        .Wait(TimeSpan.FromSeconds(3));
                }
                catch (AggregateException)
                {
                    // Los handlers ya registran sus errores; aqui solo
                    // importa que hayan terminado.
                    drained = true;
                }
            }
            if (drained)
                cts?.Dispose();
            else
                _protocol.Options.LogWarn?.Invoke(
                    "UPnP: handlers HTTP sin drenar al parar; se sigue " +
                    "con el apagado (su SOAP quedara rechazado).");

            // Apagado y limpieza de mapeos bajo el lock del protocolo:
            // sin UPnP no deben quedar puertos abiertos ni el rango de
            // consumo ensanchado.
            int removed = _protocol.StopAndRemoveExplicitMappings();
            if (removed > 0)
                _protocol.Options.LogInfo?.Invoke(
                    $"UPnP: {removed} mapeo(s) explicito(s) retirados al parar.");
            // Avisar como en Add/Delete: quien integra restaura el
            // rango de consumo del driver al instante en vez de
            // esperar al refresco periodico (interruptor ohctl upnp
            // off en caliente). Tras el apagado atomico ningun Add
            // puede colarse entre el borrado y este aviso.
            _protocol.RaiseMappingsChanged();
            _protocol.Options.LogInfo?.Invoke("UPnP IGD detenido.");
        }
    }

    public UpnpIgdStatus GetStatus()
    {
        UpnpIgdOptions options = _protocol.Options;
        return new UpnpIgdStatus(
            Running: IsRunning,
            GatewayAddress: options.GatewayAddress.ToString(),
            ExternalAddress: options.ExternalAddress.ToString(),
            HttpPort: options.HttpPort,
            Mappings: options.Nat.ListExplicitMappings(),
            SsdpSearches: _protocol.SsdpSearches,
            SoapActions: _protocol.SoapActions,
            Rejected: _protocol.Rejected);
    }

    public void Dispose() => Stop();

    // ------------------------------------------------------------------
    // SSDP
    // ------------------------------------------------------------------

    private async Task SsdpLoopAsync(CancellationToken token)
    {
        Socket socket = _ssdpSocket!;
        var buffer = new byte[8192];
        while (!token.IsCancellationRequested)
        {
            SocketReceiveFromResult received;
            try
            {
                received = await socket.ReceiveFromAsync(
                    buffer, SocketFlags.None,
                    new IPEndPoint(IPAddress.Any, 0), token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException
                                       or ObjectDisposedException
                                       or SocketException)
            {
                if (token.IsCancellationRequested)
                    return;
                _protocol.Options.LogWarn?.Invoke(
                    $"UPnP SSDP: error recibiendo ({ex.Message}); se sigue.");
                try { await Task.Delay(250, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            if (received.RemoteEndPoint is not IPEndPoint remote)
                continue;
            IReadOnlyList<string> responses;
            try
            {
                responses = _protocol.HandleSsdpSearch(
                    remote.Address,
                    buffer.AsSpan(0, received.ReceivedBytes));
            }
            catch (Exception ex)
            {
                // Un datagrama raro jamás debe matar el bucle SSDP en
                // silencio con IsRunning=true.
                _protocol.Options.LogWarn?.Invoke(
                    $"UPnP SSDP: búsqueda descartada ({ex.Message}).");
                continue;
            }
            foreach (string response in responses)
            {
                try
                {
                    await socket.SendToAsync(
                        Encoding.ASCII.GetBytes(response),
                        SocketFlags.None, remote, token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException
                                           or ObjectDisposedException
                                           or SocketException)
                {
                    if (token.IsCancellationRequested)
                        return;
                }
            }
        }
    }

    private async Task NotifyLoopAsync(CancellationToken token)
    {
        // Anuncio inicial (dos veces, como manda UPnP) y refresco
        // periodico antes de que expire el max-age=1800.
        for (int i = 0; i < 2 && !token.IsCancellationRequested; i++)
        {
            TrySendNotify(alive: true);
            try { await Task.Delay(500, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
        while (!token.IsCancellationRequested)
        {
            try { await Task.Delay(NotifyInterval, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            TrySendNotify(alive: true);
        }
    }

    private void TrySendNotify(bool alive)
    {
        Exception? error = null;
        lock (_gate)
        {
            // Bajo _gate tambien el envio: o el alive sale entero
            // antes de que Stop() marque parado y mande el byebye, o
            // no sale. Sin esto un alive capturado antes de parar
            // podia anunciarse despues del byebye.
            if (!_running || _ssdpSocket is null)
                return;
            try { SendNotify(_ssdpSocket, alive); }
            catch (Exception ex) when (ex is SocketException
                                       or ObjectDisposedException)
            {
                error = ex;
            }
        }
        if (error is not null)
            _protocol.Options.LogWarn?.Invoke(
                $"UPnP SSDP: no se pudo anunciar ({error.Message}).");
    }

    private void SendNotify(Socket socket, bool alive)
    {
        var group = new IPEndPoint(SsdpMulticast, _protocol.Options.SsdpPort);
        foreach (string message in _protocol.BuildNotify(alive))
            socket.SendTo(Encoding.ASCII.GetBytes(message), group);
    }

    // ------------------------------------------------------------------
    // HTTP minimo (descripcion, SCPD, SOAP)
    // ------------------------------------------------------------------

    private async Task HttpLoopAsync(CancellationToken token)
    {
        TcpListener listener = _httpListener!;
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException
                                       or ObjectDisposedException
                                       or SocketException)
            {
                if (token.IsCancellationRequested)
                    return;
                try { await Task.Delay(250, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            IPAddress remote =
                (client.Client.RemoteEndPoint as IPEndPoint)?.Address
                ?? IPAddress.None;
            Task handler;
            lock (_gate)
            {
                // Admision atomica bajo _gate: en marcha, cuota por
                // IP (B-03) y hueco global. Sin esto un cliente con
                // conexiones lentas ocupaba los 32 huecos globales.
                int fromIp = _httpClientsByIp.TryGetValue(
                    remote, out int count) ? count : 0;
                if (!_running || token.IsCancellationRequested
                    || fromIp >= MaxHttpClientsPerIp
                    || !_httpSlots.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                _httpClientsByIp[remote] = fromIp + 1;
                // Registrar bajo _gate: Stop() marca parado bajo el
                // mismo lock y fotografia los handlers, asi ninguno
                // aceptado antes de parar queda fuera de la espera.
                handler = Task.Run(async () =>
                {
                    try
                    {
                        await HandleHttpClientAsync(client, token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        _httpSlots.Release();
                        lock (_gate)
                        {
                            if (_httpClientsByIp.TryGetValue(
                                    remote, out int left)
                                && left > 1)
                                _httpClientsByIp[remote] = left - 1;
                            else
                                _httpClientsByIp.Remove(remote);
                        }
                    }
                }, CancellationToken.None);
                _httpHandlers.Add(handler);
            }
            _ = handler.ContinueWith(
                completed =>
                {
                    lock (_gate) _httpHandlers.Remove(completed);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private async Task HandleHttpClientAsync(
        TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var timeout = CancellationTokenSource
                    .CreateLinkedTokenSource(token);
                timeout.CancelAfter(HttpTotalTimeout);
                NetworkStream stream = client.GetStream();
                IPAddress remote =
                    (client.Client.RemoteEndPoint as IPEndPoint)?.Address
                    ?? IPAddress.None;

                (string method, string path,
                 Dictionary<string, string> headers, byte[] body) =
                    await ReadHttpRequestAsync(stream, timeout.Token)
                        .ConfigureAwait(false);
                if (method.Length == 0)
                    return;
                // Parada en curso: no despachar peticiones nuevas. La
                // que ya estuviera despachando la decide el lock del
                // protocolo (se crea y se borra, o se rechaza).
                if (token.IsCancellationRequested)
                    return;

                (int status, string contentType, string responseBody) =
                    RouteHttp(remote, method, path, headers, body);
                byte[] payload = Encoding.UTF8.GetBytes(responseBody);
                string head =
                    $"HTTP/1.1 {status} {ReasonPhrase(status)}\r\n" +
                    $"CONTENT-TYPE: {contentType}\r\n" +
                    $"CONTENT-LENGTH: {payload.Length}\r\n" +
                    "CONNECTION: close\r\n" +
                    "SERVER: OpenHotspot/0.1 UPnP/1.1\r\n" +
                    "\r\n";
                await stream.WriteAsync(
                    Encoding.ASCII.GetBytes(head), timeout.Token)
                    .ConfigureAwait(false);
                await stream.WriteAsync(payload, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException
                                       or SocketException
                                       or OperationCanceledException
                                       or ObjectDisposedException)
            {
                // Cliente que se va a mitad o timeout: sin ruido.
            }
            catch (Exception ex)
            {
                // Nunca tumbar el servidor por una peticion; pero que
                // quede en el log, no en silencio.
                _protocol.Options.LogWarn?.Invoke(
                    $"UPnP HTTP: error atendiendo una peticion " +
                    $"({ex.GetType().Name}: {ex.Message}).");
            }
        }
    }

    private (int Status, string ContentType, string Body) RouteHttp(
        IPAddress remote, string method, string path,
        Dictionary<string, string> headers, byte[] body)
    {
        if (!_protocol.IsInternalClient(remote))
        {
            _protocol.Options.LogWarn?.Invoke(
                $"UPnP HTTP: peticion rechazada desde {remote}: no es un " +
                "cliente de la subred del hotspot.");
            return (403, "text/plain", "Forbidden");
        }

        string cleanPath = path.Split('?')[0];
        if (method.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            if (cleanPath.Equals(UpnpIgdProtocol.DescriptionPath,
                    StringComparison.OrdinalIgnoreCase))
                return (200, "text/xml; charset=\"utf-8\"",
                    _protocol.BuildDescriptionXml());
            if (cleanPath.Equals(UpnpIgdProtocol.ScpdPath,
                    StringComparison.OrdinalIgnoreCase))
                return (200, "text/xml; charset=\"utf-8\"",
                    _protocol.BuildScpdXml());
            return (404, "text/plain", "Not Found");
        }
        if (method.Equals("POST", StringComparison.OrdinalIgnoreCase)
            && cleanPath.Equals(UpnpIgdProtocol.ControlPath,
                StringComparison.OrdinalIgnoreCase))
        {
            headers.TryGetValue("SOAPACTION", out string? soapAction);
            UpnpSoapResponse response =
                _protocol.HandleSoap(remote, soapAction, body);
            return (response.HttpStatusCode,
                "text/xml; charset=\"utf-8\"", response.Xml);
        }
        if (method.Equals("SUBSCRIBE", StringComparison.OrdinalIgnoreCase)
            || method.Equals("UNSUBSCRIBE", StringComparison.OrdinalIgnoreCase))
        {
            // Sin eventing en este escalon: la Xbox no lo necesita para
            // mapear puertos; documentado en docs/UPNP.md.
            return (501, "text/plain", "Eventing not implemented");
        }
        return (404, "text/plain", "Not Found");
    }

    private static async Task<(
        string Method, string Path,
        Dictionary<string, string> Headers, byte[] Body)>
        ReadHttpRequestAsync(NetworkStream stream, CancellationToken token)
    {
        var headers = new Dictionary<string, string>(
            StringComparer.OrdinalIgnoreCase);
        var buffer = new List<byte>(4096);
        var chunk = new byte[4096];
        int headerEnd = -1;
        // Plazo absoluto de cabecera (B-03), mas corto que el total:
        // enviar un byte cada pocos segundos no lo renueva; sin
        // cabecera completa en HttpHeaderTimeout se cierra. El
        // cuerpo sigue bajo el plazo total del llamador.
        using var headerTimeout = CancellationTokenSource
            .CreateLinkedTokenSource(token);
        headerTimeout.CancelAfter(HttpHeaderTimeout);
        while (headerEnd < 0)
        {
            if (buffer.Count > MaxHttpHeaderBytes)
                return ("", "", headers, Array.Empty<byte>());
            int read = await stream.ReadAsync(chunk, headerTimeout.Token)
                .ConfigureAwait(false);
            if (read == 0)
                return ("", "", headers, Array.Empty<byte>());
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            headerEnd = IndexOfHeaderEnd(buffer);
        }

        string headText = Encoding.ASCII.GetString(
            buffer.Take(headerEnd).ToArray());
        string[] lines = headText.Split("\r\n");
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2)
            return ("", "", headers, Array.Empty<byte>());
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon].Trim().ToUpperInvariant()] =
                    line[(colon + 1)..].Trim();
        }

        int contentLength = 0;
        if (headers.TryGetValue("CONTENT-LENGTH", out string? lengthText))
        {
            if (!int.TryParse(lengthText, out contentLength)
                || contentLength < 0 || contentLength > MaxHttpBodyBytes)
                return ("", "", headers, Array.Empty<byte>());
        }

        var body = new List<byte>(contentLength);
        int bodyStart = headerEnd + 4;
        if (buffer.Count > bodyStart)
            body.AddRange(buffer.Skip(bodyStart));
        while (body.Count < contentLength)
        {
            int read = await stream.ReadAsync(chunk, token)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            body.AddRange(chunk.AsSpan(0, read).ToArray());
        }
        return (requestLine[0], requestLine[1], headers,
            body.Take(contentLength).ToArray());
    }

    private static int IndexOfHeaderEnd(List<byte> buffer)
    {
        for (int i = 0; i + 3 < buffer.Count; i++)
        {
            if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n'
                && buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static string ReasonPhrase(int status) => status switch
    {
        200 => "OK",
        403 => "Forbidden",
        404 => "Not Found",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        _ => "OK",
    };
}

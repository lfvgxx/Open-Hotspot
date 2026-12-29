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
    private static readonly TimeSpan NotifyInterval = TimeSpan.FromMinutes(10);

    private readonly UpnpIgdProtocol _protocol;
    private readonly object _gate = new();
    // Tope de clientes HTTP simultáneos: sin él, una ráfaga de
    // conexiones (o clientes que no envían) agota hilos/sockets.
    private readonly SemaphoreSlim _httpSlots = new(32, 32);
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
    /// Retira el anuncio (byebye), cierra sockets y borra los mapeos
    /// explicitos del motor NAT. Idempotente y nunca lanza.
    /// </summary>
    public void Stop()
    {
        CancellationTokenSource? cts;
        Socket? ssdp;
        TcpListener? http;
        lock (_gate)
        {
            if (!_running)
                return;
            _running = false;
            cts = _cts;
            ssdp = _ssdpSocket;
            http = _httpListener;
            _cts = null;
            _ssdpSocket = null;
            _httpListener = null;
        }

        // Byebye antes de cerrar (best-effort, con el socket aun vivo).
        if (ssdp is not null)
        {
            try { SendNotify(ssdp, alive: false); }
            catch { /* el cliente expirara el anuncio solo */ }
        }
        try { cts?.Cancel(); } catch { /* best-effort */ }
        try { http?.Stop(); } catch { /* best-effort */ }
        try { ssdp?.Dispose(); } catch { /* best-effort */ }
        cts?.Dispose();

        // Limpieza de mapeos: sin UPnP no deben quedar puertos abiertos.
        int removed = 0;
        foreach (NatExplicitMapping mapping
                 in _protocol.Options.Nat.ListExplicitMappings())
        {
            if (_protocol.Options.Nat.DeleteExplicitMapping(
                    mapping.Protocol, mapping.ExternalPort))
                removed++;
        }
        if (removed > 0)
            _protocol.Options.LogInfo?.Invoke(
                $"UPnP: {removed} mapeo(s) explicito(s) retirados al parar.");
        // Avisar como en Add/Delete: quien integra restaura el rango
        // de consumo del driver al instante en vez de esperar al
        // refresco periodico (interruptor ohctl upnp off en caliente).
        _protocol.RaiseMappingsChanged();
        _protocol.Options.LogInfo?.Invoke("UPnP IGD detenido.");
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
        Socket? socket;
        lock (_gate) socket = _ssdpSocket;
        if (socket is null)
            return;
        try { SendNotify(socket, alive); }
        catch (Exception ex) when (ex is SocketException
                                   or ObjectDisposedException)
        {
            _protocol.Options.LogWarn?.Invoke(
                $"UPnP SSDP: no se pudo anunciar ({ex.Message}).");
        }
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
            if (token.IsCancellationRequested || !_httpSlots.Wait(0))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await HandleHttpClientAsync(client, token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    _httpSlots.Release();
                }
            }, CancellationToken.None);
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
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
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
        while (headerEnd < 0)
        {
            if (buffer.Count > MaxHttpHeaderBytes)
                return ("", "", headers, Array.Empty<byte>());
            int read = await stream.ReadAsync(chunk, token)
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

// Punto de acceso Wi-Fi Direct en modo legacy: el conocimiento del spike A
// con estructura limpia. LegacySettings hace que el AP se anuncie como una
// red WPA2 normal con SSID/clave propios, y el grupo autónomo garantiza que
// el PC es siempre el dueño del grupo (el AP). Probado en la fase 0 sobre el
// adaptador USB Realtek de Leo, en repetidor y con tethering USB upstream.

using System.Text.RegularExpressions;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace OpenHotspot.Core;

internal sealed class WifiDirectAp
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(15);

    private readonly HotspotLogger _log;
    private WiFiDirectAdvertisementPublisher? _publisher;
    private WiFiDirectConnectionListener? _listener;
    private volatile string? _abortError;

    public WifiDirectAp(HotspotLogger log)
    {
        _log = log;
    }

    /// <summary>
    /// Petición de conexión Wi-Fi Direct recibida (nombre, id del
    /// dispositivo). Los clientes legacy se asocian con la clave sin pasar
    /// por aquí; si aparece, es un intento Wi-Fi Direct propiamente dicho.
    /// El id suele contener la MAC, útil para ponerle nombre al cliente.
    /// </summary>
    public event Action<string, string>? ConnectionRequested;

    /// <summary>
    /// El AP se aborto despues de arrancar (radio apagada, adaptador
    /// retirado, Windows reciclo el grupo). Sin esto el hotspot quedaba
    /// "activo" sin red que anunciar y los clientes veian
    /// "obteniendo IP" al reconectar sin causa en el log del motor.
    /// </summary>
    public event Action<string>? Aborted;

    public bool IsStarted =>
        _publisher?.Status == WiFiDirectAdvertisementPublisherStatus.Started;

    /// <summary>
    /// Error de aborto latcheado (A-15): queda registrado aunque el
    /// evento llegue entre pasos del arranque del motor, para que su
    /// checkpoint lo detecte y no quede Activo sin AP. Null si el AP
    /// no se ha abortado.
    /// </summary>
    public string? AbortError => _abortError;

    /// <summary>
    /// Arranca el AP y espera a que confirme Started (timeout 15 s).
    /// Lanza HotspotException con código y mensaje accionable si no puede:
    /// "RadioNotAvailable", "ResourceInUse", "ApStartTimeout" o
    /// "ApStartFailed". Si lanza, el AP queda parado.
    /// </summary>
    public async Task StartAsync(string ssid, string password, CancellationToken cancellationToken)
    {
        await WarnIfRadioOffAsync().ConfigureAwait(false);

        var publisher = new WiFiDirectAdvertisementPublisher();
        var advertisement = publisher.Advertisement;

        advertisement.LegacySettings.IsEnabled = true;
        advertisement.LegacySettings.Ssid = ssid;
        advertisement.LegacySettings.Passphrase = new PasswordCredential
        {
            Password = password,
        };
        advertisement.IsAutonomousGroupOwnerEnabled = true;

        var completion = new TaskCompletionSource<WiFiDirectError>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void OnStatusChanged(
            WiFiDirectAdvertisementPublisher sender,
            WiFiDirectAdvertisementPublisherStatusChangedEventArgs e)
        {
            _log.Info(
                $"Estado del AP Wi-Fi Direct: {e.Status}" +
                (e.Error != WiFiDirectError.Success ? $" (error: {e.Error})" : ""));

            if (e.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                completion.TrySetResult(WiFiDirectError.Success);
            else if (e.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
                completion.TrySetResult(e.Error);
        }

        publisher.StatusChanged += OnStatusChanged;
        // Handler permanente de solo registro: si el AP se cae después de
        // arrancar (radio apagada, adaptador retirado), queda en el log.
        publisher.StatusChanged += OnPublisherStatusChanged;

        // Solo registro/enriquecimiento: no se aceptan ni rechazan
        // peticiones Wi-Fi Direct; el acceso legacy va por la clave WPA2.
        var listener = new WiFiDirectConnectionListener();
        listener.ConnectionRequested += OnConnectionRequested;

        try
        {
            _log.Info($"Arrancando AP Wi-Fi Direct legacy con SSID «{ssid}»...");
            publisher.Start();

            // Por si ya estaba Started antes de que llegara el evento.
            if (publisher.Status == WiFiDirectAdvertisementPublisherStatus.Started)
                completion.TrySetResult(WiFiDirectError.Success);

            WiFiDirectError error = await completion.Task
                .WaitAsync(StartTimeout, cancellationToken)
                .ConfigureAwait(false);

            if (error != WiFiDirectError.Success
                || publisher.Status != WiFiDirectAdvertisementPublisherStatus.Started)
            {
                throw MapStartError(error, publisher.Status);
            }

            _publisher = publisher;
            _listener = listener;
            _log.Info($"AP Wi-Fi Direct activo con SSID «{ssid}».");
        }
        catch (TimeoutException)
        {
            Cleanup(publisher, listener, OnStatusChanged);
            throw new HotspotException(
                "ApStartTimeout",
                "El punto de acceso Wi-Fi no confirmó su arranque en 15 segundos. " +
                "Comprueba que el Wi-Fi está encendido (sin modo avión), que ningún " +
                "otro hotspot esté activo y que el adaptador soporta Wi-Fi Direct " +
                "(«netsh wlan show drivers» debe decir que admite red hospedada / " +
                "Wi-Fi Direct). Luego reintenta.");
        }
        catch (OperationCanceledException)
        {
            Cleanup(publisher, listener, OnStatusChanged);
            throw;
        }
        catch (HotspotException)
        {
            Cleanup(publisher, listener, OnStatusChanged);
            throw;
        }
        catch (Exception ex)
        {
            Cleanup(publisher, listener, OnStatusChanged);
            throw new HotspotException(
                "ApStartFailed",
                "No se pudo arrancar el punto de acceso Wi-Fi: " + ex.Message +
                " Comprueba que el Wi-Fi está encendido, que vas como administrador " +
                "y que ningún otro hotspot (el móvil de Windows, Connectify u otra " +
                "app) esté activo; luego reintenta.",
                ex);
        }
        finally
        {
            // El handler de arranque ya no hace falta; el listener se queda
            // mientras el AP viva (se desuscribe en Stop).
            publisher.StatusChanged -= OnStatusChanged;
        }
    }

    /// <summary>Para el AP si estaba en marcha. Idempotente y nunca lanza.</summary>
    public void Stop()
    {
        if (_listener is not null)
        {
            try { _listener.ConnectionRequested -= OnConnectionRequested; }
            catch { /* best-effort */ }
            // B-12: cerrar el listener WinRT (IClosable -> IDisposable
            // en la proyección C#), no solo desuscribirse: si no, el
            // objeto de escucha Wi-Fi Direct quedaba vivo tras parar.
            try { ((object)_listener as IDisposable)?.Dispose(); }
            catch { /* best-effort */ }
            _listener = null;
        }

        if (_publisher is not null)
        {
            try { _publisher.StatusChanged -= OnPublisherStatusChanged; }
            catch { /* best-effort */ }
            try
            {
                _publisher.Stop();
                _log.Info("AP Wi-Fi Direct detenido.");
            }
            catch (Exception ex)
            {
                _log.Error("Falló al detener el AP Wi-Fi Direct.", ex);
            }
            _publisher = null;
        }
    }

    private void Cleanup(
        WiFiDirectAdvertisementPublisher publisher,
        WiFiDirectConnectionListener listener,
        Windows.Foundation.TypedEventHandler<
            WiFiDirectAdvertisementPublisher,
            WiFiDirectAdvertisementPublisherStatusChangedEventArgs> statusHandler)
    {
        try { publisher.StatusChanged -= statusHandler; } catch { /* best-effort */ }
        try { publisher.StatusChanged -= OnPublisherStatusChanged; } catch { /* best-effort */ }
        try { listener.ConnectionRequested -= OnConnectionRequested; } catch { /* best-effort */ }
        // B-12: cerrar el listener WinRT también en el arranque fallido.
        try { ((object)listener as IDisposable)?.Dispose(); } catch { /* best-effort */ }
        try { publisher.Stop(); } catch { /* best-effort */ }
    }

    private void OnPublisherStatusChanged(
        WiFiDirectAdvertisementPublisher sender,
        WiFiDirectAdvertisementPublisherStatusChangedEventArgs e)
    {
        if (e.Status == WiFiDirectAdvertisementPublisherStatus.Aborted)
        {
            _abortError = e.Error.ToString();
            _log.Warn(
                $"El AP Wi-Fi Direct se abortó (error: {e.Error}). Si el hotspot " +
                "seguía activo, los clientes habrán perdido la red; detén y " +
                "vuelve a arrancar Open Hotspot.");
            try { Aborted?.Invoke(e.Error.ToString()); }
            catch (Exception ex)
            {
                _log.Error("Un suscriptor de Aborted lanzó una excepción.", ex);
            }
        }
    }

    private void OnConnectionRequested(
        WiFiDirectConnectionListener sender,
        WiFiDirectConnectionRequestedEventArgs e)
    {
        try
        {
            WiFiDirectConnectionRequest request = e.GetConnectionRequest();
            string name = request.DeviceInformation.Name ?? "";
            string id = request.DeviceInformation.Id ?? "";
            _log.Info($"Petición de conexión Wi-Fi Direct de «{name}» ({id}).");
            ConnectionRequested?.Invoke(name, id);
        }
        catch (Exception ex)
        {
            _log.Warn($"Petición de conexión Wi-Fi Direct sin detalle: {ex.Message}");
        }
    }

    private static HotspotException MapStartError(
        WiFiDirectError error, WiFiDirectAdvertisementPublisherStatus status) =>
        error switch
        {
            WiFiDirectError.RadioNotAvailable => new HotspotException(
                "RadioNotAvailable",
                "La radio Wi-Fi no está disponible: el adaptador puede estar apagado, " +
                "en modo avión, o su driver no soporta Wi-Fi Direct. Enciende el Wi-Fi, " +
                "quita el modo avión y comprueba con «netsh wlan show drivers» que el " +
                "adaptador admite Wi-Fi Direct; luego reintenta."),
            WiFiDirectError.ResourceInUse => new HotspotException(
                "ResourceInUse",
                "El recurso Wi-Fi Direct está en uso: probablemente otro hotspot está " +
                "activo (el hotspot móvil de Windows, Connectify u otra app, o una " +
                "instancia anterior de Open Hotspot). Ciérralo y vuelve a intentarlo."),
            _ => new HotspotException(
                "ApStartFailed",
                $"El punto de acceso Wi-Fi no llegó a arrancar (estado {status}, " +
                $"error {error}). Comprueba que el Wi-Fi está encendido, que vas como " +
                "administrador y que ningún otro hotspot esté activo; luego reintenta."),
        };

    /// <summary>
    /// Aviso temprano en el log si la radio Wi-Fi está apagada. Best-effort:
    /// si no se puede consultar, el propio publisher reportará el error.
    /// </summary>
    private async Task WarnIfRadioOffAsync()
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync()
                .AsTask()
                .WaitAsync(TimeSpan.FromSeconds(3))
                .ConfigureAwait(false);

            foreach (var radio in radios)
            {
                if (radio.Kind == Windows.Devices.Radios.RadioKind.WiFi
                    && radio.State != Windows.Devices.Radios.RadioState.On)
                {
                    _log.Warn(
                        $"La radio Wi-Fi «{radio.Name}» está en estado {radio.State}: " +
                        "enciende el Wi-Fi (y quita el modo avión) o el AP no arrancará.");
                }
            }
        }
        catch
        {
            // No bloquear el arranque por no poder consultar la radio.
        }
    }

    /// <summary>
    /// Extrae una MAC (AA:BB:CC:DD:EE:FF) de un id de dispositivo Wi-Fi
    /// Direct, si la trae. Null si no hay MAC identificable.
    /// </summary>
    public static string? TryExtractMac(string deviceId)
    {
        Match match = Regex.Match(
            deviceId ?? "",
            @"([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}");
        return match.Success
            ? match.Value.Replace('-', ':').ToUpperInvariant()
            : null;
    }
}

// Spike A de Open Hotspot: publicar un AP Wi-Fi Direct en modo legacy.
//
// Objetivo: comprobar que este PC puede crear una red Wi-Fi con SSID y
// contraseña propios usando solo la API pública Windows.Devices.WiFiDirect,
// y que un móvil puede asociarse. No comparte internet (eso es el spike B).
//
// Código original del proyecto Open Hotspot.

using System.Text;
using Windows.Devices.WiFiDirect;
using Windows.Security.Credentials;

namespace OpenHotspot.Spikes.SpikeA;

internal static class Program
{
    private const string SsidPorDefecto = "OpenHotspot-Test";
    private const string ClavePorDefecto = "openhotspot123";

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        if (!IntentarLeerArgumentos(args, out string ssid, out string clave))
        {
            return 2;
        }

        Console.WriteLine("=== Open Hotspot - Spike A: AP Wi-Fi Direct legacy ===");
        Console.WriteLine($"SSID:  {ssid}");
        Console.WriteLine($"Clave: {clave}");
        Console.WriteLine();

        // Aviso temprano si la radio Wi-Fi está apagada (modo avión, etc.).
        await AvisarSiRadioApagadaAsync();

        var publisher = new WiFiDirectAdvertisementPublisher();
        var anuncio = publisher.Advertisement;

        // Modo legacy: el AP se anuncia como una red WPA2 normal con
        // SSID/passphrase, para que cualquier móvil pueda unirse sin
        // emparejamiento Wi-Fi Direct.
        anuncio.LegacySettings.IsEnabled = true;
        anuncio.LegacySettings.Ssid = ssid;
        anuncio.LegacySettings.Passphrase = new PasswordCredential
        {
            Password = clave,
        };

        // Grupo autónomo: el PC es siempre el "dueño" del grupo (el AP),
        // no negocia el rol con los clientes.
        anuncio.IsAutonomousGroupOwnerEnabled = true;

        var estado = new TaskCompletionSource<WiFiDirectAdvertisementPublisherStatus>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        publisher.StatusChanged += (_, e) =>
        {
            Console.WriteLine($"[{Hora()}] Estado del AP: {e.Status}" +
                (e.Error != WiFiDirectError.Success ? $" (error: {e.Error})" : ""));
            ExplicarError(e.Error);
            estado.TrySetResult(e.Status);
        };

        // Solo registro: los clientes legacy se asocian con la contraseña
        // sin pasar por este evento. Si aparece, es un intento Wi-Fi Direct.
        var listener = new WiFiDirectConnectionListener();
        listener.ConnectionRequested += (_, e) =>
        {
            try
            {
                var peticion = e.GetConnectionRequest();
                Console.WriteLine(
                    $"[{Hora()}] Petición de conexión Wi-Fi Direct de: " +
                    $"{peticion.DeviceInformation.Name} ({peticion.DeviceInformation.Id})");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{Hora()}] Petición de conexión (sin detalle): {ex.Message}");
            }
        };

        try
        {
            Console.WriteLine("Arrancando el AP...");
            publisher.Start();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"No se pudo arrancar el AP: {ex.Message}");
            Console.WriteLine("Prueba a ejecutar la consola como administrador y " +
                              "comprueba que el Wi-Fi está encendido.");
            return 1;
        }

        // Esperar a que el AP confirme que está activo (o falle).
        var limite = Task.Delay(TimeSpan.FromSeconds(15));
        var ganador = await Task.WhenAny(estado.Task, limite);
        if (ganador == limite)
        {
            Console.WriteLine("El AP no confirmó su estado en 15 segundos.");
            Console.WriteLine("Mira si el SSID aparece en el móvil; si no, " +
                              "revisa el inventario del adaptador.");
        }
        else if (publisher.Status != WiFiDirectAdvertisementPublisherStatus.Started)
        {
            Console.WriteLine("El AP no llegó a arrancar. Revisa el error de arriba.");
            publisher.Stop();
            return 1;
        }
        else
        {
            Console.WriteLine();
            Console.WriteLine($"AP activo. Busca la red \"{ssid}\" en tu móvil y " +
                              "conéctate con la clave indicada.");
            Console.WriteLine("Nota: aún no hay internet en esa red (spike B). " +
                              "El móvil puede avisar de \"sin internet\": es normal.");
        }

        Console.WriteLine();
        Console.WriteLine("Pulsa Enter para detener el AP y salir...");
        Console.ReadLine();

        publisher.Stop();
        Console.WriteLine("AP detenido. Fin del spike A.");
        return 0;
    }

    private static string Hora() => DateTime.Now.ToString("HH:mm:ss");

    private static bool IntentarLeerArgumentos(string[] args, out string ssid, out string clave)
    {
        ssid = SsidPorDefecto;
        clave = ClavePorDefecto;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--ssid" when i + 1 < args.Length:
                    ssid = args[++i];
                    break;
                case "--pass" when i + 1 < args.Length:
                    clave = args[++i];
                    break;
                case "--help" or "-h":
                    Console.WriteLine("Uso: SpikeA-WiFiDirect.exe [--ssid NOMBRE] [--pass CLAVE]");
                    Console.WriteLine($"Por defecto: --ssid {SsidPorDefecto} --pass {ClavePorDefecto}");
                    return false;
                default:
                    Console.WriteLine($"Argumento no reconocido: {args[i]}");
                    Console.WriteLine("Uso: SpikeA-WiFiDirect.exe [--ssid NOMBRE] [--pass CLAVE]");
                    return false;
            }
        }

        if (ssid.Length is < 1 or > 32)
        {
            Console.WriteLine("El SSID debe tener entre 1 y 32 caracteres.");
            return false;
        }

        if (clave.Length is < 8 or > 63)
        {
            Console.WriteLine("La clave WPA2 debe tener entre 8 y 63 caracteres.");
            return false;
        }

        return true;
    }

    private static async Task AvisarSiRadioApagadaAsync()
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
            foreach (var radio in radios)
            {
                if (radio.Kind == Windows.Devices.Radios.RadioKind.WiFi &&
                    radio.State != Windows.Devices.Radios.RadioState.On)
                {
                    Console.WriteLine(
                        $"Aviso: la radio Wi-Fi \"{radio.Name}\" está en estado " +
                        $"{radio.State}. Enciende el Wi-Fi (y quita el modo avión) " +
                        "antes de seguir.");
                }
            }
        }
        catch
        {
            // Si no se puede consultar la radio, el propio publisher
            // reportará el error al arrancar. No bloquear el spike.
        }
    }

    private static void ExplicarError(WiFiDirectError error)
    {
        switch (error)
        {
            case WiFiDirectError.Success:
                break;
            case WiFiDirectError.RadioNotAvailable:
                Console.WriteLine("  -> La radio Wi-Fi no está disponible: adaptador " +
                                  "apagado, modo avión, o el driver no soporta " +
                                  "Wi-Fi Direct. Ejecuta scripts/inventario-adaptador.ps1 " +
                                  "y revisa la salida de 'netsh wlan show drivers'.");
                break;
            case WiFiDirectError.ResourceInUse:
                Console.WriteLine("  -> El recurso está en uso: puede que otro hotspot " +
                                  "(Connectify, el Mobile Hotspot de Windows) esté " +
                                  "activo. Ciérralo y reintenta.");
                break;
            default:
                Console.WriteLine($"  -> Error Wi-Fi Direct: {error}. Anota este " +
                                  "mensaje y el estado para reportarlo.");
                break;
        }
    }
}

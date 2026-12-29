// Guarda contra drenar la cola de captura mientras el NAT propio
// del servicio esta en marcha (auditoria 2026-12-28).
//
// La cola de captura del driver es global y unica: si ohfilterctl
// capture/nat-dry-run/inject-test la drena con el consumo NAT
// encendido, cada registro leido es un original ya consumido que el
// bucle NAT nunca traduce (paquete perdido), y al salir la
// herramienta apaga la captura dejando el consumo encendido sin
// copia: clientes sin internet sin ningun error visible.
//
// El servicio crea el mutex global OpenHotspot.DriverNatActive
// (ACL SYSTEM+Administradores) mientras su NAT corre. Aqui solo se
// comprueba si existe; --force permite saltarlo a sabiendas.

namespace OpenHotspot.FilterCtl;

internal static class NatActiveGuard
{
    public const string MutexName = @"Global\OpenHotspot.DriverNatActive";

    /// <summary>True si el NAT propio del servicio esta en marcha.</summary>
    public static bool IsDriverNatActive()
    {
        try
        {
            using Mutex mutex = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            // Existe pero sin permiso para abrirlo: fail-closed.
            return true;
        }
    }

    /// <summary>
    /// Imprime el error y devuelve false si hay que negarse a correr
    /// el comando (NAT activo y sin --force).
    /// </summary>
    public static bool EnsureCaptureQueueFree(string command, bool force)
    {
        if (!IsDriverNatActive())
            return true;
        if (force)
        {
            Console.WriteLine(
                "AVISO: el NAT propio esta en marcha y has pedido " +
                "--force: esta captura robara paquetes ya consumidos " +
                "al bucle NAT (los clientes perderan trafico) y al " +
                "salir apagara la captura; el servicio la reencendera " +
                "y lo dejara en su log.");
            return true;
        }
        Console.WriteLine(
            $"ERROR: el NAT propio (red propia) esta en marcha y " +
            $"«{command}» drenaria la misma cola de captura que usa " +
            "el bucle NAT, robando paquetes a los clientes y " +
            "apagando la captura al salir. Para el hotspot (o vuelve " +
            "a ICS con «ohctl rollback-ics») y repite; si sabes lo " +
            "que haces, añade --force.");
        return false;
    }
}

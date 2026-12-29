// Guarda contra drenar la cola de captura mientras el NAT propio
// del servicio esta en marcha (auditoria 2026-12-28, M-16).
//
// La cola de captura del driver es global y unica: si ohfilterctl
// capture/nat-dry-run/inject-test la drena con el consumo NAT
// encendido, cada registro leido es un original ya consumido que el
// bucle NAT nunca traduce (paquete perdido), y al salir la
// herramienta apaga la captura dejando el consumo encendido sin
// copia: clientes sin internet sin ningun error visible.
//
// Lease (M-16): la comprobacion puntual anterior era TOCTOU — el
// servicio podia activar el NAT despues de comprobar y la
// herramienta terminaba robando paquetes y apagando la captura del
// NAT. El servicio crea el mutex global OpenHotspot.DriverNatActive
// (ACL SYSTEM+Administradores, initiallyOwned: false) antes de
// encender captura/consumo y aborta el arranque del NAT si el mutex
// ya existia (createdNew == false -> DriverNatAlreadyActive). Por
// eso la herramienta crea y RETIENE ese mismo mutex durante todo el
// comando: si lo crea ella, el NAT no puede arrancar hasta que el
// proceso termine (o se libere el lease tras apagar la captura);
// si ya existia, hay NAT en marcha (u otra ohfilterctl con la cola
// reservada) y se niega, salvo --force.
//
// Con --force y NAT ya activo no hay lease posible: se avisa, los
// bucles de Program.cs revalidan periodicamente y abortan si el NAT
// aparece, y el apagado final de la captura pasa por
// TurnOffCaptureIfSafe, que nunca apaga la captura si el NAT esta
// en marcha en ese momento. nat-dry-run no revalida en su bucle
// (archivo fuera de este frente), pero en modo normal el lease lo
// cubre entero; con --force y NAT previo conserva el comportamiento
// documentado de --force (el servicio reenciende la captura y lo
// deja en su log).

using System.Security.AccessControl;
using System.Security.Principal;

namespace OpenHotspot.FilterCtl;

internal static class NatActiveGuard
{
    public const string MutexName = @"Global\OpenHotspot.DriverNatActive";

    // Lease retenido mientras dura el comando. Estatico a proposito:
    // vive hasta el fin del proceso si nadie lo libera antes (p. ej.
    // nat-dry-run, que apaga la captura en su finally con el lease
    // aun retenido y despues el proceso sale). Program.cs lo libera
    // explicitamente tras apagar la captura.
    private static Mutex? _lease;

    // Con --force y la cola ya ocupada al arrancar, el NAT ya estaba:
    // la revalidacion periodica no debe abortar al instante (es el
    // comportamiento documentado de --force); solo aborta si el NAT
    // aparece despues de un arranque sin lease y sin NAT previo.
    private static bool _natActiveAtStart;

    /// <summary>True si esta herramienta retiene el lease de la cola.</summary>
    public static bool LeaseHeld => _lease is not null;

    /// <summary>
    /// True si el NAT propio del servicio esta en marcha (o otra
    /// ohfilterctl retiene la cola). No cuenta nuestro propio lease.
    /// </summary>
    public static bool IsDriverNatActive() =>
        !LeaseHeld && MutexExists();

    private static bool MutexExists()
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
    /// Intenta crear y retener el mutex-lease. Devuelve true solo si
    /// lo creo esta herramienta (la cola queda reservada y el NAT
    /// del servicio no podra arrancar). Si ya existia, cierra el
    /// handle y devuelve false. Lanza UnauthorizedAccessException si
    /// existe sin permiso de apertura o falta privilegio para crear
    /// objetos globales (sin administrador).
    /// </summary>
    private static bool TryAcquireLease()
    {
        if (LeaseHeld)
            return true;

        // Misma ACL que pone el servicio (SYSTEM+Administradores):
        // asi el servicio puede abrir el mutex existente, ver que
        // no lo creo el y abortar el arranque del NAT con su error
        // limpio DriverNatAlreadyActive en vez de un acceso denegado.
        var security = new MutexSecurity();
        security.AddAccessRule(new MutexAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            MutexRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new MutexAccessRule(
            new SecurityIdentifier(
                WellKnownSidType.BuiltinAdministratorsSid, null),
            MutexRights.FullControl, AccessControlType.Allow));

        Mutex mutex = MutexAcl.Create(
            initiallyOwned: false, MutexName, out bool createdNew, security);
        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }
        _lease = mutex;
        return true;
    }

    /// <summary>
    /// Libera el lease. Solo debe llamarse despues de apagar la
    /// captura (o si el comando no llego a encenderla): liberar
    /// antes permitiria arrancar el NAT y luego apagarle la captura.
    /// </summary>
    public static void ReleaseLease()
    {
        Mutex? lease = _lease;
        _lease = null;
        lease?.Dispose();
    }

    /// <summary>
    /// Reserva la cola de captura para este comando (lease) o
    /// imprime el error y devuelve false si hay que negarse a correr
    /// (NAT activo u otra herramienta con la cola, sin --force).
    /// Con --force y la cola ocupada, corre sin lease y a sabiendas.
    /// </summary>
    public static bool EnsureCaptureQueueFree(string command, bool force)
    {
        bool acquired;
        try
        {
            acquired = TryAcquireLease();
        }
        catch (UnauthorizedAccessException)
        {
            // O el mutex existe con ACL que no nos deja abrirlo (NAT
            // en marcha y no somos administradores) o no podemos
            // crear objetos Global\ (sin administrador). Fail-closed
            // salvo --force.
            acquired = false;
            if (!force)
            {
                Console.WriteLine(
                    $"ERROR: no se pudo reservar la cola de captura " +
                    $"para «{command}»: o el NAT propio (red propia) " +
                    "esta en marcha o falta PowerShell como " +
                    "administrador. Para el hotspot (o vuelve a ICS " +
                    "con «ohctl rollback-ics»), abre PowerShell como " +
                    "administrador y repite; si sabes lo que haces, " +
                    "añade --force.");
                return false;
            }
        }

        if (acquired)
        {
            Console.WriteLine(
                "Cola de captura reservada para este comando: el NAT " +
                "propio no podra arrancar hasta que termine (si " +
                "intentabas arrancar el hotspot en red propia a la " +
                "vez, espera a que esto acabe).");
            return true;
        }

        if (force)
        {
            // Si llegamos aqui por TryAcquireLease == false, la cola
            // ya estaba ocupada al arrancar; si fue por excepcion de
            // acceso, no se sabe y la revalidacion periodica manda.
            _natActiveAtStart = !acquired && MutexExists();
            Console.WriteLine(
                "AVISO: el NAT propio esta en marcha (u otra " +
                "ohfilterctl tiene la cola reservada) y has pedido " +
                "--force: esta captura robara paquetes ya consumidos " +
                "al bucle NAT (los clientes perderan trafico). Al " +
                "salir NO se apagara la captura si el NAT sigue en " +
                "marcha.");
            return true;
        }
        Console.WriteLine(
            $"ERROR: el NAT propio (red propia) esta en marcha (u " +
            $"otra ohfilterctl tiene la cola reservada) y «{command}» " +
            "drenaria la misma cola de captura que usa el bucle NAT, " +
            "robando paquetes a los clientes y apagando la captura " +
            "al salir. Para el hotspot (o vuelve a ICS con «ohctl " +
            "rollback-ics») y repite; si sabes lo que haces, añade " +
            "--force.");
        return false;
    }

    /// <summary>
    /// Revalidacion periodica para los bucles sin lease (--force):
    /// true si el NAT aparecio despues de arrancar el comando y hay
    /// que abortar para no seguir robando paquetes. Con lease
    /// retenido el NAT no puede aparecer: siempre false.
    /// </summary>
    public static bool NatBecameActive() =>
        !LeaseHeld && !_natActiveAtStart && MutexExists();

    /// <summary>
    /// Apaga la captura solo si es seguro: con lease retenido el NAT
    /// no esta ni puede estar en marcha; sin lease (--force) se
    /// intenta adquirirlo en el acto — si se consigue, el NAT no
    /// esta en marcha ni puede arrancar entre la comprobacion y el
    /// apagado; si no se consigue, el NAT esta en marcha y NO se
    /// apaga su captura. Devuelve el estado tras apagar, o null si
    /// se dejo encendida a proposito. Libera el lease al terminar.
    /// </summary>
    public static CaptureStatus? TurnOffCaptureIfSafe(FilterDevice device)
    {
        bool acquiredHere = false;
        if (!LeaseHeld)
        {
            try
            {
                acquiredHere = TryAcquireLease();
            }
            catch (UnauthorizedAccessException)
            {
                acquiredHere = false;
            }
            if (!acquiredHere)
            {
                Console.WriteLine(
                    "AVISO: el NAT propio esta en marcha; no se apaga " +
                    "la captura para no dejar a los clientes sin " +
                    "trafico. La captura queda encendida, como la " +
                    "necesita el NAT.");
                return null;
            }
        }

        try
        {
            return device.SetCapture(enabled: false);
        }
        finally
        {
            // Captura ya apagada (o el intento fallo y se cerrara
            // con el proceso): el NAT ya puede arrancar.
            ReleaseLease();
        }
    }
}

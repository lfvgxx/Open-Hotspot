// ICS (Internet Connection Sharing) vía la API COM pública
// INetSharingManager (ProgID HNetCfg.HNetShare), con late binding dynamic
// y sin paquetes NuGet: es el conocimiento del spike B con estructura limpia.
//
// Lecciones de la fase 0 que este archivo codifica:
//  - SharingInstalled=false suele significar "no eres administrador".
//  - Si ICS ya está activo en otra conexión ajena, no se toca: error claro.
//  - Si ya está activo exactamente en el par pedido, se reutiliza.
//  - EnableSharing puede lanzar COMException 0x80040201 cuando quedan
//    banderas residuales IsIcsPublic/IsIcsPrivate en WMI
//    (root/Microsoft/HomeNet, HNet_ConnectionProperties), típico al cambiar
//    de conexión upstream. Reparación probada: limpiar las banderas con
//    Put_ y reintentar; si sigue fallando, reiniciar el servicio
//    SharedAccess y reintentar una última vez.

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;

namespace OpenHotspot.Core;

/// <summary>Una conexión ICS con su objeto COM y tipo de compartición.</summary>
internal sealed record IcsConnection(
    object ComConnection,
    ConnectionInfo Info,
    int? SharingType)
{
    public bool IsSharingPublic => Info.SharingEnabled && SharingType == IcsManager.IcsPublic;
    public bool IsSharingPrivate => Info.SharingEnabled && SharingType == IcsManager.IcsPrivate;
}

/// <summary>Resultado de activar ICS en un par upstream/downstream.</summary>
internal sealed record IcsActivation(
    string UpstreamName,
    string UpstreamGuid,
    string DownstreamName,
    string DownstreamGuid,
    bool ReusedExisting);

internal static class Com
{
    /// <summary>Libera un RCW COM si lo es; nunca lanza.</summary>
    public static void Release(object? obj)
    {
        try
        {
            if (obj is not null && Marshal.IsComObject(obj))
                Marshal.FinalReleaseComObject(obj);
        }
        catch
        {
            // Limpieza best-effort: el finalizador del RCW hará el resto.
        }
    }
}

internal sealed class IcsManager : IDisposable
{
    public const int IcsPublic = 0;   // ICSSHARINGTYPE_PUBLIC (upstream)
    public const int IcsPrivate = 1;  // ICSSHARINGTYPE_PRIVATE (downstream)

    /// <summary>
    /// HRESULT que lanza EnableSharing cuando quedan banderas ICS
    /// residuales en WMI tras cambiar de upstream (fase 0).
    /// </summary>
    private const int HResultIcsStaleFlags = unchecked((int)0x80040201);

    private readonly dynamic _manager;
    private readonly List<object> _trackedComObjects = new();
    private bool _disposed;

    public IcsManager()
    {
        Type? type = Type.GetTypeFromProgID("HNetCfg.HNetShare")
                     ?? Type.GetTypeFromProgID("HNetCfg.HNetShare.1");
        if (type is null)
        {
            throw new HotspotException(
                "IcsUnavailable",
                "No se encontró el componente de Windows para compartir internet " +
                "(HNetCfg.HNetShare). Comprueba que el servicio «Conexión compartida " +
                "a Internet (ICS)» existe y no está deshabilitado en este Windows.");
        }

        _manager = Activator.CreateInstance(type)
                   ?? throw new HotspotException(
                       "IcsUnavailable",
                       "No se pudo crear el componente de Windows para compartir " +
                       "internet (HNetCfg.HNetShare). Prueba a ejecutar como administrador.");
        _trackedComObjects.Add((object)_manager);
    }

    /// <summary>
    /// False si ICS no está disponible. En la práctica (fase 0) significa
    /// casi siempre que el proceso no va elevado como administrador.
    /// </summary>
    public bool SharingInstalled
    {
        get
        {
            try { return Convert.ToBoolean(_manager.SharingInstalled); }
            catch { return false; }
        }
    }

    /// <summary>Excepción estándar cuando SharingInstalled es false.</summary>
    public static HotspotException IcsUnavailableException() => new(
        "IcsUnavailable",
        "Windows dice que compartir internet (ICS) no está disponible " +
        "(INetSharingManager.SharingInstalled = false). Casi siempre es porque " +
        "el programa no se está ejecutando como administrador: ciérralo, haz clic " +
        "derecho y elige «Ejecutar como administrador». Si ya ibas elevado, revisa " +
        "que el servicio «Conexión compartida a Internet (ICS)» no esté deshabilitado.");

    /// <summary>
    /// Enumera todas las conexiones que conoce ICS, enriquecidas con IPs y
    /// puertas de enlace de NetworkInterface (emparejadas por GUID).
    /// Los objetos COM de conexión viven hasta Dispose de este manager.
    /// </summary>
    public List<IcsConnection> Enumerate()
    {
        NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
        var result = new List<IcsConnection>();

        foreach (dynamic connection in _manager.EnumEveryConnection)
        {
            _trackedComObjects.Add((object)connection);

            dynamic props = GetIndexed("NetConnectionProps", connection);
            string name;
            string deviceName;
            string guid;
            int status;
            try
            {
                name = Convert.ToString(props.Name) ?? "";
                deviceName = Convert.ToString(props.DeviceName) ?? "";
                guid = Convert.ToString(props.Guid) ?? "";
                status = Convert.ToInt32(props.Status);
            }
            finally
            {
                Com.Release((object)props);
            }

            bool sharingEnabled;
            int? sharingType = null;
            dynamic config = GetIndexed("INetSharingConfigurationForINetConnection", connection);
            try
            {
                sharingEnabled = Convert.ToBoolean(config.SharingEnabled);
                if (sharingEnabled)
                {
                    try { sharingType = Convert.ToInt32(config.SharingConnectionType); }
                    catch { /* tipo no legible: queda como desconocido */ }
                }
            }
            finally
            {
                Com.Release((object)config);
            }

            NetworkInterface? nic = MatchNic(nics, name, deviceName, guid);

            List<string> addresses = new();
            List<string> gateways = new();
            if (nic is not null)
            {
                try
                {
                    IPInterfaceProperties ipProps = nic.GetIPProperties();
                    addresses = ipProps.UnicastAddresses
                        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.Address.ToString())
                        .ToList();
                    gateways = ipProps.GatewayAddresses
                        .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork
                                    && !g.Address.Equals(IPAddress.Any))
                        .Select(g => g.Address.ToString())
                        .ToList();
                }
                catch
                {
                    // Adaptador en transición: sin IPs conocidas, pero la
                    // conexión sigue existiendo para ICS.
                }
            }

            bool isVirtual = deviceName.Contains(
                "Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase);
            bool isConnected = status == 2
                               || nic?.OperationalStatus == OperationalStatus.Up;
            bool isUpstreamCandidate = isConnected
                                       && gateways.Count > 0
                                       && !isVirtual
                                       && nic?.NetworkInterfaceType
                                           is not (NetworkInterfaceType.Loopback
                                                   or NetworkInterfaceType.Tunnel);

            var info = new ConnectionInfo(
                Name: name,
                DeviceName: deviceName,
                Guid: guid,
                StatusText: StatusText(status),
                IsConnected: isConnected,
                IsWiFiDirectVirtual: isVirtual,
                IsUpstreamCandidate: isUpstreamCandidate,
                SharingEnabled: sharingEnabled,
                IPv4Addresses: addresses,
                IPv4Gateways: gateways);

            result.Add(new IcsConnection((object)connection, info, sharingType));
        }

        return result;
    }

    /// <summary>
    /// Lee una propiedad indexada de INetSharingManager, p. ej.
    /// NetConnectionProps[conexion]. El indexador dynamic suele resolverla
    /// vía IDispatch; si no, se cae a reflexión con GetProperty (spike B).
    /// </summary>
    private dynamic GetIndexed(string propertyName, dynamic argument)
    {
        try
        {
            return propertyName switch
            {
                "NetConnectionProps" => _manager.NetConnectionProps[argument],
                "INetSharingConfigurationForINetConnection" =>
                    _manager.INetSharingConfigurationForINetConnection[argument],
                _ => throw new ArgumentOutOfRangeException(nameof(propertyName), propertyName, null),
            };
        }
        catch (RuntimeBinderException)
        {
            object target = (object)_manager;
            return target.GetType().InvokeMember(
                       propertyName,
                       BindingFlags.GetProperty,
                       binder: null,
                       target: target,
                       args: new object[] { (object)argument })
                   ?? throw new InvalidOperationException(
                       $"La propiedad {propertyName} de ICS devolvió null.");
        }
    }

    private void EnableSharing(IcsConnection connection, int sharingType)
    {
        dynamic config = GetIndexed(
            "INetSharingConfigurationForINetConnection", connection.ComConnection);
        try
        {
            config.EnableSharing(sharingType);
        }
        finally
        {
            Com.Release((object)config);
        }
    }

    private void DisableSharing(IcsConnection connection)
    {
        dynamic config = GetIndexed(
            "INetSharingConfigurationForINetConnection", connection.ComConnection);
        try
        {
            config.DisableSharing();
        }
        finally
        {
            Com.Release((object)config);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // En orden inverso: conexiones primero, manager al final.
        for (int i = _trackedComObjects.Count - 1; i >= 0; i--)
            Com.Release(_trackedComObjects[i]);
        _trackedComObjects.Clear();
    }

    // ---- Búsqueda y estado ajeno ----

    internal static string NormalizeGuid(string? guid) =>
        (guid ?? "").Trim().Trim('{', '}').ToUpperInvariant();

    internal static IcsConnection? Find(
        IReadOnlyList<IcsConnection> connections, string? guid, string? name)
    {
        if (!string.IsNullOrEmpty(guid))
        {
            string wanted = NormalizeGuid(guid);
            IcsConnection? byGuid = connections.FirstOrDefault(
                c => NormalizeGuid(c.Info.Guid) == wanted);
            if (byGuid is not null)
                return byGuid;
        }

        if (!string.IsNullOrEmpty(name))
        {
            return connections.FirstOrDefault(
                c => string.Equals(c.Info.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    /// <summary>
    /// Conexiones con ICS activo que no son el par pedido. Si
    /// <paramref name="downstreamGuid"/> es null (aún no se conoce el
    /// downstream porque el AP no arrancó), los adaptadores virtuales
    /// Wi-Fi Direct no cuentan como ajenos: uno de ellos será el downstream.
    /// </summary>
    internal static List<IcsConnection> FindSharingElsewhere(
        IReadOnlyList<IcsConnection> connections,
        string upstreamGuid,
        string? downstreamGuid)
    {
        string up = NormalizeGuid(upstreamGuid);
        string? down = downstreamGuid is null ? null : NormalizeGuid(downstreamGuid);

        return connections
            .Where(c => c.Info.SharingEnabled
                        && NormalizeGuid(c.Info.Guid) != up
                        && (down is not null
                            ? NormalizeGuid(c.Info.Guid) != down
                            : !c.Info.IsWiFiDirectVirtual))
            .ToList();
    }

    // ---- Activar / desactivar el par, con reparación ----

    /// <summary>
    /// Estado ICS original de una conexión antes de tocarla (M-11):
    /// habilitado y tipo. Type es null si estaba deshabilitado o si
    /// Windows no dejó leer el tipo estando habilitado.
    /// </summary>
    private readonly record struct IcsSharingState(bool Enabled, int? Type);

    /// <summary>
    /// Activa ICS: upstream como pública (0) y downstream como privada (1).
    /// Reutiliza si ya estaba exactamente así; normaliza si el par tenía los
    /// tipos cambiados; se niega si ICS está activo en otra conexión ajena.
    /// Ante 0x80040201 aplica la reparación de la fase 0 (limpiar banderas
    /// WMI y reintentar; luego reiniciar SharedAccess y último intento).
    /// Si todo falla, restaura el estado original completo del par (M-11).
    /// </summary>
    internal static IcsActivation EnablePair(
        string upstreamName, string upstreamGuid,
        string downstreamName, string downstreamGuid,
        HotspotLogger log)
    {
        // Estado completo previo a la primera modificación (M-11):
        // si el par compartía con el tipo incorrecto y la activación
        // falla tras normalizarlo, RestorePair debe dejarlo como
        // estaba (habilitado con su tipo), no apagado. Se captura
        // una sola vez: las etapas de reparación no lo pisan.
        IcsSharingState? upstreamOriginal = null;
        IcsSharingState? downstreamOriginal = null;

        // Etapa 0: intento normal. Etapa 1: tras limpiar banderas WMI.
        // Etapa 2: tras reiniciar el servicio SharedAccess.
        for (int stage = 0; stage <= 2; stage++)
        {
            try
            {
                using var manager = new IcsManager();
                if (!manager.SharingInstalled)
                    throw IcsUnavailableException();

                List<IcsConnection> connections = manager.Enumerate();
                IcsConnection upstream = Find(connections, upstreamGuid, upstreamName)
                    ?? throw new HotspotException(
                        "NoUpstream",
                        $"La conexión upstream «{upstreamName}» ya no existe. " +
                        "Vuelve a elegir la conexión con internet e inténtalo otra vez.");
                IcsConnection downstream = Find(connections, downstreamGuid, downstreamName)
                    ?? throw new HotspotException(
                        "NoDownstream",
                        $"El adaptador virtual Wi-Fi Direct «{downstreamName}» desapareció " +
                        "antes de activar ICS. Apaga y enciende el Wi-Fi y reintenta.");

                List<IcsConnection> elsewhere = FindSharingElsewhere(
                    connections, upstream.Info.Guid, downstream.Info.Guid);
                if (elsewhere.Count > 0)
                {
                    throw new HotspotException(
                        "IcsInUseElsewhere",
                        Diagnostics.IcsInUseElsewhereMessage(elsewhere));
                }

                upstreamOriginal ??= new IcsSharingState(
                    upstream.Info.SharingEnabled,
                    upstream.Info.SharingEnabled ? upstream.SharingType : null);
                downstreamOriginal ??= new IcsSharingState(
                    downstream.Info.SharingEnabled,
                    downstream.Info.SharingEnabled ? downstream.SharingType : null);

                if (upstream.IsSharingPublic && downstream.IsSharingPrivate)
                {
                    log.Info(
                        $"ICS ya estaba activo en el par pedido " +
                        $"(upstream «{upstream.Info.Name}» pública, downstream " +
                        $"«{downstream.Info.Name}» privada): se reutiliza tal cual.");
                    return new IcsActivation(
                        upstream.Info.Name, upstream.Info.Guid,
                        downstream.Info.Name, downstream.Info.Guid,
                        ReusedExisting: true);
                }

                // Tipos cambiados en nuestro propio par: desactivar antes de
                // activar con el tipo correcto (EnableSharing sobre una
                // conexión ya compartiendo con otro tipo suele fallar).
                if (upstream.Info.SharingEnabled && !upstream.IsSharingPublic)
                {
                    log.Warn(
                        $"«{upstream.Info.Name}» compartía con tipo incorrecto " +
                        $"({upstream.SharingType?.ToString() ?? "?"}); se desactiva para reactivarla como pública.");
                    manager.DisableSharing(upstream);
                }
                if (downstream.Info.SharingEnabled && !downstream.IsSharingPrivate)
                {
                    log.Warn(
                        $"«{downstream.Info.Name}» compartía con tipo incorrecto " +
                        $"({downstream.SharingType?.ToString() ?? "?"}); se desactiva para reactivarla como privada.");
                    manager.DisableSharing(downstream);
                }

                if (!upstream.IsSharingPublic)
                {
                    log.Info($"Activando ICS en upstream «{upstream.Info.Name}» como pública...");
                    manager.EnableSharing(upstream, IcsPublic);
                }
                if (!downstream.IsSharingPrivate)
                {
                    log.Info($"Activando ICS en downstream «{downstream.Info.Name}» como privada...");
                    manager.EnableSharing(downstream, IcsPrivate);
                }

                // Verificación del estado final completo (M-11): no
                // basta SharingEnabled; el tipo debe ser el pedido
                // (upstream pública, downstream privada), releído de
                // una enumeración fresca.
                List<IcsConnection> after = manager.Enumerate();
                IcsConnection? upstreamAfter = Find(
                    after, upstream.Info.Guid, upstream.Info.Name);
                IcsConnection? downstreamAfter = Find(
                    after, downstream.Info.Guid, downstream.Info.Name);
                if (upstreamAfter is not { IsSharingPublic: true }
                    || downstreamAfter is not { IsSharingPrivate: true })
                {
                    throw new InvalidOperationException(
                        "EnableSharing no confirmó el estado final de ICS " +
                        $"(upstream «{upstream.Info.Name}»: " +
                        $"{DescribeState(upstreamAfter)}; downstream " +
                        $"«{downstream.Info.Name}»: " +
                        $"{DescribeState(downstreamAfter)}; se esperaba " +
                        "pública/privada respectivamente).");
                }

                log.Info("ICS activado correctamente en el par upstream/downstream.");
                return new IcsActivation(
                    upstream.Info.Name, upstream.Info.Guid,
                    downstream.Info.Name, downstream.Info.Guid,
                    ReusedExisting: false);
            }
            catch (COMException ex) when (stage == 0 && IsStaleFlagsError(ex))
            {
                log.Warn(
                    "EnableSharing lanzó 0x80040201 (banderas ICS residuales en WMI, " +
                    "típico al cambiar de upstream). Limpiando IsIcsPublic/IsIcsPrivate " +
                    "en root/Microsoft/HomeNet y reintentando...");
                WmiIcsRepair.ClearIcsFlags(log);
                // sigue a la etapa 1
            }
            catch (COMException ex) when (stage == 1)
            {
                log.Warn(
                    $"ICS sigue fallando tras limpiar las banderas WMI " +
                    $"(0x{ex.HResult:X8}: {ex.Message}). Reiniciando el servicio " +
                    "SharedAccess y haciendo un último intento...");
                SharedAccessService.Restart(log);
                // sigue a la etapa 2
            }
            catch (HotspotException)
            {
                RestorePair(upstreamName, upstreamGuid, downstreamName, downstreamGuid,
                    upstreamOriginal, downstreamOriginal, log);
                throw;
            }
            catch (Exception ex)
            {
                RestorePair(upstreamName, upstreamGuid, downstreamName, downstreamGuid,
                    upstreamOriginal, downstreamOriginal, log);
                throw new HotspotException(
                    "IcsEnableFailed",
                    "No se pudo activar el uso compartido de internet (ICS) entre " +
                    $"«{upstreamName}» y «{downstreamName}»: {ex.Message} " +
                    "Comprueba que vas como administrador, que ninguna otra conexión " +
                    "esté compartiendo ya y que el servicio «Conexión compartida a " +
                    "Internet (ICS)» esté en marcha; luego reintenta. El detalle " +
                    "queda en el log de Open Hotspot.",
                    ex);
            }
        }

        // Inalcanzable: la etapa 2 o devuelve o lanza.
        throw new HotspotException(
            "IcsEnableFailed",
            "No se pudo activar el uso compartido de internet (ICS) tras varios intentos.");
    }

    private static bool IsStaleFlagsError(COMException ex) =>
        ex.HResult == HResultIcsStaleFlags
        || ex.InnerException is COMException inner && inner.HResult == HResultIcsStaleFlags;

    private static string DescribeState(IcsConnection? connection) =>
        connection is null
            ? "conexión no encontrada"
            : connection.Info.SharingEnabled
                ? $"compartiendo (tipo {connection.SharingType?.ToString() ?? "?"})"
                : "sin compartir";

    /// <summary>
    /// Reversión best-effort tras un EnablePair fallido (M-11):
    /// restaura el estado completo original (habilitado + tipo) de
    /// cada conexión del par. Antes solo se desactivaba lo que no
    /// compartía, así que una conexión que compartía con el tipo
    /// incorrecto quedaba apagada tras normalizarla y fallar. Si el
    /// estado original no se llegó a capturar (null: el fallo fue
    /// antes de enumerar el par) no se toca esa conexión. Al final
    /// se relee el estado y se registra si no coincide.
    /// </summary>
    private static void RestorePair(
        string upstreamName, string upstreamGuid,
        string downstreamName, string downstreamGuid,
        IcsSharingState? upstreamOriginal,
        IcsSharingState? downstreamOriginal,
        HotspotLogger log)
    {
        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
                return;

            var targets = new[]
            {
                (Guid: upstreamGuid, Name: upstreamName,
                    Original: upstreamOriginal, FallbackType: IcsPublic),
                (Guid: downstreamGuid, Name: downstreamName,
                    Original: downstreamOriginal, FallbackType: IcsPrivate),
            };

            // Fase 1: desactivar lo que no coincida con el original
            // (quedó activado por nosotros, o con tipo cambiado).
            // Desactivar todo antes de reactivar evita conflictos de
            // tipo público/privado entre las dos conexiones.
            List<IcsConnection> connections = manager.Enumerate();
            foreach (var target in targets)
            {
                if (target.Original is not { } original)
                    continue;
                IcsConnection? conn = Find(connections, target.Guid, target.Name);
                if (conn is null)
                {
                    log.Warn(
                        $"Al revertir ICS, «{target.Name}» ya no existe; " +
                        "no se puede restaurar su estado original " +
                        $"({(original.Enabled ? $"compartiendo, tipo {original.Type?.ToString() ?? "?"}" : "sin compartir")}).");
                    continue;
                }
                bool matches = original.Enabled
                    ? conn.Info.SharingEnabled
                      && (original.Type is null
                          || conn.SharingType == original.Type)
                    : !conn.Info.SharingEnabled;
                if (!matches && conn.Info.SharingEnabled)
                {
                    log.Info(
                        $"Revirtiendo ICS en «{conn.Info.Name}» tras el " +
                        $"fallo de activación (está {DescribeState(conn)}).");
                    try { manager.DisableSharing(conn); }
                    catch (Exception ex)
                    {
                        log.Error(
                            $"No se pudo desactivar ICS en «{conn.Info.Name}» al revertir.", ex);
                    }
                }
            }

            // Fase 2: reactivar con su tipo original las que
            // compartían antes del intento.
            connections = manager.Enumerate();
            foreach (var target in targets)
            {
                if (target.Original is not { Enabled: true } original)
                    continue;
                IcsConnection? conn = Find(connections, target.Guid, target.Name);
                if (conn is null || conn.Info.SharingEnabled)
                    continue;
                int type = original.Type ?? target.FallbackType;
                if (original.Type is null)
                {
                    log.Warn(
                        $"«{conn.Info.Name}» compartía antes del intento " +
                        "pero Windows no dejó leer su tipo; se reactiva " +
                        $"con el tipo {type} de su rol como mejor esfuerzo.");
                }
                log.Info(
                    $"Restaurando ICS en «{conn.Info.Name}» con su tipo " +
                    $"original ({type}) tras el fallo de activación.");
                try { manager.EnableSharing(conn, type); }
                catch (Exception ex)
                {
                    log.Error(
                        $"No se pudo restaurar ICS en «{conn.Info.Name}» " +
                        $"(tipo {type}) tras el fallo de activación; " +
                        "puedes reactivarlo a mano en las propiedades " +
                        "de la conexión > Uso compartido.", ex);
                }
            }

            // Verificación final contra el original capturado.
            connections = manager.Enumerate();
            foreach (var target in targets)
            {
                if (target.Original is not { } original)
                    continue;
                IcsConnection? conn = Find(connections, target.Guid, target.Name);
                bool ok = original.Enabled
                    ? conn is { Info.SharingEnabled: true }
                      && (original.Type is null
                          || conn.SharingType == original.Type)
                    : conn is null || !conn.Info.SharingEnabled;
                if (!ok)
                {
                    log.Error(
                        $"La reversión de ICS en «{target.Name}» no " +
                        $"dejó el estado original: ahora está " +
                        $"{DescribeState(conn)} y antes " +
                        $"{(original.Enabled ? $"compartía (tipo {original.Type?.ToString() ?? "?"})" : "no compartía")}. " +
                        "Revisa el uso compartido de esa conexión a mano.");
                }
            }
        }
        catch (Exception ex)
        {
            log.Error("No se pudo revertir ICS tras el fallo de activación.", ex);
        }
    }

    /// <summary>
    /// Desactiva ICS en el par indicado (solo ahí). Intenta ambas conexiones
    /// aunque una falle; si algo falla lanza HotspotException
    /// "IcsDisableFailed" con el detalle, para que el motor lo registre y
    /// siga parando el AP igualmente.
    /// </summary>
    internal static void DisablePair(
        string upstreamName, string upstreamGuid,
        string downstreamName, string downstreamGuid,
        HotspotLogger log)
    {
        var failures = new List<string>();

        using var manager = new IcsManager();
        if (!manager.SharingInstalled)
            throw IcsUnavailableException();

        List<IcsConnection> connections = manager.Enumerate();

        void Disable(string guid, string name, string role)
        {
            IcsConnection? conn = Find(connections, guid, name);
            if (conn is null)
            {
                log.Warn(
                    $"Al desactivar ICS, la conexión {role} «{name}» ya no existe; nada que revertir ahí.");
                return;
            }
            if (!conn.Info.SharingEnabled)
            {
                log.Info($"ICS ya estaba desactivado en «{conn.Info.Name}» ({role}).");
                return;
            }
            try
            {
                manager.DisableSharing(conn);
                log.Info($"ICS desactivado en «{conn.Info.Name}» ({role}).");
            }
            catch (Exception ex)
            {
                failures.Add($"«{conn.Info.Name}»: {ex.Message}");
                log.Error($"No se pudo desactivar ICS en «{conn.Info.Name}» ({role}).", ex);
            }
        }

        // Primero la privada (downstream) y luego la pública (upstream):
        // orden inverso al de activación.
        Disable(downstreamGuid, downstreamName, "downstream");
        Disable(upstreamGuid, upstreamName, "upstream");

        if (failures.Count > 0)
        {
            throw new HotspotException(
                "IcsDisableFailed",
                "No se pudo desactivar del todo el uso compartido de internet (ICS): " +
                string.Join("; ", failures) +
                ". Puedes desactivarlo a mano en Configuración > Red e Internet > " +
                "Cambiar opciones del adaptador > propiedades de la conexión > " +
                "Uso compartido, desmarcando la casilla.");
        }
    }

    // ---- Utilidades ----

    private static NetworkInterface? MatchNic(
        NetworkInterface[] nics, string name, string deviceName, string guid)
    {
        // NetworkInterface.Id es el GUID del adaptador: la forma fiable.
        string wanted = NormalizeGuid(guid);
        if (wanted.Length > 0)
        {
            NetworkInterface? byGuid = nics.FirstOrDefault(
                n => NormalizeGuid(n.Id) == wanted);
            if (byGuid is not null)
                return byGuid;
        }

        return nics.FirstOrDefault(
                   n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? nics.FirstOrDefault(
                   n => deviceName.Length > 0
                        && (n.Description.Contains(deviceName, StringComparison.OrdinalIgnoreCase)
                            || deviceName.Contains(n.Description, StringComparison.OrdinalIgnoreCase)));
    }

    private static string StatusText(int status) => status switch
    {
        0 => "desconectado",
        1 => "conectando",
        2 => "conectado",
        3 => "desconectando",
        4 => "hardware no presente",
        5 => "hardware deshabilitado",
        6 => "fallo de hardware",
        7 => "medio desconectado",
        8 => "autenticando",
        9 => "autenticación correcta",
        10 => "autenticación fallida",
        11 => "dirección no válida",
        12 => "credenciales requeridas",
        _ => $"estado {status}",
    };
}

/// <summary>
/// Reparación WMI de la fase 0: limpiar las banderas residuales
/// IsIcsPublic/IsIcsPrivate de HNet_ConnectionProperties en
/// root/Microsoft/HomeNet. Se hace por COM late binding
/// (WbemScripting.SWbemLocator) porque no hay paquetes NuGet y
/// System.Management tampoco es BCL en .NET moderno. Ojo: Set-CimInstance
/// no sirve para esto; hace falta Put_ sobre el objeto WMI clásico.
/// Solo se llega aquí cuando EnableSharing ya falló con 0x80040201 y se ha
/// comprobado que ICS no está activo legítimamente en otra conexión, así
/// que limpiar todas las banderas no pisa un compartido ajeno en uso.
/// </summary>
internal static class WmiIcsRepair
{
    public static void ClearIcsFlags(HotspotLogger log)
    {
        object? locator = null;
        object? services = null;
        object? results = null;
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator")
                ?? throw new InvalidOperationException(
                    "No se encontró WbemScripting.SWbemLocator para reparar ICS vía WMI.");
            dynamic locatorDyn = Activator.CreateInstance(locatorType)
                ?? throw new InvalidOperationException("No se pudo crear el localizador WMI.");
            locator = (object)locatorDyn;

            dynamic servicesDyn = locatorDyn.ConnectServer(".", @"root\Microsoft\HomeNet");
            services = (object)servicesDyn;

            dynamic resultsDyn = servicesDyn.ExecQuery(
                "SELECT * FROM HNet_ConnectionProperties");
            results = (object)resultsDyn;

            int cleared = 0;
            foreach (dynamic item in resultsDyn)
            {
                try
                {
                    bool isPublic = SafeBool(item, "IsIcsPublic");
                    bool isPrivate = SafeBool(item, "IsIcsPrivate");
                    if (!isPublic && !isPrivate)
                        continue;

                    string label = SafeString(item, "Name")
                                   ?? SafeString(item, "Guid")
                                   ?? "(sin nombre)";
                    log.Info(
                        $"Limpiando banderas ICS residuales en «{label}» " +
                        $"(IsIcsPublic={isPublic}, IsIcsPrivate={isPrivate}).");

                    item.IsIcsPublic = false;
                    item.IsIcsPrivate = false;
                    item.Put_();
                    cleared++;
                }
                finally
                {
                    Com.Release((object)item);
                }
            }

            log.Info(cleared > 0
                ? $"Banderas ICS residuales limpiadas en {cleared} conexión(es)."
                : "No había banderas ICS residuales que limpiar en WMI.");
        }
        catch (Exception ex)
        {
            // La reparación es best-effort: si WMI falla, el reintento de
            // EnableSharing y el reinicio del servicio aún pueden salvarlo.
            log.Error("Falló la limpieza de banderas ICS en WMI; se sigue con el reintento.", ex);
        }
        finally
        {
            Com.Release(results);
            Com.Release(services);
            Com.Release(locator);
        }
    }

    private static bool SafeBool(dynamic item, string property)
    {
        try
        {
            return property switch
            {
                "IsIcsPublic" => Convert.ToBoolean(item.IsIcsPublic),
                "IsIcsPrivate" => Convert.ToBoolean(item.IsIcsPrivate),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static string? SafeString(dynamic item, string property)
    {
        try
        {
            object? value = property switch
            {
                "Name" => item.Name,
                "Guid" => item.Guid,
                _ => null,
            };
            string? text = Convert.ToString(value);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            // La clase puede no exponer esa propiedad con ese nombre.
            return null;
        }
    }
}

/// <summary>
/// Control del servicio SharedAccess (ICS) con sc.exe. Se usa sc.exe y no
/// ServiceController porque este último es un paquete NuGet en .NET moderno.
/// Además del reinicio para reparar ICS, el modo red propia puede pararlo
/// durante la sesión si su DHCP standalone ocupa el UDP 67 (spike D,
/// puerta 3) y debe restaurarlo siempre al salir: por eso Stop/Start
/// devuelven si el estado pedido se confirmó.
/// Nunca se cambia su tipo de inicio.
/// </summary>
internal static class SharedAccessService
{
    private const string ServiceName = "SharedAccess";

    public static void Restart(HotspotLogger log)
    {
        log.Info($"Reiniciando el servicio {ServiceName} (ICS) con sc.exe...");

        RunSc(log, "stop", ServiceName);
        WaitForState(log, "STOPPED", TimeSpan.FromSeconds(15));

        RunSc(log, "start", ServiceName);
        bool running = WaitForState(log, "RUNNING", TimeSpan.FromSeconds(15));

        log.Info(running
            ? $"Servicio {ServiceName} en marcha de nuevo."
            : $"El servicio {ServiceName} no confirmó estar en marcha; se reintenta ICS igualmente.");
    }

    /// <summary>True si SharedAccess consta en marcha (RUNNING).</summary>
    public static bool IsRunning(HotspotLogger log) =>
        QueryState(log) == "RUNNING";

    /// <summary>
    /// Para SharedAccess y espera a que conste parado. True si quedó
    /// parado (o ya lo estaba).
    /// </summary>
    public static bool Stop(HotspotLogger log)
    {
        if (QueryState(log) == "STOPPED")
            return true;
        log.Info($"Parando el servicio {ServiceName} (ICS) con sc.exe...");
        RunSc(log, "stop", ServiceName);
        bool stopped = WaitForState(log, "STOPPED", TimeSpan.FromSeconds(15));
        log.Info(stopped
            ? $"Servicio {ServiceName} parado."
            : $"El servicio {ServiceName} no confirmó estar parado en 15 s.");
        return stopped;
    }

    /// <summary>
    /// Arranca SharedAccess y espera a que conste en marcha. True si quedó
    /// en marcha (o ya lo estaba).
    /// </summary>
    public static bool Start(HotspotLogger log)
    {
        if (QueryState(log) == "RUNNING")
            return true;
        log.Info($"Arrancando el servicio {ServiceName} (ICS) con sc.exe...");
        RunSc(log, "start", ServiceName);
        bool running = WaitForState(log, "RUNNING", TimeSpan.FromSeconds(15));
        log.Info(running
            ? $"Servicio {ServiceName} en marcha."
            : $"El servicio {ServiceName} no confirmó estar en marcha en 15 s.");
        return running;
    }

    private static void RunSc(HotspotLogger log, string verb, string service)
    {
        try
        {
            // A-10: ProcessRunner lee stdout/stderr concurrentemente y
            // el timeout de 30 s es efectivo (antes ReadToEnd() antes
            // de WaitForExit bloqueaba para siempre si sc.exe se
            // colgaba, con el _gate del motor tomado). Al vencer mata
            // el arbol, espera la salida y las tareas de lectura; el
            // hijo va en Job Object kill-on-close.
            ProcessRunResult result = ProcessRunner.Run(
                new ProcessStartInfo
                {
                    FileName = Path.Combine(
                        Environment.SystemDirectory, "sc.exe"),
                    Arguments = $"{verb} {service}",
                },
                TimeSpan.FromSeconds(30),
                warn: message => log.Warn(message));
            if (result.TimedOut)
            {
                log.Warn(
                    $"sc.exe {verb} {service} no terminó en 30 s; se ha " +
                    "matado su árbol de procesos.");
                return;
            }

            // sc stop devuelve 1062 si el servicio ya estaba parado: no es
            // un problema para nuestro reinicio, solo se registra.
            log.Info(
                $"sc.exe {verb} {service} -> código {result.ExitCode}. " +
                $"{result.Stdout.Trim()} {result.Stderr.Trim()}".Trim());
        }
        catch (Exception ex)
        {
            log.Error($"No se pudo ejecutar sc.exe {verb} {service}.", ex);
        }
    }

    private static bool WaitForState(HotspotLogger log, string state, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return false;
            // Cada consulta acotada al tiempo que queda: una sola
            // QueryState colgada no puede estirar la espera total mas
            // alla del timeout pedido (+ gracia de muerte del helper).
            if (QueryState(log, remaining) == state)
                return true;
            remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                return false;
            Thread.Sleep(
                remaining < TimeSpan.FromMilliseconds(500)
                    ? remaining
                    : TimeSpan.FromMilliseconds(500));
        }
    }

    private static string? QueryState(HotspotLogger log) =>
        QueryState(log, TimeSpan.FromSeconds(10));

    private static string? QueryState(HotspotLogger log, TimeSpan timeout)
    {
        try
        {
            // A-10: timeout efectivo y muerte del arbol al vencer
            // (antes, en timeout ni se mataba el proceso).
            ProcessRunResult result = ProcessRunner.Run(
                new ProcessStartInfo
                {
                    FileName = Path.Combine(
                        Environment.SystemDirectory, "sc.exe"),
                    Arguments = $"query {ServiceName}",
                },
                timeout,
                warn: message => log.Warn(message));
            if (result.TimedOut)
            {
                log.Warn(
                    $"sc.exe query {ServiceName} no terminó en " +
                    $"{timeout.TotalSeconds:0} s; se ha matado su árbol.");
                return null;
            }
            string output = result.Stdout;

            // La salida trae una línea tipo "STATE : 4 RUNNING".
            foreach (string line in output.Split('\n'))
            {
                if (line.Contains("STATE", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("ESTADO", StringComparison.OrdinalIgnoreCase))
                {
                    if (line.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                        return "RUNNING";
                    if (line.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
                        return "STOPPED";
                    if (line.Contains("START_PENDING", StringComparison.OrdinalIgnoreCase))
                        return "START_PENDING";
                    if (line.Contains("STOP_PENDING", StringComparison.OrdinalIgnoreCase))
                        return "STOP_PENDING";
                }
            }
            return null;
        }
        catch (Exception ex)
        {
            log.Error($"No se pudo consultar el estado del servicio {ServiceName}.", ex);
            return null;
        }
    }
}

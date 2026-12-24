// Open Hotspot - Spike B: compartir internet con ICS (Internet Connection
// Sharing) usando la API COM pública INetSharingManager (HNetCfg).
//
// Qué responde este spike: ¿puede Windows compartir la conexión upstream
// (p. ej. el Wi-Fi de Leo) hacia el adaptador virtual Wi-Fi Direct que
// crea el spike A, para que el móvil conectado al AP tenga internet?
//
// Seguridad por diseño:
//   - Sin argumentos (o con --status) SOLO lista conexiones: no toca nada.
//   - Activar exige --upstream y --downstream explícitos y administrador.
//   - Antes de activar guarda el estado previo en spike-b-state.json
//     junto al ejecutable; --off revierte exactamente eso.
//   - Si ICS ya está activo en otra conexión, se niega a tocar nada.
//   - Si la red upstream ya usa la subred de ICS (por defecto
//     192.168.137.0/24), avisa del conflicto y exige --force.
//
// Interop: late binding COM (ProgID HNetCfg.HNetShare) con dynamic,
// sin paquetes NuGet ni definiciones de interfaces propias. Las
// propiedades indexadas de INetSharingManager (NetConnectionProps y
// INetSharingConfigurationForINetConnection) se leen con el indexador
// dynamic y, si el binder no las resuelve, por reflexión IDispatch.
//
// Código original, clean-room, sobre APIs públicas de Windows.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.CSharp.RuntimeBinder;
using Microsoft.Win32;

namespace OpenHotspot.Spikes.SpikeB;

internal static class Program
{
    private const int IcsPublic = 0;   // ICSSHARINGTYPE_PUBLIC
    private const int IcsPrivate = 1;  // ICSSHARINGTYPE_PRIVATE

    private static string StatePath =>
        Path.Combine(AppContext.BaseDirectory, "spike-b-state.json");

    private sealed record ConnectionInfo(
        dynamic Connection,
        string Name,
        string DeviceName,
        string Guid,
        int Status,
        bool SharingEnabled,
        int? SharingType,
        NetworkInterface? Nic)
    {
        public bool IsWiFiDirectVirtual =>
            DeviceName.Contains("Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase);

        public List<IPAddress> IPv4Addresses =>
            Nic?.GetIPProperties().UnicastAddresses
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address)
                .ToList() ?? new List<IPAddress>();

        public List<IPAddress> IPv4Gateways =>
            Nic?.GetIPProperties().GatewayAddresses
                .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(g => g.Address)
                .ToList() ?? new List<IPAddress>();

        public bool IsUpstreamCandidate =>
            Nic is { OperationalStatus: OperationalStatus.Up } && IPv4Gateways.Count > 0;
    }

    private sealed class SavedState
    {
        public string SavedAt { get; set; } = "";
        public string UpstreamName { get; set; } = "";
        public string UpstreamGuid { get; set; } = "";
        public bool UpstreamWasSharing { get; set; }
        public int? UpstreamWasType { get; set; }
        public string DownstreamName { get; set; } = "";
        public string DownstreamGuid { get; set; } = "";
        public bool DownstreamWasSharing { get; set; }
        public int? DownstreamWasType { get; set; }
    }

    private static int Main(string[] args)
    {
        Console.WriteLine("=== Open Hotspot - Spike B: ICS (INetSharingManager) ===");
        Console.WriteLine();

        string? upstreamName = null;
        string? downstreamName = null;
        bool off = false;
        bool force = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--status":
                    break;
                case "--off":
                    off = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--upstream" when i + 1 < args.Length:
                    upstreamName = args[++i];
                    break;
                case "--downstream" when i + 1 < args.Length:
                    downstreamName = args[++i];
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    Console.WriteLine($"ERROR: argumento no reconocido o incompleto: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        try
        {
            dynamic manager = CreateSharingManager();
            try
            {
                if (!(bool)manager.SharingInstalled)
                {
                    Console.WriteLine("ERROR: ICS no está instalado/disponible en este Windows");
                    Console.WriteLine("(INetSharingManager.SharingInstalled = false).");
                    return 1;
                }

                List<ConnectionInfo> connections = EnumerateConnections(manager);

                if (off)
                    return DisableSharing(manager, connections, upstreamName, downstreamName);

                if (upstreamName is null && downstreamName is null)
                {
                    PrintStatus(connections);
                    return 0;
                }

                if (upstreamName is null || downstreamName is null)
                {
                    Console.WriteLine("ERROR: para activar ICS hacen falta AMBOS argumentos:");
                    Console.WriteLine("  --upstream \"<conexion con internet>\" --downstream \"<adaptador virtual Wi-Fi Direct>\"");
                    Console.WriteLine("Sin argumentos el programa solo lista las conexiones.");
                    return 2;
                }

                return EnableSharing(manager, connections, upstreamName, downstreamName, force);
            }
            finally
            {
                ReleaseCom(manager);
            }
        }
        catch (COMException ex)
        {
            Console.WriteLine($"ERROR COM (0x{ex.HResult:X8}): {ex.Message}");
            Console.WriteLine("Si el error es de acceso denegado, ejecuta la consola como administrador.");
            return 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR inesperado: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("Uso:");
        Console.WriteLine("  SpikeB-Ics.exe                     Lista conexiones y estado ICS (no toca nada)");
        Console.WriteLine("  SpikeB-Ics.exe --status            Igual que sin argumentos");
        Console.WriteLine("  SpikeB-Ics.exe --upstream \"Wi-Fi\" --downstream \"Conexion de area local* 1\"");
        Console.WriteLine("                                     Activa ICS (requiere administrador)");
        Console.WriteLine("  SpikeB-Ics.exe --off               Revierte lo activado (segun spike-b-state.json)");
        Console.WriteLine("  SpikeB-Ics.exe --off --upstream \"Wi-Fi\" --downstream \"...\"");
        Console.WriteLine("                                     Desactiva ICS en esas dos conexiones");
        Console.WriteLine("  --force                            Procede pese al conflicto de subred 192.168.137.0/24");
    }

    // ---------- COM ----------

    private static dynamic CreateSharingManager()
    {
        Type? type = Type.GetTypeFromProgID("HNetCfg.HNetShare")
                     ?? Type.GetTypeFromProgID("HNetCfg.HNetShare.1");
        if (type is null)
        {
            throw new InvalidOperationException(
                "No se encontró el componente COM HNetCfg.HNetShare. " +
                "Comprueba que el servicio \"Conexión compartida a Internet (ICS)\" existe en este Windows.");
        }
        return Activator.CreateInstance(type)
               ?? throw new InvalidOperationException("No se pudo crear HNetCfg.HNetShare.");
    }

    /// <summary>
    /// Lee una propiedad indexada de INetSharingManager, p. ej.
    /// NetConnectionProps[conexion]. El indexador dynamic suele resolverla
    /// vía IDispatch; si no, se cae a reflexión con GetProperty.
    /// </summary>
    private static dynamic GetIndexed(dynamic manager, string propertyName, dynamic argument)
    {
        try
        {
            return propertyName switch
            {
                "NetConnectionProps" => manager.NetConnectionProps[argument],
                "INetSharingConfigurationForINetConnection" =>
                    manager.INetSharingConfigurationForINetConnection[argument],
                _ => throw new ArgumentOutOfRangeException(nameof(propertyName), propertyName, null),
            };
        }
        catch (RuntimeBinderException)
        {
            object target = (object)manager;
            return target.GetType().InvokeMember(
                       propertyName,
                       BindingFlags.GetProperty,
                       binder: null,
                       target: target,
                       args: new object[] { (object)argument })
                   ?? throw new InvalidOperationException($"La propiedad {propertyName} devolvió null.");
        }
    }

    private static List<ConnectionInfo> EnumerateConnections(dynamic manager)
    {
        NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
        var result = new List<ConnectionInfo>();

        foreach (dynamic connection in manager.EnumEveryConnection)
        {
            dynamic props = GetIndexed(manager, "NetConnectionProps", connection);
            string name = (string)props.Name;
            string deviceName = (string)props.DeviceName;
            string guid = (string)props.Guid;
            int status = Convert.ToInt32(props.Status);

            dynamic config = GetIndexed(
                manager, "INetSharingConfigurationForINetConnection", connection);
            bool sharingEnabled = Convert.ToBoolean(config.SharingEnabled);
            int? sharingType = null;
            if (sharingEnabled)
            {
                try { sharingType = Convert.ToInt32(config.SharingConnectionType); }
                catch { /* tipo no legible: se informa como desconocido */ }
            }

            NetworkInterface? nic =
                nics.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? nics.FirstOrDefault(n =>
                    n.Description.Contains(deviceName, StringComparison.OrdinalIgnoreCase)
                    || deviceName.Contains(n.Description, StringComparison.OrdinalIgnoreCase));

            result.Add(new ConnectionInfo(
                connection, name, deviceName, guid, status, sharingEnabled, sharingType, nic));
        }

        return result;
    }

    private static void ReleaseCom(dynamic obj)
    {
        try
        {
            if (Marshal.IsComObject((object)obj))
                Marshal.FinalReleaseComObject((object)obj);
        }
        catch { /* limpieza best-effort al salir */ }
    }

    // ---------- Estado / listado ----------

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
        9 => "autenticacion correcta",
        10 => "autenticacion fallida",
        11 => "direccion no valida",
        12 => "credenciales requeridas",
        _ => $"estado {status}",
    };

    private static string SharingText(ConnectionInfo c) =>
        !c.SharingEnabled
            ? "ICS desactivado"
            : c.SharingType switch
            {
                IcsPublic => "ICS ACTIVO (publica/upstream)",
                IcsPrivate => "ICS ACTIVO (privada/downstream)",
                _ => "ICS ACTIVO (tipo desconocido)",
            };

    /// <summary>
    /// Dirección que ICS asignará al adaptador privado (ScopeAddress del
    /// servicio SharedAccess). Por defecto 192.168.137.1; puede haberse
    /// cambiado en el registro.
    /// </summary>
    private static IPAddress IcsScopeAddress()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters");
            if (key?.GetValue("ScopeAddress") is string text
                && IPAddress.TryParse(text, out IPAddress? parsed))
            {
                return parsed;
            }
        }
        catch { /* sin permiso o sin clave: se asume el valor por defecto */ }
        return IPAddress.Parse("192.168.137.1");
    }

    private static bool InSameSlash24(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes();
        byte[] y = b.GetAddressBytes();
        return x.Length == 4 && y.Length == 4
               && x[0] == y[0] && x[1] == y[1] && x[2] == y[2];
    }

    private static void PrintStatus(List<ConnectionInfo> connections)
    {
        IPAddress scope = IcsScopeAddress();
        Console.WriteLine($"Conexiones de red ({connections.Count}). Esto es solo lectura: no se ha tocado nada.");
        Console.WriteLine($"Si se activa ICS, el adaptador privado recibira la IP {scope} " +
                          $"(subred {scope}/24) y repartira DHCP/DNS a los clientes.");
        Console.WriteLine();

        foreach (ConnectionInfo c in connections)
        {
            Console.WriteLine($"- \"{c.Name}\"");
            Console.WriteLine($"    Dispositivo : {c.DeviceName}");
            Console.WriteLine($"    Estado      : {StatusText(c.Status)}");
            Console.WriteLine($"    Compartir   : {SharingText(c)}");
            if (c.IPv4Addresses.Count > 0)
                Console.WriteLine($"    IPv4        : {string.Join(", ", c.IPv4Addresses)}");
            if (c.IPv4Gateways.Count > 0)
                Console.WriteLine($"    Puerta      : {string.Join(", ", c.IPv4Gateways)}");
            if (c.IsUpstreamCandidate)
                Console.WriteLine("    >> Candidata UPSTREAM (tiene puerta de enlace)");
            if (c.IsWiFiDirectVirtual)
                Console.WriteLine("    >> Adaptador virtual Wi-Fi Direct (candidato DOWNSTREAM con el spike A en marcha)");
            Console.WriteLine();
        }

        foreach (ConnectionInfo c in connections.Where(c => c.IsUpstreamCandidate))
        {
            if (c.IPv4Addresses.Any(ip => InSameSlash24(ip, scope))
                || c.IPv4Gateways.Any(ip => InSameSlash24(ip, scope)))
            {
                Console.WriteLine("AVISO DE CONFLICTO DE SUBRED:");
                Console.WriteLine($"  La conexion \"{c.Name}\" ya esta en la subred {scope}/24 " +
                                  $"(puerta {string.Join(", ", c.IPv4Gateways)}),");
                Console.WriteLine($"  y ICS quiere dar {scope} al adaptador del hotspot. Habria dos");
                Console.WriteLine("  interfaces en la misma subred y la puerta duplicada: ICS puede");
                Console.WriteLine("  fallar al activarse o dejar sin internet al PC y al movil.");
                Console.WriteLine("  Mitigacion recomendada (ver README del spike): cambiar el rango");
                Console.WriteLine("  de ICS en el registro (ScopeAddress) a una subred libre, p. ej.");
                Console.WriteLine("  192.168.138.1, antes de activar. O probar con --force y revertir");
                Console.WriteLine("  con --off si algo se rompe.");
                Console.WriteLine();
            }
        }

        Console.WriteLine("Para activar (con el spike A en marcha, como administrador):");
        Console.WriteLine("  SpikeB-Ics.exe --upstream \"<conexion con internet>\" --downstream \"<virtual Wi-Fi Direct>\"");
        Console.WriteLine("Para revertir:  SpikeB-Ics.exe --off");
    }

    // ---------- Activar / desactivar ----------

    private static bool IsAdministrator()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static ConnectionInfo? Find(List<ConnectionInfo> connections, string name) =>
        connections.FirstOrDefault(c =>
            string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    private static int EnableSharing(
        dynamic manager, List<ConnectionInfo> connections,
        string upstreamName, string downstreamName, bool force)
    {
        if (!IsAdministrator())
        {
            Console.WriteLine("ERROR: activar ICS requiere administrador.");
            Console.WriteLine("Abre PowerShell con \"Ejecutar como administrador\" y repite el comando.");
            return 1;
        }

        ConnectionInfo? upstream = Find(connections, upstreamName);
        ConnectionInfo? downstream = Find(connections, downstreamName);
        if (upstream is null || downstream is null)
        {
            if (upstream is null)
                Console.WriteLine($"ERROR: no existe una conexion llamada \"{upstreamName}\".");
            if (downstream is null)
                Console.WriteLine($"ERROR: no existe una conexion llamada \"{downstreamName}\".");
            Console.WriteLine("Conexiones disponibles (ejecuta sin argumentos para el detalle):");
            foreach (ConnectionInfo c in connections)
                Console.WriteLine($"  - \"{c.Name}\"  ({c.DeviceName}, {StatusText(c.Status)})");
            Console.WriteLine("Ojo: el adaptador virtual Wi-Fi Direct puede cambiar de nombre/estado");
            Console.WriteLine("segun este el spike A en marcha o no. Arranca primero el spike A.");
            return 1;
        }

        if (string.Equals(upstream.Guid, downstream.Guid, StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("ERROR: upstream y downstream son la misma conexion.");
            return 1;
        }

        List<ConnectionInfo> othersSharing = connections
            .Where(c => c.SharingEnabled
                        && !string.Equals(c.Guid, upstream.Guid, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(c.Guid, downstream.Guid, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (othersSharing.Count > 0)
        {
            Console.WriteLine("ERROR: ICS ya esta activo en otra conexion y no voy a tocarlo:");
            foreach (ConnectionInfo c in othersSharing)
                Console.WriteLine($"  - \"{c.Name}\": {SharingText(c)}");
            Console.WriteLine("Desactivalo antes (Configuracion de Windows > Conexiones de red >");
            Console.WriteLine("propiedades de esa conexion > Uso compartido) y reintenta.");
            return 1;
        }

        if (upstream.SharingEnabled && upstream.SharingType == IcsPublic
            && downstream.SharingEnabled && downstream.SharingType == IcsPrivate)
        {
            Console.WriteLine("ICS ya esta activo exactamente como pides:");
            Console.WriteLine($"  upstream   : \"{upstream.Name}\" (publica)");
            Console.WriteLine($"  downstream : \"{downstream.Name}\" (privada)");
            Console.WriteLine("No se ha cambiado nada. Para revertirlo: SpikeB-Ics.exe --off");
            Console.WriteLine("(con --upstream/--downstream si no hay archivo de estado).");
            return 0;
        }

        IPAddress scope = IcsScopeAddress();
        bool subnetConflict =
            upstream.IPv4Addresses.Any(ip => InSameSlash24(ip, scope))
            || upstream.IPv4Gateways.Any(ip => InSameSlash24(ip, scope));
        if (subnetConflict)
        {
            Console.WriteLine("AVISO DE CONFLICTO DE SUBRED:");
            Console.WriteLine($"  \"{upstream.Name}\" ya usa la subred {scope}/24 " +
                              $"(IP {string.Join(", ", upstream.IPv4Addresses)}, " +
                              $"puerta {string.Join(", ", upstream.IPv4Gateways)}),");
            Console.WriteLine($"  y ICS asignara {scope} al adaptador \"{downstream.Name}\".");
            Console.WriteLine("  Resultado probable: EnableSharing falla, o el PC/movil pierden");
            Console.WriteLine("  internet por rutas ambiguas y puerta duplicada.");
            Console.WriteLine("  Mitigacion recomendada: cambiar el rango de ICS en el registro");
            Console.WriteLine("  (ScopeAddress/ScopeAddressBackup/StandaloneDHCPAddress en");
            Console.WriteLine("  HKLM\\SYSTEM\\CurrentControlSet\\Services\\SharedAccess\\Parameters)");
            Console.WriteLine("  a una subred libre como 192.168.138.1, reiniciar el servicio ICS");
            Console.WriteLine("  o el PC, y reintentar. Detalle y copia de seguridad en el README.");
            if (!force)
            {
                Console.WriteLine();
                Console.WriteLine("No se ha tocado nada. Si aun asi quieres probar tal cual,");
                Console.WriteLine("repite el comando anadiendo --force (reversible con --off).");
                return 1;
            }
            Console.WriteLine("  --force indicado: se intenta igualmente.");
            Console.WriteLine();
        }

        // Guardar estado previo ANTES de tocar nada, para revertir exacto.
        var state = new SavedState
        {
            SavedAt = DateTimeOffset.Now.ToString("o"),
            UpstreamName = upstream.Name,
            UpstreamGuid = upstream.Guid,
            UpstreamWasSharing = upstream.SharingEnabled,
            UpstreamWasType = upstream.SharingType,
            DownstreamName = downstream.Name,
            DownstreamGuid = downstream.Guid,
            DownstreamWasSharing = downstream.SharingEnabled,
            DownstreamWasType = downstream.SharingType,
        };
        File.WriteAllText(StatePath,
            JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Estado previo guardado en {StatePath}");

        dynamic upstreamConfig = GetIndexed(
            manager, "INetSharingConfigurationForINetConnection", upstream.Connection);
        dynamic downstreamConfig = GetIndexed(
            manager, "INetSharingConfigurationForINetConnection", downstream.Connection);

        try
        {
            Console.WriteLine($"Activando ICS: \"{upstream.Name}\" como publica (upstream)...");
            upstreamConfig.EnableSharing(IcsPublic);
            Console.WriteLine($"Activando ICS: \"{downstream.Name}\" como privada (downstream)...");
            downstreamConfig.EnableSharing(IcsPrivate);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR al activar ICS: {ex.Message}");
            Console.WriteLine("Intentando revertir lo que se hubiera activado...");
            TryDisable(upstreamConfig, upstream.Name);
            TryDisable(downstreamConfig, downstream.Name);
            Console.WriteLine("Reversion intentada. Comprueba el estado con: SpikeB-Ics.exe --status");
            if (subnetConflict)
                Console.WriteLine("El conflicto de subred de arriba es el sospechoso numero uno.");
            return 1;
        }

        bool upOk = Convert.ToBoolean(upstreamConfig.SharingEnabled);
        bool downOk = Convert.ToBoolean(downstreamConfig.SharingEnabled);
        Console.WriteLine();
        Console.WriteLine($"ICS activado: upstream \"{upstream.Name}\" compartiendo = {upOk}, " +
                          $"downstream \"{downstream.Name}\" compartiendo = {downOk}.");
        Console.WriteLine($"El adaptador \"{downstream.Name}\" deberia tener ahora la IP {scope}");
        Console.WriteLine("y repartir DHCP/DNS a los clientes del AP.");
        Console.WriteLine();
        Console.WriteLine("Siguiente paso: en el movil, desconecta y vuelve a conectar a");
        Console.WriteLine("OpenHotspot-Test para que pida una IP nueva por DHCP, y prueba a navegar.");
        Console.WriteLine("Para revertir todo: SpikeB-Ics.exe --off  (y luego Enter en el spike A).");
        return upOk && downOk ? 0 : 1;
    }

    private static void TryDisable(dynamic config, string name)
    {
        try
        {
            if (Convert.ToBoolean(config.SharingEnabled))
            {
                config.DisableSharing();
                Console.WriteLine($"  ICS desactivado en \"{name}\".");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  No se pudo desactivar ICS en \"{name}\": {ex.Message}");
        }
    }

    private static int DisableSharing(
        dynamic manager, List<ConnectionInfo> connections,
        string? upstreamName, string? downstreamName)
    {
        if (!IsAdministrator())
        {
            Console.WriteLine("ERROR: desactivar ICS requiere administrador.");
            Console.WriteLine("Abre PowerShell con \"Ejecutar como administrador\" y repite el comando.");
            return 1;
        }

        var targets = new List<string>();
        bool fromStateFile = false;

        if (upstreamName is not null || downstreamName is not null)
        {
            if (upstreamName is not null) targets.Add(upstreamName);
            if (downstreamName is not null) targets.Add(downstreamName);
        }
        else if (File.Exists(StatePath))
        {
            SavedState? state = JsonSerializer.Deserialize<SavedState>(File.ReadAllText(StatePath));
            if (state is null)
            {
                Console.WriteLine($"ERROR: {StatePath} no se pudo leer. Indica --upstream/--downstream.");
                return 1;
            }
            targets.Add(state.UpstreamName);
            targets.Add(state.DownstreamName);
            fromStateFile = true;
            Console.WriteLine($"Revirtiendo lo activado el {state.SavedAt}:");
            Console.WriteLine($"  upstream \"{state.UpstreamName}\", downstream \"{state.DownstreamName}\"");
        }
        else
        {
            Console.WriteLine("ERROR: no hay archivo de estado (spike-b-state.json junto al .exe)");
            Console.WriteLine("y no indicaste que desactivar. Opciones:");
            Console.WriteLine("  SpikeB-Ics.exe --off --upstream \"Wi-Fi\" --downstream \"<virtual Wi-Fi Direct>\"");
            Console.WriteLine("  SpikeB-Ics.exe --status   (para ver donde esta activo ICS)");
            return 1;
        }

        int failures = 0;
        foreach (string name in targets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            ConnectionInfo? conn = Find(connections, name);
            if (conn is null)
            {
                Console.WriteLine($"AVISO: la conexion \"{name}\" ya no existe (¿spike A detenido?). Nada que revertir ahi.");
                continue;
            }
            if (!conn.SharingEnabled)
            {
                Console.WriteLine($"\"{name}\": ICS ya estaba desactivado.");
                continue;
            }
            try
            {
                dynamic config = GetIndexed(
                    manager, "INetSharingConfigurationForINetConnection", conn.Connection);
                config.DisableSharing();
                bool still = Convert.ToBoolean(config.SharingEnabled);
                Console.WriteLine(still
                    ? $"ERROR: \"{name}\" sigue compartiendo tras DisableSharing."
                    : $"\"{name}\": ICS desactivado.");
                if (still) failures++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"ERROR al desactivar ICS en \"{name}\": {ex.Message}");
                failures++;
            }
        }

        if (failures == 0 && fromStateFile)
        {
            File.Delete(StatePath);
            Console.WriteLine("Archivo de estado eliminado: reversion completa.");
        }

        Console.WriteLine("Comprueba el estado final con: SpikeB-Ics.exe --status");
        return failures == 0 ? 0 : 1;
    }
}

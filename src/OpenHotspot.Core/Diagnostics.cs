// Diagnósticos previos al arranque: conflicto de subred con ICS, filtros
// de red ajenos (LWF) que pueden bloquear el NAT, y elección de upstream.
//
// Detección de LWF: se consulta WMI root/StandardCimv2, clase
// MSFT_NetAdapterBindingSettingData (la misma que usa Get-NetAdapterBinding),
// vía COM late binding WbemScripting.SWbemLocator porque System.Management
// es un paquete NuGet en .NET moderno y aquí no se usan paquetes. Cada
// instancia es un binding adaptador<->componente con Name (adaptador),
// ComponentID (p. ej. ms_tcpip, nt_cnnctfy4), DisplayName y Enabled.
// Se marca como ajeno todo componente habilitado cuyo ComponentID empiece
// por "nt_" y no sea un componente conocido de Microsoft (los de Microsoft
// usan prefijo "ms_"; el caso real de la fase 0 fue nt_cnnctfy4, el filtro
// de Connectify, que bloqueaba el NAT de ICS aunque se parara su servicio).
// Es solo un aviso: nunca se deshabilita nada y si la consulta falla se
// registra y se sigue; jamás bloquea el arranque.

using System.Net;
using Microsoft.Win32;

namespace OpenHotspot.Core;

internal static class Diagnostics
{
    private static readonly IPAddress DefaultScopeAddress = IPAddress.Parse("192.168.137.1");

    /// <summary>
    /// Componentes "nt_" que sí son de Microsoft y no deben avisarse.
    /// Hoy no se conoce ninguno (Microsoft usa "ms_"), pero la lista queda
    /// como sitio obvio donde añadir excepciones si aparece alguna.
    /// </summary>
    private static readonly HashSet<string> KnownMicrosoftNtComponents =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Dirección que ICS asignará al adaptador privado (ScopeAddress del
    /// servicio SharedAccess). Por defecto 192.168.137.1; en el PC de Leo
    /// se movió a 192.168.138.1 en la fase 0 porque su red upstream ya
    /// usaba 192.168.137.0/24.
    /// </summary>
    public static IPAddress ScopeAddress()
    {
        try
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters");
            if (key?.GetValue("ScopeAddress") is string text
                && IPAddress.TryParse(text, out IPAddress? parsed)
                && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                return parsed;
            }
        }
        catch
        {
            // Sin permiso o sin clave: se asume el valor por defecto.
        }
        return DefaultScopeAddress;
    }

    public static bool InSameSlash24(IPAddress a, IPAddress b)
    {
        byte[] x = a.GetAddressBytes();
        byte[] y = b.GetAddressBytes();
        return x.Length == 4 && y.Length == 4
               && x[0] == y[0] && x[1] == y[1] && x[2] == y[2];
    }

    /// <summary>True si la conexión ya vive en la subred /24 que ICS quiere usar.</summary>
    public static bool HasSubnetConflict(ConnectionInfo upstream, IPAddress scope) =>
        upstream.IPv4Addresses.Concat(upstream.IPv4Gateways)
            .Select(text => IPAddress.TryParse(text, out IPAddress? ip) ? ip : null)
            .Any(ip => ip is not null && InSameSlash24(ip, scope));

    /// <summary>
    /// Aviso bloqueante de conflicto de subred, con la solución probada en
    /// la fase 0. Open Hotspot NO toca el registro automáticamente: cambiar
    /// la subred de ICS es decisión del usuario y pide reinicio.
    /// </summary>
    public static DiagnosticWarning SubnetConflictWarning(
        ConnectionInfo upstream, IPAddress scope)
    {
        byte[] b = scope.GetAddressBytes();
        string network = $"{b[0]}.{b[1]}.{b[2]}.0/24";
        string suggestion = SuggestFreeScopeAddress(upstream, scope);

        string ips = upstream.IPv4Addresses.Count > 0
            ? string.Join(", ", upstream.IPv4Addresses)
            : "sin IP conocida";
        string gateways = upstream.IPv4Gateways.Count > 0
            ? string.Join(", ", upstream.IPv4Gateways)
            : "sin puerta conocida";

        return new DiagnosticWarning(
            Code: "SubnetConflict",
            Message:
                $"Conflicto de subred: la conexión upstream «{upstream.Name}» ya está en " +
                $"la red {network} (IP {ips}, puerta {gateways}), y es la misma red que " +
                $"ICS quiere usar para el hotspot (daría {scope} al adaptador del AP). " +
                "Con dos interfaces en la misma subred, ICS puede fallar al activarse o " +
                "dejar sin internet al PC y a los clientes. " +
                "Solución (probada en la fase 0): cambia la subred de ICS en el registro, " +
                @"en HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters, " +
                $"poniendo ScopeAddress, ScopeAddressBackup y StandaloneDHCPAddress a una " +
                $"subred libre, por ejemplo {suggestion}, y reinicia el PC. " +
                "Open Hotspot no modifica el registro automáticamente. " +
                "Si aun así quieres intentarlo tal cual, usa la opción de forzar el " +
                "conflicto de subred sabiendo el riesgo.",
            IsBlocking: true);
    }

    private static string SuggestFreeScopeAddress(ConnectionInfo upstream, IPAddress scope)
    {
        byte[] b = scope.GetAddressBytes();
        var upstreamIps = upstream.IPv4Addresses.Concat(upstream.IPv4Gateways)
            .Select(text => IPAddress.TryParse(text, out IPAddress? ip) ? ip : null)
            .Where(ip => ip is not null)
            .Cast<IPAddress>()
            .ToList();

        for (int i = 1; i <= 255; i++)
        {
            var candidate = new IPAddress(new[]
            {
                b[0], b[1], (byte)((b[2] + i) % 256), b[3],
            });
            if (!upstreamIps.Any(ip => InSameSlash24(ip, candidate)))
                return candidate.ToString();
        }
        return "192.168.138.1";
    }

    /// <summary>
    /// Resuelve qué conexión será upstream. Con nombre pedido, esa (si
    /// existe y no es el adaptador virtual). Sin nombre, la primera
    /// candidata con puerta de enlace, prefiriendo una sin conflicto de
    /// subred si hay varias. Si no hay upstream posible devuelve el aviso
    /// bloqueante "NoUpstream" en vez de lanzar, para que CheckDiagnostics
    /// y StartAsync compartan la lógica.
    /// </summary>
    public static (ConnectionInfo? Upstream, DiagnosticWarning? Problem) ResolveUpstream(
        IReadOnlyList<ConnectionInfo> connections, string? requestedName, IPAddress scope)
    {
        if (!string.IsNullOrWhiteSpace(requestedName))
        {
            ConnectionInfo? found = connections.FirstOrDefault(
                c => string.Equals(c.Name, requestedName, StringComparison.OrdinalIgnoreCase));

            if (found is null)
            {
                string available = connections.Count > 0
                    ? string.Join(", ", connections.Select(c => $"«{c.Name}»"))
                    : "(ninguna)";
                return (null, new DiagnosticWarning(
                    "NoUpstream",
                    $"No existe una conexión llamada «{requestedName}». " +
                    $"Conexiones disponibles: {available}. Elige una con internet " +
                    "o deja la elección en automático.",
                    IsBlocking: true));
            }

            if (found.IsWiFiDirectVirtual)
            {
                return (null, new DiagnosticWarning(
                    "NoUpstream",
                    $"«{found.Name}» es el adaptador virtual Wi-Fi Direct del propio " +
                    "hotspot, no puede ser la conexión upstream. Elige la conexión que " +
                    "tiene internet (Wi-Fi, Ethernet, tethering USB...).",
                    IsBlocking: true));
            }

            return (found, null);
        }

        List<ConnectionInfo> candidates = connections
            .Where(c => c.IsUpstreamCandidate)
            .ToList();

        if (candidates.Count == 0)
        {
            return (null, new DiagnosticWarning(
                "NoUpstream",
                "No se encontró ninguna conexión con internet para compartir: ninguna " +
                "está conectada con puerta de enlace. Conecta el PC por Wi-Fi, cable o " +
                "tethering USB, comprueba que navegas, y vuelve a intentarlo.",
                IsBlocking: true));
        }

        ConnectionInfo chosen =
            candidates.FirstOrDefault(c => !HasSubnetConflict(c, scope))
            ?? candidates[0];
        return (chosen, null);
    }

    /// <summary>Mensaje accionable cuando ICS ya está activo en otra conexión.</summary>
    public static string IcsInUseElsewhereMessage(IReadOnlyList<IcsConnection> elsewhere)
    {
        string list = string.Join(", ", elsewhere.Select(c =>
            $"«{c.Info.Name}» ({(c.SharingType == IcsManager.IcsPublic ? "pública" : c.SharingType == IcsManager.IcsPrivate ? "privada" : "tipo desconocido")})"));

        return
            $"El uso compartido de internet (ICS) ya está activo en otra conexión: {list}. " +
            "Windows solo permite compartir una conexión a la vez y Open Hotspot no va a " +
            "tocar esa configuración. Desactívalo antes (Configuración > Red e Internet > " +
            "Cambiar opciones del adaptador > propiedades de esa conexión > Uso compartido, " +
            "desmarca la casilla; o apaga el hotspot móvil de Windows / la otra app que lo " +
            "esté usando) y vuelve a intentarlo.";
    }

    /// <summary>
    /// Busca filtros de red ajenos (LWF) habilitados en los adaptadores
    /// indicados. Avisos no bloqueantes; lista vacía si no hay o si la
    /// detección falla (se registra y se sigue).
    /// </summary>
    public static List<DiagnosticWarning> FindForeignLwfWarnings(
        IReadOnlyList<ConnectionInfo> adapters, HotspotLogger log)
    {
        var warnings = new List<DiagnosticWarning>();
        if (adapters.Count == 0)
            return warnings;

        object? locator = null;
        object? services = null;
        object? results = null;
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType is null)
            {
                log.Warn("Sin WbemScripting.SWbemLocator: no se pueden detectar filtros LWF ajenos.");
                return warnings;
            }

            dynamic locatorDyn = Activator.CreateInstance(locatorType)
                ?? throw new InvalidOperationException("No se pudo crear el localizador WMI.");
            locator = (object)locatorDyn;

            dynamic servicesDyn = locatorDyn.ConnectServer(".", @"root\StandardCimv2");
            services = (object)servicesDyn;

            dynamic resultsDyn = servicesDyn.ExecQuery(
                "SELECT Name, ComponentID, DisplayName, Enabled, InterfaceDescription " +
                "FROM MSFT_NetAdapterBindingSettingData");
            results = (object)resultsDyn;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (dynamic binding in resultsDyn)
            {
                try
                {
                    string componentId = SafeString(binding, "ComponentID") ?? "";
                    if (!componentId.StartsWith("nt_", StringComparison.OrdinalIgnoreCase)
                        || KnownMicrosoftNtComponents.Contains(componentId))
                    {
                        continue;
                    }

                    if (!SafeBool(binding, "Enabled"))
                        continue;

                    string adapterName = SafeString(binding, "Name") ?? "";
                    string interfaceDescription =
                        SafeString(binding, "InterfaceDescription") ?? "";

                    ConnectionInfo? adapter = adapters.FirstOrDefault(a =>
                        string.Equals(a.Name, adapterName, StringComparison.OrdinalIgnoreCase)
                        || (interfaceDescription.Length > 0
                            && string.Equals(a.DeviceName, interfaceDescription,
                                StringComparison.OrdinalIgnoreCase)));
                    if (adapter is null)
                        continue;

                    if (!seen.Add($"{adapter.Name}|{componentId}"))
                        continue;

                    string displayName = SafeString(binding, "DisplayName") ?? componentId;
                    warnings.Add(ForeignLwfWarning(adapter, componentId, displayName));
                }
                finally
                {
                    Com.Release((object)binding);
                }
            }
        }
        catch (Exception ex)
        {
            // Nunca bloquear el arranque por la detección de LWF.
            log.Error("Falló la detección de filtros LWF ajenos; se sigue sin ese aviso.", ex);
            return new List<DiagnosticWarning>();
        }
        finally
        {
            Com.Release(results);
            Com.Release(services);
            Com.Release(locator);
        }

        return warnings;
    }

    private static DiagnosticWarning ForeignLwfWarning(
        ConnectionInfo adapter, string componentId, string displayName)
    {
        string knownCase = string.Equals(componentId, "nt_cnnctfy4", StringComparison.OrdinalIgnoreCase)
            ? "Es el filtro de Connectify: en la fase 0 bloqueaba el NAT de ICS aunque " +
              "se parara su servicio y se deshabilitara el binding; solo se arregló " +
              "desinstalando Connectify y reiniciando. "
            : "En la fase 0, un filtro así (nt_cnnctfy4, de Connectify) bloqueaba el " +
              "NAT de ICS: los clientes se conectaban al AP pero no navegaban. ";

        return new DiagnosticWarning(
            Code: "ForeignLwf",
            Message:
                $"El adaptador «{adapter.Name}» tiene activo un filtro de red que no es " +
                $"de Microsoft: «{displayName}» ({componentId}). {knownCase}" +
                "Si los clientes se conectan pero no tienen internet, desinstala el " +
                "programa dueño de ese filtro o deshabilita su binding en las " +
                "propiedades del adaptador y reinicia. Open Hotspot no deshabilita " +
                "nada por su cuenta.",
            IsBlocking: false);
    }

    private static string? SafeString(dynamic item, string property)
    {
        try
        {
            object? value = property switch
            {
                "Name" => item.Name,
                "ComponentID" => item.ComponentID,
                "DisplayName" => item.DisplayName,
                "InterfaceDescription" => item.InterfaceDescription,
                _ => null,
            };
            string? text = Convert.ToString(value);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch
        {
            return null;
        }
    }

    private static bool SafeBool(dynamic item, string property)
    {
        try
        {
            return property == "Enabled" && Convert.ToBoolean(item.Enabled);
        }
        catch
        {
            return false;
        }
    }
}

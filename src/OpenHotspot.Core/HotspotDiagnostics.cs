// Diagnóstico integrado (fase 2): comprobaciones estructuradas con
// severidad y mensaje accionable en español, reutilizando Diagnostics.cs
// (conflicto de subred, LWF ajeno, resolución de upstream) e IcsManager.
//
// Comprobaciones, en orden:
//   WifiAdapter       adaptador Wi-Fi presente (y si está activo)
//   ServiceInstalled  servicio OpenHotspot instalado / corriendo
//   IcsAvailable      ICS (uso compartido) disponible para este proceso
//   UpstreamGateway   conexión a compartir con puerta de enlace
//   SubnetConflict    la upstream no vive en la subred de los clientes
//   IcsInUseElsewhere ICS no está activo en otra conexión ajena
//   ForeignLwf        sin filtros de red ajenos que bloqueen el NAT
//   (solo red propia) OwnNetworkMode, WinNatProvider, ForeignNat,
//                     DefaultRoute, OwnNetworkPorts
//
// Nunca lanza: cada problema sale como DiagnosticCheck. Severidad Error =
// bloqueante (IsBlocking). El aviso de servicio no instalado/corriendo es
// Aviso, no Error: el modo directo elevado de la fase 1 sigue siendo un
// fallback válido.
//
// Ojo al contexto: ejecutado dentro del servicio (LocalSystem), IcsAvailable
// refleja la realidad del servicio. Ejecutado desde la app sin elevar en
// modo directo, ICS puede salir no disponible solo por falta de elevación;
// el mensaje lo explica y sugiere el servicio.

using System.Net;
using System.Net.NetworkInformation;

namespace OpenHotspot.Core;

public static class HotspotDiagnostics
{
    /// <summary>
    /// Ejecuta todas las comprobaciones. <paramref name="upstreamConnectionName"/>
    /// null = la upstream automática. <paramref name="runningInsideService"/>
    /// ajusta los mensajes de servicio/ICS cuando quien diagnostica es el
    /// propio servicio.
    /// </summary>
    public static IReadOnlyList<DiagnosticCheck> RunAll(
        string? upstreamConnectionName,
        HotspotLogger? logger = null,
        bool runningInsideService = false,
        HotspotSettings? settings = null)
    {
        HotspotLogger log = logger ?? new HotspotLogger();
        bool ownMode = settings?.NetworkMode == NetworkMode.OwnNetwork;
        var checks = new List<DiagnosticCheck>
        {
            CheckWifiAdapter(),
            CheckService(runningInsideService),
        };
        if (ownMode)
        {
            checks.Add(new DiagnosticCheck(
                "OwnNetworkMode",
                "Modo red propia (experimental)",
                DiagnosticSeverity.Informativo,
                "Está seleccionado el modo red propia: DHCP/DNS de Open " +
                "Hotspot en vez de ICS, con NAT propio vía driver " +
                "ohfilter 0.4+ (sin Hyper-V/WinNAT) o, si el driver no " +
                "está, NAT WinNAT. Guía y riesgos en " +
                "docs\\INTEGRACION-NAT.md."));
            HotspotValidation.NormalizeOwnNetwork(settings!);
            if (HotspotValidation.ValidateOwnNetwork(settings!) is { } ownError)
            {
                checks.Add(new DiagnosticCheck(
                    "InvalidOwnNetworkSettings",
                    "Ajustes de red propia",
                    DiagnosticSeverity.Error,
                    ownError));
            }
        }

        try
        {
            using var manager = new IcsManager();
            if (!manager.SharingInstalled)
            {
                checks.Add(new DiagnosticCheck(
                    "IcsAvailable",
                    "Uso compartido de internet (ICS)",
                    DiagnosticSeverity.Error,
                    runningInsideService
                        ? "Windows dice que compartir internet (ICS) no está disponible " +
                          "para el servicio (SharingInstalled = false). Revisa que el " +
                          "servicio «Conexión compartida a Internet (ICS)» no esté " +
                          "deshabilitado y reinicia el servicio Open Hotspot."
                        : "Windows dice que compartir internet (ICS) no está disponible " +
                          "para este proceso (SharingInstalled = false). Casi siempre " +
                          "es porque la app no corre como administrador: con el " +
                          "servicio Open Hotspot en marcha no hace falta elevar la app; " +
                          "en modo directo, ejecútala como administrador. Si ya ibas " +
                          "elevado, revisa que el servicio «Conexión compartida a " +
                          "Internet (ICS)» no esté deshabilitado."));
                return checks;
            }

            checks.Add(new DiagnosticCheck(
                "IcsAvailable",
                "Uso compartido de internet (ICS)",
                DiagnosticSeverity.Correcto,
                "ICS está disponible: Open Hotspot puede compartir la conexión " +
                "upstream con los clientes (NAT, DHCP y DNS de Windows)."));

            List<IcsConnection> connections = manager.Enumerate();
            List<ConnectionInfo> infos = connections.Select(c => c.Info).ToList();
            IPAddress scope = ownMode
                              && IPAddress.TryParse(
                                  settings!.OwnNetworkGatewayAddress,
                                  out IPAddress? ownGateway)
                ? ownGateway
                : Diagnostics.ScopeAddress();

            (ConnectionInfo? upstream, DiagnosticWarning? problem) =
                Diagnostics.ResolveUpstream(infos, upstreamConnectionName, scope);

            if (upstream is null)
            {
                checks.Add(new DiagnosticCheck(
                    "UpstreamGateway",
                    "Conexión a compartir",
                    DiagnosticSeverity.Error,
                    problem?.Message
                    ?? "No se encontró una conexión con internet para compartir."));
            }
            else if (upstream.IPv4Gateways.Count == 0 || !upstream.IsConnected)
            {
                checks.Add(new DiagnosticCheck(
                    "UpstreamGateway",
                    "Conexión a compartir",
                    DiagnosticSeverity.Aviso,
                    $"La conexión elegida «{upstream.Name}» está {upstream.StatusText} " +
                    "y no muestra puerta de enlace IPv4, así que puede que no tenga " +
                    "internet. Comprueba que el PC navega con esa conexión o elige " +
                    "otra (Wi-Fi, Ethernet, tethering USB...)."));
            }
            else
            {
                checks.Add(new DiagnosticCheck(
                    "UpstreamGateway",
                    "Conexión a compartir",
                    DiagnosticSeverity.Correcto,
                    $"Se compartirá «{upstream.Name}» ({upstream.DeviceName}), " +
                    $"puerta de enlace {string.Join(", ", upstream.IPv4Gateways)}."));
            }

            if (upstream is not null)
            {
                if (Diagnostics.HasSubnetConflict(upstream, scope))
                {
                    checks.Add(new DiagnosticCheck(
                        "SubnetConflict",
                        "Conflicto de subred",
                        DiagnosticSeverity.Error,
                        ownMode
                            ? $"Conflicto de subred: la conexión upstream " +
                              $"«{upstream.Name}» ya está en la red " +
                              $"{HotspotValidation.SubnetPrefix(scope)}, la misma " +
                              "que la red propia quiere usar para los clientes. " +
                              "Cambia la IP gateway de la red propia en los " +
                              "ajustes a otra subred libre o elige otra conexión " +
                              "upstream."
                            : Diagnostics.SubnetConflictWarning(upstream, scope).Message));
                }
                else
                {
                    checks.Add(new DiagnosticCheck(
                        "SubnetConflict",
                        "Conflicto de subred",
                        DiagnosticSeverity.Correcto,
                        ownMode
                            ? $"Sin conflicto: los clientes usarán la subred " +
                              $"{HotspotValidation.SubnetPrefix(scope)}, distinta " +
                              $"de la de «{upstream.Name}»."
                            : $"Sin conflicto: los clientes usarán la subred de {scope}/24, " +
                              $"distinta de la de «{upstream.Name}»."));
                }

                if (ownMode)
                {
                    List<IcsConnection> sharing = connections
                        .Where(c => c.Info.SharingEnabled)
                        .ToList();
                    checks.Add(sharing.Count > 0
                        ? new DiagnosticCheck(
                            "IcsInUseElsewhere",
                            "ICS activo",
                            DiagnosticSeverity.Error,
                            "ICS está activo en " +
                            string.Join(", ", sharing.Select(c => $"«{c.Info.Name}»")) +
                            " y la red propia no puede convivir con él: su " +
                            "DHCP/DNS competiría por los puertos 67/53. Detén el " +
                            "hotspot en modo ICS (o el hotspot móvil de Windows) " +
                            "antes de arrancar en red propia.")
                        : new DiagnosticCheck(
                            "IcsInUseElsewhere",
                            "ICS activo",
                            DiagnosticSeverity.Correcto,
                            "ICS no está activo; los puertos 67/53 quedan para " +
                            "el DHCP/DNS propios (salvo DHCP standalone al " +
                            "arrancar el AP, que el motor detecta y gestiona)."));
                }
                else
                {
                    List<IcsConnection> elsewhere = IcsManager.FindSharingElsewhere(
                        connections, upstream.Guid, downstreamGuid: null);
                    checks.Add(elsewhere.Count > 0
                        ? new DiagnosticCheck(
                            "IcsInUseElsewhere",
                            "ICS en otra conexión",
                            DiagnosticSeverity.Error,
                            Diagnostics.IcsInUseElsewhereMessage(elsewhere))
                        : new DiagnosticCheck(
                            "IcsInUseElsewhere",
                            "ICS en otra conexión",
                            DiagnosticSeverity.Correcto,
                            "ICS no está activo en ninguna otra conexión."));
                }
            }

            var lwfAdapters = new List<ConnectionInfo>();
            if (upstream is not null)
                lwfAdapters.Add(upstream);
            lwfAdapters.AddRange(infos.Where(c => c.IsWiFiDirectVirtual));

            List<DiagnosticWarning> lwfWarnings =
                Diagnostics.FindForeignLwfWarnings(lwfAdapters, log);
            if (lwfWarnings.Count == 0)
            {
                checks.Add(new DiagnosticCheck(
                    "ForeignLwf",
                    "Filtros de red ajenos",
                    DiagnosticSeverity.Correcto,
                    "No se detectaron filtros de red ajenos (LWF) en la conexión " +
                    "upstream ni en el adaptador virtual Wi-Fi Direct."));
            }
            else
            {
                foreach (DiagnosticWarning warning in lwfWarnings)
                {
                    checks.Add(new DiagnosticCheck(
                        "ForeignLwf",
                        "Filtros de red ajenos",
                        DiagnosticSeverity.Aviso,
                        warning.Message));
                }
            }
            if (ownMode)
                checks.AddRange(CheckOwnNetwork(settings!, upstream, scope, log));
        }
        catch (HotspotException ex)
        {
            checks.Add(new DiagnosticCheck(
                ex.Code,
                "Diagnóstico",
                DiagnosticSeverity.Error,
                ex.Message));
        }
        catch (Exception ex)
        {
            log.Error("Falló el diagnóstico integrado.", ex);
            checks.Add(new DiagnosticCheck(
                "DiagnosticsFailed",
                "Diagnóstico",
                DiagnosticSeverity.Error,
                "No se pudieron completar las comprobaciones: " + ex.Message +
                " Revisa el registro de Open Hotspot y vuelve a intentarlo."));
        }

        return checks;
    }

    /// <summary>
    /// Convierte los checks con problema a los DiagnosticWarning de la fase 1
    /// (para reutilizar la UI/CLI existentes). Correcto/Informativo no salen.
    /// </summary>
    public static IReadOnlyList<DiagnosticWarning> ToWarnings(
        IEnumerable<DiagnosticCheck> checks) =>
        checks
            .Where(c => c.Severity is DiagnosticSeverity.Aviso or DiagnosticSeverity.Error)
            .Select(c => new DiagnosticWarning(c.Code, c.Message, c.IsBlocking))
            .ToList();

    /// <summary>
    /// Comprobaciones específicas de la red propia (puertas 1 y 2 del
    /// spike D + ruta por defecto + puertos). Hace una consulta PowerShell
    /// de solo lectura (Get-NetNat/Get-NetRoute); si falla, sale como
    /// aviso, no como error de diagnóstico entero.
    /// </summary>
    private static List<DiagnosticCheck> CheckOwnNetwork(
        HotspotSettings settings, ConnectionInfo? upstream, IPAddress gateway,
        HotspotLogger log)
    {
        var checks = new List<DiagnosticCheck>();
        string prefix = HotspotValidation.SubnetPrefix(gateway);

        // Backend preferido: NAT propio con el driver 0.4+. Si esta,
        // WinNAT ni se consulta (en MiniOS no existe y no hace falta).
        using (FilterDriverClient? driver = FilterDriverClient.TryOpen(
                   out string driverReason))
        {
            if (driver is not null)
            {
                checks.Add(new DiagnosticCheck(
                    "DriverNat",
                    "NAT propio (driver ohfilter)",
                    DiagnosticSeverity.Correcto,
                    $"Driver ohfilter {driver.DriverMajor}.{driver.DriverMinor} " +
                    "con captura+inyeccion+consumo: la red propia usara el " +
                    "NAT propio de Open Hotspot, sin ICS ni WinNAT."));
                checks.AddRange(CheckOwnNetworkPortsAndDns(settings, gateway));
                return checks;
            }
            checks.Add(new DiagnosticCheck(
                "DriverNat",
                "NAT propio (driver ohfilter)",
                DiagnosticSeverity.Aviso,
                $"Sin driver NAT utilizable ({driverReason}); la red propia " +
                "caera a WinNAT si este Windows lo ofrece."));
        }

        var manager = new WinNatManager(log);
        WinNatQueryResult query;
        try
        {
            query = manager.QueryAsync(
                    upstream?.Name, gateway: gateway,
                    timeout: TimeSpan.FromSeconds(20))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            checks.Add(new DiagnosticCheck(
                "WinNatProvider",
                "WinNAT (Hyper-V)",
                DiagnosticSeverity.Aviso,
                "No se pudo comprobar WinNAT: " + ex.Message +
                " El arranque en red propia lo volverá a comprobar antes de " +
                "tocar nada."));
            return checks;
        }

        if (!query.ProviderAvailable)
        {
            checks.Add(new DiagnosticCheck(
                "WinNatProvider",
                "WinNAT (Hyper-V)",
                DiagnosticSeverity.Error,
                "Get-NetNat no responde en este Windows" +
                (string.IsNullOrWhiteSpace(query.ProviderError)
                    ? "."
                    : $" («{query.ProviderError}»).") +
                " El modo red propia necesita el proveedor NetNat, que llega " +
                "con Hyper-V (edición Pro, virtualización en BIOS y reinicio). " +
                "Sin él, usa el modo ICS. Detalle en docs\\FASE-RED-PROPIA.md."));
            return checks;
        }

        checks.Add(new DiagnosticCheck(
            "WinNatProvider",
            "WinNAT (Hyper-V)",
            DiagnosticSeverity.Correcto,
            "El proveedor WinNAT responde (Get-NetNat funciona): la puerta 1 " +
            "del spike D está superada en este PC."));

        try
        {
            bool adopt = manager.ValidateNatPreflight(query, prefix);
            checks.Add(new DiagnosticCheck(
                "ForeignNat",
                "NAT WinNAT existente",
                DiagnosticSeverity.Correcto,
                adopt
                    ? $"Ya existe nuestro NAT «{WinNatManager.NatName}» ({prefix}); " +
                      "se adoptará al arrancar (resto de una sesión anterior)."
                    : "No hay ningún NAT WinNAT en el PC: el nuestro podrá " +
                      "crearse sin conflicto."));
        }
        catch (HotspotException ex)
        {
            checks.Add(new DiagnosticCheck(
                ex.Code,
                "NAT WinNAT existente",
                DiagnosticSeverity.Error,
                ex.Message));
        }

        if (upstream is not null)
        {
            if (query.DefaultRoutes.Count == 0)
            {
                checks.Add(new DiagnosticCheck(
                    "DefaultRoute",
                    "Ruta por defecto",
                    DiagnosticSeverity.Aviso,
                    "No se detectó ruta por defecto IPv4. WinNAT saca a los " +
                    "clientes por la ruta por defecto del PC: sin ella, " +
                    "tendrán red local pero no internet."));
            }
            else
            {
                DefaultRouteInfo best = query.DefaultRoutes[0];
                bool viaUpstream = string.Equals(
                    best.InterfaceAlias, upstream.Name,
                    StringComparison.OrdinalIgnoreCase);
                checks.Add(new DiagnosticCheck(
                    "DefaultRoute",
                    "Ruta por defecto",
                    viaUpstream
                        ? DiagnosticSeverity.Correcto
                        : DiagnosticSeverity.Error,
                    viaUpstream
                        ? $"La ruta por defecto sale por «{best.InterfaceAlias}» " +
                          $"(puerta {best.NextHop}), la conexión elegida."
                        : $"La ruta por defecto sale por «{best.InterfaceAlias}» " +
                          $"(puerta {best.NextHop}), no por «{upstream.Name}». " +
                          "WinNAT no fija el upstream como ICS: elige " +
                          $"«{best.InterfaceAlias}» como conexión a compartir o " +
                          "ajusta las métricas de interfaz."));
            }
        }

        checks.AddRange(CheckOwnNetworkPortsAndDns(settings, gateway));
        return checks;
    }

    private static List<DiagnosticCheck> CheckOwnNetworkPortsAndDns(
        HotspotSettings settings, IPAddress gateway)
    {
        var checks = new List<DiagnosticCheck>();
        IReadOnlyList<string> conflicts =
            OwnNetworkPortProbe.FindConflicts(gateway);
        checks.Add(conflicts.Count == 0
            ? new DiagnosticCheck(
                "OwnNetworkPorts",
                "Puertos DHCP/DNS (67/53)",
                DiagnosticSeverity.Correcto,
                "UDP 67 y UDP/TCP 53 están libres para el DHCP/DNS propios.")
            : new DiagnosticCheck(
                "OwnNetworkPorts",
                "Puertos DHCP/DNS (67/53)",
                DiagnosticSeverity.Aviso,
                "Ya hay escucha en " + string.Join("; ", conflicts) +
                ". Si es el DHCP standalone de ICS al arrancar el AP, el motor " +
                "parará SharedAccess durante la sesión y lo restaurará al " +
                "salir; si es otro programa, habrá que cerrarlo."));

        if (settings.DnsBlockingEnabled
            && settings.DnsBlocklistPath is { } blocklistPath
            && !File.Exists(blocklistPath))
        {
            checks.Add(new DiagnosticCheck(
                "DnsBlocklistMissing",
                "Lista de bloqueo DNS",
                DiagnosticSeverity.Aviso,
                $"El archivo de lista de bloqueo «{blocklistPath}» no existe; " +
                "no se bloqueará ningún dominio hasta corregirlo."));
        }

        return checks;
    }

    private static DiagnosticCheck CheckWifiAdapter()
    {
        try
        {
            NetworkInterface[] interfaces = NetworkInterface.GetAllNetworkInterfaces();
            List<NetworkInterface> wifi = interfaces
                .Where(IsWifiAdapter)
                .ToList();

            if (wifi.Count == 0)
            {
                return new DiagnosticCheck(
                    "WifiAdapter",
                    "Adaptador Wi-Fi",
                    DiagnosticSeverity.Error,
                    "No se encontró ningún adaptador Wi-Fi en este PC. Open Hotspot " +
                    "necesita un adaptador Wi-Fi compatible con Wi-Fi Direct para " +
                    "crear el punto de acceso: conecta un adaptador USB Wi-Fi, " +
                    "comprueba en el Administrador de dispositivos que no esté " +
                    "deshabilitado y vuelve a intentarlo.");
            }

            List<NetworkInterface> up = wifi
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .ToList();
            string names = string.Join(", ", wifi.Select(n => $"«{n.Name}»"));

            if (up.Count == 0)
            {
                return new DiagnosticCheck(
                    "WifiAdapter",
                    "Adaptador Wi-Fi",
                    DiagnosticSeverity.Aviso,
                    $"Hay adaptador Wi-Fi ({names}) pero ninguno está activo ahora " +
                    "mismo. Enciende el Wi-Fi de Windows (modo avión desactivado) " +
                    "antes de iniciar el hotspot.");
            }

            return new DiagnosticCheck(
                "WifiAdapter",
                "Adaptador Wi-Fi",
                DiagnosticSeverity.Correcto,
                $"Adaptador Wi-Fi presente y activo: {names}.");
        }
        catch (Exception ex)
        {
            return new DiagnosticCheck(
                "WifiAdapter",
                "Adaptador Wi-Fi",
                DiagnosticSeverity.Aviso,
                "No se pudo enumerar los adaptadores de red para comprobar el " +
                $"Wi-Fi: {ex.Message} Si el hotspot no arranca, revisa el " +
                "Administrador de dispositivos.");
        }
    }

    private static bool IsWifiAdapter(NetworkInterface nic)
    {
        // El adaptador virtual Wi-Fi Direct no cuenta como adaptador físico:
        // sin adaptador real no hay AP, aunque el virtual siga presente de
        // una sesión anterior. Se excluye antes de mirar el tipo, porque
        // también puede anunciarse como Wireless80211.
        string description = nic.Description ?? "";
        if (description.Contains("Wi-Fi Direct Virtual", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Virtual Adapter", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            return true;

        // Algunos adaptadores USB se anuncian como Ethernet; la descripción
        // suele delatarlos.

        return description.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase)
               || description.Contains("Wireless", StringComparison.OrdinalIgnoreCase)
               || description.Contains("802.11", StringComparison.OrdinalIgnoreCase)
               || description.Contains("WLAN", StringComparison.OrdinalIgnoreCase);
    }

    private static DiagnosticCheck CheckService(bool runningInsideService)
    {
        if (runningInsideService)
        {
            return new DiagnosticCheck(
                "ServiceRunning",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Correcto,
                "El servicio Open Hotspot está en marcha y responde por IPC; la " +
                "app y la CLI no necesitan permisos de administrador.");
        }

        WindowsServiceStatus status = WindowsServiceInfo.Query();
        return status.State switch
        {
            WindowsServiceState.Corriendo => new DiagnosticCheck(
                "ServiceRunning",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Correcto,
                "El servicio Open Hotspot está instalado y en marcha" +
                (status.StartTypeText is not null
                    ? $" (arranque {status.StartTypeText})"
                    : "") +
                "; la app y la CLI pueden controlarlo sin elevar."),
            WindowsServiceState.NoInstalado => new DiagnosticCheck(
                "ServiceInstalled",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Aviso,
                "El servicio Open Hotspot no está instalado. Sin él, la app " +
                "tiene que correr como administrador (modo directo de la fase 1) " +
                "y el hotspot se apaga al cerrarla. Instala el servicio para " +
                "controlar el hotspot sin elevar y que sobreviva a cerrar la app."),
            WindowsServiceState.Detenido => new DiagnosticCheck(
                "ServiceRunning",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Aviso,
                "El servicio Open Hotspot está instalado pero detenido" +
                (status.StartTypeText is not null
                    ? $" (arranque {status.StartTypeText})"
                    : "") +
                ". Inícialo desde services.msc o con «sc start OpenHotspot» en " +
                "una consola de administrador; mientras tanto solo funciona el " +
                "modo directo elevado."),
            WindowsServiceState.Arrancando => new DiagnosticCheck(
                "ServiceRunning",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Informativo,
                "El servicio Open Hotspot se está iniciando; espera unos " +
                "segundos y vuelve a comprobar."),
            _ => new DiagnosticCheck(
                "ServiceRunning",
                "Servicio Open Hotspot",
                DiagnosticSeverity.Informativo,
                $"No se pudo confirmar el estado del servicio Open Hotspot " +
                $"(estado: {status.State}). Si la app no conecta con él, revisa " +
                "services.msc y el registro en %ProgramData%\\OpenHotspot\\logs."),
        };
    }
}

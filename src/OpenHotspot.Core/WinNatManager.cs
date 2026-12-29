// Gestión de la «red propia» experimental: NAT WinNAT + IP gateway +
// forwarding + reglas de firewall, con estado persistente para deshacer
// todo también tras un reinicio del servicio. Diseño y puertas de
// decisión en docs/SPIKE-D.md; guía de uso/prueba en
// docs/FASE-RED-PROPIA.md.
//
// Por qué PowerShell y no CIM/WMI directo ni P/Invoke:
//  - No hay API Win32 documentada para NetNat; la superficie soportada es
//    el cmdlet (New-NetNat/Get-NetNat/Remove-NetNat) sobre la clase CIM
//    MSFT_NetNat de root/StandardCimv2 (spike D §2.4).
//  - System.Management no está en la BCL sin NuGet. El truco COM
//    WbemScripting.SWbemLocator que ya usa Diagnostics.cs sirve para
//    leer, pero crear instancias MSFT_NetNat/MSFT_NetIPAddress/
//    MSFT_NetFirewallRule con Put_ es indocumentado y frágil (decenas de
//    propiedades con valores por defecto que el cmdlet rellena).
//  - Los cmdlets son la vía que Microsoft documenta para WinNAT, IP
//    estática, forwarding y firewall; si algo cambia en Windows, fallan
//    con un error legible que registramos tal cual.
// Seguridad de la invocación: los scripts son constantes en este archivo
// y ningún dato del usuario se interpola en el texto del script. Los
// parámetros viajan en variables de entorno del proceso hijo (OH_*), que
// PowerShell lee como valores, nunca como código: no hay inyección
// posible aunque un adaptador se llame «"; Remove-NetNat; "». Además los
// valores se validan antes (IPs parseadas, prefijo construido por
// nosotros, nombre NAT fijo «OpenHotspot»).
// Coste: cada operación arranca powershell.exe (~0,5-2 s). El arranque de
// la red propia hace ~5 invocaciones y la parada ~5; aceptable frente a
// los segundos que ya tarda el AP, y cada paso queda registrado.
//
// Reglas que este archivo garantiza:
//  - Jamás se borra un NAT ajeno: si existe un NAT que no sea el nuestro
//    («OpenHotspot» con nuestro prefijo), el arranque se niega antes de
//    tocar nada. Windows solo admite un prefijo NAT por host.
//  - Todo lo que se toca se anota antes en own-network-state.json
//    (valores previos de forwarding, si la IP gateway ya existía, si
//    paramos SharedAccess...) y se deshace en orden inverso.
//  - No se toca el registro: ni SharedAccess\Parameters ni IPEnableRouter
//    (spike D §5).

using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenHotspot.Core;

/// <summary>Un objeto NAT existente en el host, según Get-NetNat.</summary>
internal sealed record NetNatInfo(string Name, string Prefix, bool Active);

/// <summary>Una ruta por defecto IPv4 del host, según Get-NetRoute.</summary>
internal sealed record DefaultRouteInfo(
    string InterfaceAlias, int InterfaceIndex, string NextHop, int TotalMetric);

/// <summary>
/// Foto del host relevante para la red propia: proveedor NetNat, NATs
/// existentes, rutas por defecto, forwarding de los alias pedidos y quién
/// tiene ya la IP gateway. Se obtiene con una sola invocación PowerShell.
/// </summary>
internal sealed record WinNatQueryResult(
    bool ProviderAvailable,
    string? ProviderError,
    IReadOnlyList<NetNatInfo> Nats,
    IReadOnlyList<DefaultRouteInfo> DefaultRoutes,
    IReadOnlyDictionary<string, bool?> ForwardingByAlias,
    IReadOnlyList<string> GatewayIpOwners);

/// <summary>
/// Estado persistente de una sesión de red propia
/// (%ProgramData%\OpenHotspot\own-network-state.json). Se escribe antes de
/// tocar nada y se actualiza tras cada paso; si el servicio muere a mitad,
/// el siguiente arranque lo usa para deshacer lo que quede (reconciliación).
/// </summary>
internal sealed class OwnNetworkState
{
    public int Version { get; set; } = 1;
    public DateTimeOffset StartedAt { get; set; }
    public int ProcessId { get; set; }
    public string NatName { get; set; } = WinNatManager.NatName;
    public string NatPrefix { get; set; } = "";
    public bool NatCreatedByUs { get; set; }
    public string GatewayAddress { get; set; } = "";
    public bool GatewayIpAddedByUs { get; set; }
    public string DownstreamAlias { get; set; } = "";
    public int DownstreamInterfaceIndex { get; set; }
    public string UpstreamAlias { get; set; } = "";
    public int UpstreamInterfaceIndex { get; set; }
    public bool? DownstreamForwardingBefore { get; set; }
    public bool? UpstreamForwardingBefore { get; set; }
    public List<string> FirewallRules { get; set; } = new();
    public bool SharedAccessWasRunning { get; set; }
    public bool StoppedSharedAccess { get; set; }
    /// <summary>"WinNat" (defecto, sesiones anteriores) o "DriverNat".</summary>
    public string Backend { get; set; } = "WinNat";
    /// <summary>Alias donde desactivamos RSC IPv4 (solo DriverNat).</summary>
    public List<string> RscDisabledAliases { get; set; } = new();
}

/// <summary>Como se da NAT en la red propia.</summary>
internal enum OwnNetworkNatBackend
{
    /// <summary>WinNAT de Windows (exige Hyper-V; no va en MiniOS).</summary>
    WinNat,
    /// <summary>NAT propio via driver ohfilter 0.4+ (captura/consumo/inyeccion).</summary>
    DriverNat,
}

/// <summary>Datos para montar la red propia (ya validados por el motor).</summary>
internal sealed record OwnNetworkSetupRequest(
    IPAddress Gateway,
    string NatPrefix,
    string DownstreamAlias,
    int DownstreamInterfaceIndex,
    string UpstreamAlias,
    int UpstreamInterfaceIndex,
    bool SharedAccessWasRunning,
    bool StoppedSharedAccess);

internal sealed class WinNatManager
{
    /// <summary>Nombre fijo de nuestro objeto NAT. Nunca se borra otro.</summary>
    public const string NatName = "OpenHotspot";

    /// <summary>Reglas de firewall propias (se crean al arrancar, se borran al parar).</summary>
    public static readonly IReadOnlyList<string> FirewallRuleNames =
        new[]
        {
            "OpenHotspot-DHCP", "OpenHotspot-DNS-UDP", "OpenHotspot-DNS-TCP",
            "OpenHotspot-UPnP-SSDP", "OpenHotspot-UPnP-HTTP",
        };

    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly HotspotLogger _log;

    // Mutex de propietario unico de la sesion de red propia (A-12):
    // quien monta la red lo retiene hasta deshacerla; si el proceso
    // muere, queda abandonado y el siguiente que reconcilia lo adquiere
    // (AbandonedMutexException = adquirido). Si otro proceso vivo lo
    // retiene, no se reconcilia ni se monta encima de su sesion.
    private readonly object _ownerMutexGate = new();
    private bool _ownerMutexHeld;
    // El mutex lo retiene un hilo dedicado: ReleaseMutex exige el
    // mismo hilo que adquirio, y con async el hilo que monta no es el
    // que deshace. Si el proceso muere, el hilo muere con el y el
    // mutex queda abandonado para el siguiente propietario.
    private Thread? _ownerMutexThread;
    private ManualResetEventSlim? _ownerMutexRelease;

    public WinNatManager(HotspotLogger log) => _log = log;

    // ------------------------------------------------------------------
    // Consulta y preflight
    // ------------------------------------------------------------------

    /// <summary>
    /// Una invocación PowerShell con todo lo que el preflight necesita.
    /// No toca nada. Lanza HotspotException "WinNatQueryFailed" si ni
    /// siquiera se puede ejecutar PowerShell.
    /// </summary>
    public async Task<WinNatQueryResult> QueryAsync(
        string? alias1 = null, string? alias2 = null, IPAddress? gateway = null,
        TimeSpan? timeout = null)
    {
        var env = new Dictionary<string, string>
        {
            ["OH_ALIAS_1"] = alias1 ?? "",
            ["OH_ALIAS_2"] = alias2 ?? "",
            ["OH_GATEWAY_IP"] = gateway?.ToString() ?? "",
        };
        string output = await RunPowerShellAsync(
            QueryScript, env, timeout ?? TimeSpan.FromSeconds(45),
            "consultar el estado de WinNAT (Get-NetNat)", "WinNatQueryFailed")
            .ConfigureAwait(false);

        JsonObject root = ParseJsonObject(output, "WinNatQueryFailed");
        var nats = AsArray(root["nats"]).OfType<JsonObject>()
            .Select(n => new NetNatInfo(
                GetText(n, "name") ?? "",
                GetText(n, "prefix") ?? "",
                GetBool(n, "active")))
            .ToList();
        var routes = AsArray(root["defaultRoutes"]).OfType<JsonObject>()
            .Select(r => new DefaultRouteInfo(
                GetText(r, "alias") ?? "",
                GetInt(r, "ifIndex"),
                GetText(r, "nextHop") ?? "",
                GetInt(r, "routeMetric") + GetInt(r, "interfaceMetric")))
            .OrderBy(r => r.TotalMetric)
            .ToList();
        var forwarding = new Dictionary<string, bool?>(
            StringComparer.OrdinalIgnoreCase);
        if (root["forwarding"] is JsonObject forwardingObject)
        {
            foreach ((string alias, JsonNode? value) in forwardingObject)
            {
                string? text = value is null ? null : SafeText(value);
                forwarding[alias] = text switch
                {
                    "Enabled" => true,
                    "Disabled" => false,
                    _ => null,
                };
            }
        }
        var owners = AsArray(root["gatewayIpOwners"])
            .Select(SafeText)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Cast<string>()
            .ToList();

        return new WinNatQueryResult(
            ProviderAvailable: GetBool(root, "providerAvailable"),
            ProviderError: GetText(root, "providerError"),
            Nats: nats,
            DefaultRoutes: routes,
            ForwardingByAlias: forwarding,
            GatewayIpOwners: owners);
    }

    /// <summary>
    /// Puertas 1 y 2 del spike D sobre la foto de <see cref="QueryAsync"/>:
    /// proveedor NetNat presente y ningún NAT ajeno. Devuelve true si ya
    /// existe nuestro NAT con el prefijo pedido (se adopta: típico resto
    /// de una sesión anterior que murió sin limpiar). Lanza
    /// HotspotException accionable si no se puede arrancar; no toca nada.
    /// </summary>
    public bool ValidateNatPreflight(WinNatQueryResult query, string natPrefix)
    {
        if (!query.ProviderAvailable)
        {
            throw new HotspotException(
                "WinNatUnavailable",
                "El modo red propia necesita WinNAT (New-NetNat) y este Windows " +
                "no lo ofrece: Get-NetNat falló" +
                (string.IsNullOrWhiteSpace(query.ProviderError)
                    ? "."
                    : $" con «{Truncate(query.ProviderError, 200)}».") +
                " Casi siempre significa que Hyper-V no está activado. Actívalo " +
                "en «Activar o desactivar las características de Windows» " +
                "(Hyper-V; edición Pro, virtualización en BIOS y reinicio) o " +
                "comprueba en PowerShell como administrador que «Get-NetNat» " +
                "responde. Mientras tanto, el modo ICS sigue funcionando sin " +
                "tocar nada. Detalle en docs\\FASE-RED-PROPIA.md.");
        }

        NetNatInfo? ours = query.Nats.FirstOrDefault(n =>
            string.Equals(n.Name, NatName, StringComparison.OrdinalIgnoreCase));
        List<NetNatInfo> foreign = query.Nats
            .Where(n => !string.Equals(n.Name, NatName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (foreign.Count > 0)
        {
            string list = string.Join(", ", foreign.Select(
                n => $"«{n.Name}» ({n.Prefix})"));
            throw new HotspotException(
                "ForeignNatPresent",
                $"Ya existe un NAT de WinNAT en este PC: {list}. Windows solo " +
                "admite un prefijo NAT por equipo (suele ser de WSL2, Docker o " +
                "el Default Switch de Hyper-V) y Open Hotspot jamás borra un " +
                "NAT ajeno. Cierra el programa dueño de ese NAT (o acepta no " +
                "usarlo mientras dure el hotspot) y vuelve a intentarlo; o usa " +
                "el modo ICS, que no tiene este conflicto.");
        }

        if (ours is not null
            && !string.Equals(ours.Prefix, natPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new HotspotException(
                "ForeignNatPresent",
                $"Existe un NAT llamado «{NatName}» pero con otro prefijo " +
                $"({ours.Prefix}) distinto del configurado ({natPrefix}). Si es " +
                "resto de una sesión anterior con otra subred, retíralo a mano " +
                "en PowerShell como administrador con «Remove-NetNat -Name " +
                $"{NatName}» y reintenta; Open Hotspot no lo borra sin saber " +
                "si lo creaste tú para otra cosa.");
        }

        return ours is not null;
    }

    // ------------------------------------------------------------------
    // Montaje y desmontaje
    // ------------------------------------------------------------------

    /// <summary>
    /// Monta la red propia: IP gateway en el downstream, forwarding en
    /// downstream y upstream (guardando el valor previo), NAT WinNAT y
    /// reglas de firewall acotadas. Escribe own-network-state.json antes
    /// de tocar nada y tras cada paso. Si un paso falla, deshace lo hecho
    /// en orden inverso y relanza; el archivo de estado solo queda si el
    /// deshacer también falló (para reconciliar en el próximo arranque).
    /// </summary>
    public async Task<OwnNetworkState> SetupAsync(
        OwnNetworkSetupRequest request,
        OwnNetworkNatBackend backend = OwnNetworkNatBackend.WinNat)
    {
        // Propietario unico (A-12): si otro proceso Open Hotspot vivo
        // ya tiene montada la red propia, no montar encima. Si el
        // estado previo se guardo con
        // SavePendingSharedAccessStopState en este mismo proceso, el
        // mutex ya es nuestro y esto es un no-op.
        AcquireOwnerMutexOrThrow();
        try
        {
            return await SetupCoreAsync(request, backend)
                .ConfigureAwait(false);
        }
        catch
        {
            // SetupCoreAsync ya deshizo lo hecho: si no queda archivo
            // de estado, la sesion no existe y soltamos la propiedad;
            // si queda (deshacer con avisos), la retenemos mientras
            // este proceso viva para que nadie reconcilie encima.
            if (!File.Exists(AppPaths.OwnNetworkStatePath))
                ReleaseOwnerMutex();
            throw;
        }
    }

    private async Task<OwnNetworkState> SetupCoreAsync(
        OwnNetworkSetupRequest request,
        OwnNetworkNatBackend backend)
    {
        // Valores previos, antes de tocar nada. Si no se puede leer el
        // forwarding de alguna interfaz, mejor no empezar: no sabríamos
        // restaurarlo.
        WinNatQueryResult before = await QueryAsync(
            request.DownstreamAlias, request.UpstreamAlias, request.Gateway)
            .ConfigureAwait(false);
        bool? downstreamForwarding =
            before.ForwardingByAlias.GetValueOrDefault(request.DownstreamAlias);
        bool? upstreamForwarding =
            before.ForwardingByAlias.GetValueOrDefault(request.UpstreamAlias);
        // Con DriverNat no se toca el forwarding (debe seguir apagado:
        // la pila no debe rutear, el NAT es nuestro), asi que no hace
        // falta conocer su valor previo para restaurarlo.
        if (backend == OwnNetworkNatBackend.WinNat
            && (downstreamForwarding is null || upstreamForwarding is null))
        {
            string which = downstreamForwarding is null
                ? $"«{request.DownstreamAlias}»"
                : $"«{request.UpstreamAlias}»";
            throw new HotspotException(
                "WinNatSetupFailed",
                $"No se pudo leer el estado de reenvío (Forwarding) de la " +
                $"interfaz {which} con Get-NetIPInterface, así que no se toca " +
                "nada: sin conocer el valor previo no se podría restaurar. " +
                "Comprueba que el adaptador sigue presente y reintenta.");
        }

        bool gatewayIpExistedBefore = before.GatewayIpOwners.Any(owner =>
            string.Equals(owner, request.DownstreamAlias,
                          StringComparison.OrdinalIgnoreCase));
        var state = new OwnNetworkState
        {
            // Si el montaje muere a mitad de crear reglas, el deshacer
            // debe intentar retirarlas igualmente (es idempotente).
            FirewallRules = FirewallRuleNames.ToList(),
            StartedAt = DateTimeOffset.Now,
            ProcessId = Environment.ProcessId,
            NatPrefix = request.NatPrefix,
            GatewayAddress = request.Gateway.ToString(),
            DownstreamAlias = request.DownstreamAlias,
            DownstreamInterfaceIndex = request.DownstreamInterfaceIndex,
            UpstreamAlias = request.UpstreamAlias,
            UpstreamInterfaceIndex = request.UpstreamInterfaceIndex,
            DownstreamForwardingBefore =
                backend == OwnNetworkNatBackend.WinNat ? downstreamForwarding : null,
            UpstreamForwardingBefore =
                backend == OwnNetworkNatBackend.WinNat ? upstreamForwarding : null,
            Backend = backend.ToString(),
            SharedAccessWasRunning = request.SharedAccessWasRunning,
            StoppedSharedAccess = request.StoppedSharedAccess,
        };
        SaveState(state);
        _log.Info(backend == OwnNetworkNatBackend.WinNat
            ? $"Red propia: estado previo guardado en {AppPaths.OwnNetworkStatePath} " +
              $"(forwarding downstream {(downstreamForwarding!.Value ? "activado" : "desactivado")}, " +
              $"upstream {(upstreamForwarding!.Value ? "activado" : "desactivado")})."
            : $"Red propia: estado previo guardado en {AppPaths.OwnNetworkStatePath} " +
              "(backend DriverNat: sin WinNAT ni forwarding).");

        try
        {
            // 1) IP gateway estática en el downstream.
            _log.Info(
                $"Red propia: asignando la IP gateway {request.Gateway}/24 al " +
                $"adaptador «{request.DownstreamAlias}»...");
            string ipOutput = await RunPowerShellAsync(
                AddGatewayIpScript,
                InterfaceEnv(request.DownstreamAlias,
                             request.DownstreamInterfaceIndex,
                             ("OH_GATEWAY_IP", request.Gateway.ToString())),
                TimeSpan.FromSeconds(45),
                "asignar la IP gateway (New-NetIPAddress)", "WinNatSetupFailed")
                .ConfigureAwait(false);
            bool ipExisted = GetBool(
                ParseJsonObject(ipOutput, "WinNatSetupFailed"), "existed");
            // La foto previa manda si el script y ella discrepan: solo se
            // retira al parar lo que seguro pusimos nosotros.
            state.GatewayIpAddedByUs = !ipExisted && !gatewayIpExistedBefore;
            SaveState(state);
            _log.Info(ipExisted
                ? $"Red propia: la IP {request.Gateway} ya estaba en " +
                  $"«{request.DownstreamAlias}»; se reutiliza y no se retirará al parar."
                : $"Red propia: IP gateway {request.Gateway}/24 asignada.");

            if (backend == OwnNetworkNatBackend.DriverNat)
            {
                // 2D) RSC IPv4 fuera en ambos adaptadores: si el
                // miniport coalesce segmentos TCP recibidos en NBLs
                // grandes, la captura (2048 B) los truncaria y el
                // consumo los perderia. Se restaura al parar.
                await DisableRscAsync(state, request).ConfigureAwait(false);
            }
            else
            {
            // 2) Forwarding IPv4 en downstream y upstream.
            await SetForwardingAsync(
                request.DownstreamAlias, request.DownstreamInterfaceIndex,
                enabled: true, "downstream").ConfigureAwait(false);
            await SetForwardingAsync(
                request.UpstreamAlias, request.UpstreamInterfaceIndex,
                enabled: true, "upstream").ConfigureAwait(false);
            // Persistencia tras cada paso relevante (A-13): el estado
            // no cambia aqui (los valores previos ya constaban), pero
            // si el disco dejo de aceptar escrituras se aborta y se
            // deshace ahora, no tras crear el NAT.
            SaveState(state);

            // 3) NAT WinNAT por prefijo (adoptar el nuestro si ya existe).
            _log.Info(
                $"Red propia: creando el NAT WinNAT «{NatName}» para " +
                $"{request.NatPrefix}...");
            string natOutput = await RunPowerShellAsync(
                CreateNatScript,
                new Dictionary<string, string>
                {
                    ["OH_NAT_NAME"] = NatName,
                    ["OH_NAT_PREFIX"] = request.NatPrefix,
                },
                TimeSpan.FromSeconds(60),
                "crear el NAT WinNAT (New-NetNat)", "WinNatSetupFailed")
                .ConfigureAwait(false);
            bool natCreated = GetBool(
                ParseJsonObject(natOutput, "WinNatSetupFailed"), "created");
            state.NatCreatedByUs = natCreated;
            SaveState(state);
            _log.Info(natCreated
                ? $"Red propia: NAT «{NatName}» ({request.NatPrefix}) creado."
                : $"Red propia: NAT «{NatName}» ({request.NatPrefix}) ya existía; se adopta.");
            }

            // 4) Firewall: solo DHCP/DNS, solo desde el downstream/subred.
            _log.Info(
                "Red propia: creando reglas de firewall OpenHotspot-* " +
                "(DHCP UDP 67, DNS UDP/TCP 53 y UPnP SSDP 1900/HTTP 5000, " +
                "acotadas al adaptador del hotspot)...");
            await RunPowerShellAsync(
                EnsureFirewallScript,
                new Dictionary<string, string>
                {
                    ["OH_ALIAS"] = request.DownstreamAlias,
                    ["OH_SUBNET"] = request.NatPrefix,
                },
                TimeSpan.FromSeconds(45),
                "crear las reglas de firewall (New-NetFirewallRule)",
                "WinNatSetupFailed").ConfigureAwait(false);
            state.FirewallRules = FirewallRuleNames.ToList();
            SaveState(state);
            _log.Info("Red propia: reglas de firewall creadas.");

            return state;
        }
        catch (Exception ex)
        {
            _log.Error(
                "Red propia: el montaje falló; deshaciendo lo hecho en orden inverso.",
                ex);
            List<string> warnings = await TeardownCoreAsync(
                state, restoreSharedAccess: false).ConfigureAwait(false);
            if (warnings.Count == 0)
            {
                DeleteStateFile();
            }
            else
            {
                _log.Warn(
                    "Red propia: el deshacer tras el fallo dejó avisos (" +
                    string.Join(" ", warnings) +
                    "); el archivo de estado queda para reconciliar en el " +
                    "próximo arranque.");
                // SaveState ahora lanza si no puede persistir (A-13),
                // pero aqui no debe enmascarar el fallo original del
                // montaje: la version anterior del estado sigue en
                // disco y basta para reconciliar (es idempotente).
                try { SaveState(state); }
                catch (Exception saveEx)
                {
                    _log.Error(
                        "Red propia: tampoco se pudo actualizar el " +
                        "estado tras el fallo; queda la version anterior " +
                        "en disco para reconciliar.", saveEx);
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Deshace una sesión de red propia en orden inverso: firewall, NAT,
    /// forwarding a su valor previo, IP gateway si la pusimos nosotros y
    /// SharedAccess si lo paramos. Best-effort paso a paso: un fallo no
    /// impide intentar el resto; los problemas vuelven como avisos en
    /// español para mostrarlos (nunca se deja la red rota en silencio).
    /// Borra el archivo de estado solo si todo salió bien.
    /// </summary>
    public async Task<IReadOnlyList<string>> TeardownAsync(OwnNetworkState state)
    {
        SanitizeState(state);
        List<string> warnings = await TeardownCoreAsync(
            state, restoreSharedAccess: true).ConfigureAwait(false);
        if (warnings.Count == 0)
        {
            DeleteStateFile();
            ReleaseOwnerMutex();
        }
        else
        {
            // SaveState lanza si no puede persistir (A-13); en el
            // deshacer eso no aborta nada (ya se deshizo lo que se
            // pudo), pero debe verse como aviso, no en silencio: el
            // estado residual en disco puede estar desactualizado.
            try { SaveState(state); }
            catch (Exception ex)
            {
                warnings.Add(
                    "No se pudo actualizar own-network-state.json tras " +
                    $"el deshacer parcial ({ex.Message}); el estado en " +
                    "disco puede no reflejar lo que queda por retirar.");
            }
        }
        return warnings;
    }

    private async Task<List<string>> TeardownCoreAsync(
        OwnNetworkState state, bool restoreSharedAccess)
    {
        // A-12: ningun acceso a campos antes de sanear (un JSON con
        // nulls sobrescribia los inicializadores y el .Count/.Length
        // de abajo lanzaba NullReferenceException fuera de los pasos
        // protegidos).
        SanitizeState(state);
        var warnings = new List<string>();

        async Task StepAsync(string what, Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                string message = $"No se pudo {what}: {ex.Message}";
                warnings.Add(message);
                _log.Warn($"Red propia (deshacer): {message}");
            }
        }

        // 1) Firewall.
        if (state.FirewallRules.Count > 0)
        {
            _log.Info("Red propia: retirando las reglas de firewall OpenHotspot-*...");
            await StepAsync("retirar las reglas de firewall OpenHotspot-*",
                async () =>
                {
                    await RunPowerShellAsync(
                        RemoveFirewallScript, new Dictionary<string, string>(),
                        TimeSpan.FromSeconds(45),
                        "retirar las reglas de firewall (Remove-NetFirewallRule)",
                        "WinNatTeardownFailed").ConfigureAwait(false);
                    state.FirewallRules = new List<string>();
                }).ConfigureAwait(false);
        }

        // 2) NAT WinNAT (solo el nuestro, jamás otro nombre; con
        // DriverNat no se creo ninguno).
        if (!string.Equals(state.Backend, "DriverNat", StringComparison.OrdinalIgnoreCase)
            && string.Equals(state.NatName, NatName, StringComparison.OrdinalIgnoreCase)
            && state.NatPrefix.Length > 0)
        {
            _log.Info($"Red propia: retirando el NAT WinNAT «{NatName}»...");
            await StepAsync($"retirar el NAT WinNAT «{NatName}»", async () =>
            {
                string output = await RunPowerShellAsync(
                    RemoveNatScript,
                    new Dictionary<string, string> { ["OH_NAT_NAME"] = NatName },
                    TimeSpan.FromSeconds(60),
                    "retirar el NAT WinNAT (Remove-NetNat)",
                    "WinNatTeardownFailed").ConfigureAwait(false);
                JsonObject result = ParseJsonObject(output, "WinNatTeardownFailed");
                if (GetText(result, "error") is { } error)
                    throw new HotspotException("WinNatTeardownFailed", error);
                _log.Info(GetBool(result, "removed")
                    ? $"Red propia: NAT «{NatName}» retirado."
                    : $"Red propia: el NAT «{NatName}» ya no existía.");
                state.NatPrefix = "";
            }).ConfigureAwait(false);
        }

        // 3) Forwarding a su valor previo. Si el adaptador ya no existe
        // (el virtual desaparece con el AP), el script lo da por bueno:
        // el forwarding muere con la interfaz.
        if (state.DownstreamForwardingBefore is { } downstreamBefore)
        {
            await StepAsync(
                $"restaurar el forwarding de «{state.DownstreamAlias}»",
                async () =>
                {
                    await SetForwardingAsync(
                        state.DownstreamAlias, state.DownstreamInterfaceIndex,
                        downstreamBefore, "downstream", tolerateMissing: true)
                        .ConfigureAwait(false);
                    state.DownstreamForwardingBefore = null;
                }).ConfigureAwait(false);
        }
        if (state.UpstreamForwardingBefore is { } upstreamBefore)
        {
            await StepAsync(
                $"restaurar el forwarding de «{state.UpstreamAlias}»",
                async () =>
                {
                    await SetForwardingAsync(
                        state.UpstreamAlias, state.UpstreamInterfaceIndex,
                        upstreamBefore, "upstream", tolerateMissing: true)
                        .ConfigureAwait(false);
                    state.UpstreamForwardingBefore = null;
                }).ConfigureAwait(false);
        }

        // 4) IP gateway, solo si la pusimos nosotros.
        if (state.GatewayIpAddedByUs && state.GatewayAddress.Length > 0)
        {
            _log.Info(
                $"Red propia: retirando la IP gateway {state.GatewayAddress} de " +
                $"«{state.DownstreamAlias}»...");
            await StepAsync(
                $"retirar la IP gateway {state.GatewayAddress}",
                async () =>
                {
                    await RunPowerShellAsync(
                        RemoveGatewayIpScript,
                        InterfaceEnv(state.DownstreamAlias,
                                     state.DownstreamInterfaceIndex,
                                     ("OH_GATEWAY_IP", state.GatewayAddress)),
                        TimeSpan.FromSeconds(45),
                        "retirar la IP gateway (Remove-NetIPAddress)",
                        "WinNatTeardownFailed").ConfigureAwait(false);
                    state.GatewayIpAddedByUs = false;
                }).ConfigureAwait(false);
        }

        // 4D) RSC IPv4 de vuelta donde lo desactivamos (DriverNat).
        if (state.RscDisabledAliases.Count > 0)
        {
            await StepAsync("restaurar RSC IPv4 en los adaptadores",
                async () =>
                {
                    await SetRscAsync(state.RscDisabledAliases, enabled: true)
                        .ConfigureAwait(false);
                    state.RscDisabledAliases = new List<string>();
                }).ConfigureAwait(false);
        }

        // 5) SharedAccess, si lo paramos para la sesión.
        if (restoreSharedAccess && state.StoppedSharedAccess)
        {
            _log.Info(
                "Red propia: restaurando el servicio SharedAccess (ICS), " +
                "que se paró durante la sesión...");
            bool started;
            try
            {
                started = await Task.Run(() => SharedAccessService.Start(_log))
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Paso protegido como el resto (A-12): un fallo aqui
                // no debe tumbar el deshacer ni perder los avisos.
                _log.Warn(
                    $"Red propia (deshacer): SharedAccess lanzo {ex.Message}");
                started = false;
            }
            if (started)
            {
                state.StoppedSharedAccess = false;
                _log.Info("Red propia: SharedAccess en marcha de nuevo.");
            }
            else
            {
                warnings.Add(
                    "No se pudo volver a arrancar el servicio SharedAccess " +
                    "(ICS). Sin él no funcionarán el modo ICS ni el hotspot " +
                    "móvil de Windows: arráncalo a mano en services.msc " +
                    "(«Conexión compartida a Internet (ICS)») o con " +
                    "«sc.exe start SharedAccess» como administrador.");
            }
        }

        return warnings;
    }


    /// <summary>
    /// Desactiva RSC IPv4 en downstream/upstream si estaba activado,
    /// anotando en el estado (antes de tocar) donde hay que
    /// restaurarlo. Best-effort: si el cmdlet no existe (MiniOS
    /// recortado) o falla, se avisa y se sigue; el sintoma seria
    /// descartes por trama truncada en las estadisticas NAT.
    /// </summary>
    private async Task DisableRscAsync(
        OwnNetworkState state, OwnNetworkSetupRequest request)
    {
        try
        {
            string output = await RunPowerShellAsync(
                QueryRscScript,
                new Dictionary<string, string>
                {
                    ["OH_ALIAS_1"] = request.DownstreamAlias,
                    ["OH_ALIAS_2"] = request.UpstreamAlias,
                },
                TimeSpan.FromSeconds(45),
                "consultar RSC (Get-NetAdapterRsc)", "OwnNetworkSetupFailed")
                .ConfigureAwait(false);
            JsonObject result = ParseJsonObject(output, "OwnNetworkSetupFailed");
            var toDisable = new List<string>();
            if (GetBool(result, "alias1")) toDisable.Add(request.DownstreamAlias);
            if (GetBool(result, "alias2")) toDisable.Add(request.UpstreamAlias);
            if (toDisable.Count == 0)
            {
                _log.Info("Red propia: RSC IPv4 ya estaba desactivado en " +
                          "downstream/upstream; nada que tocar.");
                return;
            }
            state.RscDisabledAliases = toDisable;
            SaveState(state);
            await SetRscAsync(toDisable, enabled: false).ConfigureAwait(false);
            _log.Info(
                "Red propia: RSC IPv4 desactivado en " +
                string.Join(", ", toDisable.Select(a => $"«{a}»")) +
                " durante la sesion (se restaura al parar) para que la " +
                "captura del driver no trunque segmentos coalescidos.");
        }
        // A-13: un fallo al persistir el estado NO es best-effort:
        // aborta el montaje (lo deshace SetupAsync).
        catch (Exception ex) when (ex is HotspotException hotspot
                                       && hotspot.Code
                                           != "OwnNetworkStateSaveFailed")
        {
            _log.Warn(
                $"Red propia: no se pudo desactivar RSC ({ex.Message}). Se " +
                "sigue igualmente; si las estadisticas NAT muestran muchos " +
                "descartes por trama truncada, desactivalo a mano con " +
                "«Disable-NetAdapterRsc -Name <adaptador> -IPv4» como " +
                "administrador.");
            state.RscDisabledAliases = new List<string>();
            SaveState(state);
        }
    }

    private async Task SetRscAsync(IReadOnlyList<string> aliases, bool enabled)
    {
        var env = new Dictionary<string, string>
        {
            ["OH_RSC_ENABLED"] = enabled ? "true" : "false",
            ["OH_ALIAS_1"] = aliases.Count > 0 ? aliases[0] : "",
            ["OH_ALIAS_2"] = aliases.Count > 1 ? aliases[1] : "",
        };
        string output = await RunPowerShellAsync(
            SetRscScript, env, TimeSpan.FromSeconds(45),
            enabled ? "restaurar RSC (Enable-NetAdapterRsc)"
                    : "desactivar RSC (Disable-NetAdapterRsc)",
            "OwnNetworkSetupFailed").ConfigureAwait(false);
        JsonObject result = ParseJsonObject(output, "OwnNetworkSetupFailed");
        var errors = AsArray(result["errors"])
            .Select(SafeText).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        if (errors.Count > 0)
            throw new HotspotException(
                "OwnNetworkSetupFailed",
                "RSC: " + string.Join("; ", errors));
    }

    private async Task SetForwardingAsync(
        string alias, int interfaceIndex, bool enabled, string role,
        bool tolerateMissing = false)
    {
        _log.Info(
            $"Red propia: forwarding IPv4 {(enabled ? "activado" : "desactivado")} " +
            $"en {role} «{alias}»...");
        string output = await RunPowerShellAsync(
            SetForwardingScript,
            InterfaceEnv(alias, interfaceIndex,
                         ("OH_FORWARDING", enabled ? "Enabled" : "Disabled")),
            TimeSpan.FromSeconds(45),
            $"ajustar el forwarding de «{alias}» (Set-NetIPInterface)",
            "WinNatSetupFailed").ConfigureAwait(false);
        JsonObject result = ParseJsonObject(output, "WinNatSetupFailed");
        if (!GetBool(result, "applied"))
        {
            string reason = GetText(result, "reason") ?? "motivo desconocido";
            if (tolerateMissing && reason == "notfound")
            {
                _log.Info(
                    $"Red propia: la interfaz «{alias}» ya no existe; su " +
                    "forwarding desapareció con ella.");
                return;
            }
            throw new HotspotException(
                "WinNatSetupFailed",
                $"No se pudo ajustar el forwarding de la interfaz «{alias}» " +
                $"({reason}).");
        }
    }

    // ------------------------------------------------------------------
    // Estado persistente y reconciliación
    // ------------------------------------------------------------------

    /// <summary>
    /// Estado minimo persistido ANTES de parar SharedAccess (A-13).
    /// El motor debe llamarlo justo antes de
    /// <c>SharedAccessService.Stop</c>: si el proceso muere entre la
    /// parada y el <see cref="SetupAsync"/> (que tarda una consulta
    /// PowerShell de hasta 45 s antes de su propio SaveState), la
    /// reconciliacion del siguiente arranque encuentra este estado y
    /// restaura SharedAccess en vez de dejarlo parado sin registro.
    /// <c>StoppedSharedAccess</c> se anota como intencion: si el
    /// proceso muere antes de pararlo de verdad, el deshacer intenta
    /// arrancarlo, lo cual es idempotente si ya estaba en marcha.
    /// LANZA HotspotException si no puede persistir (o si otro proceso
    /// Open Hotspot vivo ya es propietario de la red propia): en ese
    /// caso el llamante NO debe parar SharedAccess.
    /// </summary>
    public OwnNetworkState SavePendingSharedAccessStopState(
        IPAddress gateway, string natPrefix,
        string downstreamAlias, int downstreamInterfaceIndex,
        string upstreamAlias, int upstreamInterfaceIndex,
        OwnNetworkNatBackend backend, bool sharedAccessWasRunning)
    {
        AcquireOwnerMutexOrThrow();
        var state = new OwnNetworkState
        {
            StartedAt = DateTimeOffset.Now,
            ProcessId = Environment.ProcessId,
            NatPrefix = natPrefix,
            GatewayAddress = gateway.ToString(),
            DownstreamAlias = downstreamAlias,
            DownstreamInterfaceIndex = downstreamInterfaceIndex,
            UpstreamAlias = upstreamAlias,
            UpstreamInterfaceIndex = upstreamInterfaceIndex,
            // Retirar reglas que quiza aun no existen es idempotente;
            // anotarlas ya cubre una muerte a mitad de crearlas.
            FirewallRules = FirewallRuleNames.ToList(),
            SharedAccessWasRunning = sharedAccessWasRunning,
            StoppedSharedAccess = true,
            Backend = backend.ToString(),
        };
        try
        {
            SaveState(state);
        }
        catch
        {
            ReleaseOwnerMutex();
            throw;
        }
        _log.Info(
            "Red propia: estado minimo guardado antes de parar " +
            "SharedAccess; si el proceso muere ahora, la reconciliacion " +
            "lo restaurara.");
        return state;
    }

    /// <summary>
    /// Lee own-network-state.json (formato DPAPI de la fase 2:
    /// {"ProtectedState": blob}). Null si no existe. Si existe pero
    /// esta corrupto, sin autenticar, es un enlace o es demasiado
    /// grande, se pone en cuarentena (.bak-&lt;fecha&gt;) SIN procesarlo
    /// (A-12) y se devuelve null: un estado corrupto no debe impedir
    /// arrancar en cada intento ni dictar un deshacer. Un error
    /// transitorio de lectura (archivo bloqueado) no cuarentena: se
    /// avisa y se reintentara en la proxima reconciliacion. El estado
    /// devuelto va saneado (nulls y campos invalidos neutralizados).
    /// </summary>
    public OwnNetworkState? TryLoadState()
    {
        string path = AppPaths.OwnNetworkStatePath;
        string json;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return null;
            if (info.Length > 256 * 1024
                || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                QuarantineStateFile(
                    "es demasiado grande o un enlace/junction");
                return null;
            }
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException)
        {
            _log.Warn(
                $"No se pudo leer {path} ({ex.Message}). Si quedó un NAT " +
                "huérfano de una sesión anterior, revísalo con " +
                "«Get-NetNat» en PowerShell como administrador.");
            return null;
        }

        // Autenticado con DPAPI (A-05): el servicio SYSTEM no debe
        // ejecutar el deshacer que dicte un JSON plantado por otro
        // usuario. El formato antiguo en claro ya no se acepta.
        string? clear = null;
        try
        {
            if (JsonNode.Parse(json) is JsonObject root
                && root["ProtectedState"] is JsonValue blobValue
                && blobValue.TryGetValue<string>(out string? blob)
                && blob is not null
                && DpapiProtector.TryUnprotect(blob, out string? unprotected))
            {
                clear = unprotected;
            }
        }
        catch (JsonException)
        {
            clear = null;
        }
        if (clear is null)
        {
            QuarantineStateFile(
                "no esta autenticado con DPAPI (formato antiguo, " +
                "corrupto o archivo plantado)");
            return null;
        }

        OwnNetworkState? state;
        try
        {
            state = JsonSerializer.Deserialize<OwnNetworkState>(
                clear, StateJsonOptions);
        }
        catch (JsonException)
        {
            state = null;
        }
        if (state is null || !SanitizeState(state))
        {
            QuarantineStateFile("su contenido no es un estado valido");
            return null;
        }
        return state;
    }

    /// <summary>
    /// Sanea un estado deserializado (A-12): un JSON con
    /// "FirewallRules": null, "NatPrefix": null, etc. sobrescribe los
    /// inicializadores y antes causaba NullReferenceException en el
    /// deshacer. Neutraliza nulls, recorta listas/cadenas a tamanos
    /// razonables y valida IP/prefijo/backend/indices. Devuelve false
    /// solo si el estado es irrecuperable (version desconocida): el
    /// llamante lo cuarentena sin procesarlo.
    /// </summary>
    internal static bool SanitizeState(OwnNetworkState state)
    {
        if (state.Version != 1)
            return false;
        state.NatName = CleanText(state.NatName, 64);
        if (state.NatName.Length == 0)
            state.NatName = NatName;
        state.NatPrefix = CleanText(state.NatPrefix, 64);
        if (state.NatPrefix.Length > 0 && !IsValidNatPrefix(state.NatPrefix))
            state.NatPrefix = "";
        state.GatewayAddress = CleanText(state.GatewayAddress, 64);
        if (state.GatewayAddress.Length > 0
            && !IPAddress.TryParse(state.GatewayAddress, out _))
        {
            state.GatewayAddress = "";
            state.GatewayIpAddedByUs = false;
        }
        state.DownstreamAlias = CleanText(state.DownstreamAlias, 256);
        state.UpstreamAlias = CleanText(state.UpstreamAlias, 256);
        if (state.DownstreamInterfaceIndex < 0)
            state.DownstreamInterfaceIndex = 0;
        if (state.UpstreamInterfaceIndex < 0)
            state.UpstreamInterfaceIndex = 0;
        if (state.ProcessId < 0)
            state.ProcessId = 0;
        state.Backend = string.Equals(
            CleanText(state.Backend, 32), "DriverNat",
            StringComparison.OrdinalIgnoreCase)
            ? "DriverNat"
            : "WinNat";
        state.FirewallRules = CleanList(state.FirewallRules);
        state.RscDisabledAliases = CleanList(state.RscDisabledAliases);
        return true;
    }

    private static string CleanText(string? value, int maxLength)
    {
        string text = (value ?? "").Trim();
        return text.Length <= maxLength ? text : text[..maxLength];
    }

    private static List<string> CleanList(List<string>? values) =>
        (values ?? new List<string>())
            .Select(v => CleanText(v, 256))
            .Where(v => v.Length > 0)
            .Take(32)
            .ToList();

    private static bool IsValidNatPrefix(string prefix)
    {
        int slash = prefix.LastIndexOf('/');
        if (slash <= 0
            || !IPAddress.TryParse(prefix[..slash], out IPAddress? address)
            || address.AddressFamily
                != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(prefix[(slash + 1)..], out int length))
        {
            return false;
        }
        return length is >= 0 and <= 32;
    }

    /// <summary>
    /// Mueve el estado corrupto a own-network-state.json.bak-&lt;fecha&gt;
    /// sin procesarlo (A-12), para que no bloquee cada arranque y
    /// quede evidencia. Best-effort: si ni mover se puede, se avisa y
    /// el archivo queda (la proxima reconciliacion lo reintentara).
    /// </summary>
    private void QuarantineStateFile(string reason)
    {
        string path = AppPaths.OwnNetworkStatePath;
        string quarantinePath = path + ".bak-"
            + DateTime.Now.ToString("yyyyMMddHHmmss");
        try
        {
            if (File.Exists(quarantinePath))
            {
                quarantinePath += "-"
                    + Guid.NewGuid().ToString("N")[..8];
            }
            File.Move(path, quarantinePath);
            _log.Warn(
                $"own-network-state.json {reason}; se ha puesto en " +
                $"cuarentena como {Path.GetFileName(quarantinePath)} sin " +
                "procesarlo. Si quedo un NAT huerfano de una sesion " +
                "anterior, revisalo con «Get-NetNat» en PowerShell como " +
                "administrador.");
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException)
        {
            _log.Warn(
                $"own-network-state.json {reason} y no se pudo poner en " +
                $"cuarentena ({ex.Message}); no se procesa. Borralo a " +
                "mano si persiste.");
        }
    }

    /// <summary>
    /// Si queda estado de una sesión de red propia anterior (el servicio
    /// murió o el PC se reinició con el modo activo), deshace lo que
    /// conste: NAT nuestro, firewall, forwarding, IP gateway y
    /// SharedAccess. Llamar solo con el hotspot detenido. Devuelve los
    /// avisos del deshacer (vacío si no había nada o todo salió bien).
    /// A-12: si el PID del estado sigue vivo y es un proceso Open
    /// Hotspot, NO se reconcilia (seria deshacer la red de una sesion
    /// viva en modo directo al arrancar el servicio); igual si otro
    /// proceso retiene el mutex de propietario.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReconcileOrphanAsync()
    {
        OwnNetworkState? orphan = TryLoadState();
        if (orphan is null)
            return Array.Empty<string>();

        if (orphan.ProcessId == Environment.ProcessId)
        {
            _log.Warn(
                "Red propia: el estado en disco es de este mismo " +
                "proceso (sesion viva); no se reconcilia.");
            return Array.Empty<string>();
        }
        if (IsLiveOpenHotspotOwner(orphan))
        {
            string message =
                "Queda estado de red propia de un proceso Open Hotspot " +
                $"que sigue vivo (PID {orphan.ProcessId}); no se " +
                "deshace su red. Si ese proceso ya no deberia estar, " +
                "cierralo y reintenta.";
            _log.Warn("Red propia: " + message);
            return new[] { message };
        }

        // Propietario unico durante el deshacer: si otro proceso vivo
        // retiene el mutex, es su sesion; no tocar.
        if (!TryAcquireOwnerMutex())
        {
            string message =
                "Otro proceso Open Hotspot vivo es propietario de la " +
                "red propia (mutex retenido); no se reconcilia su " +
                "estado.";
            _log.Warn("Red propia: " + message);
            return new[] { message };
        }
        try
        {
            _log.Warn(
                $"Red propia: queda estado de una sesión anterior (desde " +
                $"{orphan.StartedAt:yyyy-MM-dd HH:mm}, NAT {orphan.NatPrefix}, " +
                $"downstream «{orphan.DownstreamAlias}»). Deshaciéndolo antes de " +
                "seguir para no dejar el PC actuando de router sin hotspot.");
            IReadOnlyList<string> warnings = await TeardownAsync(orphan)
                .ConfigureAwait(false);
            if (warnings.Count == 0)
                _log.Info("Red propia: sesión anterior deshecha por completo.");
            return warnings;
        }
        finally
        {
            // TeardownAsync ya suelta el mutex si todo salio bien;
            // esto cubre el deshacer parcial (el estado queda en
            // disco para la proxima reconciliacion, sin retener la
            // propiedad desde un proceso que no es el dueno original).
            ReleaseOwnerMutex();
        }
    }

    /// <summary>
    /// True si el PID del estado sigue vivo, su imagen es un
    /// ejecutable Open Hotspot y arranco antes de escribirse el
    /// estado (si arranco despues, es un PID reutilizado por otro
    /// proceso y el estado si es huerfano).
    /// </summary>
    private bool IsLiveOpenHotspotOwner(OwnNetworkState state)
    {
        if (state.ProcessId <= 0)
            return false;
        try
        {
            using Process process = Process.GetProcessById(state.ProcessId);
            if (process.HasExited)
                return false;
            string? imageName = null;
            try
            {
                imageName = Path.GetFileNameWithoutExtension(
                    process.MainModule?.FileName);
            }
            catch
            {
                // Sin permiso para leer la imagen (p. ej. servicio
                // SYSTEM desde la app sin elevar): vale el nombre.
            }
            imageName ??= process.ProcessName;
            bool isOpenHotspot =
                imageName.Equals("OpenHotspot", StringComparison.OrdinalIgnoreCase)
                || imageName.Equals(
                    "OpenHotspot.Service", StringComparison.OrdinalIgnoreCase)
                || imageName.Equals("ohctl", StringComparison.OrdinalIgnoreCase);
            if (!isOpenHotspot)
                return false;
            try
            {
                DateTimeOffset processStart = process.StartTime;
                // El dueno arranco antes de persistir el estado; un
                // margen amplio cubre relojes y la escritura inicial.
                if (processStart > state.StartedAt + TimeSpan.FromMinutes(5))
                    return false;
            }
            catch
            {
                // Sin hora de arranque legible: nombre + PID vivo
                // basta para no deshacer una sesion posiblemente viva.
            }
            return true;
        }
        catch (ArgumentException)
        {
            return false; // el PID ya no existe
        }
        catch (Exception ex)
        {
            _log.Warn(
                $"Red propia: no se pudo comprobar si el PID " +
                $"{state.ProcessId} del estado sigue vivo ({ex.Message}); " +
                "se trata como huerfano.");
            return false;
        }
    }

    // Mutex de propietario unico (A-12). En Windows, Global\ para que
    // servicio (sesion 0) y app (sesion interactiva) se excluyan; si
    // crear el global falla por privilegios, se degrada a Local\ y el
    // chequeo de PID sigue cubriendo el caso principal. Fuera de
    // Windows no hay sesion que proteger: no-op.
    private bool TryAcquireOwnerMutex()
    {
        if (!OperatingSystem.IsWindows())
            return true;
        lock (_ownerMutexGate)
        {
            if (_ownerMutexHeld)
                return true;
            using var acquired = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            bool result = false;
            var thread = new Thread(() =>
            {
                foreach (string name in new[]
                         {
                             @"Global\OpenHotspot.OwnNetworkOwner",
                             @"Local\OpenHotspot.OwnNetworkOwner",
                         })
                {
                    Mutex? mutex = null;
                    try
                    {
                        mutex = new Mutex(initiallyOwned: false, name);
                        bool got;
                        try
                        {
                            got = mutex.WaitOne(TimeSpan.Zero);
                        }
                        catch (AbandonedMutexException)
                        {
                            // El dueno anterior murio sin soltarlo: es
                            // nuestro (y su estado es huerfano de verdad).
                            got = true;
                        }
                        if (!got)
                        {
                            mutex.Dispose();
                            result = false;
                            acquired.Set();
                            return;
                        }
                        result = true;
                        acquired.Set();
                        release.Wait();
                        try { mutex.ReleaseMutex(); }
                        catch { /* best-effort */ }
                        mutex.Dispose();
                        return;
                    }
                    catch (Exception ex) when (
                        ex is UnauthorizedAccessException or IOException)
                    {
                        mutex?.Dispose();
                        _log.Warn(
                            "Red propia: no se pudo crear el mutex de " +
                            $"propietario {name} ({ex.Message}); se sigue " +
                            "apoyandose en el chequeo de PID.");
                    }
                }
                // Sin mutex disponible: degradacion segura, no bloquear
                // el arranque por ello; el chequeo de PID manda.
                result = true;
                acquired.Set();
            })
            {
                IsBackground = true,
                Name = "OpenHotspot.OwnNetworkOwner",
            };
            thread.Start();
            acquired.Wait();
            if (!result)
            {
                release.Dispose();
                return false;
            }
            _ownerMutexHeld = true;
            _ownerMutexThread = thread;
            _ownerMutexRelease = release;
            return true;
        }
    }

    private void AcquireOwnerMutexOrThrow()
    {
        if (!TryAcquireOwnerMutex())
        {
            throw new HotspotException(
                "OwnNetworkAlreadyOwned",
                "Otro proceso Open Hotspot vivo ya es propietario de la " +
                "red propia; no se monta una segunda sesion encima. " +
                "Cierra el otro proceso (app en modo directo o servicio) " +
                "y reintenta.");
        }
    }

    private void ReleaseOwnerMutex()
    {
        Thread? thread;
        ManualResetEventSlim? release;
        lock (_ownerMutexGate)
        {
            if (!_ownerMutexHeld)
                return;
            _ownerMutexHeld = false;
            thread = _ownerMutexThread;
            release = _ownerMutexRelease;
            _ownerMutexThread = null;
            _ownerMutexRelease = null;
        }
        release?.Set();
        // Esperar a que el hilo suelte de verdad: si no, un Setup
        // inmediato podria ver el mutex aun retenido por nosotros.
        thread?.Join(TimeSpan.FromSeconds(5));
        release?.Dispose();
    }

    /// <summary>
    /// Persiste el estado de forma atomica (temporal restringido +
    /// reemplazo, via RestrictedFileSecurity) y autenticado con DPAPI
    /// (formato fase 2, sin cambios). A-13: si no puede persistir,
    /// LANZA HotspotException "OwnNetworkStateSaveFailed" y el
    /// llamante aborta/deshace: seguir sin estado persistente dejaria
    /// NAT/SharedAccess sin forma automatica de restaurarse si el
    /// proceso muere.
    /// </summary>
    private void SaveState(OwnNetworkState state)
    {
        try
        {
            string json = JsonSerializer.Serialize(state, StateJsonOptions);
            if (!DpapiProtector.TryProtect(json, out string? blob)
                || blob is null)
            {
                throw new IOException(
                    "DPAPI no pudo autenticar own-network-state.json.");
            }
            string wrapped = new JsonObject
            {
                ["ProtectedState"] = blob,
            }.ToJsonString(StateJsonOptions);
            // Solo SYSTEM/Administradores: ni siquiera el propietario
            // necesita escribir el estado que SYSTEM deshara.
            RestrictedFileSecurity.WriteAllTextRestricted(
                AppPaths.OwnNetworkStatePath, wrapped, _log,
                grantCurrentUser: false);
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException)
        {
            _log.Error(
                "No se pudo guardar own-network-state.json; se aborta " +
                "para no dejar la red propia sin estado persistente.",
                ex);
            throw new HotspotException(
                "OwnNetworkStateSaveFailed",
                "No se pudo guardar el estado de la red propia en " +
                $"{AppPaths.OwnNetworkStatePath} ({ex.Message}). Sin " +
                "ese estado, un cuelgue dejaria el NAT puesto y " +
                "SharedAccess parado sin forma automatica de " +
                "restaurarlos, asi que no se sigue. Revisa permisos y " +
                "espacio en la carpeta de datos de Open Hotspot y " +
                "reintenta.",
                ex);
        }
    }

    private void DeleteStateFile()
    {
        try
        {
            if (File.Exists(AppPaths.OwnNetworkStatePath))
                File.Delete(AppPaths.OwnNetworkStatePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn(
                $"No se pudo borrar {AppPaths.OwnNetworkStatePath} ({ex.Message}); " +
                "la próxima reconciliación lo intentará deshacer de nuevo " +
                "(es idempotente).");
        }
    }

    // ------------------------------------------------------------------
    // Ejecutor PowerShell (scripts constantes, parámetros por entorno)
    // ------------------------------------------------------------------

    private async Task<string> RunPowerShellAsync(
        string script,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout,
        string operationDescription,
        string errorCode)
    {
        string powershellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellPath))
        {
            throw new HotspotException(
                "WinNatUnavailable",
                $"No se encontró PowerShell en {powershellPath}, y el modo red " +
                "propia lo necesita para hablar con WinNAT. El modo ICS no lo " +
                "necesita.");
        }

        string encoded = Convert.ToBase64String(
            Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = powershellPath,
            Arguments =
                "-NoProfile -NonInteractive -ExecutionPolicy Bypass " +
                $"-EncodedCommand {encoded}",
        };
        foreach ((string key, string value) in environment)
            startInfo.Environment[key] = value;

        // A-10/A-13: ProcessRunner da timeout efectivo con lecturas
        // concurrentes, Job Object kill-on-close (si el servicio
        // muere, PowerShell no queda huerfano aplicando cambios) y, al
        // vencer, mata el arbol y espera salida + tareas de lectura.
        ProcessRunResult result;
        try
        {
            result = await ProcessRunner.RunAsync(
                startInfo, timeout,
                warn: message => _log.Warn(message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw new HotspotException(
                errorCode,
                $"No se pudo ejecutar PowerShell para {operationDescription}: " +
                ex.Message,
                ex);
        }
        if (result.TimedOut)
        {
            throw new HotspotException(
                errorCode,
                $"PowerShell tardó más de {timeout.TotalSeconds:0} s en " +
                $"{operationDescription} y se ha detenido. Revisa el estado " +
                "con «Get-NetNat» en PowerShell como administrador antes de " +
                "reintentar.");
        }

        string stdout = result.Stdout;
        string stderr = result.Stderr;
        if (result.ExitCode != 0)
        {
            string detail = FirstMeaningfulLines(
                string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
            _log.Warn(
                $"PowerShell ({operationDescription}) salió con código " +
                $"{result.ExitCode}: {Truncate(detail, 1000)}");
            throw new HotspotException(
                errorCode,
                $"Falló {operationDescription}." +
                (detail.Length > 0 ? $" PowerShell dice: {Truncate(detail, 400)}" : "") +
                " Revisa el registro de Open Hotspot para el detalle.");
        }
        return stdout;
    }

    private static Dictionary<string, string> InterfaceEnv(
        string alias, int interfaceIndex, params (string Key, string Value)[] extra)
    {
        var env = new Dictionary<string, string>
        {
            ["OH_ALIAS"] = alias,
            ["OH_IFINDEX"] = interfaceIndex.ToString(),
        };
        foreach ((string key, string value) in extra)
            env[key] = value;
        return env;
    }

    private static JsonObject ParseJsonObject(string output, string errorCode)
    {
        // La última línea con forma de objeto JSON es nuestro resultado
        // (PowerShell podría imprimir avisos antes en casos raros).
        string? jsonLine = output
            .Split('\n')
            .Select(line => line.Trim())
            .LastOrDefault(line => line.StartsWith('{') && line.EndsWith('}'));
        if (jsonLine is null)
        {
            throw new HotspotException(
                errorCode,
                "PowerShell no devolvió el resultado esperado en JSON. " +
                $"Salida recibida: {Truncate(output.Trim(), 300)}");
        }
        try
        {
            return JsonNode.Parse(jsonLine) as JsonObject
                ?? throw new JsonException("no es un objeto");
        }
        catch (JsonException ex)
        {
            throw new HotspotException(
                errorCode,
                "No se pudo interpretar la respuesta de PowerShell: " + ex.Message,
                ex);
        }
    }

    private static IEnumerable<JsonNode?> AsArray(JsonNode? node)
    {
        // ConvertTo-Json de PowerShell 5.1 a veces desenvuelve arrays de
        // un elemento o representa el vacío como null: aceptar las tres
        // formas.
        return node switch
        {
            null => Array.Empty<JsonNode?>(),
            JsonArray array => array,
            _ => new[] { node },
        };
    }

    private static string? SafeText(JsonNode? node)
    {
        try
        {
            return node?.GetValue<string>();
        }
        catch
        {
            return node?.ToString();
        }
    }

    private static string? GetText(JsonObject obj, string name) =>
        SafeText(obj[name]);

    private static bool GetBool(JsonObject obj, string name)
    {
        try
        {
            return obj[name]?.GetValue<bool>() ?? false;
        }
        catch
        {
            return false;
        }
    }

    private static int GetInt(JsonObject obj, string name)
    {
        try
        {
            return obj[name]?.GetValue<int>() ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    private static string FirstMeaningfulLines(string text)
    {
        string[] lines = text
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0
                           && !line.StartsWith("At line:", StringComparison.OrdinalIgnoreCase)
                           && !line.StartsWith("+", StringComparison.Ordinal)
                           && !line.StartsWith("CategoryInfo", StringComparison.OrdinalIgnoreCase)
                           && !line.StartsWith("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase))
            .Take(3)
            .ToArray();
        return string.Join(" ", lines);
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength] + "…";

    // ------------------------------------------------------------------
    // Scripts constantes. Parámetros SOLO por variables de entorno OH_*.
    // Sin acentos en los textos que devuelve PowerShell, para que la
    // codificación de consola no los estropee.
    // ------------------------------------------------------------------

    private const string Preamble =
        "$ErrorActionPreference = 'Stop'; " +
        "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; ";

    private const string QueryScript = Preamble + """
        $result = [ordered]@{
          providerAvailable = $true; providerError = $null;
          nats = @(); defaultRoutes = @(); forwarding = [ordered]@{};
          gatewayIpOwners = @()
        }
        try {
          $nats = @(Get-NetNat)
          $result.nats = @($nats | ForEach-Object {
            [ordered]@{ name = [string]$_.Name;
                        prefix = [string]$_.InternalIPInterfaceAddressPrefix;
                        active = [bool]$_.Active } })
        } catch {
          $result.providerAvailable = $false
          $result.providerError = $_.Exception.Message
        }
        try {
          $routes = @(Get-NetRoute -DestinationPrefix '0.0.0.0/0' |
                      Sort-Object RouteMetric, InterfaceMetric)
          $result.defaultRoutes = @($routes | ForEach-Object {
            [ordered]@{ alias = [string]$_.InterfaceAlias;
                        ifIndex = [int]$_.InterfaceIndex;
                        nextHop = [string]$_.NextHop;
                        routeMetric = [int]$_.RouteMetric;
                        interfaceMetric = [int]$_.InterfaceMetric } })
        } catch { }
        foreach ($alias in @($env:OH_ALIAS_1, $env:OH_ALIAS_2)) {
          if ([string]::IsNullOrWhiteSpace($alias)) { continue }
          try {
            $escaped = [System.Management.Automation.WildcardPattern]::Escape($alias)
            $iface = Get-NetIPInterface -InterfaceAlias $escaped -AddressFamily IPv4
            $result.forwarding[$alias] = [string]$iface.Forwarding
          } catch { $result.forwarding[$alias] = $null }
        }
        if (-not [string]::IsNullOrWhiteSpace($env:OH_GATEWAY_IP)) {
          try {
            $owners = @(Get-NetIPAddress -IPAddress $env:OH_GATEWAY_IP -AddressFamily IPv4 -ErrorAction SilentlyContinue)
            $result.gatewayIpOwners = @($owners | ForEach-Object { [string]$_.InterfaceAlias })
          } catch { }
        }
        $result | ConvertTo-Json -Compress -Depth 5
        """;

    private const string CreateNatScript = Preamble + """
        $existing = @(Get-NetNat -Name $env:OH_NAT_NAME -ErrorAction SilentlyContinue)
        if ($existing.Count -gt 0) {
          [ordered]@{ created = $false;
                      prefix = [string]$existing[0].InternalIPInterfaceAddressPrefix } |
            ConvertTo-Json -Compress
          exit 0
        }
        New-NetNat -Name $env:OH_NAT_NAME -InternalIPInterfaceAddressPrefix $env:OH_NAT_PREFIX | Out-Null
        [ordered]@{ created = $true; prefix = $env:OH_NAT_PREFIX } | ConvertTo-Json -Compress
        """;

    private const string RemoveNatScript = Preamble + """
        try {
          $existing = @(Get-NetNat -Name $env:OH_NAT_NAME -ErrorAction SilentlyContinue)
          if ($existing.Count -eq 0) {
            [ordered]@{ removed = $false; error = $null } | ConvertTo-Json -Compress
            exit 0
          }
          Remove-NetNat -Name $env:OH_NAT_NAME -Confirm:$false
          [ordered]@{ removed = $true; error = $null } | ConvertTo-Json -Compress
        } catch {
          [ordered]@{ removed = $false; error = $_.Exception.Message } | ConvertTo-Json -Compress
        }
        """;

    private const string AddGatewayIpScript = Preamble + """
        $owners = @(Get-NetIPAddress -IPAddress $env:OH_GATEWAY_IP -AddressFamily IPv4 -ErrorAction SilentlyContinue)
        foreach ($owner in $owners) {
          if ($owner.InterfaceAlias -ne $env:OH_ALIAS) {
            throw "La IP $($env:OH_GATEWAY_IP) ya esta asignada al adaptador '$($owner.InterfaceAlias)'."
          }
        }
        $alias = [System.Management.Automation.WildcardPattern]::Escape($env:OH_ALIAS)
        if ($owners.Count -gt 0) {
          if ([int]$owners[0].PrefixLength -ne 24) {
            Set-NetIPAddress -InterfaceAlias $alias -IPAddress $env:OH_GATEWAY_IP -PrefixLength 24 | Out-Null
          }
          [ordered]@{ existed = $true } | ConvertTo-Json -Compress
          exit 0
        }
        $ifIndex = 0
        [void][int]::TryParse($env:OH_IFINDEX, [ref]$ifIndex)
        if ($ifIndex -gt 0) {
          New-NetIPAddress -InterfaceIndex $ifIndex -IPAddress $env:OH_GATEWAY_IP -PrefixLength 24 | Out-Null
        } else {
          New-NetIPAddress -InterfaceAlias $alias -IPAddress $env:OH_GATEWAY_IP -PrefixLength 24 | Out-Null
        }
        [ordered]@{ existed = $false } | ConvertTo-Json -Compress
        """;

    private const string RemoveGatewayIpScript = Preamble + """
        $owners = @(Get-NetIPAddress -IPAddress $env:OH_GATEWAY_IP -AddressFamily IPv4 -ErrorAction SilentlyContinue |
                    Where-Object { $_.InterfaceAlias -eq $env:OH_ALIAS })
        $alias = [System.Management.Automation.WildcardPattern]::Escape($env:OH_ALIAS)
        foreach ($owner in $owners) {
          Remove-NetIPAddress -InterfaceAlias $alias -IPAddress $env:OH_GATEWAY_IP -Confirm:$false
        }
        [ordered]@{ removed = ($owners.Count -gt 0) } | ConvertTo-Json -Compress
        """;

    private const string SetForwardingScript = Preamble + """
        try {
          $ifIndex = 0
          [void][int]::TryParse($env:OH_IFINDEX, [ref]$ifIndex)
          if ($ifIndex -gt 0) {
            Set-NetIPInterface -InterfaceIndex $ifIndex -AddressFamily IPv4 -Forwarding $env:OH_FORWARDING | Out-Null
          } else {
            $alias = [System.Management.Automation.WildcardPattern]::Escape($env:OH_ALIAS)
            Set-NetIPInterface -InterfaceAlias $alias -AddressFamily IPv4 -Forwarding $env:OH_FORWARDING | Out-Null
          }
          [ordered]@{ applied = $true; reason = $null } | ConvertTo-Json -Compress
        } catch {
          $msg = $_.Exception.Message
          if ($msg -match 'No MSFT_NetIPInterface objects found|not found|no se encontr') {
            [ordered]@{ applied = $false; reason = 'notfound' } | ConvertTo-Json -Compress
          } else { throw }
        }
        """;

    private const string EnsureFirewallScript = Preamble + """
        $rules = @(
          @{ Name = 'OpenHotspot-DHCP';    Display = 'Open Hotspot DHCP (red propia)';
             Protocol = 'UDP'; Port = 67; Remote = 'Any' },
          @{ Name = 'OpenHotspot-DNS-UDP'; Display = 'Open Hotspot DNS UDP (red propia)';
             Protocol = 'UDP'; Port = 53; Remote = $env:OH_SUBNET },
          @{ Name = 'OpenHotspot-DNS-TCP'; Display = 'Open Hotspot DNS TCP (red propia)';
             Protocol = 'TCP'; Port = 53; Remote = $env:OH_SUBNET },
          @{ Name = 'OpenHotspot-UPnP-SSDP'; Display = 'Open Hotspot UPnP SSDP (red propia)';
             Protocol = 'UDP'; Port = 1900; Remote = $env:OH_SUBNET },
          @{ Name = 'OpenHotspot-UPnP-HTTP'; Display = 'Open Hotspot UPnP HTTP (red propia)';
             Protocol = 'TCP'; Port = 5000; Remote = $env:OH_SUBNET }
        )
        foreach ($rule in $rules) {
          $existing = @(Get-NetFirewallRule -Name $rule.Name -ErrorAction SilentlyContinue)
          if ($existing.Count -gt 0) { Remove-NetFirewallRule -Name $rule.Name }
          New-NetFirewallRule -Name $rule.Name -DisplayName $rule.Display `
            -Description 'Regla temporal de Open Hotspot en modo red propia; se borra al detener el hotspot.' `
            -Direction Inbound -Action Allow -Protocol $rule.Protocol `
            -LocalPort $rule.Port -RemoteAddress $rule.Remote `
            -InterfaceAlias ([System.Management.Automation.WildcardPattern]::Escape($env:OH_ALIAS)) -Profile Any -Enabled True | Out-Null
        }
        [ordered]@{ created = @($rules | ForEach-Object { $_.Name }) } | ConvertTo-Json -Compress
        """;


    private const string QueryRscScript = Preamble + """
        $result = [ordered]@{ alias1 = $false; alias2 = $false }
        foreach ($pair in @(@('alias1', $env:OH_ALIAS_1), @('alias2', $env:OH_ALIAS_2))) {
          if ([string]::IsNullOrWhiteSpace($pair[1])) { continue }
          try {
            $escaped = [System.Management.Automation.WildcardPattern]::Escape($pair[1])
            $rsc = Get-NetAdapterRsc -Name $escaped -ErrorAction Stop
            $result[$pair[0]] = [bool]$rsc.IPv4Enabled
          } catch { $result[$pair[0]] = $false }
        }
        $result | ConvertTo-Json -Compress
        """;

    private const string SetRscScript = Preamble + """
        $errors = @()
        foreach ($alias in @($env:OH_ALIAS_1, $env:OH_ALIAS_2)) {
          if ([string]::IsNullOrWhiteSpace($alias)) { continue }
          try {
            $escaped = [System.Management.Automation.WildcardPattern]::Escape($alias)
            if ($env:OH_RSC_ENABLED -eq 'true') {
              Enable-NetAdapterRsc -Name $escaped -IPv4 -ErrorAction Stop | Out-Null
            } else {
              Disable-NetAdapterRsc -Name $escaped -IPv4 -ErrorAction Stop | Out-Null
            }
          } catch { $errors += ($alias + ': ' + $_.Exception.Message) }
        }
        [ordered]@{ errors = @($errors) } | ConvertTo-Json -Compress
        """;

    private const string RemoveFirewallScript = Preamble + """
        foreach ($name in @('OpenHotspot-DHCP', 'OpenHotspot-DNS-UDP', 'OpenHotspot-DNS-TCP', 'OpenHotspot-UPnP-SSDP', 'OpenHotspot-UPnP-HTTP')) {
          $existing = @(Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue)
          if ($existing.Count -gt 0) { Remove-NetFirewallRule -Name $name }
        }
        [ordered]@{ removed = $true } | ConvertTo-Json -Compress
        """;
}

/// <summary>
/// Plan resuelto de la red propia a partir de los ajustes validados:
/// gateway/prefijo, pool DHCP efectivo, reservas y DNS upstream efectivos
/// (con el porqué, para registrarlo). Lo usan el motor y el diagnóstico.
/// </summary>
internal sealed record OwnNetworkPlan(
    IPAddress Gateway,
    string SubnetPrefix,
    IPAddress PoolStart,
    IPAddress PoolEnd,
    IReadOnlyDictionary<string, IPAddress> Reservations,
    IReadOnlyList<IPAddress> DnsUpstreams,
    string DnsUpstreamSource)
{
    /// <summary>
    /// Resuelve el plan. <paramref name="upstreamDnsServers"/> son los DNS
    /// IPv4 de la conexión upstream detectada (para el modo automático).
    /// Asume ajustes normalizados y validados; aun así, ante un valor
    /// imposible lanza HotspotException "InvalidOwnNetworkSettings".
    /// </summary>
    public static OwnNetworkPlan Resolve(
        HotspotSettings settings,
        IReadOnlyList<IPAddress>? upstreamDnsServers = null)
    {
        HotspotValidation.NormalizeOwnNetwork(settings);
        if (HotspotValidation.ValidateOwnNetwork(settings) is { } error)
            throw new HotspotException("InvalidOwnNetworkSettings", error);

        IPAddress gateway = IPAddress.Parse(settings.OwnNetworkGatewayAddress);
        byte[] g = gateway.GetAddressBytes();

        IPAddress poolStart;
        IPAddress poolEnd;
        if (settings.DhcpPoolStart is not null && settings.DhcpPoolEnd is not null)
        {
            poolStart = IPAddress.Parse(settings.DhcpPoolStart);
            poolEnd = IPAddress.Parse(settings.DhcpPoolEnd);
        }
        else
        {
            // Automático .100–.200, recortado si la gateway cae dentro.
            int start = 100;
            int end = 200;
            if (g[3] >= start && g[3] <= end)
            {
                if (g[3] < end)
                    start = g[3] + 1;
                else
                    end = g[3] - 1;
            }
            poolStart = new IPAddress(new[] { g[0], g[1], g[2], (byte)start });
            poolEnd = new IPAddress(new[] { g[0], g[1], g[2], (byte)end });
        }

        var reservations = settings.DhcpReservations.ToDictionary(
            r => r.MacAddress,
            r => IPAddress.Parse(r.IpAddress),
            StringComparer.OrdinalIgnoreCase);

        (IReadOnlyList<IPAddress> dnsUpstreams, string dnsSource) =
            HotspotValidation.ResolveDnsUpstreams(
                settings, upstreamDnsServers, gateway);

        return new OwnNetworkPlan(
            gateway,
            HotspotValidation.SubnetPrefix(gateway),
            poolStart,
            poolEnd,
            reservations,
            dnsUpstreams,
            dnsSource);
    }
}

/// <summary>
/// Sonda de puertos para la red propia: ¿quién escucha ya en UDP 67
/// (DHCP) y UDP/TCP 53 (DNS)? El DHCP propio ata 0.0.0.0:67 en exclusiva,
/// así que cualquier escucha en 67 choca; el DNS ata la IP gateway, así
/// que solo choca una escucha en 0.0.0.0 o en la propia gateway.
/// </summary>
internal static class OwnNetworkPortProbe
{
    /// <summary>Conflictos encontrados, en español; vacío = puertos libres.</summary>
    public static IReadOnlyList<string> FindConflicts(IPAddress gateway)
    {
        var conflicts = new List<string>();
        try
        {
            IPGlobalProperties properties = IPGlobalProperties.GetIPGlobalProperties();
            foreach (IPEndPoint endpoint in properties.GetActiveUdpListeners())
            {
                if (endpoint.Port == 67)
                    conflicts.Add($"UDP 67 (DHCP) ya está en escucha en {endpoint.Address}");
                else if (endpoint.Port == 53 && ConflictsWithGateway(endpoint.Address, gateway))
                    conflicts.Add($"UDP 53 (DNS) ya está en escucha en {endpoint.Address}");
            }
            foreach (IPEndPoint endpoint in properties.GetActiveTcpListeners())
            {
                if (endpoint.Port == 53 && ConflictsWithGateway(endpoint.Address, gateway))
                    conflicts.Add($"TCP 53 (DNS) ya está en escucha en {endpoint.Address}");
            }
        }
        catch
        {
            // Si la sonda falla, el bind real de DHCP/DNS dirá la verdad
            // con su propio error; no bloquear por la sonda.
        }
        return conflicts.Distinct().ToList();
    }

    private static bool ConflictsWithGateway(IPAddress listen, IPAddress gateway) =>
        listen.Equals(IPAddress.Any) || listen.Equals(gateway);
}

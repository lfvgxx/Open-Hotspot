// Persistencia de ajustes en %ProgramData%\OpenHotspot\settings.json.
//
// Fase 2: la clave Wi-Fi ya NO se guarda en claro. Formato en disco:
//   {
//     "Ssid": "...",
//     "PasswordProtected": "<base64 DPAPI ámbito máquina>",
//     "UpstreamConnectionName": "...",
//     "AutoStartHotspot": false,
//     "AutoStartOnServiceStart": false,
//     "NetworkMode": "Ics", ... (red propia, campos aditivos)
//   }
// Ver DpapiProtector para el porqué del ámbito máquina (servicio LocalSystem
// + app de usuario) y RestrictedFileSecurity para la ACL del archivo
// (SYSTEM + Administradores + usuario creador), que es la otra mitad de la
// defensa frente a otros usuarios locales.
//
// Migración transparente desde la fase 1: si el JSON trae "Password" en
// claro (formato MVP), Load lo acepta y reescribe el archivo ya protegido
// con DPAPI (best-effort: si no puede reescribir, devuelve la clave igual y
// el próximo Save lo migra).
//
// Si DPAPI falla al guardar: FAIL-CLOSED (auditoria 2026-12-28, M-01).
// Ya no se guarda la clave en claro como "plain-fallback": Save lanza un
// error accionable y settings.json queda como estaba. Un settings.json
// antiguo con clave en claro se sigue aceptando al cargar y se migra a
// DPAPI en cuanto este vuelve a funcionar.
//  - Al cargar: si "PasswordProtected" existe pero no se puede descifrar
//    (archivo copiado de otro PC, blob corrupto), se genera una clave nueva,
//    se avisa en el log y se intenta guardar. El SSID y el resto de ajustes
//    se conservan; solo cambia la clave, visible en la app/QR.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenHotspot.Core;

public static class SettingsStore
{
    /// <summary>Tamano maximo aceptado de settings.json al cargar.</summary>
    internal const int MaxSettingsBytes = 256 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>Ruta completa de settings.json (%ProgramData%\OpenHotspot).</summary>
    public static string SettingsPath => AppPaths.SettingsPath;

    /// <summary>
    /// Carga los ajustes. Si el archivo no existe o está corrupto, devuelve
    /// los valores por defecto. Si la contraseña está vacía (o el blob DPAPI
    /// ya no se puede descifrar), genera una nueva y la guarda, para que
    /// siempre haya una clave que mostrar. Migra en silencio el formato en
    /// claro de la fase 1 a DPAPI.
    /// </summary>
    public static HotspotSettings Load() => Load(SettingsPath, new HotspotLogger());

    internal static HotspotSettings Load(string path, HotspotLogger log)
    {
        var settings = new HotspotSettings();
        bool needsMigrationSave = false;
        bool protectedBlobUnreadable = false;
        bool existingFileUnreadable = false;

        try
        {
            JsonObject? root = null;
            if (File.Exists(path))
            {
                var info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // Junction/symlink plantado: no se lee ni se copia a
                    // traves de el (podria apuntar fuera de la carpeta).
                    existingFileUnreadable = true;
                    log.Warn(
                        "settings.json es un enlace/junction y no se ha " +
                        "leido; se usan valores por defecto en memoria. " +
                        "Quita el enlace y deja un archivo real.");
                }
                else if (info.Length > MaxSettingsBytes)
                {
                    existingFileUnreadable = true;
                    log.Warn(
                        $"settings.json ocupa {info.Length} bytes y supera " +
                        $"el maximo de {MaxSettingsBytes}; no se lee (un " +
                        "archivo gigante plantado no debe agotar memoria) " +
                        "y queda intacto.");
                    BackupUnreadable(path, log);
                }
                // Una sola lectura/parseo: antes se leia dos veces y
                // un cambio entre lecturas podia mezclar estados.
                else if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject parsed)
                {
                    root = parsed;
                }
                else
                {
                    // JSON válido pero no un objeto: tratarlo como
                    // corrupto, no como "sin ajustes".
                    existingFileUnreadable = true;
                    log.Warn(
                        "settings.json no contiene un objeto JSON; se usan " +
                        "valores por defecto en memoria y NO se sobrescribe " +
                        "el archivo.");
                    BackupUnreadable(path, log);
                }
            }
            if (root is not null)
            {
                settings.Ssid = GetString(root, "Ssid") ?? settings.Ssid;
                settings.UpstreamConnectionName =
                    GetString(root, "UpstreamConnectionName");
                settings.AutoStartHotspot = GetBool(root, "AutoStartHotspot");
                settings.AutoStartOnServiceStart =
                    GetBool(root, "AutoStartOnServiceStart");
                LoadOwnNetwork(root, settings);

                string? protectedBlob = GetString(root, "PasswordProtected");
                string? plainPassword = GetString(root, "Password");

                if (!string.IsNullOrEmpty(protectedBlob))
                {
                    if (DpapiProtector.TryUnprotect(protectedBlob, out string? clear)
                        && clear is not null)
                    {
                        settings.Password = clear;
                    }
                    else
                    {
                        // Blob de otra máquina o corrupto: no hay forma de
                        // recuperar esa clave; se generará una nueva abajo.
                        protectedBlobUnreadable = true;
                        log.Warn(
                            "La clave Wi-Fi guardada no se pudo descifrar con DPAPI " +
                            "(¿settings.json copiado de otro PC?). Se generará una " +
                            "clave nueva; revísala en la app antes de conectar " +
                            "dispositivos.");
                    }
                }
                else if (!string.IsNullOrEmpty(plainPassword))
                {
                    // Formato fase 1 (o fallback en claro): aceptar y migrar.
                    settings.Password = plainPassword;
                    needsMigrationSave = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            // Archivo ilegible o corrupto (bloqueo transitorio del
            // antivirus, apagón a mitad de escritura...): arrancar con
            // valores por defecto en memoria, pero NO sobrescribir el
            // archivo al cargar: antes, la clave vacía generaba una
            // nueva y el guardado de migración pisaba settings.json
            // con defaults, perdiendo SSID/modo/reservas sin copia.
            // Se deja una copia .bak con fecha para poder recuperarlo
            // a mano; un Save explícito posterior sí lo reescribe.
            settings = new HotspotSettings();
            existingFileUnreadable = true;
            log.Warn(
                $"No se pudo leer settings.json ({ex.Message}); se usan " +
                "valores por defecto en memoria y el archivo queda " +
                "intacto.");
            BackupUnreadable(path, log);
        }

        if (string.IsNullOrWhiteSpace(settings.Ssid))
            settings.Ssid = "OpenHotspot";
        settings.Password ??= "";

        if (settings.Password.Length == 0)
        {
            settings.Password = PasswordGenerator.Generate();
            needsMigrationSave = true;
            if (protectedBlobUnreadable)
            {
                log.Warn(
                    "Se ha generado una clave Wi-Fi nueva porque la anterior " +
                    "no era descifrable en esta máquina.");
            }
        }

        if (needsMigrationSave && !existingFileUnreadable)
        {
            try
            {
                Save(settings, path, log);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin permiso de escritura (p. ej. la carpeta la creó un
                // administrador y ahora corre un usuario normal, o la ACL
                // restrictiva es de otro usuario): se devuelven los ajustes
                // igualmente; la migración ocurrirá en el próximo Save con
                // permiso (servicio o app elevada). Save() explícito sí lanza.
                log.Warn(
                    "No se pudo reescribir settings.json al cargar (migración " +
                    $"DPAPI o clave nueva): {ex.Message}");
            }
        }

        return settings;
    }

    private static void BackupUnreadable(string path, HotspotLogger log)
    {
        try
        {
            if (!File.Exists(path))
                return;
            string backup = path + ".bak-" +
                DateTime.Now.ToString("yyyyMMdd-HHmmss");
            // Con DACL restrictiva y poda a las 3 ultimas (M-01): la
            // copia puede llevar la clave y no debe quedar legible por
            // cualquier usuario local ni acumularse sin limite.
            RestrictedFileSecurity.CopyRestricted(path, backup, log);
            log.Warn($"Copia del settings.json ilegible en {backup}.");
        }
        catch
        {
            // La copia es best-effort; lo importante es no pisarlo.
        }
    }

    /// <summary>
    /// Guarda los ajustes creando la carpeta si hace falta, con la clave
    /// protegida con DPAPI y ACL restrictiva. Lanza
    /// IOException/UnauthorizedAccessException si no puede escribir.
    /// </summary>
    public static void Save(HotspotSettings settings) =>
        Save(settings, SettingsPath, new HotspotLogger());

    internal static void Save(HotspotSettings settings, string path, HotspotLogger log)
    {
        ArgumentNullException.ThrowIfNull(settings);

        HotspotValidation.NormalizeOwnNetwork(settings);
        var root = new JsonObject
        {
            ["Ssid"] = settings.Ssid,
            ["UpstreamConnectionName"] = settings.UpstreamConnectionName,
            ["AutoStartHotspot"] = settings.AutoStartHotspot,
            ["AutoStartOnServiceStart"] = settings.AutoStartOnServiceStart,
            // Red propia (aditivo: un lector antiguo ignora estos campos y
            // un settings.json antiguo carga con los valores por defecto).
            ["NetworkMode"] = settings.NetworkMode.ToString(),
            ["OwnNetworkGatewayAddress"] = settings.OwnNetworkGatewayAddress,
            ["DhcpPoolStart"] = settings.DhcpPoolStart,
            ["DhcpPoolEnd"] = settings.DhcpPoolEnd,
            ["DhcpReservations"] = new JsonArray(settings.DhcpReservations
                .Select(r => (JsonNode)new JsonObject
                {
                    ["MacAddress"] = r.MacAddress,
                    ["IpAddress"] = r.IpAddress,
                    ["Name"] = r.Name,
                })
                .ToArray()),
            ["DnsUpstreamAuto"] = settings.DnsUpstreamAuto,
            ["DnsUpstreamServers"] = new JsonArray(settings.DnsUpstreamServers
                .Select(server => (JsonNode)JsonValue.Create(server))
                .ToArray()),
            ["DnsBlockingEnabled"] = settings.DnsBlockingEnabled,
            ["DnsBlockResponse"] = settings.DnsBlockResponse.ToString(),
            ["DnsBlocklistPath"] = settings.DnsBlocklistPath,
            ["LocalDomain"] = settings.LocalDomain,
            ["UpnpEnabled"] = settings.UpnpEnabled,
        };

        string password = settings.Password ?? "";
        if (password.Length > 0
            && DpapiProtector.TryProtect(password, out string? blob)
            && blob is not null)
        {
            root["PasswordProtected"] = blob;
        }
        else if (password.Length > 0)
        {
            // Fail-closed (M-01): sin DPAPI no se persiste la clave en
            // claro. El archivo anterior queda intacto.
            throw new IOException(
                "DPAPI no pudo proteger la clave Wi-Fi, asi que los " +
                "ajustes NO se han guardado (antes se guardaba la clave " +
                "en claro; ya no). Revisa el estado de Windows " +
                "(servicio de proteccion de datos) y vuelve a intentarlo.");
        }

        string json = root.ToJsonString(JsonOptions);
        RestrictedFileSecurity.WriteAllTextRestricted(path, json, log);
    }

    /// <summary>
    /// Campos de la red propia. Todos opcionales en disco: si faltan o
    /// tienen un tipo inesperado quedan los valores por defecto (modo ICS).
    /// Un valor semánticamente inválido (p. ej. pool fuera de subred) se
    /// conserva tal cual; lo rechazará la validación al guardar/arrancar
    /// con un mensaje accionable, no la carga.
    /// </summary>
    private static void LoadOwnNetwork(JsonObject root, HotspotSettings settings)
    {
        if (TryParseNamedEnum(GetString(root, "NetworkMode"),
                out NetworkMode mode))
        {
            settings.NetworkMode = mode;
        }
        settings.OwnNetworkGatewayAddress =
            GetString(root, "OwnNetworkGatewayAddress")
            ?? settings.OwnNetworkGatewayAddress;
        settings.DhcpPoolStart = GetString(root, "DhcpPoolStart");
        settings.DhcpPoolEnd = GetString(root, "DhcpPoolEnd");
        settings.DnsUpstreamAuto = GetBool(root, "DnsUpstreamAuto", defaultValue: true);
        settings.DnsBlockingEnabled =
            GetBool(root, "DnsBlockingEnabled", defaultValue: true);
        if (TryParseNamedEnum(GetString(root, "DnsBlockResponse"),
                out DnsBlockResponseMode blockResponse))
        {
            settings.DnsBlockResponse = blockResponse;
        }
        settings.DnsBlocklistPath = GetString(root, "DnsBlocklistPath");
        // LocalDomain: ausente = defecto (home.arpa); presente y null o
        // vacío = sin dominio local a propósito.
        if (root.ContainsKey("LocalDomain"))
            settings.LocalDomain = GetString(root, "LocalDomain");
        // Interruptor UPnP: ausente (settings.json anterior) = activado.
        settings.UpnpEnabled = GetBool(root, "UpnpEnabled", defaultValue: true);

        if (root["DnsUpstreamServers"] is JsonArray servers)
        {
            settings.DnsUpstreamServers = servers
                .Select(node => SafeString(node))
                .Where(server => !string.IsNullOrWhiteSpace(server))
                .Cast<string>()
                .ToList();
        }

        if (root["DhcpReservations"] is JsonArray reservations)
        {
            settings.DhcpReservations = reservations
                .OfType<JsonObject>()
                .Select(item => new DhcpReservationSetting
                {
                    MacAddress = GetString(item, "MacAddress") ?? "",
                    IpAddress = GetString(item, "IpAddress") ?? "",
                    Name = GetString(item, "Name"),
                })
                .Where(r => r.MacAddress.Length > 0 || r.IpAddress.Length > 0)
                .ToList();
        }

        HotspotValidation.NormalizeOwnNetwork(settings);
    }

    /// <summary>
    /// Enum solo por nombre: Enum.TryParse acepta "999" como valor
    /// numérico inexistente y eso dejaba un modo imposible cargado.
    /// </summary>
    private static bool TryParseNamedEnum<TEnum>(
        string? text, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (string name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(name, text.Trim(),
                    StringComparison.OrdinalIgnoreCase))
            {
                value = Enum.Parse<TEnum>(name);
                return true;
            }
        }
        return false;
    }

    private static string? SafeString(JsonNode? node)
    {
        try
        {
            return node?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private static string? GetString(JsonObject root, string name)
    {
        try
        {
            return root[name]?.GetValue<string>();
        }
        catch
        {
            return null;
        }
    }

    private static bool GetBool(
        JsonObject root, string name, bool defaultValue = false)
    {
        try
        {
            return root[name]?.GetValue<bool>() ?? defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }
}

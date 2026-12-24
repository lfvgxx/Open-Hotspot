// Persistencia de ajustes en %ProgramData%\OpenHotspot\settings.json.
//
// Fase 2: la clave Wi-Fi ya NO se guarda en claro. Formato en disco:
//   {
//     "Ssid": "...",
//     "PasswordProtected": "<base64 DPAPI ámbito máquina>",
//     "UpstreamConnectionName": "...",
//     "AutoStartHotspot": false,
//     "AutoStartOnServiceStart": false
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
// Fallbacks documentados si DPAPI falla:
//  - Al guardar: si CryptProtectData falla, se guarda la clave en claro con
//    el campo "PasswordStorage": "plain-fallback" y un aviso en el log (sin
//    la clave). Es preferible a perder los ajustes; la ACL restrictiva sigue
//    aplicada. En cuanto DPAPI vuelva a funcionar, el siguiente Load/Save
//    lo migra a protegido.
//  - Al cargar: si "PasswordProtected" existe pero no se puede descifrar
//    (archivo copiado de otro PC, blob corrupto), se genera una clave nueva,
//    se avisa en el log y se intenta guardar. El SSID y el resto de ajustes
//    se conservan; solo cambia la clave, visible en la app/QR.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenHotspot.Core;

public static class SettingsStore
{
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

        try
        {
            if (File.Exists(path)
                && JsonNode.Parse(File.ReadAllText(path)) is JsonObject root)
            {
                settings.Ssid = GetString(root, "Ssid") ?? settings.Ssid;
                settings.UpstreamConnectionName =
                    GetString(root, "UpstreamConnectionName");
                settings.AutoStartHotspot = GetBool(root, "AutoStartHotspot");
                settings.AutoStartOnServiceStart =
                    GetBool(root, "AutoStartOnServiceStart");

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
            // Archivo ilegible o corrupto: mejor arrancar con valores por
            // defecto que impedir abrir la app. El próximo Save lo reescribe.
            settings = new HotspotSettings();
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

        if (needsMigrationSave)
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

        var root = new JsonObject
        {
            ["Ssid"] = settings.Ssid,
            ["UpstreamConnectionName"] = settings.UpstreamConnectionName,
            ["AutoStartHotspot"] = settings.AutoStartHotspot,
            ["AutoStartOnServiceStart"] = settings.AutoStartOnServiceStart,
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
            // Fallback documentado: DPAPI no disponible. En claro pero
            // marcado y con ACL restrictiva; se migra solo al recuperarse.
            root["Password"] = password;
            root["PasswordStorage"] = "plain-fallback";
            log.Warn(
                "DPAPI no pudo proteger la clave Wi-Fi; se guarda en claro en " +
                "settings.json (marcado como plain-fallback, con ACL " +
                "restrictiva). Revisa el estado de Windows si esto se repite.");
        }

        string json = root.ToJsonString(JsonOptions);
        RestrictedFileSecurity.WriteAllTextRestricted(path, json, log);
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

    private static bool GetBool(JsonObject root, string name)
    {
        try
        {
            return root[name]?.GetValue<bool>() ?? false;
        }
        catch
        {
            return false;
        }
    }
}

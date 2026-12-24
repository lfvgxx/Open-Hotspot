// Preferencias de interfaz de la app (fase 2, bloque 2): tema, QR visible
// y mostrar historial de clientes.
//
// Dónde viven y por qué: en %AppData%\OpenHotspot\app-preferences.json,
// NO en HotspotSettings. Los ajustes del hotspot (settings.json en
// %ProgramData%) son el contrato compartido con el servicio: ámbito
// máquina, clave con DPAPI, ACL restrictiva y saveSettings rechaza cambios
// de SSID/clave/upstream con el hotspot activo. El tema es una preferencia
// por usuario y de solo interfaz: debe poder cambiarse en cualquier
// momento, sin administrador, sin pasar por el servicio y sin afectar a
// otros usuarios del PC. %AppData% cumple todo eso y, como la elevación
// UAC conserva el perfil del usuario, el modo directo elevado y el modo
// servicio comparten las mismas preferencias.

using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenHotspot.App;

/// <summary>Tema de la interfaz elegido por el usuario.</summary>
internal enum AppTheme
{
    /// <summary>Seguir el tema de aplicaciones de Windows.</summary>
    Sistema,

    Claro,
    Oscuro,
}

/// <summary>
/// Preferencias de UI persistentes. Cargar nunca lanza: si el archivo no
/// existe o está corrupto se usan los valores por defecto. Guardar es
/// best-effort (un fallo de escritura no debe tumbar la app).
/// </summary>
internal sealed class AppPreferences
{
    public AppTheme Theme { get; set; } = AppTheme.Sistema;

    /// <summary>Si el código QR de unión se muestra (true por defecto).</summary>
    public bool QrVisible { get; set; } = true;

    /// <summary>Si la lista de clientes incluye el historial completo.</summary>
    public bool ShowClientHistory { get; set; } = true;

    private static string PreferencesPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "OpenHotspot", "app-preferences.json");

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions { WriteIndented = true };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    public static AppPreferences Load()
    {
        try
        {
            if (File.Exists(PreferencesPath))
            {
                var loaded = JsonSerializer.Deserialize<AppPreferences>(
                    File.ReadAllText(PreferencesPath), JsonOptions);
                if (loaded is not null)
                    return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or JsonException)
        {
            // Preferencias ilegibles: valores por defecto y a seguir.
        }
        return new AppPreferences();
    }

    public void Save()
    {
        try
        {
            string directory = Path.GetDirectoryName(PreferencesPath)!;
            Directory.CreateDirectory(directory);
            // Escritura atómica sencilla: temporal + reemplazo.
            string tempPath = PreferencesPath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, PreferencesPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort: perder una preferencia no es un error de usuario.
        }
    }
}

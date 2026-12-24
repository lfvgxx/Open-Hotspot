// Persistencia de ajustes en %ProgramData%\OpenHotspot\settings.json.
//
// LIMITACIÓN CONOCIDA DEL MVP: la contraseña Wi-Fi se guarda EN CLARO en el
// JSON. Quien pueda leer %ProgramData%\OpenHotspot\settings.json puede verla.
// Pendiente: cifrarla con DPAPI (ProtectedData, ámbito LocalMachine para que
// App y CLI la compartan) antes de considerar esto apto para distribuir.

using System.Text.Json;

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
    /// los valores por defecto. Si la contraseña está vacía, genera una
    /// nueva y la guarda, para que siempre haya una clave que mostrar.
    /// </summary>
    public static HotspotSettings Load()
    {
        HotspotSettings settings;

        try
        {
            if (File.Exists(SettingsPath))
            {
                string json = File.ReadAllText(SettingsPath);
                settings = JsonSerializer.Deserialize<HotspotSettings>(json, JsonOptions)
                           ?? new HotspotSettings();
            }
            else
            {
                settings = new HotspotSettings();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Archivo ilegible o corrupto: mejor arrancar con valores por
            // defecto que impedir abrir la app. El próximo Save lo reescribe.
            settings = new HotspotSettings();
        }

        // El JSON podría traer nulls pese a los tipos no anulables.
        if (string.IsNullOrWhiteSpace(settings.Ssid))
            settings.Ssid = "OpenHotspot";
        settings.Password ??= "";

        if (settings.Password.Length == 0)
        {
            settings.Password = PasswordGenerator.Generate();
            try
            {
                Save(settings);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Sin permiso de escritura (p. ej. la carpeta la creó un
                // administrador y ahora corre un usuario normal): se devuelve
                // la clave generada igualmente; no se podrá persistir hasta
                // que alguien con permiso guarde. Save() explícito sí lanza.
            }
        }

        return settings;
    }

    /// <summary>
    /// Guarda los ajustes creando la carpeta si hace falta.
    /// Lanza IOException/UnauthorizedAccessException si no puede escribir.
    /// </summary>
    public static void Save(HotspotSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        AppPaths.EnsureBaseDirectory();
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsPath, json);
    }
}

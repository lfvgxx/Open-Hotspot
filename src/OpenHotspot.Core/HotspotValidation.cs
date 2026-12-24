// Validación de SSID y clave WPA2. Devuelve null si todo está bien o el
// mensaje en español listo para mostrar junto al campo que falla.

namespace OpenHotspot.Core;

public static class HotspotValidation
{
    /// <summary>Null si el SSID es válido (1-32 caracteres); si no, el motivo.</summary>
    public static string? ValidateSsid(string ssid)
    {
        if (string.IsNullOrEmpty(ssid))
            return "El nombre de la red (SSID) no puede estar vacío.";
        if (ssid.Length > 32)
            return $"El nombre de la red (SSID) tiene {ssid.Length} caracteres y el máximo es 32. Acórtalo un poco.";
        return null;
    }

    /// <summary>Null si la clave es válida para WPA2 (8-63 caracteres); si no, el motivo.</summary>
    public static string? ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            return "La clave Wi-Fi no puede estar vacía: WPA2 pide entre 8 y 63 caracteres.";
        if (password.Length < 8)
            return $"La clave Wi-Fi tiene {password.Length} caracteres y WPA2 pide al menos 8.";
        if (password.Length > 63)
            return $"La clave Wi-Fi tiene {password.Length} caracteres y WPA2 permite como máximo 63.";
        return null;
    }
}

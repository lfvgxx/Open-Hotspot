// Generación de claves WPA2 legibles: alfanuméricas y sin caracteres
// ambiguos (0/O, 1/l/I, o) para poder dictarlas o teclearlas en un móvil.

using System.Security.Cryptography;

namespace OpenHotspot.Core;

public static class PasswordGenerator
{
    // Sin I, O, i, l, o, 0 ni 1: los que se confunden al leerlos.
    private const string Alphabet =
        "ABCDEFGHJKLMNPQRSTUVWXYZ" +
        "abcdefghijkmnpqrstuvwxyz" +
        "23456789";

    /// <summary>
    /// Genera una contraseña alfanumérica sin caracteres ambiguos usando
    /// <see cref="RandomNumberGenerator"/> (nada de Random).
    /// </summary>
    /// <param name="length">Longitud deseada; 12 por defecto. Para WPA2
    /// debe estar entre 8 y 63 (ver <see cref="HotspotValidation"/>).</param>
    public static string Generate(int length = 12)
    {
        if (length < 1)
            throw new ArgumentOutOfRangeException(nameof(length), length,
                "La longitud de la contraseña debe ser al menos 1.");

        char[] chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(chars);
    }
}

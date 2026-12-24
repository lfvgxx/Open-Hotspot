// Protección de secretos con DPAPI (Windows Data Protection API) por
// P/Invoke directo a crypt32.dll: System.Security.Cryptography.ProtectedData
// no está en el ref pack de .NET 10 sin paquete NuGet, y este proyecto no
// usa paquetes externos.
//
// Ámbito elegido: LOCAL MACHINE (CRYPTPROTECT_LOCAL_MACHINE). Es el único
// que cumple el requisito de la fase 2: el servicio corre como LocalSystem
// y la app/CLI como el usuario interactivo (o elevado); con ámbito usuario,
// cada cuenta tendría su propia clave maestra y el servicio no podría leer
// lo que guardó la app ni al revés.
//
// Qué protege y qué no, sin exagerar:
//  - El blob cifrado solo se puede descifrar en ESTA máquina Windows.
//    Copiar settings.json a otro PC (o leer el disco offline sin las claves
//    de la máquina) no revela la clave Wi-Fi.
//  - DPAPI ámbito máquina NO distingue usuarios locales: cualquier proceso
//    local que pueda LEER el blob puede pedir a DPAPI que lo descifre. Por
//    eso SettingsStore además restringe la ACL de settings.json a
//    SYSTEM + Administradores + el usuario que lo creó (ver
//    RestrictedFileSecurity). La combinación DPAPI+ACL es la defensa; DPAPI
//    a secas no bastaría contra otro usuario local.
//  - La entropía adicional ("OpenHotspot.v1") no es un secreto: ata el blob
//    a esta aplicación para que un blob DPAPI de otro programa no se pueda
//    reutilizar aquí tal cual, y viceversa.
//
// Fallback si DPAPI falla (crypt32 ausente/roto, perfil de máquina dañado):
// TryProtect/TryUnprotect devuelven false sin lanzar y SettingsStore decide
// (guardar en claro marcado como tal y avisar en el log, o generar clave
// nueva si el blob guardado ya no se puede descifrar). Nunca se registra el
// secreto ni el blob en el log.

using System.Runtime.InteropServices;
using System.Text;

namespace OpenHotspot.Core;

internal static class DpapiProtector
{
    private const uint CryptProtectLocalMachine = 0x4;
    private const uint CryptProtectUiForbidden = 0x1;

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("OpenHotspot.v1");

    /// <summary>
    /// Cifra texto UTF-8 con DPAPI ámbito máquina. False si DPAPI no está
    /// disponible o falla; nunca lanza por un fallo de DPAPI.
    /// </summary>
    public static bool TryProtect(string plaintext, out string? base64Blob)
    {
        base64Blob = null;
        if (!OperatingSystem.IsWindows())
            return false;

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        if (!TryCrypt(plainBytes, protect: true, out byte[]? cipherBytes)
            || cipherBytes is null)
        {
            return false;
        }

        base64Blob = Convert.ToBase64String(cipherBytes);
        return true;
    }

    /// <summary>
    /// Descifra un blob base64 creado por <see cref="TryProtect"/>.
    /// False si el blob es inválido, de otra máquina o DPAPI falla.
    /// </summary>
    public static bool TryUnprotect(string base64Blob, out string? plaintext)
    {
        plaintext = null;
        if (!OperatingSystem.IsWindows())
            return false;

        byte[] cipherBytes;
        try
        {
            cipherBytes = Convert.FromBase64String(base64Blob);
        }
        catch (FormatException)
        {
            return false;
        }

        if (!TryCrypt(cipherBytes, protect: false, out byte[]? plainBytes)
            || plainBytes is null)
        {
            return false;
        }

        plaintext = Encoding.UTF8.GetString(plainBytes);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint CbData;
        public IntPtr PbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? dataDescription,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescription,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static bool TryCrypt(byte[] input, bool protect, out byte[]? output)
    {
        output = null;
        IntPtr inputPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        var outputBlob = default(DataBlob);
        try
        {
            inputPtr = Marshal.AllocHGlobal(Math.Max(input.Length, 1));
            Marshal.Copy(input, 0, inputPtr, input.Length);
            var inputBlob = new DataBlob
            {
                CbData = (uint)input.Length,
                PbData = inputPtr,
            };

            entropyPtr = Marshal.AllocHGlobal(Entropy.Length);
            Marshal.Copy(Entropy, 0, entropyPtr, Entropy.Length);
            var entropyBlob = new DataBlob
            {
                CbData = (uint)Entropy.Length,
                PbData = entropyPtr,
            };

            bool ok = protect
                ? CryptProtectData(
                    ref inputBlob, "Open Hotspot", ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero,
                    CryptProtectLocalMachine | CryptProtectUiForbidden,
                    out outputBlob)
                : CryptUnprotectData(
                    ref inputBlob, IntPtr.Zero, ref entropyBlob,
                    IntPtr.Zero, IntPtr.Zero,
                    CryptProtectUiForbidden,
                    out outputBlob);

            if (!ok || outputBlob.PbData == IntPtr.Zero)
                return false;

            output = new byte[outputBlob.CbData];
            Marshal.Copy(outputBlob.PbData, output, 0, output.Length);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                       or EntryPointNotFoundException
                                       or OutOfMemoryException)
        {
            return false;
        }
        finally
        {
            if (outputBlob.PbData != IntPtr.Zero)
                LocalFree(outputBlob.PbData);
            if (inputPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(inputPtr);
            if (entropyPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(entropyPtr);
        }
    }
}

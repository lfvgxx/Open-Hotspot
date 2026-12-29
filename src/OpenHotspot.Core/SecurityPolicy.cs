// Politica de seguridad pura (sin APIs de Windows), compartida por el
// servidor IPC, la ACL de archivos y el logger, y probada en los tests
// sinteticos. Fase 2 de la auditoria 2026-12-28 (A-02, M-02, M-04):
//
//  - Quien puede llamar a cada metodo IPC segun quien sea el cliente
//    autenticado del pipe (propietario, administrador elevado, SYSTEM,
//    otro usuario interactivo o desconocido). Solo ping queda abierto a
//    cualquier sesion interactiva: no revela nada (version y estado) y
//    sirve para diagnosticar "el servicio responde pero no soy el
//    propietario". Todo lo demas, incluida la clave Wi-Fi de
//    getSettings, exige propietario/administrador/SYSTEM.
//  - Que SIDs se pueden preservar al reescribir un archivo restringido:
//    solo cuentas de usuario concretas (S-1-5-21-... local/dominio o
//    S-1-12-1-... Entra). Nunca grupos amplios (Everyone, Authenticated
//    Users, Users, Interactive...): preservarlos convertia la ACL
//    restrictiva en papel mojado si el archivo anterior los traia.
//  - Saneamiento de texto para el log: los caracteres de control y los
//    saltos de linea de un SSID/nombre de cliente no pueden inyectar
//    lineas falsas en el registro.

namespace OpenHotspot.Core;

/// <summary>Quien es el cliente IPC ya autenticado por el pipe.</summary>
public enum IpcCallerKind
{
    /// <summary>El usuario propietario registrado del hotspot.</summary>
    Owner,

    /// <summary>Administrador con token elevado.</summary>
    Administrator,

    /// <summary>LocalSystem (el propio servicio o herramientas del sistema).</summary>
    System,

    /// <summary>Otro usuario con sesion interactiva local.</summary>
    OtherInteractive,

    /// <summary>No se pudo autenticar (sin SID/sesion legibles).</summary>
    Unknown,
}

/// <summary>Cliente IPC autenticado que atiende el servidor del pipe.</summary>
public sealed record IpcCallerContext(
    IpcCallerKind Kind,
    string? UserSid,
    int? SessionId,
    int ProcessId)
{
    public static readonly IpcCallerContext Unknown =
        new(IpcCallerKind.Unknown, null, null, -1);
}

public static class SecurityPolicy
{
    /// <summary>
    /// True si un cliente de este tipo puede ejecutar el metodo. Falla
    /// cerrado: metodo desconocido o cliente desconocido, no.
    /// </summary>
    public static bool AuthorizeIpcMethod(string method, IpcCallerKind caller) =>
        caller switch
        {
            IpcCallerKind.Owner
                or IpcCallerKind.Administrator
                or IpcCallerKind.System =>
                IpcProtocol.Methods.Contains(method),
            IpcCallerKind.OtherInteractive => method == "ping",
            _ => false,
        };

    /// <summary>
    /// True si la respuesta puede llevar la clave Wi-Fi en claro a este
    /// cliente. Defensa en profundidad sobre AuthorizeIpcMethod: aunque
    /// un metodo se abra en el futuro, la clave no sale sin propietario.
    /// </summary>
    public static bool CanSeeWifiPassword(IpcCallerKind caller) =>
        caller is IpcCallerKind.Owner
            or IpcCallerKind.Administrator
            or IpcCallerKind.System;

    /// <summary>
    /// Clasifica al cliente autenticado. <paramref name="ownerSids"/> son
    /// los SID propietarios registrados (archivo owner-sid.txt del
    /// instalador y/o ACE de usuario concreto en settings.json).
    /// </summary>
    public static IpcCallerKind ClassifyIpcCaller(
        string? userSid,
        bool isSystem,
        bool isElevatedAdministrator,
        IEnumerable<string> ownerSids)
    {
        if (isSystem)
            return IpcCallerKind.System;
        if (string.IsNullOrWhiteSpace(userSid))
            return IpcCallerKind.Unknown;
        if (isElevatedAdministrator)
            return IpcCallerKind.Administrator;
        foreach (string owner in ownerSids)
        {
            if (string.Equals(owner, userSid, StringComparison.OrdinalIgnoreCase))
                return IpcCallerKind.Owner;
        }
        return IpcCallerKind.OtherInteractive;
    }

    /// <summary>
    /// True si el SID es una cuenta de usuario concreta que se puede
    /// preservar en una ACL restringida. False para grupos amplios y
    /// SIDs bien conocidos (Everyone S-1-1-0, Interactive S-1-5-4,
    /// Authenticated Users S-1-5-11, Users S-1-5-32-545, etc.).
    /// </summary>
    public static bool IsPreservableUserSid(string? sid)
    {
        if (string.IsNullOrWhiteSpace(sid))
            return false;
        string value = sid.Trim();
        // S-1-5-21-<autoridad>-<sub>...-<RID>: usuario local o de dominio.
        // S-1-12-1-...: identidad Entra ID.
        return value.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Texto seguro para una linea de log: caracteres de control fuera
    /// (salvo tabulador) y saltos de linea convertidos en continuacion
    /// marcada, para que un SSID o nombre con \r\n no inyecte lineas
    /// falsas que parezcan entradas legitimas del registro.
    /// </summary>
    public static string SanitizeLogText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var builder = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                builder.Append("\n    | ");
            }
            else if (c == '\n')
            {
                builder.Append("\n    | ");
            }
            else if (char.IsControl(c) && c != '\t')
            {
                builder.Append($"\\u{(int)c:X4}");
            }
            else
            {
                builder.Append(c);
            }
        }
        return builder.ToString();
    }

    /// <summary>True si el texto trae caracteres de control (para validar SSID/nombres).</summary>
    public static bool ContainsControlCharacters(string? text) =>
        text is not null && text.Any(char.IsControl);
}

# Fase 1 — MVP de Open Hotspot: guía de prueba

Primera versión usable: app WPF + CLI sobre un motor común
(`OpenHotspot.Core`) que levanta el AP Wi-Fi Direct legacy y comparte
internet con ICS, incorporando las lecciones de la fase 0
(ver [decisiones.md](../decisiones.md)).

## Qué hay

```
src/
├─ OpenHotspot.Core/   motor: AP Wi-Fi Direct, ICS con reparación de
│                      estado residual, diagnósticos (conflicto de
│                      subred, driver LWF ajeno), clientes por ARP,
│                      ajustes JSON y log a archivo
├─ OpenHotspot.App/    ventana WPF (SSID, clave, conexión a compartir,
│                      iniciar/detener, estado, clientes)
└─ OpenHotspot.Cli/    ohctl: start / stop / status / clients
```

Ajustes y logs viven en `%ProgramData%\OpenHotspot`
(`settings.json`, `logs\openhotspot-YYYYMMDD.log`).

## Compilar

Requiere el SDK de .NET 10. Desde PowerShell, en la raíz del proyecto:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Compila la solución completa en Release y muestra las rutas de
`OpenHotspot.exe` (app) y `ohctl.exe` (CLI). Si `build.ps1` te llegó
como `build.ps1.txt`, renómbralo quitando el `.txt` (Muse no puede
escribir scripts directamente en tu PC).

## Primera prueba (app)

1. Ejecuta `src\OpenHotspot.App\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.exe`.
   Pedirá permisos de administrador (UAC): acéptalos. En esta primera
   versión la app corre elevada entera; el servicio + IPC para que la
   UI no necesite admin es un refinamiento posterior.
2. Revisa SSID y clave (puedes generar una nueva) y elige la conexión
   a compartir: la que tenga internet (Wi-Fi en modo repetidor, o el
   adaptador USB si compartes por tethering).
3. Si aparece un aviso de conflicto de subred o de driver ajeno,
   léelo antes de iniciar: el de subred bloquea el arranque y el
   mensaje explica la solución.
4. Pulsa **Iniciar**. El estado debe pasar a Activo con tu SSID.
5. Conecta el móvil a ese SSID con la clave y comprueba que navega.
   El cliente debe aparecer en la lista (MAC e IP) en unos segundos.
6. Pulsa **Detener** y comprueba que el SSID desaparece y tu red
   queda como estaba. Cerrar la ventana con el hotspot activo también
   lo detiene limpio.

Repite la prueba en los dos escenarios de la fase 0: repetidor
Wi-Fi→Wi-Fi y upstream por USB tethering.

## Prueba por CLI (opcional)

En PowerShell como administrador:

```powershell
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe status
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe start --upstream "Wi-Fi"
```

`start` se queda en primer plano hasta Enter, Ctrl+C o un
`ohctl stop` desde otra consola. `ohctl clients` lista los clientes
del hotspot en marcha. Códigos de salida: 0 OK, 1 error, 2 uso
incorrecto.

## Qué reportar

Como en la fase 0, redirige la salida a la carpeta `logs\` del
proyecto y avisa; Muse la lee directamente. Para la app, el log
importante es `%ProgramData%\OpenHotspot\logs\openhotspot-YYYYMMDD.log`:
si algo falla, copia ese archivo a `logs\` del proyecto.

Reporta en cada escenario: ¿arrancó?, ¿el móvil obtuvo IP y navegó?,
¿apareció en la lista de clientes?, ¿al detener quedó todo limpio?,
y cualquier aviso o error tal como se mostró.

## Limitaciones conocidas del MVP

- La app corre como administrador (manifest `requireAdministrator`);
  sin servicio separado todavía, así que cerrar la app apaga el
  hotspot y no hay arranque con Windows del hotspot sin abrir la app
  (la casilla de arranque automático actúa al abrirla).
- Sin QR de unión todavía (requiere librería; sin NuGet en esta fase).
- La clave se guarda en claro en `settings.json` (DPAPI pendiente).
- Clientes por tabla ARP: MAC e IP, sin nombre de dispositivo ni
  estadísticas de datos (ICS no las expone).
- ICS impone su subred y su DHCP; si tu upstream ya usa esa subred,
  la app avisa y no arranca hasta resolverlo (ver decisiones.md).
- Un driver LWF de otro hotspot puede bloquear el NAT de ICS: la app
  lo detecta y avisa, pero no deshabilita nada automáticamente.
- Sin instalador todavía: se ejecuta desde la carpeta de build.

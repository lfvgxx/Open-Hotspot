# Fase 2, bloque 1 — Servicio Windows + IPC + mejoras de Core

> Documento técnico del bloque 1. La fase 2 ya está completa (bloque 2:
> app/`ohctl` por IPC; bloque 3: guía y scripts de servicio): la guía
> de instalación y prueba paso a paso es [FASE2.md](FASE2.md). Este
> documento queda como referencia de diseño del servicio, el protocolo
> IPC, DPAPI, el historial de clientes, el diagnóstico y el QR; donde
> dice que la app/CLI «todavía no usan el IPC», se refiere al momento
> del bloque 1.

Primera entrega de la fase 2: el motor pasa a poder vivir en un servicio
Windows elevado y la app/CLI podrán controlarlo por IPC sin administrador.
**La app y la CLI todavía no usan el IPC** (eso es el bloque 2): siguen en
modo directo elevado de la fase 1, que queda como fallback y no se ha roto
(compila y su contrato con Core es compatible). ICS sigue aportando
NAT+DHCP+DNS; no hay DHCP/DNS propios en esta entrega.

## Qué hay de nuevo

```
src/
├─ OpenHotspot.Core/     + protocolo IPC (servidor y cliente), DPAPI,
│                          historial de clientes con fabricante/renombrar,
│                          diagnóstico estructurado, codificador QR propio
├─ OpenHotspot.Service/  NUEVO: servicio Windows (LocalSystem) que aloja
│                          HotspotEngine y atiende el pipe IPC; modo
│                          --console para depurar
├─ OpenHotspot.App/      sin cambios en este bloque
└─ OpenHotspot.Cli/      sin cambios en este bloque
```

Datos en `%ProgramData%\OpenHotspot`: `settings.json` (clave con DPAPI),
`clients.json` (historial), `logs\openhotspot-YYYYMMDD.log`,
`runtime-state.json`/`stop-request` (fallback modo directo, como en fase 1).

## Servicio Windows

- Nombre de servicio: `OpenHotspot`, nombre visible «Open Hotspot», corre
  como **LocalSystem**, arranque automático si se instala con `start= auto`.
- Sin paquetes NuGet: `ServiceBase` no está en el ref pack de .NET 10 (vive
  en el paquete `System.ServiceProcess.ServiceController`), así que el
  protocolo SCM va a mano por P/Invoke a `advapi32.dll`
  (`StartServiceCtrlDispatcher`, `RegisterServiceCtrlHandlerEx`,
  `SetServiceStatus`) en `WindowsServiceRunner.cs`.
- Al iniciar: carga ajustes, levanta el pipe IPC y, **solo si**
  `AutoStartOnServiceStart` está activado en los ajustes (apagado por
  defecto), arranca el hotspot en segundo plano. Si el autoarranque falla,
  el servicio sigue vivo atendiendo IPC para poder diagnosticarlo.
- Al parar (o al apagar/reiniciar Windows): cierra el IPC y detiene el
  hotspot limpiamente (ICS off, AP off, historial guardado) antes de salir.
- Modo depuración: `OpenHotspot.Service.exe --console` (Enter o Ctrl+C para
  parar). Para arrancar el hotspot desde ahí hace falta consola de
  administrador; el IPC responde sin elevar.
- Logs en `%ProgramData%\OpenHotspot\logs`. **Nunca** se registra la clave
  Wi-Fi: los métodos IPC se registran por nombre, duración y código.

### Instalar a mano (hasta que haya instalador)

Consola de administrador, tras compilar con `build.ps1` (imprime la ruta):

```powershell
sc.exe create OpenHotspot binPath= "C:\ruta\OpenHotspot.Service.exe" start= auto DisplayName= "Open Hotspot"
sc.exe description OpenHotspot "Punto de acceso Wi-Fi de Open Hotspot."
sc.exe start OpenHotspot
```

Desinstalar: `sc.exe stop OpenHotspot` y `sc.exe delete OpenHotspot`.

## Protocolo IPC

- Transporte: named pipe local **`\\.\pipe\OpenHotspot.Service.v1`**
  (constante `IpcProtocol.PipeName`; el sufijo versiona el protocolo).
- Formato: JSON por líneas, UTF-8, una petición y una respuesta por línea.
  Se admiten varias peticiones por conexión; el cliente de Core abre una
  conexión por llamada. JSON en camelCase, enums como texto, fechas ISO 8601.
- Petición: `{"id":"abc","method":"status","params":{...}}` (`id` opcional,
  se refleja tal cual; `params` según el método).
- Éxito: `{"id":"abc","ok":true,"result":{...}}`.
- Error: `{"id":"abc","ok":false,"error":{"code":"SubnetConflict","message":"..."}}`
  con código estable y mensaje accionable en español.
- Límites: petición ≤ 64 KiB (si se supera: `MessageTooLarge` y cierre de
  la conexión), respuesta ≤ 1 MiB. Método desconocido → `UnknownMethod`;
  JSON inválido → `InvalidRequest`; parámetros mal formados →
  `InvalidParams`. Ningún error tumba el servidor.
- Concurrencia: varias conexiones a la vez; `status` responde mientras un
  `start` tarda en otra conexión. El motor serializa arranque/parada.

| Método | Parámetros | Resultado |
|---|---|---|
| `ping` | — | `{protocolVersion, serviceVersion, processId, state}` |
| `status` | — | `HotspotStatusSnapshot` (estado, SSID, upstream/downstream, desde cuándo, nº clientes; **sin clave**) |
| `getSettings` | — | `{settings}` completo, incluida la clave (solo por este pipe) |
| `saveSettings` | ajustes completos | `{settings}` guardados. Rechaza cambiar SSID/clave/upstream con el hotspot activo (`HotspotActive`); los autoarranques sí se pueden cambiar en caliente |
| `listConnections` | — | `{connections: [ConnectionInfo]}` |
| `start` | opcionales `{ssid, password, upstreamConnectionName, forceSubnetConflict}` | `HotspotStatusSnapshot`. Los overrides se guardan como ajustes antes de arrancar. Idempotente si ya está activo |
| `stop` | — | `HotspotStatusSnapshot`. Idempotente |
| `clients` | opcionales `{includeHistory}` | `{hotspotActive, clients: [HotspotClient]}` |
| `diagnostics` | opcionales `{upstreamConnectionName}` | `{checks: [DiagnosticCheck], warnings: [DiagnosticWarning]}` |
| `renameClient` | `{macAddress, name}` (`name` null/vacío quita el nombre) | `{client: HotspotClient}` |

### Seguridad del pipe

- **ACL**: SYSTEM y Administradores con control total; el **usuario
  interactivo local** (SID S-1-5-4) con lectura/escritura. Nadie más puede
  conectar: ni usuarios sin sesión interactiva ni la red. En un PC de un
  solo usuario significa «Leo en su sesión controla su hotspot sin elevar».
  Matiz: con varias sesiones interactivas simultáneas (cambio rápido de
  usuario), cualquiera de ellas podría controlarlo; es el compromiso para
  no atar la ACL a un usuario que quizá aún no ha iniciado sesión cuando el
  servicio arranca con Windows.
- **Suplantación del pipe**: .NET no expone `FILE_FLAG_FIRST_PIPE_INSTANCE`,
  así que otro proceso local podría crear antes un pipe con el mismo nombre.
  El cliente lo cierra verificando tras conectar el PID del proceso
  servidor (`GetNamedPipeServerProcessId`): si el SCM dice que el servicio
  está corriendo, el PID debe ser exactamente el del servicio; si no,
  `ServiceImpersonation` **antes de enviar nada** (importante porque
  `saveSettings` lleva la clave). Sin servicio corriendo (modo `--console`
  de depuración) se acepta un servidor del mismo usuario y se rechaza uno
  de otro usuario cuando su token se puede leer.
- La clave solo viaja en `getSettings`/`saveSettings`/`start` por este pipe
  con ACL; no va en `status` ni a los logs.

### Cliente IPC (Core, para App/CLI)

`HotspotIpcClient` con métodos tipados (`PingAsync`, `GetStatusAsync`,
`GetSettingsAsync`, `SaveSettingsAsync`, `ListConnectionsAsync`,
`StartAsync`, `StopAsync`, `GetClientsAsync(includeHistory)`,
`GetDiagnosticsAsync`, `RenameClientAsync`, `IsServiceAvailableAsync`) y
timeouts por método (ping/status 15 s, start 120 s, stop 60 s, diagnostics
30 s; conexión 3 s; configurables con `HotspotIpcClientOptions`).

Si no se puede conectar, distingue el motivo consultando el SCM y lanza
`HotspotException` con código y mensaje accionable:

- `ServiceNotInstalled` — no hay servicio: instalarlo o modo directo elevado.
- `ServiceNotRunning` — instalado pero detenido: cómo iniciarlo.
- `ServiceNotResponding` — consta en marcha pero no responde / timeout.
- `ServiceAccessDenied` — la ACL del pipe rechaza esta sesión.
- `ServiceImpersonation` — el pipe lo atiende otro usuario (ver arriba).

Los errores del servicio conservan su código (`SubnetConflict`,
`NoUpstream`, `InvalidSsid`, `HotspotActive`, ...).

## Clave Wi-Fi con DPAPI

- En `settings.json` la clave se guarda como `PasswordProtected` (base64),
  cifrada con **DPAPI ámbito máquina** (`CRYPTPROTECT_LOCAL_MACHINE`) por
  P/Invoke a `crypt32.dll` — `ProtectedData` no está en el ref pack sin
  NuGet. Entropía adicional fija `OpenHotspot.v1` (no es un secreto; ata el
  blob a esta app).
- **Por qué ámbito máquina**: el servicio es LocalSystem y la app es el
  usuario interactivo; con ámbito usuario cada cuenta tendría su clave
  maestra y no podrían leerse mutuamente. Es el ámbito que el plan ya
  preveía.
- **Qué no hace DPAPI máquina**: no distingue usuarios locales; cualquier
  proceso que pueda *leer* el blob puede descifrarlo en esta máquina. Por
  eso `settings.json` (y `clients.json`) llevan además **ACL restrictiva**:
  SYSTEM + Administradores + el usuario que lo creó (preservado al
  reescribir, para que el servicio no deje fuera a Leo). La defensa es
  DPAPI+ACL; copiar el archivo a otro PC no revela la clave.
- **Migración**: un `settings.json` de la fase 1 con `Password` en claro se
  acepta al cargar y se reescribe protegido automáticamente.
- **Fallbacks si DPAPI falla**: al guardar, se guarda en claro marcado
  `"PasswordStorage": "plain-fallback"` con aviso en el log (y la ACL
  sigue aplicada); se migra solo cuando DPAPI vuelva. Al cargar, si el blob
  no se puede descifrar (archivo de otro PC, corrupto), se genera una clave
  nueva, se avisa en el log y el resto de ajustes se conserva.
- Escritura atómica (temporal + reemplazo) con la ACL aplicada antes del
  reemplazo: el archivo final nunca existe con la ACL permisiva por defecto.

## Clientes mejorados

- **Historial persistente** en `%ProgramData%\OpenHotspot\clients.json` por
  MAC: nombre personalizado, nombre de dispositivo detectado, última IP,
  primera/última vez visto en la historia y veces que ha aparecido
  (`TimesSeen`). Guardado atómico con ACL restrictiva y throttle (al
  aparecer un cliente nuevo, al renombrar, y como mucho cada 30 s; flush al
  parar). Si el archivo está corrupto se empieza de cero con aviso.
- **Renombrar por MAC**: `HotspotEngine.RenameClient(mac, nombre)` y método
  IPC `renameClient`. Persistente, funciona sin estar conectado e incluso
  antes de la primera conexión. Nombre vacío/null lo quita. Máximo 64
  caracteres; MAC aceptada con `:`, `-`, `.` o sin separador.
- **Fabricante por OUI**: tabla reducida embebida (Apple, Samsung, Xiaomi,
  Huawei/Honor, Intel, Realtek, TP-Link, Microsoft, Google, Amazon, LG,
  Sony, Motorola, OnePlus, Oppo, Vivo, ZTE, Espressif, Raspberry Pi, Dell,
  HP, Lenovo, ASUS, Cisco, Netgear, D-Link, Broadcom, Qualcomm/Atheros,
  Nintendo, Canon, Epson, Brother...). Es cosmética y best-effort: si el
  OUI no está, `Vendor` es null. Sin descargas ni base de datos IEEE completa.
- **MAC aleatoria**: bit localmente administrado → `IsRandomizedMac` y
  `Vendor` null (el OUI es inventado). Ojo: cada MAC aleatoria es un
  «dispositivo» distinto para el historial.
- **Sesión**: `FirstSeen`/`LastSeen` de la sesión actual (como en fase 1),
  `ConnectedSince` (presencia continua actual), `SessionSeconds`,
  `IsConnected` (visto en ARP hace < 90 s con el hotspot activo) y
  `HistoryFirstSeen`/`HistoryLastSeen`. ARP no es presencia en tiempo real:
  los tiempos son aproximados hasta que haya driver propio (fase 3).
- El motor refresca clientes cada 5 s mientras el hotspot está activo,
  aunque nadie pregunte: `ClientSeen` salta también en el servicio y el
  historial se mantiene al día.

`HotspotClient` crece de forma compatible: los campos nuevos van al final
con valores por defecto, y `Name` sigue siendo el nombre a mostrar
(personalizado → dispositivo → null). La app/CLI de la fase 1 compilan sin
tocar.

## Diagnóstico integrado

`HotspotDiagnostics.RunAll(upstream, logger, runningInsideService)` y
`HotspotEngine.RunDiagnostics(...)` devuelven `DiagnosticCheck` con
`Code`, `Title`, `Severity` (`Correcto`/`Informativo`/`Aviso`/`Error`;
`Error` = bloqueante) y `Message` accionable en español. Nunca lanza.
Comprobaciones: `WifiAdapter` (adaptador Wi-Fi presente/activo),
`ServiceInstalled`/`ServiceRunning` (servicio OpenHotspot vía SCM),
`IcsAvailable`, `UpstreamGateway`, `SubnetConflict`, `IcsInUseElsewhere` y
`ForeignLwf`, reutilizando `Diagnostics.cs`/`IcsManager` de la fase 1. El
servicio no instalado/detenido es `Aviso`, no `Error`: el modo directo
elevado sigue siendo fallback válido. `HotspotDiagnostics.ToWarnings(...)`
convierte a los `DiagnosticWarning` de la fase 1 para reutilizar UI/CLI.
`HotspotEngine.CheckDiagnostics(...)` de la fase 1 se mantiene tal cual.

## QR de unión Wi-Fi

Codificador QR propio en Core, sin NuGet (`QrCode.cs`):

- `WifiQrCode.Create(ssid, password)` → `QrCodeMatrix` con `Modules`
  (`bool[fila, columna]`, true = oscuro, **sin zona tranquila**: la app
  debe pintar 4 módulos claros alrededor), `Version`, `Size`, `Payload`,
  `IsDark(x, y)` y `ToRows()` para depurar.
- Payload `WIFI:T:WPA;S:<ssid>;P:<clave>;;` con escape de `\ ; , :` y
  comillas (`WifiQrPayload.Build`/`Escape`).
- Alcance: modo byte UTF-8, corrección **M**, versiones **1-10**, máximo
  **213 bytes** de payload. El máximo ASCII posible (SSID 32 y clave 63,
  todo escapable) son 208 bytes: **siempre cabe**. Solo SSID/clave con
  muchos caracteres multibyte pueden pasarse; entonces
  `HotspotException` `QrPayloadTooLarge` con mensaje claro.
- Versión mínima que cabe y máscara de menor penalización según el estándar.

### Verificación QR en la VM

Sin decodificador QR instalado en la VM, se verificó con un extractor
independiente en Python sobre las matrices generadas por el código C#
(compilado standalone en la VM): patrones buscadores y temporización,
ambas copias de formato con BCH válido y nivel M, información de versión
BCH (v≥7), desmáscara, extracción zigzag, de-entrelazado de bloques,
**síndromes Reed-Solomon a cero** en cada bloque y decodificación del
payload en modo byte idéntica a la esperada. Casos: SSID/clave normales
(v4), SSID/clave con todos los caracteres escapables (v4), máximo ASCII
208 bytes (v10, 5 bloques), SSID/clave con acentos y emoji (v4), 213 bytes
exactos (v10) y 240 bytes rechazado con `QrPayloadTooLarge`. Además se
renderizó un ejemplo a PNG y se inspeccionó visualmente. Falta la prueba
real: escanearlo con el móvil en el PC de Leo (bloque 2, al pintarlo la app).

## Contrato para el bloque 2 (App/CLI)

No hay cambios incompatibles: App/CLI de la fase 1 compilan sin tocar.
Para pasar a modo servicio, el bloque 2 debería:

1. **App sin elevar**: quitar `requireAdministrator` del manifiesto y usar
   `HotspotIpcClient` como vía principal (status/settings/start/stop/
   clients/diagnostics/rename). Si `ServiceNotInstalled`/
   `ServiceNotRunning`, ofrecer el modo directo elevado actual como
   fallback (relanzar elevada o avisar), sin perderlo.
2. **Ajustes**: `HotspotSettings.AutoStartOnServiceStart` nuevo (casilla
   «arrancar el hotspot al iniciar el servicio/Windows»); `AutoStartHotspot`
   sigue siendo el autoarranque al abrir la app en modo directo. Guardar vía
   `saveSettings`; tratar `HotspotActive` si se edita SSID/clave/upstream
   con el hotspot en marcha (deshabilitar campos o avisar).
3. **Clientes**: pintar `Vendor`, `IsRandomizedMac` («MAC aleatoria»),
   `CustomName`/`DeviceName`, `IsConnected`, `SessionSeconds`,
   `HistoryFirstSeen`/`HistoryLastSeen`, `TimesSeen`; renombrar con
   `renameClient`; pestaña/sección de historial con
   `GetClientsAsync(includeHistory: true)`.
4. **QR**: pintar `WifiQrCode.Create(ssid, password).Modules` con zona
   tranquila de 4 módulos; tratar `QrPayloadTooLarge`.
5. **Diagnóstico**: mostrar `GetDiagnosticsAsync()` por severidad; los
   `Error` bloquean, los `Aviso` informan.
6. **CLI**: `ohctl` por IPC cuando el servicio responda (start ya no se
   queda en primer plano ni necesita consola de administrador; stop/status/
   clients contra el servicio), con fallback al modo directo actual y
   comandos nuevos tipo `rename`, `diagnostics`, `history` si se quiere.
7. **Instalador** (cuando toque): crear el servicio `OpenHotspot` como
   LocalSystem, arranque automático o manual a elegir, y al desinstalar
   pararlo y borrarlo sin dejar ICS activo.

## Limitaciones conocidas de este bloque

- App/CLI aún no usan IPC ni QR ni historial (bloque 2); el servicio se
  puede probar con `--console` y un cliente IPC, pero la experiencia
  completa llega al adaptar la app.
- Sin instalador: instalación manual con `sc.exe` (arriba).
- DPAPI ámbito máquina + ACL: otro usuario local sin acceso al archivo no
  puede descifrar la clave, pero un administrador o SYSTEM siempre pueden
  (es su máquina). Malware corriendo como el propio Leo también podría:
  eso no lo resuelve DPAPI.
- Varias sesiones interactivas simultáneas comparten control del hotspot
  (ACL Interactive), ver «Seguridad del pipe».
- Clientes por ARP: presencia y tiempos aproximados; sin nombre de
  dispositivo salvo petición Wi-Fi Direct identificable; sin estadísticas
  de datos (ICS no las expone) hasta el driver propio.
- Tabla OUI reducida: fabricantes no listados salen sin nombre.
- QR hasta versión 10-M (213 bytes); suficiente para el payload Wi-Fi
  máximo en ASCII, ver arriba.
- El punto a validar primero en el PC de Leo es que el AP Wi-Fi Direct
  (WinRT) y ICS funcionen desde la sesión 0 del servicio LocalSystem igual
  que desde la app elevada. Si WinRT pusiera pegas en sesión 0, el fallback
  sería un proceso ayudante en la sesión interactiva o seguir en modo
  directo; el IPC y el resto del bloque no cambiarían.
- Todo lo de Windows (servicio SCM, pipe ACL, DPAPI, ICS, AP) está
  compilado y revisado pero **sin probar en el PC de Leo** en este bloque:
  la verificación en VM cubre QR, protocolo/envelope IPC, cliente contra
  pipe falso, historial, migración de ajustes y DTOs. La prueba real es
  instalar el servicio en su PC y arrancar el hotspot vía IPC.

# OpenHotspot.App — interfaz WPF (fase 2, bloque 2)

Ventana principal de Open Hotspot en español: SSID, clave
(mostrar/ocultar y botón «Generar»), conexión a compartir, autoarranques,
botón Iniciar/Detener, estado, código QR de unión, clientes con historial
y renombrar, diagnóstico por severidades y tema claro/oscuro/sistema.
Incluye el selector de modo de red (ICS estable / red propia experimental
con ajustes DHCP/DNS, estadísticas y reserva de IP por cliente; ver
`docs/historico/FASE-RED-PROPIA.md`).

Code-behind directo contra una interfaz propia `IHotspotBackend`
(`HotspotBackend.cs`), sin frameworks MVVM ni paquetes NuGet.

## Modos de operación

La app ya **no pide administrador al abrirse** (`app.manifest` =
`asInvoker`). Al abrir detecta el servicio con `HotspotIpcClient`:

- **Modo servicio** (el normal): el servicio Windows `OpenHotspot`
  responde por IPC y la app lo controla sin elevar: ajustes, conexiones,
  iniciar/detener, estado, clientes, diagnóstico y renombrar. **Cerrar
  la ventana no apaga el hotspot**: sigue en marcha en el servicio (la
  ventana lo dice junto al botón principal).
- **Sin servicio**: si el servicio no está instalado, está detenido o no
  responde y la app no está elevada, se muestra un aviso con el motivo y
  dos caminos: instrucciones para instalar/iniciar el servicio (con los
  comandos `sc.exe` copiables y referencia a `docs/historico/FASE2.md`) y botón
  **«Usar modo directo (administrador)»**, que relanza la propia app
  elevada (`runas` + `--direct`) y opera con el motor local como en la
  fase 1. El botón «Volver a comprobar» reintenta la detección sin
  reiniciar la app (p. ej. tras instalar el servicio).
- **Modo directo**: motor en el propio proceso elevado. Si la app ya
  corre como administrador y el servicio no está instalado o está
  detenido, entra en modo directo sin relanzar. **Cerrar la ventana
  detiene el hotspot** limpiamente, como en la fase 1.
- Si el servicio se detiene o deja de responder con la app abierta, el
  sondeo de estado lo detecta y vuelve al aviso «sin servicio» sin
  perder lo que se estaba viendo.

El argumento `--direct` fuerza el modo directo, pero solo se honra si la
app ya corre elevada (es el que usa el relanzamiento con `runas`).

## Interfaz

- **QR de unión**: matriz del Core (`WifiQrCode.Create`) pintada por
  `QrCodeView` con zona tranquila de 4 módulos, siempre negro sobre
  blanco también en tema oscuro. Se actualiza al editar SSID/clave, se
  puede mostrar/ocultar (preferencia persistente) y si SSID/clave no son
  válidos o el payload no cabe (`QrPayloadTooLarge`) se explica en vez
  de pintar un QR inútil.
- **Clientes**: nombre personalizado editable en la propia fila
  (Enter, botón «Guardar nombre» o al salir del campo; vacío lo quita;
  Esc revierte), fabricante por OUI o «MAC aleatoria», IP, MAC,
  conectado desde y tiempo de sesión, última vez visto y veces que ha
  aparecido. El historial no conectado va atenuado y se puede ocultar
  con «Mostrar historial». El sondeo cada 3 s actualiza las filas en
  sitio sin pisar un nombre a medio editar.
- **Autoarranques**: «al iniciar el servicio» (`AutoStartOnServiceStart`,
  con Windows si el servicio está en automático) y «al abrir esta
  aplicación» (`AutoStartHotspot`, en ambos modos). Se guardan al
  cambiar la casilla, también con el hotspot activo.
- **Con el hotspot activo**, SSID/clave/conexión a compartir quedan
  deshabilitados con una nota explicativa (el servicio además rechaza
  esos cambios con `HotspotActive` si otro cliente los intenta).
- **Diagnóstico**: comprobaciones estructuradas con severidad
  (Correcto/Informativo/Aviso/Error) y mensaje accionable, botón
  «Re-comprobar». Sin servicio también funciona en local para ayudar a
  resolver la instalación.
- **Tema**: claro, oscuro o sistema (lee `AppsUseLightTheme` del
  registro y sigue los cambios de Windows). Recursos WPF propios con
  `DynamicResource`; la barra de título sigue el tema vía DWM.

## Dónde se guarda cada cosa

- **Ajustes del hotspot** (SSID, clave, upstream, autoarranques): los de
  siempre, `settings.json` en `%ProgramData%\OpenHotspot` vía
  `saveSettings`/ `SettingsStore`, con DPAPI. Es el contrato compartido
  con el servicio.
- **Preferencias de interfaz** (tema, QR visible, mostrar historial):
  `%AppData%\OpenHotspot\app-preferences.json`, por usuario. No van en
  `HotspotSettings` a propósito: el tema debe poder cambiarse en
  cualquier momento, sin administrador, sin pasar por el servicio y sin
  afectar a otros usuarios; además `saveSettings` rechaza cambios con
  el hotspot activo. La elevación UAC conserva el perfil, así que modo
  servicio y modo directo comparten preferencias.

## Limitaciones conocidas

- Sin instalador gráfico todavía: el servicio se instala con
  `scripts/instalar-servicio.ps1` o a mano con `sc.exe` (la propia app
  muestra los comandos; guía completa en `docs/historico/FASE2.md`).
- Clientes por ARP (vía servicio o motor local): presencia y tiempos
  aproximados, sin estadísticas de datos, hasta el driver propio.
- En tema oscuro, las barras de desplazamiento y algunos desplegables
  nativos de WPF conservan parte del aspecto del sistema.
- El sondeo de estado/clientes es cada 3 s: los cambios hechos desde
  otro cliente (ohctl, otra ventana) tardan hasta ese tiempo en verse.
- Todo lo de Windows (IPC contra el servicio real, QR escaneado con el
  móvil, temas) está compilado pero pendiente de probar en el PC de Leo.

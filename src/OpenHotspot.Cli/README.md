# OpenHotspot.Cli — `ohctl` (fase 2, bloque 2)

Control por consola de Open Hotspot, sin paquetes NuGet externos y sin
manifiesto de administrador.

## Modo de operación

Cada comando indica qué modo usó en su primera línea (`Modo: ...`):

- **Servicio (IPC)**: si el servicio Windows `OpenHotspot` responde,
  ohctl lo controla por el pipe sin necesitar administrador. `start` ya
  no se queda en primer plano: el hotspot vive en el servicio y cerrar
  la consola no lo apaga.
- **Directo (fallback fase 1)**: si el servicio no está instalado o está
  detenido, se usa el motor en este proceso. `start` se queda en primer
  plano hasta Enter, Ctrl+C u `ohctl stop` desde otra consola, y puede
  requerir consola de administrador.
- `--service` fuerza IPC (si no responde, error sin fallback) y
  `--direct` fuerza el modo directo aunque el servicio responda.
- Si el servicio consta en marcha pero no responde, hay acceso denegado
  o el pipe lo atiende otro proceso, **no** se cae en silencio al modo
  directo: se informa del problema, porque podría haber un hotspot del
  servicio en marcha con el que el directo chocaría.
- Cruces entre modos: arrancar en un modo con un hotspot ya en marcha en
  el otro se detecta y se explica antes de tocar nada (`status`/`stop`
  también avisan si consta un hotspot en modo directo).

## Comandos

- `ohctl start [--ssid NOMBRE] [--pass CLAVE] [--upstream "Conexión"] [--mode ics|own] [--force]`
  Sin opciones usa los ajustes guardados; las opciones tienen prioridad
  y se guardan. `--force` continúa aunque haya conflicto de subred.
- `ohctl stop` — detiene el hotspot en marcha. Si no hay ninguno, lo
  indica y sale con código **1**.
- `ohctl status` — estado del hotspot, conexiones disponibles y
  diagnóstico con severidades.
- `ohctl clients [--history]` — clientes de la sesión con nombre,
  fabricante o «MAC aleatoria», IP, MAC, conectado desde/sesión o última
  vez visto y veces que ha aparecido. Con `--history`, todo el
  historial conocido, también con el hotspot detenido. Sin hotspot
  activo y sin `--history`, código **1**.
- `ohctl diagnostics [--upstream "Conexión"]` — comprobaciones
  estructuradas (adaptador Wi-Fi, servicio, ICS, upstream, conflicto de
  subred, filtros ajenos) con severidad y mensaje accionable. Sale con
  código **1** si hay errores bloqueantes (útil para scripts).
- `ohctl rename [--direct|--service] MAC [NOMBRE... | --clear]` — nombre
  personalizado persistente por MAC (máx. 64 caracteres; funciona aunque
  el dispositivo no esté conectado). El nombre puede ir sin comillas;
  `--clear` lo quita.
- `ohctl qr` — código QR para unirse a la red guardada, pintado en la
  terminal con zona tranquila de 4 módulos (fondos ANSI blanco/negro en
  consola interactiva; bloques Unicode si la salida está redirigida). La
  clave va dentro del QR, no se imprime en texto.
- `ohctl help` / `--help` — uso en español. Sin argumentos también
  muestra el uso, con código **2**.

## Códigos de salida

- `0` correcto
- `1` error de ejecución, incluido `stop`/`clients` sin hotspot en
  marcha y `diagnostics` con errores bloqueantes
- `2` uso incorrecto

## Limitaciones conocidas

- En modo directo, `ohctl clients` no aloja el motor: la lista sale del
  historial persistente que actualiza el proceso dueño del hotspot (app
  elevada u `ohctl start`), así que «conectado» es aproximado (visto
  hace menos de 2 minutos) y puede tardar unos segundos en reflejar
  altas/bajas. En modo servicio la lista es en vivo.
- Renombrar en modo directo con un hotspot en marcha en otro proceso
  puede pisarse si ese proceso guarda su historial después; ohctl avisa.
  Renombrar vía servicio o desde la app dueña lo evita.
- Clientes por ARP: presencia y tiempos aproximados, sin estadísticas
  de datos, hasta el driver propio.
- Sin instalador gráfico todavía: el servicio se instala con
  `scripts/instalar-servicio.ps1` o a mano con `sc.exe` (guía en
  `docs/historico/FASE2.md`).

## Red propia (experimental)

- `ohctl mode [ics|own]` — muestra/cambia el modo de red configurado.
- `ohctl dns [stats|reload]` — estadísticas del DNS propio / recarga de
  la lista de bloqueo (en vivo solo con el servicio).
- `ohctl leases` — concesiones DHCP vigentes y reservas.
- `ohctl reserve MAC [IP] [--name Nombre]` / `ohctl unreserve MAC` —
  reservas de IP fija (se aplican en el próximo arranque en red propia).

Guía completa: `docs/historico/FASE-RED-PROPIA.md`.

# Fase 2 — Servicio Windows, app sin administrador y clientes con memoria

Guía completa de la fase 2 de Open Hotspot: qué trae, cómo compilar,
cómo instalar el servicio, cómo probarlo paso a paso y qué reportar.
El detalle técnico del servicio y del protocolo IPC (seguridad del
pipe, DPAPI, métodos IPC, verificación del QR) está en
[FASE2-BLOQUE1.md](FASE2-BLOQUE1.md); esta guía es la de uso y prueba.
La guía del MVP sigue en [FASE1.md](FASE1.md) y el plan general en
[PLAN.md](../PLAN.md).

## Qué trae la fase 2

En la fase 1 la app corría entera como administrador y cerrar la
ventana apagaba el hotspot. En la fase 2 el motor vive en un servicio
Windows elevado y la app lo controla sin pedir permisos:

- **Servicio Windows `OpenHotspot`** (`src/OpenHotspot.Service/`,
  nombre visible «Open Hotspot», cuenta LocalSystem, arranque
  automático): aloja el motor (AP Wi-Fi Direct legacy + ICS, como en
  la fase 1) y atiende a la app y a `ohctl` por un named pipe local
  (`\\.\pipe\OpenHotspot.Service.v1`, JSON por líneas, con ACL para
  SYSTEM/administradores y el usuario interactivo local). Al parar el
  servicio o apagar Windows, el hotspot se detiene limpiamente.
- **App WPF sin administrador** (`asInvoker`): ya no sale el aviso UAC
  al abrirla. Controla el servicio por IPC; **cerrar la ventana no
  apaga el hotspot**, que sigue en marcha en el servicio. Si el
  servicio no está instalado, está detenido o no responde, la app lo
  explica, muestra los comandos para instalarlo y ofrece el **modo
  directo elevado** de la fase 1 como fallback (relanza la app como
  administrador con `--direct`).
- **`ohctl` por IPC con fallback**: cada comando dice en su primera
  línea qué modo usó (`Modo: servicio...` o `Modo: directo...`). Con
  servicio, `ohctl start` ya no se queda en primer plano ni necesita
  consola de administrador. Comandos nuevos: `diagnostics`,
  `rename` y `qr`, además de `start`/`stop`/`status`/`clients`.
  `--service` fuerza IPC y `--direct` fuerza el modo directo.
- **Clave Wi-Fi protegida con DPAPI** (ámbito máquina) en
  `%ProgramData%\OpenHotspot\settings.json`, con ACL restrictiva. Un
  `settings.json` de la fase 1 con la clave en claro se migra solo al
  cargarlo. La clave nunca va a los logs.
- **Clientes con memoria**: historial persistente por MAC en
  `%ProgramData%\OpenHotspot\clients.json` (primera/última vez visto,
  veces que ha aparecido, última IP), nombre personalizado editable
  en la app o con `ohctl rename`, fabricante por OUI (tabla reducida
  embebida) y aviso de «MAC aleatoria». El historial se ve aunque el
  dispositivo no esté conectado.
- **Nombre de dispositivo automático**: ICS no expone las concesiones
  DHCP, así que el nombre no puede venir de ahí. Al ver un cliente sin
  nombre, el motor lo busca en segundo plano (sin bloquear la lista) por
  mDNS inverso, NetBIOS NBSTAT, LLMNR inverso y DNS inverso, con
  timeouts cortos y reintentos espaciados (30 s, luego cada 60 s). El
  nombre encontrado se guarda en el historial por MAC y aparece en la
  lista en el siguiente refresco; el log dice qué método funcionó. El
  nombre personalizado siempre manda sobre el detectado. Limitación
  honesta: algunos Android (y cualquier dispositivo que no responda a
  esos protocolos, p. ej. con MAC aleatoria y servicios de nombre
  apagados) no anuncian nombre por ninguna vía; en ese caso queda el
  renombrado manual, que persiste igual.
- **QR de unión Wi-Fi propio** (sin NuGet): la app lo pinta junto a
  los ajustes y `ohctl qr` lo dibuja en la terminal. Escanearlo con
  el móvil conecta a la red sin teclear la clave.
- **Diagnóstico estructurado por severidad** (Correcto / Informativo
  / Aviso / Error) en la app y con `ohctl diagnostics`: adaptador
  Wi-Fi, servicio instalado/en marcha, ICS disponible, puerta de
  enlace del upstream, conflicto de subred, ICS en uso en otra parte
  y driver LWF ajeno. Los `Error` bloquean el arranque; los `Aviso`
  informan.
- **Tema claro / oscuro / sistema** en la app (preferencia por
  usuario en `%AppData%\OpenHotspot\app-preferences.json`).
- **Autoarranque del hotspot al iniciar el servicio** (casilla «al
  iniciar el servicio» en la app, ajuste `AutoStartOnServiceStart`,
  apagado por defecto): con el servicio en automático, el hotspot
  arranca solo al encender Windows, sin abrir la app. La casilla de
  la fase 1 («al abrir esta aplicación») sigue existiendo.

Lo que **no** trae esta fase: DHCP/DNS propios ni bloqueo por DNS
(ICS sigue aportando NAT + DHCP + DNS, con su subred impuesta), ni
instalador gráfico, ni driver propio. Ver «Limitaciones conocidas» y
«DHCP/DNS propios: diseño pendiente» al final.

Datos y logs en `%ProgramData%\OpenHotspot`: `settings.json`,
`clients.json` y `logs\openhotspot-YYYYMMDD.log`.

## Compilar

Requiere el SDK de .NET 10. Desde PowerShell, en la raíz del proyecto:

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Compila la solución completa en Release (Core + App + CLI + Servicio
+ spikes) sin paquetes NuGet y al final imprime las rutas reales de
`OpenHotspot.exe` (app), `ohctl.exe` (CLI) y
`OpenHotspot.Service.exe` (servicio), además de los comandos para
instalar el servicio y la referencia a los scripts de `scripts\`.

Si `build.ps1` te llegó como `build.ps1.txt`, renómbralo quitando el
`.txt` antes de ejecutarlo (Muse no puede escribir scripts
directamente en tu PC; lo mismo vale para los scripts de `scripts\`,
que llegan como `.ps1.txt`).

Rutas resultantes, relativas a la raíz del proyecto:

```
src\OpenHotspot.App\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.exe
src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe
src\OpenHotspot.Service\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.Service.exe
```

Ojo: el servicio queda registrado apuntando a esa ruta del exe. Si
mueves la carpeta del proyecto o borras `bin\`, el servicio dejará de
arrancar hasta que lo reinstales con la ruta nueva. Y para recompilar
con el servicio en marcha puede hacer falta pararlo antes
(`sc.exe stop OpenHotspot`), porque el exe en uso queda bloqueado.

## Instalar el servicio

Solo hace falta una vez (y cada vez que cambie la ruta del exe).
Necesitas una consola de administrador: abre PowerShell con
«Ejecutar como administrador».

### Opción A: script (recomendada)

Renombra `scripts\instalar-servicio.ps1.txt` a
`scripts\instalar-servicio.ps1` si aún lleva el `.txt`, y desde la
raíz del proyecto, en PowerShell de administrador:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\instalar-servicio.ps1
```

El script es idempotente: comprueba que eres administrador y que
existe el exe del servicio (si no, te dice que compiles primero con
`build.ps1`), y según el estado previo crea el servicio, actualiza su
ruta si ya existía apuntando a otro sitio, o lo deja como está si ya
está bien; al final lo arranca y verifica que responde. Puedes
ejecutarlo las veces que quieras sin romper nada.

### Opción B: a mano con sc.exe

Es exactamente lo que muestra la app cuando no detecta el servicio.
Sustituye `<ruta>` por la ruta real que imprime `build.ps1` (en tu PC
será algo como
`D:\Programacion\Mis Proyectos\Open Hotspot\src\OpenHotspot.Service\bin\Release\net10.0-windows10.0.19041.0\OpenHotspot.Service.exe`):

```powershell
sc.exe create OpenHotspot binPath= "<ruta>\OpenHotspot.Service.exe" start= auto DisplayName= "Open Hotspot"
sc.exe description OpenHotspot "Punto de acceso Wi-Fi de Open Hotspot."
sc.exe start OpenHotspot
```

Detalles que importan: el espacio después de `binPath=`, `start=` y
`DisplayName=` es obligatorio en `sc.exe`; las comillas protegen la
ruta con espacios; `start= auto` hace que el servicio arranque con
Windows; por defecto corre como LocalSystem, que es lo que necesita
(no añadas `obj=`).

### Verificar que quedó instalado

En cualquier consola (sin administrador):

```powershell
sc.exe query OpenHotspot
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe status
```

`sc.exe query` debe mostrar `STATE : 4 RUNNING`. `ohctl status` debe
empezar con `Modo: servicio Open Hotspot por IPC (sin administrador...)`
y mostrar el estado del hotspot (detenido, si aún no lo has iniciado),
las conexiones disponibles y el diagnóstico. Si `ohctl` dice que usa
el modo directo, el servicio no está respondiendo: revisa el
diagnóstico que imprime y el log en
`%ProgramData%\OpenHotspot\logs`.

También puedes verlo en `services.msc` como «Open Hotspot», en
automático y en ejecución.

## Desinstalar el servicio

### Opción A: script

En PowerShell de administrador, desde la raíz del proyecto (renombra
antes el `.ps1.txt` si hace falta):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\desinstalar-servicio.ps1
```

Detiene primero el hotspot/servicio de forma ordenada (parar el
servicio detiene el hotspot limpiamente: ICS off, AP off, historial
guardado) y después elimina el servicio. Es idempotente: si el
servicio no existe, lo dice y no falla. **No borra** ajustes ni logs:
`%ProgramData%\OpenHotspot` queda intacto, así que al reinstalar
recuperas SSID, clave, historial de clientes y preferencias.

### Opción B: a mano

En PowerShell de administrador:

```powershell
sc.exe stop OpenHotspot
sc.exe delete OpenHotspot
```

Si el hotspot estaba activo, `sc.exe stop` lo detiene limpiamente
antes de salir. Tras `delete`, `sc.exe query OpenHotspot` debe decir
que el servicio especificado no existe (error 1060). La app y `ohctl`
volverán a ofrecer el modo directo elevado hasta que reinstales.

## Modo fallback directo (sin servicio)

Es el modo de la fase 1, conservado entero como red de seguridad:

- En la **app**: si no hay servicio (no instalado, detenido o sin
  respuesta) y la app no está elevada, aparece un aviso con el motivo,
  los comandos de instalación copiables y el botón «Usar modo directo
  (administrador)», que relanza la app elevada (`runas` + `--direct`)
  tras el aviso UAC. En modo directo el motor vive en la propia app:
  **cerrar la ventana detiene el hotspot**. El botón «Volver a
  comprobar» reintenta la detección sin reiniciar la app (útil tras
  instalar el servicio con la app abierta).
- En **`ohctl`**: si el servicio no está instalado o está detenido,
  cae al modo directo y lo dice en la línea `Modo:`. Ahí `start` se
  queda en primer plano hasta Enter, Ctrl+C o un `ohctl stop` desde
  otra consola, y puede requerir consola de administrador.
- Si el servicio consta en marcha pero no responde (o el pipe lo
  atiende otro proceso), ni la app ni `ohctl` caen en silencio al
  modo directo: informan del problema, porque podría haber un hotspot
  del servicio en marcha con el que el directo chocaría.
- Arrancar en un modo con un hotspot ya en marcha en el otro se
  detecta y se explica antes de tocar nada.

Para depurar el servicio sin instalarlo:
`OpenHotspot.Service.exe --console` lo ejecuta en primer plano
(Enter o Ctrl+C para parar; consola de administrador si vas a
arrancar el hotspot desde ahí; el IPC responde sin elevar, así que la
app y `ohctl` lo controlan igual que al servicio instalado).

## Prueba paso a paso

Hazla en este orden; cada paso dice qué deberías ver. Si algo difiere,
anota el paso y el mensaje exacto (ver «Qué reportar»).

### 1. Compilar e instalar

1. `powershell -ExecutionPolicy Bypass -File .\build.ps1` → compila
   con 0 errores e imprime las rutas de app, CLI y servicio.
2. Instala el servicio con el script o con `sc.exe` (arriba), en
   PowerShell de administrador.
3. `sc.exe query OpenHotspot` → `STATE : 4 RUNNING`.
4. `ohctl.exe status` (sin administrador) → primera línea
   `Modo: servicio Open Hotspot por IPC...`, hotspot detenido,
   conexiones listadas y diagnóstico sin errores bloqueantes.

### 2. App sin UAC, con servicio

1. Ejecuta `OpenHotspot.exe`. **No debe pedir administrador.** Debe
   abrir en modo servicio, con tus ajustes de la fase 1 (SSID, clave,
   conexión a compartir) ya cargados.
2. Revisa SSID/clave y la conexión a compartir (la que tenga
   internet). Si el diagnóstico muestra un `Error` (p. ej. conflicto
   de subred), resuélvelo antes de iniciar; los `Aviso` no bloquean.
3. Pulsa **Iniciar**. El estado pasa a Activo con tu SSID; los campos
   SSID/clave/conexión quedan deshabilitados mientras esté activo.

### 3. QR escaneado y cliente conectado

1. Con el hotspot activo (o antes de iniciarlo), apunta la cámara del
   móvil al código QR de la app. Debe ofrecer unirse a tu SSID sin
   teclear la clave; acepta y comprueba que el móvil navega.
2. En la app, el móvil aparece en la lista de clientes en unos
   segundos: nombre o fabricante (o «MAC aleatoria»), IP, MAC, tiempo
   de sesión y veces que ha aparecido.
3. Repite la conexión a mano con la clave si el QR fallara, y anota
   qué hizo el móvil al escanear (esto valida el codificador QR
   propio, verificado en la VM pero pendiente de escaneo real).

### 4. Cerrar la app con el hotspot activo

1. Con el móvil navegando a través del hotspot, cierra la ventana de
   la app. El hotspot **sigue activo**: el móvil sigue navegando y el
   SSID sigue visible.
2. Vuelve a abrir la app (sin UAC): debe mostrar el hotspot Activo con
   su tiempo en marcha y el cliente conectado, tal como lo dejó el
   servicio.

### 5. Renombrar e historial

1. En la fila del móvil, escribe un nombre personalizado (p. ej.
   «Móvil de Leo») y confirma con Enter o «Guardar nombre». Debe
   quedarse guardado.
2. Desconecta el móvil del Wi-Fi y espera un poco: la fila pasa al
   historial (atenuada, con «última vez visto»); con «Mostrar
   historial» puedes ocultarla y volver a mostrarla.
3. Detén el hotspot y vuelve a iniciarlo; reconecta el móvil: debe
   reaparecer con tu nombre personalizado y «veces que ha aparecido»
   incrementado. El nombre sobrevive a reiniciar app y servicio
   (vive en `clients.json`).
4. Opcional por consola: `ohctl.exe clients --history` lista todo el
   historial y `ohctl.exe rename <MAC> Otro nombre` (o `--clear` para
   quitarlo) hace lo mismo que la app.

### 6. Temas

1. Cambia el tema en la app entre claro, oscuro y sistema: la ventana
   (incluida la barra de título) sigue el tema al momento, y el QR
   sigue negro sobre blanco también en oscuro.
2. En «sistema», cambia el tema de Windows (Configuración →
   Personalización → Colores): la app lo sigue sin reiniciar.
3. Cierra y abre la app: el tema elegido se recuerda.

### 7. CLI por IPC y fallback

Sin administrador, desde la raíz del proyecto (ajusta la ruta):

```powershell
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe status
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe diagnostics
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe clients
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe qr
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe stop
.\src\OpenHotspot.Cli\bin\Release\net10.0-windows10.0.19041.0\ohctl.exe start
```

- Todas deben decir `Modo: servicio...` y `start` debe devolver el
  control enseguida (el hotspot vive en el servicio; cerrar la
  consola no lo apaga). `diagnostics` sale con código 1 solo si hay
  errores bloqueantes.
- `ohctl qr` pinta el QR en la terminal; escanéalo también si puedes.
- Fallback: para el servicio (`sc.exe stop OpenHotspot`, como
  administrador) y repite `ohctl status` y abre la app: ambos deben
  explicar que el servicio está detenido y ofrecer/usar el modo
  directo. En la app, prueba el botón «Usar modo directo
  (administrador)»: tras el UAC, inicia y detén el hotspot como en la
  fase 1, y comprueba que cerrar esa ventana sí lo detiene. Después
  vuelve a arrancar el servicio (`sc.exe start OpenHotspot`) y usa
  «Volver a comprobar» en la app sin elevar para volver al modo
  servicio.

### 8. Autoarranque con el servicio y reinicio de Windows

1. En la app (modo servicio), activa la casilla de autoarranque «al
   iniciar el servicio» y detén el hotspot si estaba activo.
2. Reinicia el servicio: `sc.exe stop OpenHotspot` y
   `sc.exe start OpenHotspot` (administrador). Sin abrir la app, el
   SSID debe aparecer en unos segundos y el móvil debe poder conectar
   y navegar. `ohctl status` lo confirma.
3. Prueba completa: reinicia Windows. Al llegar al escritorio, sin
   abrir la app, el servicio (automático) debe haber arrancado el
   hotspot solo: SSID visible, móvil conecta y navega, y al abrir la
   app (sin UAC) se ve Activo.
4. Si no quieres que arranque siempre, desactiva la casilla; el
   servicio seguirá en automático pero el hotspot solo arrancará
   cuando tú lo inicies.

### 9. Detener y dejar limpio

1. Detén el hotspot desde la app u `ohctl stop`: el SSID desaparece,
   el móvil se desconecta y tu red queda como estaba (sin ICS
   residual).
2. Repite la prueba en los dos escenarios de la fase 0/1: repetidor
   Wi-Fi→Wi-Fi y upstream por USB tethering.

## Qué reportar

Como en fases anteriores: redirige salidas a la carpeta `logs\` del
proyecto y avisa; Muse la lee directamente de tu PC.

- **Log principal**: `%ProgramData%\OpenHotspot\logs\openhotspot-YYYYMMDD.log`
  (el de hoy). Si algo falla, copia ese archivo a `logs\` del
  proyecto. No contiene la clave Wi-Fi.
- **Salidas de consola**: la de `build.ps1`, la de los scripts de
  instalación/desinstalación y la de los `ohctl` que pruebes
  (p. ej. `ohctl status > logs\ohctl-status.txt`). Recuerda que
  `ohctl qr` pinta un QR que contiene la clave: no hace falta
  compartir esa salida.
- **Por paso de la prueba**: ¿la app abrió sin UAC?, ¿el QR conectó el
  móvil a la primera?, ¿al cerrar la app el móvil siguió navegando?,
  ¿el nombre personalizado y el historial sobrevivieron a
  detener/iniciar?, ¿los temas se aplicaron y se recordaron?, ¿el
  autoarranque funcionó al reiniciar el servicio y al reiniciar
  Windows?, ¿`ohctl` dijo `Modo: servicio` y el fallback directo
  funcionó con el servicio parado?, ¿al detener quedó todo limpio?
- Cualquier aviso o error tal como se mostró (texto exacto o captura),
  y en qué escenario: repetidor Wi-Fi→Wi-Fi o upstream USB.

## Limitaciones conocidas

- **Sin instalador gráfico todavía**: el servicio se instala con el
  script de `scripts\` o a mano con `sc.exe`, y queda apuntando a la
  carpeta de build. Instalador (WiX/NSIS) es trabajo posterior.
- **ICS sigue mandando en la red**: NAT + DHCP + DNS son los de
  Windows ICS, con su subred impuesta (si tu upstream ya usa esa
  subred, la app avisa y no arranca hasta resolverlo) y sin control
  por cliente ni estadísticas de datos. Un driver LWF de otro hotspot
  puede bloquear el NAT de ICS: se detecta y se avisa, no se
  deshabilita nada automáticamente.
- **Clientes por tabla ARP**: presencia y tiempos de sesión son
  aproximados (visto en ARP hace < 90 s = conectado). El nombre de
  dispositivo se descubre por mDNS/NetBIOS/LLMNR/DNS inverso (ICS no da
  los nombres DHCP), pero no todos los dispositivos responden: si el
  tuyo no aparece con nombre en un minuto, renómbralo a mano. La tabla de
  fabricantes por OUI es reducida: si el fabricante no está, sale sin
  nombre; con MAC aleatoria cada MAC es un «dispositivo» distinto
  para el historial.
- **DPAPI ámbito máquina + ACL**: copiar `settings.json` a otro PC no
  revela la clave, y otro usuario local sin acceso al archivo no puede
  descifrarla; un administrador, SYSTEM o malware corriendo como tú
  sí podrían (es tu máquina). Ver detalle en
  [FASE2-BLOQUE1.md](FASE2-BLOQUE1.md).
- **Varias sesiones interactivas simultáneas** (cambio rápido de
  usuario) comparten el control del hotspot: la ACL del pipe admite a
  cualquier usuario interactivo local, compromiso necesario para que
  el servicio pueda arrancar con Windows antes de que inicies sesión.
  En un PC de un solo usuario no cambia nada.
- **QR hasta versión 10-M** (213 bytes de payload): suficiente para el
  SSID/clave máximos en ASCII; solo SSID/clave con muchos caracteres
  multibyte pueden no caber, y entonces la app lo explica en vez de
  pintar un QR inútil.
- En tema oscuro, algunos controles nativos de WPF (barras de
  desplazamiento, desplegables) conservan parte del aspecto del
  sistema. El estado se sondea cada 3 s: cambios hechos desde `ohctl`
  u otra ventana tardan hasta eso en verse en la app.
- Todo lo de Windows de esta fase (AP e ICS desde la sesión 0 del
  servicio LocalSystem, pipe, DPAPI, QR escaneado, temas) está
  compilado y revisado, y el QR/IPC/historial verificados en la VM,
  pero la prueba real es la de arriba en tu PC. Si WinRT pusiera
  pegas al AP en sesión 0, el fallback sería un proceso ayudante en la
  sesión interactiva o seguir en modo directo; el IPC no cambiaría.

## DHCP/DNS propios: diseño pendiente (fases 3+)

El plan original ([PLAN.md](../PLAN.md)) preveía para la fase 2 un DHCP
propio con rango configurable y reservas, y un DNS propio con bloqueo
de anuncios/malware. **No están entregados en esta fase y no se
prometen**: lo entregado es el servicio + IPC + app sin administrador
+ clientes con memoria + QR + diagnóstico. Esto es lo que queda
diseñado y por qué no convive sin más con lo actual:

- **El choque con ICS**: ICS ya reparte IPs por su DHCP, anuncia su
  propio DNS/gateway y hace NAT sobre su subred impuesta. Si
  levantáramos nuestro DHCP (UDP 67) y DNS (UDP 53) sobre la misma
  interfaz downstream, habría dos servidores DHCP compitiendo (el
  cliente acepta la primera oferta: IPs y DNS impredecibles) y el DNS
  anunciado por ICS seguiría ganando para quien lo use. No es un
  problema de código, es de convivencia en la misma red.
- **La salida prevista es un interruptor de modo**: «modo ICS» (el
  actual, estable) y «modo red propia» (experimental): sin ICS, con
  nuestro DHCP/DNS en el servicio y un reenvío interino sin driver
  (a evaluar: WinNAT/HNS) hasta que el driver NDIS propio de la fase
  3 aporte NAT/firewall/límites por cliente de verdad. Antes de
  construirlo toca un spike que valide ese reenvío en tu PC; si no
  funciona, la red propia espera a la fase 3 y esta fase se queda con
  lo entregado.
- **Qué traería cuando llegue**: pool DHCP configurable con leases
  persistentes y reservas por MAC (IP fija), nombre de dispositivo
  desde DHCP, DNS con caché, upstream configurable y listas de
  bloqueo (mejor esfuerzo: quien use DNS-over-HTTPS en el navegador
  se lo salta, como en cualquier producto), y diagnósticos de
  gateway/DNS/portal cautivo más finos. Todo eso se apoya en el
  servicio y el historial de clientes de esta fase, que ya están.

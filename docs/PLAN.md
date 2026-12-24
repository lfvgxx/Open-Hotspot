# Open Hotspot — Plan completo por fases

Plan de construcción de **Open Hotspot**, una aplicación propia para Windows que
busca paridad funcional con Connectify Hotspot, incluido un driver propio.
Basado en el análisis clean-room de la fase 1
(`analysis/INVENTORY.md`, `analysis/ARCHITECTURE.md`, `analysis/FEATURES.md`).

Fecha del plan: 2026-12-23. Los requisitos de firma de drivers y los precios de
certificados citados se verificaron en la web en esa fecha (fuentes al final).

---

## 1. Objetivo, principios y alcance

### 1.1 Objetivo

Construir, por fases verificables, una aplicación de hotspot para Windows 10/11
x64 que acabe ofreciendo el mismo conjunto de funciones observables que
Connectify Hotspot 27: crear un punto de acceso Wi-Fi con SSID/contraseña
propios, compartir una conexión (Wi-Fi, Ethernet, módem, VPN), gestionar
clientes, y controlar la red de los clientes (NAT, firewall, DHCP, DNS,
estadísticas, límites) con un driver NDIS propio.

El proyecto vive en `D:\Programacion\Mis Proyectos\Open Hotspot` en el PC de
Leo. Cada fase entrega algo usable o una respuesta de viabilidad; ninguna fase
depende de «terminar todo» para tener valor.

### 1.2 Principios clean-room

1. **Código, assets, textos y marca 100 % propios.** Del producto analizado
   solo tomamos la especificación funcional observable (qué hace) y el
   conocimiento de qué APIs públicas de Windows usa (Wi-Fi Direct legacy,
   NDIS LWF). No se copia código, recursos, iconos, cadenas ni diseño visual.
2. **Nada de saltar licencias.** La activación/límites PRO/MAX de Connectify
   quedan fuera de alcance: ni se analizan ni se imitan mecanismos de
   licenciamiento ajenos. Open Hotspot tendrá su propio modelo (gratis,
   donaciones o licencia propia, a decidir en la fase 5).
3. **APIs públicas y documentadas primero.** Wi-Fi Direct
   (`Windows.Devices.WiFiDirect`), ICS (`INetSharingManager`), IPHLPAPI, NDIS
   6.x con el WDK oficial y su sample público de filtro LWF como referencia de
   aprendizaje (licencia MIT de Microsoft), no el binario de nadie.
4. **Seguridad por diseño.** El servicio elevado y el driver son superficie de
   ataque local: IPC con ACL, validación estricta de IOCTLs, parsers de
   DHCP/DNS con fuzzing, secretos con DPAPI. Un driver con un bug de seguridad
   es peor que no tener driver.
5. **Verificable en el PC de Leo.** Muse escribe código, scripts y CI; Leo
   compila y prueba en Windows. Cada tarea deja un script (`.bat`/`.ps1`) y un
   criterio de aceptación comprobable, para que el ciclo
   «Muse escribe → Leo ejecuta → Leo pega el log» sea corto.

### 1.3 Alcance de paridad (funciones objetivo)

Tomado de `analysis/FEATURES.md`, agrupado. La columna de fase indica dónde se
consigue cada función (detalle en la sección 4).

**Hotspot básico**
- SSID y contraseña propios, generador de contraseña, QR de unión,
  iniciar/detener, pausar/reanudar. *(Fase 1)*
- Elegir conexión a compartir (Wi-Fi, Ethernet, módem, VPN) con selección
  automática; repetidor (compartir la misma Wi-Fi) y modo wired/router.
  *(Fases 1 y 4)*
- Modos routed (NAT), bridged (puente) y repetidor; canal Wi-Fi visible.
  *(NAT: fases 1/3; bridged: fase 4)*

**Clientes**
- Lista de clientes conectados e históricos: nombre, fabricante por MAC,
  IP/MAC, tiempo conectado, datos usados, renombrar, IP fija, copiar IP.
  *(Fases 1–3 según el dato)*
- Permitir/bloquear internet y acceso a red local por cliente. *(Fase 3)*
- Estadísticas por cliente y actividad en vivo (tasa de transferencia).
  *(Fase 3)*

**Red y seguridad**
- DHCP propio con rango configurable; DNS propio con bloqueo de
  anuncios/malware y DNS personalizado. *(Fase 2)*
- Firewall por cliente/puerto/protocolo; UPnP IGD; modo stealth; «low data».
  *(Fases 3–4)*
- IPv6: off, bridge, routed/NAT, proxy. *(Fase 4)*
- Detección de portal cautivo, estado DNS/gateway, diagnósticos. *(Fases 2 y 4)*

**Producto**
- Arranque con Windows, auto-inicio del hotspot, bandeja del sistema,
  notificaciones, temas claro/oscuro/sistema, idiomas, tutorial, CLI,
  centro de ayuda, ajustes de energía, límites de uso por interfaz/red.
  *(Fases 1, 4 y 5)*

Fuera de alcance permanente: compatibilidad binaria o de configuración con
Connectify, importar sus ajustes, y cualquier función que dependa de sus
servidores (cuentas, licencias, telemetría).

---

## 2. Arquitectura objetivo

### 2.1 Componentes propios

```
┌──────────────────────── sesión de usuario ─────────────────────────┐
│ OpenHotspot.App (C#/.NET, WPF)                                     │
│   ventana principal, bandeja, QR, ajustes, lista de clientes       │
│ ohctl.exe (CLI C#) ── start/stop/status/clients/...                │
│        │  named pipe con ACL (solo usuario actual + admins)        │
├────────┼───────────────────────────────────────────────────────────┤
│ OpenHotspot.Service (C#/.NET, servicio Windows, LocalSystem)       │
│   estado, ajustes, orquestación, clientes, estadísticas, logs      │
│   ├─ HotspotEngine: AP Wi-Fi Direct legacy (WinRT)                 │
│   ├─ SharingEngine: ICS (fase 1) → NAT propio (fase 3)             │
│   ├─ NetServices: DHCPv4/v6 + DNS con bloqueo (fase 2)             │
│   └─ DriverClient: IOCTLs al driver, reglas, contadores            │
├────────────────────────────────────────────────────────────────────┤
│ ohfilter.sys (C, NDIS 6.x LightWeight Filter)        [fase 3+]     │
│   intercepta paquetes en adaptadores upstream y del AP;            │
│   clasifica, cuenta, limita y desvía a user-mode para NAT          │
└────────────────────────────────────────────────────────────────────┘
Instalador: WiX o NSIS propio, instala servicio + app (+ driver en fase 3+)
```

Decisiones clave y por qué:

- **UI y servicio en C#/.NET moderno** (la versión LTS vigente al empezar,
  hoy .NET 10): Leo conoce C#, hay proyección WinRT oficial para Wi-Fi
  Direct, COM interop para ICS, y `Worker Service` para el servicio. WPF para
  la UI: maduro, buen soporte de bandeja/temas, sin la fricción de empaquetado
  de WinUI 3 para una app que instala un servicio. Si más adelante se quiere
  una UI web como la de referencia, WebView2 se puede añadir sin cambiar el
  servicio; no es necesario para la paridad funcional.
- **Servicio separado y elevado**: crear el AP, tocar ICS, abrir UDP 67/53 e
  instalar el driver requieren privilegios. La UI corre sin admin y habla con
  el servicio por un named pipe con ACL y un protocolo de mensajes versionado
  (JSON sobre el pipe al principio; binario solo si hace falta).
- **DHCP/DNS en C# dentro del servicio** (o proceso hijo): el volumen de un
  hotspot doméstico es bajo; no hace falta Rust ni un proceso aparte al
  principio. Si el rendimiento o el aislamiento lo piden, se separa después.
  Evita añadir un toolchain que hoy no está en el PATH de Leo.
- **Motor NAT en user-mode (C++ nativo o C# con buffers) + driver fino**:
  el driver LWF clasifica y cuenta paquetes y desvía el tráfico de clientes a
  user-mode, donde vive la lógica NAT/firewall/límites (más fácil de depurar
  que en kernel). Es el mismo espíritu arquitectónico que el análisis
  observó, con diseño y código propios. El precio es rendimiento: suficiente
  para uso doméstico, no para saturar enlaces gigabit con paquetes pequeños.
  Optimizar (NAT en kernel para flujos establecidos) sería una fase posterior
  opcional, no necesaria para la paridad.
- **Driver en C con NDIS 6.x**: es el modelo soportado para filtrado L2 en
  Windows 10/11. Alternativa considerada: callout de WFP (Windows Filtering
  Platform), bueno para firewall L3/L4 pero no ve tramas Ethernet ni permite
  bridging/estadísticas L2 con la misma naturalidad. Se elige LWF como pieza
  principal; WFP solo si una función concreta lo exige.
- **Persistencia**: JSON para ajustes en `%ProgramData%\OpenHotspot`, SQLite
  para historial de clientes/estadísticas (desde la fase 2/3). Logs rotativos
  en la misma carpeta. Contraseña del hotspot protegida con DPAPI (ámbito
  máquina, porque la usa el servicio).

### 2.2 Qué aporta Windows en cada fase

| Fase | Mecanismo del sistema | Qué nos da | Qué falta |
|---|---|---|---|
| 0–1 | Wi-Fi Direct legacy AP (WinRT) | SSID/passphrase, grupo autónomo, eventos de cliente | — |
| 0–1 | ICS (`INetSharingManager`, COM HNetCfg) | NAT + DHCP + DNS del sistema | Sin control por cliente ni estadísticas |
| 2 | Sockets UDP propios (67/53) | DHCP/DNS nuestros, bloqueo por DNS | Convivencia con ICS: ver riesgo 6.2 |
| 3 | Driver NDIS LWF propio | Interceptación de paquetes, contadores, límites | Firma para distribuir (sección 5) |
| 4 | APIs de red (IPHLPAPI, WLAN, energía) | Diagnóstico, canal, portal cautivo, suspensión | — |

### 2.3 Estructura del repositorio y flujo de trabajo

```
Open Hotspot/
├─ src/
│  ├─ OpenHotspot.App/          (WPF)
│  ├─ OpenHotspot.Service/      (servicio + motores)
│  ├─ OpenHotspot.Core/         (modelos, protocolo IPC, ajustes)
│  ├─ OpenHotspot.NetServices/  (DHCP/DNS)
│  ├─ ohctl/                    (CLI)
│  └─ driver/                   (ohfilter: C + INF)        [fase 3]
├─ installer/                   (WiX o NSIS)
├─ scripts/                     (build.ps1, test.ps1, dev-install.ps1…)
├─ tests/                       (unitarios + guiones de prueba manual)
└─ docs/                        (este plan, decisiones, matriz de adaptadores)
```

- **Build reproducible**: `scripts/build.ps1` compila todo con un comando;
  versiones de SDK fijadas en `global.json`. Muse puede compilar el código
  .NET en su VM Linux para cazar errores de compilación antes de pasarlo,
  pero la prueba real (AP, ICS, driver) solo ocurre en el PC de Leo.
- **CI en GitHub Actions** (`windows-latest`): compila app/servicio/CLI y,
  desde la fase 3, el driver con firma de prueba (test-signing) usando el WDK
  como paquete NuGet. Sin secretos de firma de producción en CI. Los
  artefactos de CI sirven para que Leo descargue builds sin compilar, si su
  conexión lo permite; el camino principal sigue siendo compilar en local.
- **Git desde el día 1**, con commits por tarea y ramas por fase. El repo
  puede ser privado; publicar el código es decisión de la fase 5.

---

## 3. Cómo leer las fases

Cada fase tiene: objetivo, tareas en orden (con quién hace qué: **[Muse]**
escribe código/scripts/documentación; **[Leo]** ejecuta en su PC y reporta;
**[Ambos]** iteramos sobre logs), entregables, criterios de aceptación
verificables, y riesgos/dependencias. Una fase no se da por cerrada hasta que
sus criterios se cumplen en el PC de Leo con un cliente real (móvil u otro
portátil).

La estimación de esfuerzo de cada fase está en la sección 6, en sesiones de
2–4 horas de trabajo a tiempo parcial. Son rangos honestos, no fechas.

---

## 4. Fases

### Fase 0 — Spikes de viabilidad

**Objetivo:** responder, con código desechable, las tres preguntas que pueden
matar el proyecto antes de construir nada serio.

**Tareas, en orden:**

1. **[Muse]** Esqueleto del repo: solución .NET, `global.json`,
   `scripts/build.ps1`, README de desarrollo. **[Leo]** Instalar el SDK de
   .NET vigente si falta y compilar el esqueleto.
2. **[Muse]** Spike A — AP Wi-Fi Direct legacy desde C#: programa de consola
   que publica un SSID de prueba con passphrase (LegacySettings + grupo
   autónomo), lista eventos de cliente conectado/desconectado y se detiene
   limpio. **[Leo]** Ejecutarlo como administrador y conectar el móvil.
3. **[Muse]** Spike B — ICS por COM: enumerar conexiones con
   `INetSharingManager`, habilitar ICS entre el adaptador upstream elegido y
   el adaptador virtual Wi-Fi Direct creado en el spike A, y deshabilitarlo
   al salir. **[Leo]** Ejecutarlo y comprobar que el móvil navega.
4. **[Muse]** Spike C — inventario del adaptador de Leo: capacidades Wi-Fi
   Direct, bandas/canales, comportamiento en modo repetidor (AP + cliente
   simultáneos en el mismo adaptador), qué pasa al suspender/reanudar.
   **[Leo]** Ejecutar y pegar la salida.
5. **[Ambos]** Registrar resultados y decisiones en `docs/decisiones.md`:
   ¿AP viable en su hardware?, ¿ICS viable?, ¿repetidor viable?, ¿hace falta
   un helper nativo C++/WinRT o basta la proyección C#?

**Entregables:** repo compilable, tres spikes ejecutados, documento de
decisiones con la matriz inicial de compatibilidad.

**Criterios de aceptación:**
- El móvil ve el SSID de prueba, se conecta con la passphrase y aparece en los
  eventos de cliente.
- Con ICS activo, el móvil tiene internet a través del PC; al detener el
  spike, ICS queda como estaba (sin dejar la red del PC rota).
- Sabemos si el adaptador de Leo soporta repetidor y en qué banda/canal.

**Riesgos/dependencias:** el adaptador/driver Wi-Fi de Leo puede no soportar
Wi-Fi Direct legacy o repetidor (es la causa clásica de «el hotspot no
arranca»); ICS puede estar deshabilitado por política o en conflicto con
software de VPN/virtualización. Si el spike A falla en su hardware, hay que
decidir: fallback a Mobile Hotspot del sistema, otro adaptador USB para
desarrollar, o replantear. Mejor saberlo en la semana 1 que en el mes 6.

### Fase 1 — MVP: hotspot funcional con ICS

**Objetivo:** una app instalable y usable a diario por Leo: crear el hotspot,
compartir internet, ver clientes, arrancar con Windows. Sin driver todavía.

**Tareas, en orden:**

1. **[Muse]** `OpenHotspot.Core`: modelos (ajustes, estado, cliente),
   protocolo IPC versionado, persistencia JSON + DPAPI, logging rotativo.
2. **[Muse]** `OpenHotspot.Service`: servicio Windows que hospeda
   HotspotEngine (Wi-Fi Direct) y SharingEngine (ICS), con máquina de estados
   (detenido/arrancando/activo/pausado/error) y recuperación ante fallos
   (reintentos, limpieza de ICS al parar).
3. **[Muse]** Detección de adaptadores y selección de upstream: enumerar
   interfaces (Ethernet, Wi-Fi, módem, VPN), marcar cuál tiene internet,
   selección automática con override manual.
4. **[Muse]** Clientes v1: eventos Wi-Fi Direct + tabla de vecinos
   (`GetIpNetTable2`) para IP/MAC, fabricante por OUI (base reducida propia),
   tiempo conectado. Sin estadísticas de datos (ICS no las expone).
5. **[Muse]** `OpenHotspot.App` (WPF): ventana principal (SSID, contraseña
   con generador y mostrar/ocultar, selector de conexión, iniciar/detener/
   pausar, estado, canal), QR de unión generado localmente, lista de
   clientes, bandeja del sistema con menú, notificaciones de cliente
   conectado, tema claro/oscuro/sistema.
6. **[Muse]** `ohctl` CLI: `start`, `stop`, `status`, `clients` contra el
   mismo IPC.
7. **[Muse]** Arranque con Windows y auto-inicio del hotspot (opcional,
   apagado por defecto); restauración de estado tras reinicio/suspensión.
8. **[Muse]** Instalador v1 (WiX o NSIS): instala servicio + app + CLI,
   desinstalación limpia que revierte ICS. Sin firma de código aún (ver
   riesgo SmartScreen, sección 7).
9. **[Leo]** Pruebas con clientes reales (móvil, otro PC): navegar, vídeo,
   reconexión, suspender el PC con el hotspot activo, cambiar de upstream,
   modo repetidor si el spike C lo permitió. **[Ambos]** corregir fallos.

**Entregables:** instalador v0.1, app + servicio + CLI, guía de uso breve.

**Criterios de aceptación:**
- Instalar en limpio, crear hotspot con SSID/contraseña propios, conectar el
  móvil por QR y navegar, todo sin tocar configuración de Windows a mano.
- Detener el hotspot deja la red del PC como estaba; desinstalar no deja
  servicio ni ICS residual.
- La UI no requiere admin; el servicio sobrevive a cerrar sesión y a
  suspensión/reanudación sin dejar el AP fantasma.
- `ohctl status/clients` coincide con lo que muestra la UI.

**Riesgos/dependencias:** ICS impone su subred y su DHCP (no configurable);
algunos adaptadores no hacen repetidor; Windows puede apagar el adaptador
virtual por energía. Todo eso se documenta como limitación conocida de la
v0.1, no se persigue hasta la fase 3.

### Fase 2 — Red propia: DHCP, DNS y clientes con memoria

**Objetivo:** que el direccionamiento y la resolución de nombres sean
nuestros: DHCP configurable con reservas, DNS con bloqueo de
anuncios/malware, historial de clientes. Es la base que la fase 3 necesita
para que el NAT propio tenga sentido.

**Aviso de diseño:** DHCP/DNS propios conviven mal con el ICS de la fase 1
(ICS ya reparte IPs y anuncia su DNS). Por eso esta fase se construye tras un
interruptor de modo: «modo ICS» (fase 1, estable) y «modo red propia»
(experimental hasta la fase 3). En modo red propia, el reenvío interino se
resuelve con lo que el spike de la tarea 1 demuestre viable; la solución
definitiva llega con el driver.

**Tareas, en orden:**

1. **[Muse]** Spike D — reenvío sin ICS y sin driver: evaluar WinNAT/HNS
   (la NAT que usa Hyper-V/WSL) como puente interino: crear NAT, enrutar el
   adaptador del AP, medir qué se puede controlar. **[Leo]** probarlo.
   Resultado: decisión documentada (puente viable o esperar al driver).
2. **[Muse]** Servidor DHCPv4 propio: pool configurable, leases persistentes,
   reservas por MAC (IP fija), opciones (gateway, DNS, dominio), detección de
   conflictos, logs. Tests unitarios del parser de paquetes + fuzzing básico.
3. **[Muse]** Servidor DNS propio: caché, reenvío a upstream configurable,
   hosts estáticos, listas de bloqueo (formato hosts, actualización manual
   desde URL que Leo elija; la lista es de Leo, no copiamos la de nadie),
   estadísticas de consultas/bloqueos.
4. **[Muse]** DHCPv6 básico (stateful) y anuncios de router según modo IPv6
   (se completa en fase 4).
5. **[Muse]** Clientes v2: historial en SQLite (vistos antes, primera/última
   vez), renombrar, notas, IP fija desde la UI, nombre por DHCP/NetBIOS/mDNS
   cuando se pueda.
6. **[Muse]** Diagnósticos v1: estado de upstream, gateway, DNS, portal
   cautivo (sonda HTTP propia), errores de adaptador/servicio con mensajes
   accionables en la UI.
7. **[Leo]** Pruebas: clientes reciben IP de nuestro DHCP, el bloqueo DNS
   corta dominios de la lista, reservas respetadas tras reiniciar el servicio.

**Entregables:** modo red propia funcional en el PC de Leo, DHCP/DNS con
tests, historial de clientes.

**Criterios de aceptación:**
- Un cliente nuevo recibe IP/gateway/DNS nuestros y navega (en el modo que el
  spike D haya validado).
- Un dominio en la lista de bloqueo no resuelve; uno legítimo sí; la caché no
  sirve respuestas caducadas.
- Las reservas y el historial sobreviven a reiniciar servicio y PC.
- El modo ICS de la fase 1 sigue funcionando igual (sin regresiones).

**Riesgos/dependencias:** conflictos de puertos 67/53 con otros servicios;
clientes que ignoran el DNS anunciado (DNS-over-HTTPS en el navegador) — el
bloqueo por DNS es «mejor esfuerzo», como en cualquier producto; WinNAT puede
resultar no usable fuera de escenarios Hyper-V, en cuyo caso el modo red
propia queda en espera hasta la fase 3 y esta fase entrega DHCP/DNS probados
en laboratorio, no integrados. Esa es una salida aceptable y hay que decirla
sin maquillar.

### Fase 3 — Driver NDIS propio + NAT/firewall/estadísticas/límites

**Objetivo:** el corazón técnico: interceptar paquetes con un driver propio
para hacer NAT, firewall por cliente, estadísticas y límites de ancho de
banda sin depender de ICS. Es la fase más larga y la que más aprendizaje
exige (kernel). Detalle del driver y la firma en la sección 5.

**Tareas, en orden:**

1. **[Leo, guiado por Muse]** Instalar Visual Studio (Community basta) con
   carga de trabajo C++ y el WDK + SDK a juego; crear una VM Windows de
   pruebas (Hyper-V/VMware/VirtualBox) con snapshot limpio. Nunca depurar el
   driver en el PC principal sin red de seguridad.
2. **[Muse]** Driver v0 «pass-through»: LWF NDIS 6.x mínimo que se adjunta a
   los adaptadores, deja pasar todo y cuenta paquetes/bytes por adaptador.
   INF propio, instalación con `pnputil`/script, firma de prueba
   (test-signing) en la VM. **[Leo]** compilar, instalar en la VM, verificar
   que la red sigue viva.
3. **[Muse]** Canal driver ↔ servicio: dispositivo de control con IOCTLs
   versionados y ACL (solo SYSTEM/admins), cola de paquetes hacia user-mode
   (inverted call), inyección de paquetes de vuelta, contadores por
   adaptador/cliente. Validación paranoica de buffers (el servicio también
   puede tener bugs).
4. **[Muse]** Clasificación: distinguir tráfico de clientes del AP vs. resto,
   por MAC/IP; reglas de «capturar / dejar pasar / descartar» configurables
   desde el servicio; estadísticas por cliente (bytes, paquetes, tasa).
5. **[Muse]** Motor NAT en user-mode: tablas TCP/UDP/ICMP con timeouts,
   asignación de puertos, checksums, fragmentación, hairpinning si aplica.
   Tests con tráfico sintético antes de tocar la red real.
6. **[Muse]** Integración: modo red propia completo sin ICS (AP + DHCP/DNS
   fase 2 + NAT propio), conmutación de modo en caliente y vuelta atrás
   segura si algo falla.
7. **[Muse]** Firewall por cliente: permitir/bloquear internet, acceso a red
   local, reglas por puerto/protocolo/dirección. Aplicación en el driver para
   lo simple (descartar) y en user-mode para lo complejo.
8. **[Muse]** Límites de ancho de banda por cliente (token bucket en el
   camino de paquetes) y límites de uso (cuotas por tiempo/datos).
9. **[Muse]** Estadísticas en vivo en UI/CLI: tasa por cliente, totales,
   actividad; persistencia en SQLite.
10. **[Ambos]** Endurecimiento: Driver Verifier en la VM, pruebas de
    suspensión/reanudación, cambio de adaptador, desinstalación con tráfico
    activo, fuzzing de IOCTLs, revisión de fugas de NET_BUFFER_LIST y de
    referencias. Pantallas azules se depuran con WinDbg y el volcado, en la
    VM, con símbolos.

**Entregables:** `ohfilter.sys` + INF, NAT/firewall/límites funcionando en el
PC de Leo (test-signing) y en VM, estadísticas por cliente en la UI.

**Criterios de aceptación:**
- Cliente conectado navega a través de nuestro NAT sin ICS, con DHCP/DNS
  propios; velocidad medida y documentada (iperf3 contra un servidor local).
- Bloquear un cliente lo deja sin internet en segundos; desbloquear lo
  restaura. Una regla de puerto se cumple.
- Un límite de, p. ej., 5 Mbps por cliente se respeta aproximadamente en
  descarga y subida medidos.
- 24 h de uso normal sin pantalla azul ni fuga de memoria apreciable en el
  servicio; Driver Verifier sin quejas en la VM en las rutas probadas.
- Desinstalar el driver deja la red del PC intacta.

**Riesgos/dependencias:** es desarrollo kernel: cada bug puede ser una
pantalla azul o corrupción silenciosa. El rendimiento user-mode puede quedarse
corto en enlaces rápidos. La firma para distribuir fuera del PC de Leo es un
problema aparte (sección 5): sin ella, esta fase funciona en máquinas con
test-signing activado, que es suficiente para uso personal y desarrollo, no
para publicar.

### Fase 4 — Paridad avanzada

**Objetivo:** cerrar la lista de funciones de la sección 1.3 que aún falten.

**Tareas (orden sugerido, reordenable según lo que Leo use más):**

1. **[Muse]** UPnP IGD: servidor para que los clientes abran puertos
   (WANIPConnection, mapeos con caducidad, solo desde la LAN del hotspot).
2. **[Muse]** IPv6 completo: off / bridge / routed con NAT66 o prefijo
   delegado si el upstream lo da / proxy NDP; DHCPv6 y RA coherentes por modo.
3. **[Muse]** Modo bridged (puente L2 entre AP y upstream) y modo
   wired/router pulido; repetidor probado en más adaptadores.
4. **[Muse]** Modo stealth y «low data»: qué significan en nuestro diseño
   (ocultar presencia en la red upstream / reducir tráfico de fondo) y
   su implementación honesta, sin prometer invisibilidad imposible.
5. **[Muse]** Energía y ciclo de vida: impedir suspensión con clientes
   activos (opcional), pausar al bloquear sesión, reanudar tras suspensión,
   comportamiento con tapa cerrada en portátiles.
6. **[Muse]** Diagnósticos v2 y centro de ayuda propio: asistente de
   problemas (adaptador, driver, upstream, DNS), exportar logs para soporte.
7. **[Muse]** Producto: idiomas (empezar es/en, estructura para más),
   tutorial inicial, notificaciones ricas, límites de uso por
   interfaz/red, ajustes avanzados (rango DHCP, TTL si se decide, canal).
8. **[Leo]** Matriz de compatibilidad: probar con los adaptadores/clientes a
   su alcance y registrar resultados en `docs/compatibilidad.md`.

**Entregables:** lista de paridad de la sección 1.3 marcada función a función
con su estado real (hecho / parcial / imposible y por qué).

**Criterios de aceptación:** cada función marcada «hecho» tiene una prueba
manual documentada que Leo ha ejecutado; ninguna se marca por «debería
funcionar».

**Riesgos/dependencias:** IPv6 routed depende del ISP/router de Leo; UPnP es
superficie de ataque (solo LAN, mapeos auditables); «stealth» y TTL tienen
límites físicos y de detección que hay que comunicar sin vender humo.

### Fase 5 — Pulido, firma y distribución

**Objetivo:** que otra persona pueda instalar Open Hotspot sin ayuda y sin
asustarse, si Leo decide publicarlo. Si el objetivo final es solo uso
personal, esta fase se reduce a instalador cómodo y copias de seguridad de
ajustes.

**Tareas, en orden:**

1. **[Ambos]** Decidir modelo: uso personal / gratis público / de pago.
   De eso depende cuánto se invierte en firma y soporte.
2. **[Muse]** Instalador final: instala/actualiza/desinstala app, servicio y
   driver; comprueba requisitos (Windows 10/11 x64, adaptador Wi-Fi);
   migración de ajustes entre versiones.
3. **[Leo, con guía]** Firma de código de la app/instalador (certificado OV o
   EV; sección 5) y, si se distribuye el driver, registro en el programa de
   hardware de Microsoft y envío del driver (atestación o HLK según aplique).
4. **[Muse]** Actualizaciones: comprobación de versión y descarga firmada,
   con verificación de firma antes de instalar nada.
5. **[Muse]** Documentación de usuario, preguntas frecuentes, página del
   proyecto si aplica; telemetría solo si es opt-in y mínima (o ninguna).
6. **[Ambos]** Beta con pocos usuarios y adaptadores variados antes de
   anunciar nada; canal de reporte de fallos con logs.

**Entregables:** instalador firmado (si se decide), driver firmado por
Microsoft (si se distribuye), documentación.

**Criterios de aceptación:** instalación limpia en una VM Windows 10 y otra
Windows 11 sin avisos de editor desconocido (si hay firma) y con el driver
cargando con Secure Boot y HVCI activados (si se distribuye).

**Riesgos/dependencias:** costes y burocracia de firma (sección 5);
SmartScreen/antivirus hasta ganar reputación; soporte a hardware que no
tenemos. Publicar un driver kernel implica responsabilidad: un bug puede
dejar sin red o en pantalla azul a desconocidos.

---

## 5. El driver en detalle

### 5.1 Tipo y diseño

- **NDIS 6.x LightWeight Filter (LWF)** en C, clase NetService, que se adjunta
  a los adaptadores físicos/virtuales relevantes. Es el mismo tipo de pieza
  que el análisis identificó en el producto de referencia, con nombre,
  diseño y código propios (`ohfilter.sys`).
- Responsabilidades en kernel, las mínimas: adjuntarse/desadjuntarse sin
  romper la pila, clasificar paquetes (¿son de un cliente del hotspot?),
  contar bytes/paquetes, aplicar descartes simples y límites de tasa, y
  desviar el resto a user-mode para NAT/firewall complejo. Cuanta menos
  lógica en kernel, menos pantallas azules.
- Comunicación con el servicio por IOCTLs versionados sobre un dispositivo de
  control con ACL restrictiva. Todo buffer que cruza la frontera se valida
  como si el otro lado estuviera comprometido.
- Compatible con **HVCI / integridad de memoria** desde el primer día: pools
  NX (`NonPagedPoolNx`), nada de código dinámico ni secciones
  escribibles+ejecutables, alineación de secciones a página. Microsoft lo
  exige a los drivers desde Windows 10 1607 y lo comprueba con Driver
  Verifier y el HLK.

### 5.2 Herramientas y entorno de desarrollo

- **Visual Studio** (Community sirve) con la carga «Desarrollo de escritorio
  con C++», más **Windows SDK y WDK de la misma versión**. Microsoft
  recomienda hoy el WDK más reciente con Visual Studio 2026; si Leo prefiere
  Visual Studio 2022, hay WDK compatible indicado en la misma página. El WDK
  también se puede instalar con WinGet o como paquete NuGet, útil para CI.
- **VM de pruebas Windows** con snapshot, red en modo puente o adaptador USB
  Wi-Fi pasado a la VM si se quiere probar el AP dentro. El PC principal solo
  recibe builds ya probadas en VM.
- **Test-signing** en la VM (y, para uso personal, en el PC de Leo):
  certificado de prueba propio, `bcdedit /set testsigning on`, marca de agua
  en el escritorio. Con Secure Boot activado hay que tenerlo en cuenta al
  provisionar la VM; el flujo de despliegue de Visual Studio/WDK lo prepara.
- **WinDbg** (incluido con el WDK) para depuración kernel y análisis de
  volcados; **Driver Verifier** para cazar IRQL, fugas y violaciones HVCI;
  símbolos propios guardados por build.
- Referencia de aprendizaje: el sample oficial **NDIS 6.0 Filter Driver**
  (`ndislwf`) de Microsoft, pass-through, pensado exactamente para esto.

### 5.3 Firma: uso personal vs. distribución pública

Esto es lo que más condiciona el proyecto fuera del PC de Leo. Verificado en
la documentación de Microsoft (enlaces en la sección 9):

**Uso personal / desarrollo (fases 3–4): coste 0.**
Con test-signing activado, Leo puede cargar nuestro driver en su PC y en VMs
sin certificado comercial ni cuenta de Microsoft. Limitaciones: marca de agua
«Modo de prueba», hay que activar test-signing en cada máquina, y no es una
vía para repartir el programa a terceros.

**Distribución pública del driver:**
- Desde Windows 10 1607, Windows no carga drivers kernel nuevos que no estén
  **firmados por Microsoft** a través del Hardware Dev Center (Partner
  Center). Firmar el `.sys` nosotros mismos con un certificado normal ya no
  basta.
- Para registrarse en el **Windows Hardware Developer Program** hace falta un
  **certificado EV de firma de código**, una cuenta de administrador global
  de Microsoft Entra ID de la organización y un contacto legal autorizado
  para firmar acuerdos. Es un trámite de organización, no de persona
  individual con cuenta personal: hay que valorar si Leo puede cumplirlo
  (entidad legal, validación de la CA, recepción del token, pago).
- Vías de firma en Partner Center:
  - **Atestación (attestation signing):** sin pruebas HLK; Microsoft firma el
    paquete. Su documentación actual la presenta para escenarios de prueba,
    no se publica en Windows Update para público retail y solo cubre Windows
    10/11 de escritorio. Antes de contar con ella para distribuir, hay que
    confirmar la elegibilidad y el uso permitido vigentes en ese momento.
  - **HLK / WHCP (certificación):** pasar las pruebas del Hardware Lab Kit y
    enviar los registros; es la vía recomendada por Microsoft para
    producción y la que permite Windows Update y todas las versiones
    soportadas. Para un filtro de red software-only hay que confirmar qué
    pruebas HLK aplican; puede ser la parte más pesada del proceso.
- **Secure Boot y HVCI:** el driver distribuido debe cargar con ambos
  activados; eso se prueba en VM con la configuración de un usuario normal,
  no solo en la VM de desarrollo con test-signing.
- La **app y el instalador** se firman aparte con Authenticode normal (OV o
  EV). Sin firma: avisos de SmartScreen («editor desconocido») y más falsos
  positivos de antivirus. Azure Trusted Signing es una opción barata para la
  app, pero **no** sirve para el registro del programa de hardware ni para
  firmar drivers: para eso el EV sigue siendo obligatorio según Microsoft.

**Costes aproximados del certificado EV (verificados 2026-12-23, USD/año,
precios de lista; los revendedores suelen ser más baratos):**

| Proveedor | EV 1 año | Almacenamiento de clave |
|---|---:|---|
| SSL.com | 349 $ | Aparte: token YubiKey 379 $ (ojo: SSL.com advierte que puede no cumplir requisitos de driver kernel; confirmar antes de comprar) o eSigner en la nube (plan EV desde ~900 $/año) |
| Sectigo | 829 $ | Token incluido |
| GlobalSign | 669 $ | Token incluido |
| DigiCert | 972–1.272 $ | Según token propio / token DigiCert / KeyLocker en la nube |

Es decir: **presupuestar del orden de 350–1.300 USD el primer año** según
proveedor y custodia de clave, y renovación anual (desde 2026 la validez
máxima de estos certificados es de unos 459–460 días, así que es un gasto
recurrente mientras se distribuya). A eso se suma el tiempo de validación de
la CA (identidad de la organización) y, si aplica, el esfuerzo HLK. No
comprar nada hasta llegar a la fase 5 y confirmar: elegibilidad de Leo para
un EV, aceptación del certificado por Partner Center y vía de firma
(atestación vs. HLK) vigente entonces.

---

## 6. Estimación de esfuerzo

Sesión = 2–4 horas de trabajo concentrado, a tiempo parcial, contando
iteraciones Muse↔Leo y depuración. No incluye esperas (descargas, validación
de certificados, respuestas de Microsoft).

| Fase | Sesiones | Calendario orientativo a tiempo parcial |
|---|---:|---|
| 0 — Spikes | 3–6 | 1–2 semanas |
| 1 — MVP con ICS | 15–30 | 4–8 semanas |
| 2 — DHCP/DNS/clientes | 20–40 | 6–12 semanas |
| 3 — Driver + NAT/firewall/límites | 60–120 | 4–9 meses |
| 4 — Paridad avanzada | 40–80 | 3–6 meses |
| 5 — Pulido/distribución | 20–40 (+ trámites) | 1–3 meses + burocracia |
| **Total** | **~160–320 sesiones** | **~9–18 meses** |

La fase 3 domina el total y su rango es el más ancho: depende de cuánto
kernel haya que aprender sobre la marcha y de cuántas pantallas azules haya
que cazar. Si el objetivo se recorta a «hotspot propio usable» (fases 0–1, o
0–2), el proyecto es de semanas, no de meses. La paridad completa con driver
es un proyecto serio de un año a tiempo parcial; conviene decidirlo sabiendo
eso, y por eso cada fase entrega algo usable por el camino.

---

## 7. Riesgos principales y mitigaciones

1. **Compatibilidad del adaptador Wi-Fi.** Wi-Fi Direct legacy y el modo
   repetidor dependen del adaptador y su driver; hay hardware donde el AP no
   arranca o comparte canal y rinde mal.
   *Mitigación:* spikes de la fase 0 en el hardware real de Leo, matriz de
   compatibilidad desde el principio, mensajes de error claros, fallback
   documentado (Mobile Hotspot del sistema u otro adaptador) sin prometer lo
   que el hardware no da.
2. **ICS como cimiento temporal.** Subred fija, DHCP no configurable,
   conflictos con VPN/virtualización, y convivencia imposible con DHCP/DNS
   propios.
   *Mitigación:* aislar ICS tras la interfaz SharingEngine, modo red propia
   separado en fase 2, y no construir funciones sobre ICS que luego haya que
   tirar.
3. **Pantallas azules y corrupción en kernel.** El riesgo técnico mayor.
   *Mitigación:* driver mínimo, lógica en user-mode, VM con snapshots,
   Driver Verifier, WinDbg, fuzzing de IOCTLs, nunca probar builds nuevas
   primero en el PC principal.
4. **Firma y distribución.** EV caro y de organización, atestación con uso
   restringido según la documentación actual, HLK pesado, Secure Boot/HVCI
   exigentes.
   *Mitigación:* no gastar en certificados hasta la fase 5; uso personal con
   test-signing mientras tanto; confirmar elegibilidad y vía vigente antes
   de comprar; diseñar HVCI-compatible desde el día 1.
5. **SmartScreen y antivirus.** Servicio elevado + driver + instalador sin
   firma = avisos y falsos positivos.
   *Mitigación:* firma Authenticode de app/instalador en cuanto se distribuya,
   builds reproducibles, nada de técnicas que parezcan malware (sin
   ofuscación, sin inyección, IPC y servicios con nombres claros).
6. **Rendimiento del NAT en user-mode.** Puede limitar enlaces rápidos o
   muchos clientes.
   *Mitigación:* medir con iperf3 desde la fase 3, optimizar el camino
   caliente (buffers, lotes), y solo si hace falta mover flujos establecidos
   a kernel en una fase posterior.
7. **Seguridad del propio producto.** DHCP/DNS/UPnP e IOCTLs son superficie
   de ataque desde la LAN del hotspot.
   *Mitigación:* parsers con tests y fuzzing, UPnP solo-LAN con mapeos
   auditables, ACL en IPC/IOCTL, actualizaciones firmadas y verificadas.
8. **Mantenimiento.** Windows cambia (APIs Wi-Fi, políticas de firma,
   HVCI), los adaptadores fallan de formas nuevas, y un driver publicado
   genera soporte.
   *Mitigación:* CI que compile con SDK/WDK actuales, matriz de pruebas
   pequeña pero real (Win10/Win11), y decidir en fase 5 si se publica o se
   queda como herramienta personal.

---

## 8. Primeros pasos inmediatos (fase 0/1)

1. **Crear el repo y el esqueleto.** [Muse] Solución .NET con
   `OpenHotspot.Core`, `scripts/build.ps1` y README de desarrollo, lista para
   la carpeta `D:\Programacion\Mis Proyectos\Open Hotspot`. [Leo] confirmar
   versión de .NET instalada (`dotnet --list-sdks`) y compilar.
2. **Spike A: AP Wi-Fi Direct legacy.** [Muse] Consola C# que publica
   SSID/passphrase de prueba y registra eventos de cliente. [Leo] ejecutarla
   como administrador y conectar el móvil; reportar si el SSID aparece y el
   móvil se asocia.
3. **Spike B: ICS por COM.** [Muse] Consola que habilita ICS entre el
   upstream de Leo y el adaptador virtual del spike A, y lo revierte al
   salir. [Leo] comprobar navegación desde el móvil y que su red queda como
   estaba al terminar.
4. **Inventario del adaptador.** [Muse] Script/consola de capacidades
   (Wi-Fi Direct, bandas, repetidor, suspensión). [Leo] ejecutarlo y pegar la
   salida para la matriz de compatibilidad.
5. **Decisión de arranque de la fase 1.** [Ambos] Con los spikes en verde,
   cerrar en `docs/decisiones.md` el stack definitivo (WPF, .NET LTS, IPC por
   named pipe) y empezar por `OpenHotspot.Core` + servicio con máquina de
   estados. Si algún spike falla, decidir fallback antes de escribir la app.

---

## 9. Fuentes (firma, WDK y precios)

Verificadas el 2026-12-23. La documentación de Microsoft manda sobre
cualquier resumen de terceros, incluido este plan.

- Microsoft Learn — Opciones de firma de drivers (HLK, atestación, límites):
  https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/driver-signing-offerings
- Microsoft Learn — Firma por atestación, paso a paso:
  https://learn.microsoft.com/en-us/windows-hardware/drivers/dashboard/code-signing-attestation
- Microsoft Learn — Política de firma de drivers (desde Win10 1607, firma de
  Microsoft obligatoria; EV para la cuenta del dashboard):
  https://learn.microsoft.com/en-us/windows-hardware/drivers/install/kernel-mode-code-signing-policy--windows-vista-and-later-
- Microsoft Learn — Registro en el Windows Hardware Developer Program
  (EV, Entra ID, contacto legal):
  https://learn.microsoft.com/he-il/windows-hardware/drivers/dashboard/hardware-program-register
- Microsoft Learn — Instalar el WDK con WinGet (VS + SDK + WDK a juego):
  https://learn.microsoft.com/en-us/windows-hardware/drivers/install-the-wdk-using-winget
- Microsoft Learn — Sample oficial NDIS 6.0 Filter Driver:
  https://learn.microsoft.com/en-us/samples/microsoft/windows-driver-samples/ndis-60-filter-driver
- Microsoft Learn — Compatibilidad de drivers con HVCI/integridad de memoria:
  https://learn.microsoft.com/tr-tr/windows-hardware/test/hlk/testref/driver-compatibility-with-device-guard
- Precios EV comparados (tiendas de las CA, diciembre 2026):
  https://my-ssl.com/learn/code-signing-certificate-price
- Precios EV/OV y custodia de clave (diciembre 2026):
  https://www.softforja.com/blog/best-code-signing-software/

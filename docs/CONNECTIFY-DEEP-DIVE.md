# Connectify Hotspot 27.2 — análisis profundo y guía de construcción de Open Hotspot

Documento maestro clean-room (2026-12-24). Objetivo de Leo: una app que replique
la funcionalidad completa de Connectify Hotspot con código, UI, textos y marca
originales. No se copia código, assets ni textos; licencia/activación y límites
por edición quedan fuera de alcance y no se analizan ni se eluden.

Fuentes: inventario estático del instalador oficial 27.2.0.40423 sin ejecutarlo
(`INVENTORY.md`), arquitectura inferida (`ARCHITECTURE.md`), inventario funcional
exhaustivo de 159 funciones (`deep-funcional.md`: 149 observables [hecho], 10
[inferido]), driver (`CONNECTIFY-DRIVER.md`, `connectify-driver/HALLAZGOS.md`),
auditoría de nuestro repo (`deep-estado.md`) y `PLAN.md`. [hecho] = observable en
claves de UI, exports, configs o archivos; [inferido] = deducción razonable.

---

## 1. Inventario funcional completo (159 funciones)

Detalle función a función en `deep-funcional.md`. Resumen por área:

| Área | N | Qué incluye (síntesis propia) |
|---|---:|---|
| Hotspot/AP | 14 | SSID/clave con validación, mostrar/ocultar, generador, QR, start/stop, estados del ciclo de vida, edición con reinicio, canal+frecuencia visibles, difusión SSID, esquema WPA2, región, interruptor Wi-Fi Direct, detección de ubicación Windows desactivada |
| Modos | 12 | Wi-Fi clásico, wired/router por Ethernet, repetidor (SSID separado, reutilizar clave), routed NAT, bridged L2, elección de upstream (Wi-Fi/Ethernet/módem/VPN/virtual), selección automática guiada, compartir sin internet, pausa sin internet, pausa manual con motivo, forwarding IPv4 independiente |
| Clientes | 16 | Conectados + historial + equipos LAN, nombre (incl. DHCP), fabricante/icono, IP(s), MAC, tiempo conectado, datos usados, renombrar, IP fija con validación, copiar IP, permitir/bloquear internet y red local por cliente, derechos por defecto y aplicar a todos, modo gaming por cliente |
| DHCP/DNS | 12 | DHCPv4 propio, rango configurable, leases persistentes, DHCPv6 stateful, DNS con caché, DNS del upstream o personalizado, bloqueo ads y malware (lista local ~186k líneas), contador bloqueados sesión+histórico, estado DNS visible, nombres locales/inversos |
| Firewall | 8 | Bloqueo por cliente a nivel paquete, bloqueo entrante total, reglas por puerto y protocolo por cliente, alta en Firewall de Windows, listas IP de consolas (gaming), paso NAT por cliente, limpieza de reglas |
| UPnP | 5 | Servidor IGD activable, interruptor de reenvío, estado visible, port mapping a petición [inferido], detección de otro IGD |
| IPv6 | 8 | Off, bridge, routed, NAT66, ND proxy [inferido], prefijo configurable, estados waiting/held/paused con autor, pausa integrada |
| Stealth | 7 | Interruptor único; TTL up/down, IP ID, timestamps TCP, rango de puertos origen; finalidad anti-detección tethering [inferido] |
| Low-data | 3 | Interruptor, aplicado en capa AP Wi-Fi Direct, señalización de red medida [inferido] |
| Portal cautivo/diagnóstico | 10 | Chequeo portal cautivo, detección continua de internet, estado DNS, info gateway/DNS/MAC/velocidad, catálogo de errores enumerados (driver, Wi-Fi HW, GPO, rango IP, puente), pantalla servicio caído, acceso a log, volcados (adaptadores, IfTable, IpNetTable, bindings), checks de soporte, aviso sin internet |
| Autostart/residencia | 6 | Arranque con Windows, reanudar hotspot, ejecutable de arranque, apagado ordenado, bandeja con estados, demonio servicio supervisado |
| Temas/idiomas | 7 | Claro/oscuro/sistema, 10 idiomas reales + 2 pseudo, selector, localización .NET paralela, RTL árabe [inferido] |
| Notificaciones | 7 | Cambios, popups, toast Windows, globos bandeja, banners novedades, sección noticias, diálogos «no mostrar» |
| CLI | 9 | CLI contra el demonio: estado/config, clientes, acceso por cliente/todos, IP fija, gaming, ajustes (DNS/ads/stealth/low-data/IPv6/UPnP), pausa/reanudar; sintaxis exacta [inferido] |
| Soporte | 7 | Centro de soporte separado, checks automáticos, paquete de logs, enlaces ayuda, acerca de, tutorial guiado, créditos |
| Energía | 5 | Permitir suspensión, apagar gestión energía adaptador, estado por adaptador, mantener despierto [inferido], página de ajustes |
| Instalador/actualizaciones | 9 | NSIS firmado, driver embebido amd64+i386, registro servicio, desinstalador [inferido], auto-check y check manual de updates, verificador de versión, estado en UI, asistente gráfico |
| Límites de uso | 5 | Pausa OVERLIMIT, contadores por cliente, reinicio contadores, límite configurable [inferido], acción pausar [inferido] |
| Estadísticas | 9 | Bytes up/down por cliente, tasa en vivo, kbps, uptime bandeja, contador clientes, total ads bloqueados, tablas NAT TCP/UDP/ICMP, datos por interfaz, historial SQLite |

Lectura clave: Connectify no es «un hotspot», es una **plataforma de red
personal**: AP + NAT propio + DHCP/DNS + firewall + estadísticas + producto
(bandeja, tutorial, soporte, updates, 10 idiomas). La paridad total exige
construir las tres capas: kernel (captura/inyección), motor de red user-mode y
producto. Nuestro avance actual cubre bien la superficie básica y parte del
motor; el corazón (NAT propio) está por construir.

## 2. Arquitectura de referencia y mapeo a Open Hotspot

### Connectify [hecho salvo donde se indica]

```
UI .NET 4.7 + WebView2/Angular local ──WCF localhost──► Demonio .NET (servicio)
CLI / Startup / Gopher / Support ──────WCF────────────►   ├─ LibHotspot.dll C++ (NAT, firewall, UPnP, stats SQLite, control driver)
                                                          ├─ OneAPNative.dll C++/WinRT (Wi-Fi Direct legacy AP)
                                                          └─ NetServices Rust (DHCPv4/v6 + DNS + bloqueo)
Servicio supervisor nativo ──lanza/vigila──► demonio
DriverSwitcher (admin) ──instala──► cnnctfy4.sys NDIS LWF 6.20 modifying/mandatory
                                     captura/inyección; NAT en user-mode
```

- **AP**: Wi-Fi Direct legacy (SSID/passphrase, autonomous group owner), API
  pública WinRT. Igual que nosotros.
- **Driver**: LWF pequeño, solo NDIS+ntoskrnl, sin hilos/timers propios; captura
  paquetes desviados copiándolos a user-mode y completa/devuelve el original al
  instante; inyecta desde pool propio; respeta RESOURCES indicando de uno en
  uno; Pause cancela OIDs y drena; Restart síncrono con ajuste MTU; canal
  IOCTL con ProbeForRead/Write+SEH, eventos por handle y MDL bloqueado.
- **Motor**: NAT TCP/UDP/ICMP con tablas consultables, NAT por cliente
  activable, firewall por cliente/puerto/protocolo, UPnP IGD completo,
  IPv6 bridge/routed/NAT66, stealth (TTL/IP ID/timestamps/puertos), estadísticas
  y límites en SQLite.
- **Servicios de red**: proceso separado DHCPv4/v6+DNS con leases JSON, caché,
  hosts estáticos, bloqueo por lista.
- **Producto**: bandeja, notificaciones, tutorial, soporte con checks y paquete
  de logs, actualizaciones, 10 idiomas, instalador NSIS firmado con driver
  embebido.

### Open Hotspot hoy

```
App WPF (sin admin) ──named pipe JSON──► Servicio LocalSystem ──► Core
CLI ohctl ────────────named pipe──────►   ├─ Wi-Fi Direct AP + ICS (verificado)
                                          ├─ DHCP/DNS propios (sin probar: MiniOS sin WinNAT)
                                          └─ (sin NAT propio, sin hablar con el driver)
ohfilter.sys LWF pass-through (contadores) — MSVC/WDK en Actions, corrección
BSOD RESOURCES pendiente de probar; FilterCtl como herramienta de prueba
```

Mapeo: UI≈App (WPF vs WebView2: decisión §5), demonio≈Servicio+Core,
OneAPNative≈WifiDirectAp, NetServices≈DhcpServer/DnsServer en Core,
LibHotspot≈**no existe aún** (será `OpenHotspot.Nat`), cnnctfy4≈ohfilter
(pass-through hoy; captura/inyección mañana), DriverSwitcher≈scripts driver
(mañana instalador), Support/Startup/Gopher≈diagnóstico+autoarranque parciales.

Ventajas nuestras ya: IPC con ACL y anti-suplantación (su WCF local no declara
seguridad de transporte), SDDL explícito en el dispositivo del driver, DPAPI,
QR propio, diagnóstico estructurado. Deudas: sin tests en repo, monolitos,
JSON para todo, solo un hardware/SO probado (ver `deep-estado.md` §3).

## 3. Matriz de paridad

Estado: ● hecho/verificado · ◐ parcial o sin probar · ○ pendiente.
Esfuerzo: S 1–4, M 5–12, L 13–30, XL 31–70+ sesiones de 2–4 h con pruebas.

| Área (N) | Estado | Qué falta | Dependencia | Fase | Esf. |
|---|---|---|---|---|---|
| Hotspot/AP (14) | ● ~10 | Canal/frecuencia, difusión SSID, región, estados pausa, ubicación | API Wi-Fi Direct/WinRT | 3–4 | S |
| Modos (12) | ◐ ~6 | Wired, bridged, pausa con motivos, selección automática, sin-internet | NAT propio (bridged: driver L2) | 3–4 | L |
| Clientes (16) | ◐ ~8 | Datos por cliente, bloquear internet/local, derechos defecto, gaming, iconos | Captura/NAT + estadísticas | 3–4 | M |
| DHCP/DNS (12) | ◐ ~7 | Probar con clientes reales, DHCPv6, contador ads histórico, lista bloqueo propia mantenida | Red propia sin ICS | 3 | M |
| Firewall (8) | ○ | Todo: por cliente/puerto/protocolo, gaming, paso NAT | Captura/clasificación driver | 3–4 | L |
| UPnP (5) | ○ | IGD SSDP/SOAP + port mapping sobre NAT | NAT propio | 4 | M |
| IPv6 (8) | ○ | Bridge/routed/NAT66/ND proxy, prefijo, estados | Driver + NAT66 | 4 | L |
| Stealth (7) | ○ | TTL/IP ID/timestamps/puertos en camino NAT | NAT propio | 4 | M |
| Low-data (3) | ○ | Señalización red medida | AP/DHCP opción | 4 | S |
| Portal/diagnóstico (10) | ◐ ~5 | Portal cautivo, detección internet continua, volcados, errores enumerados | Motor + UI | 4 | M |
| Autostart (6) | ◐ ~4 | Bandeja con estados, apagado ordenado producto | UI producto | 4 | S |
| Temas/idiomas (7) | ◐ ~3 | i18n (10 idiomas), RTL | UI producto | 4–5 | M |
| Notificaciones (7) | ○ | Toast/globos/banners/tutorial | Bandeja/UI | 4 | M |
| CLI (9) | ● ~6 | Bloquear/limitar/gaming/ajustes nuevos, JSON | Motor | 3–4 | S |
| Soporte (7) | ◐ ~2 | Checks guiados, paquete logs, tutorial, acerca de | UI producto | 4–5 | M |
| Energía (5) | ○ | Suspensión, gestión adaptador, mantener despierto | Servicio/UI | 4 | S |
| Instalador/updates (9) | ○ ~1 | Instalador firmado con driver+servicio, updates | Firma EV/attestation | 5 | L |
| Límites uso (5) | ○ | Cuotas por cliente/interfaz, pausa OVERLIMIT | Estadísticas+NAT | 4 | M |
| Estadísticas (9) | ◐ ~2 | Por cliente en vivo/histórico, tablas NAT, SQLite | Captura+NAT | 3–4 | M |

**Paridad estimada hoy: ~30–35 % de las 159 funciones** contadas una a una,
pero **~60 % del uso diario básico** (crear hotspot, compartir, clientes, QR,
CLI, diagnóstico ya funcionan). El 65 % restante se concentra en el motor de
red propio y en producto/distribución.

## 4. Roadmap revisado desde donde estamos

Orden estricto por dependencia. Cada hito se prueba en el PC de Leo (MiniOS
19045, Realtek USB, sin Hyper-V/WinNAT) antes de seguir; ICS sigue intacto como
modo seguro hasta que la red propia lo sustituya probada.

### Hito 0 — Cerrar driver v0 (inmediato)
Probar la corrección BSOD RESOURCES+Pause síncrono (commit 88c0942): descargar
artefacto Actions, firmar, instalar con tráfico vivo, forzar ciclos
pause/restart (deshabilitar/habilitar adaptador, conectar/desconectar clientes),
contadores subiendo en upstream y virtual, desinstalar limpio.
**Aceptación:** instala sin BSOD, `ohfilterctl version/counters` correctos,
red e ICS vivos, desinstalación sin residuos. Si BSOD: sin OID MAC → ethernet
solo vs wlan solo → Driver Verifier.

### Hito 1 — Captura/inyección driver↔servicio (fase 3a)
Protocolo IOCTL v2 versionado: clasificación por adaptador (upstream/downstream)
y MAC/IP de cliente; reglas capturar/pasar/descartar; cola invertida con eventos
por handle y buffers MDL (patrón Connectify/sample), validación paranoica,
pool propio de inyección discriminable en SendComplete/Return, contadores por
cliente. INF a modifying/mandatory cuando capture de verdad, revalidando.
**Aceptación:** servicio recibe copias de paquetes de un cliente, los reinyecta
sin romper tráfico; ping/navegación del móvil intactos con captura activa;
sin fugas NBL tras 30 min de tráfico y ciclos pause/restart.

### Hito 2 — NAT user-mode (fase 3b, el corazón)
Proyecto nuevo `OpenHotspot.Nat` testeable sin Windows: parsers Ethernet/IP/
TCP/UDP/ICMP, tablas de sesiones con timeouts, asignación de puertos, checksums,
fragmentación, hairpinning, RST/ICMP errores, tests sintéticos exhaustivos y
fuzzing de parsers antes de tocar red real.
**Aceptación:** tests sintéticos verdes; en PC, cliente navega vía NAT propio
con upstream Wi-Fi y USB; descargas largas y videollamada estables; CPU razonable.

### Hito 3 — Red propia sin ICS (fase 3c)
Integrar AP + DHCP/DNS ya construidos + NAT propio tras el interruptor de modo;
retirar WinNAT como camino (decisión §5); nombre de cliente por DHCP opción 12;
bloqueo DNS real; reconciliación y rollback completos.
**Aceptación:** en MiniOS, sin ICS: móvil obtiene IP/nombre, navega, DNS bloquea
un dominio de prueba, hotspot sobrevive reinicio del servicio y del PC.

### Hito 4 — Control por cliente (fase 3d/4a)
Estadísticas por cliente en vivo e histórico (SQLite), bloquear internet/local,
derechos por defecto, firewall por puerto/protocolo, límites de ancho de banda
(token bucket) y cuotas con pausa OVERLIMIT, modo gaming básico.
**Aceptación:** bloquear/limitar un cliente se nota al instante y solo a él;
contadores cuadran con descarga conocida; cuota pausa y reanuda.

### Hito 5 — Modos y protocolos avanzados (fase 4b)
Wired/router, bridged L2, UPnP IGD con port mapping, IPv6 off/bridge/routed/
NAT66, stealth, low-data, portal cautivo y detección de internet, pausa con
motivos, energía.
**Aceptación:** consola/juego abre puerto UPnP; cliente IPv6 navega en routed;
bridged pone al cliente en la LAN; stealth cambia TTL observable.

### Hito 6 — UI de producto (fase 4c)
Bandeja con estados, notificaciones toast/globos, tutorial, soporte con checks
y paquete de logs, canal/banda, gráficas por cliente, i18n (es/en primero),
accesibilidad. Decidir WPF pulido vs WebView2 (§5).
**Aceptación:** uso completo sin PowerShell ni logs; tutorial completable;
notificación al conectar un cliente.

### Hito 7 — Instalador, firma y distribución (fase 5)
Instalador único (app+servicio+driver+certificados), desinstalador limpio,
actualizaciones, firma: EV + attestation/HLK Microsoft para el driver (o
SignPath para la app si se abre el código), matriz de compatibilidad.
**Aceptación:** instalación en Windows 10/11 estándar sin test-signing ni
Secure Boot desactivado; desinstala sin dejar driver/servicio.

### Riesgos transversales
- **BSOD/kernel:** cada cambio de driver se prueba primero en el PC principal;
  mitigación: hitos pequeños, LastInitStage, punto de restauración, Driver
  Verifier cuando haya VM Windows estándar, nunca capturar por defecto.
- **MiniOS:** sin Hyper-V/WinNAT ni dumps; lo que funciona ahí es robusto, pero
  hay que validar en Windows estándar antes de distribuir.
- **Firma:** sin EV+Microsoft no hay distribución pública del driver; coste y
  elegibilidad se reconfirman en fase 5, no antes.
- **Rendimiento:** NAT user-mode con copia por paquete debe medirse (objetivo:
  saturar el enlace de Leo sin CPU disparada; jumbo/LSO a vigilar).
- **Deuda:** tests en repo y partir monolitos antes del NAT (D1/D2 de la
  auditoría); si no, el motor crecerá sin red de seguridad.

## 5. Decisiones para Leo (con recomendación)

1. **UI: seguir WPF o pasar a WebView2/Angular como Connectify.**
   Recomendación: **WPF pulido**. Ya funciona sin admin, sin dependencia de
   runtime web y con temas; WebView2 solo si se busca un aspecto idéntico,
   que no es el objetivo (marca propia).
2. **Modo ICS: mantenerlo como respaldo o retirarlo al llegar la red propia.**
   Recomendación: **mantenerlo** como modo seguro/fallback; cuesta poco y
   salva en hardware donde el driver falle.
3. **WinNAT: retirar o conservar para PCs con Hyper-V.**
   Recomendación: **retirar** al cerrar el hito 3; tres motores (ICS, WinNAT,
   NAT propio) es deuda sin beneficio en tu PC.
4. **Cero NuGet: ¿sigue la regla en fase 3+?**
   Recomendación: **relajarla con criterio**: SQLite y bandeja/toast merecen
   librería probada; el resto, propio. Cada dependencia se justifica.
5. **Código abierto o cerrado.**
   Recomendación: decidir en fase 5; abrirlo habilita SignPath gratis para la
   app y comunidad, pero el driver seguirá necesitando EV+Microsoft.
6. **Idiomas: ¿cuáles primero?**
   Recomendación: **español + inglés** completos en hito 6; el resto, con
   archivos de recursos listos para traducir.
7. **Prioridad tras el NAT: ¿control por cliente o modos avanzados?**
   Recomendación: **control por cliente** (bloquear/limitar/estadísticas) es
   lo que más se nota a diario; UPnP/IPv6/bridged después.
8. **Hardware de pruebas: ¿VM Windows estándar o segundo PC?**
   Recomendación: cuando el driver capture, una VM Windows 10/11 estándar con
   Driver Verifier reduce el riesgo de BSOD en tu PC principal.

---

*Documentos hermanos: `deep-funcional.md` (159 funciones), `deep-estado.md`
(auditoría repo), `CONNECTIFY-DRIVER.md`, `ARCHITECTURE.md`, `INVENTORY.md`,
`../PLAN.md`. Copia en `repo/docs/CONNECTIFY-DEEP-DIVE.md`.*

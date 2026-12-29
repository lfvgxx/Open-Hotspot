# Auditoría y pulido (2026-12-28, noche)

Pedido de Leo tras validar red propia + UPnP: «primero pule lo que ya
hay, audita, detecta posibles errores o bugs, el celular se me sigue
desconectando». Auditoría de código completa (servicio, motor, DHCP,
DNS, NAT/router, UPnP, IPC, ajustes, FilterCtl) sin tocar el driver
ohfilter 0.4 validado en hardware. Cada hallazgo: severidad, evidencia
y qué se hizo. Lo corregido lleva tests cuando la estructura lo
permite; lo arriesgado queda como pendiente con propuesta, no se
reescribe por gusto.

## El teléfono que se desconecta cada ~2 min 20 s

Síntomas: Samsung S21 Ultra, cliente del hotspot y a la vez fuente del
tethering USB upstream. Cada ~140 s entra en «obteniendo IP», se
desconecta y se reconecta. Concesión DHCP de 24 h renovada bien,
estadísticas NAT sin captura perdida, avisos repetidos de upstream
DNS sin respuesta en 2 s.

Qué se revisó y qué se encontró:

- **Ningún temporizador nuestro de ~140 s** puede desasociar un
  cliente: poller ARP 5 s (solo lectura), expiración de mapeos NAT
  cada 10 s (UDP 120 s: expira mapeos ociosos, no toca Wi-Fi ni
  DHCP), limpieza DHCP 1 min (concesiones de 24 h), reanuncio SSDP
  10 min, estadísticas 15 s. El AP Wi-Fi Direct no tiene
  temporizadores propios; si se abortara, quedaría en el log.
- **Clasificación correcta**: ARP, DHCP y DNS hacia la gateway pasan
  a la pila local sin consumirse (`NatFrameRouter`); ICMP echo a
  internet se traduce; fragmentos e ICMP no-echo se descartan
  contados, por diseño. El ACK de renovación con ciaddr va unicast;
  con ciaddr=0 y opción 50 (lo que hace Android) va broadcast fijado
  a la interfaz downstream, que es lo que el log de Leo muestra.
- **El fallo real estaba en DNS** (ver Alta-1): en automático solo se
  usaba el DNS del upstream —el propio teléfono por tethering— sin la
  reserva 1.1.1.1/8.8.8.8 que la CLI ya prometía, y el reenvío era
  secuencial con timeout de 2 s por intento. Un DNS upstream lento
  dejaba consultas en SERVFAIL o tardando 2 s+, la validación de
  conectividad de Android marca la red «sin internet» y Samsung
  rota/desconecta y reprovisiona en ciclo. Es la explicación que
  mejor encaja con el periodo regular y con los avisos de DNS del
  log; el bucle cliente=fuente del tethering lo agrava.
- Mitigación aplicada: reserva pública tras el DNS del upstream y
  reenvío escalonado (si el primer upstream tarda >700 ms se prueba
  el siguiente; gana la primera respuesta útil). Si aun así el ciclo
  sigue en la PC de Leo, el log nuevo (cliente deja de verse /
  reaparece con hueco, renovaciones DHCP, avisos DNS) permite
  atarlo: ver «Cómo observarlo» al final. En la laptop de casa, con
  cable y sin bucle de tethering, no debería reproducirse.

## Alta

1. **DNS automático sin reserva y reenvío secuencial lento.**
   `OwnNetworkPlan.Resolve` solo incluía los DNS del upstream en
   automático; la reserva solo aparecía si el upstream no anunciaba
   ninguno, contra lo que anunciaban CLI y ajustes. Corregido:
   `HotspotValidation.ResolveDnsUpstreams` añade 1.1.1.1/8.8.8.8 tras
   los del upstream (manual intacto) y `DnsServer` reenvía
   escalonado (`HedgeDelay` 700 ms). Tests: resolución de upstreams
   (4) y escalonado con upstreams en memoria (3).
2. **Parada del servicio vs. arranque en vuelo.**
   Reconciliación y autoarranque corrían como `Task.Run` descartados
   en paralelo; `StopAsync` no los esperaba y `Dispose` podía
   disponer el gate del motor con un `StartAsync` dentro o en cola
   (estado aún Detenido en preflight), dejando el motor inutilizable.
   Corregido: una sola tarea secuencial reconciliación→autoarranque
   observable y esperada (acotado) al parar; el gate ya no se dispone
   nunca y `StartAsync` rechequea `_disposed` dentro del gate.
3. **`settings.json` ilegible/corrupto se sobrescribía con defaults.**
   Cualquier error de lectura devolvía defaults sin log y el guardado
   de migración pisaba el archivo (SSID, modo, reservas y clave
   perdidos sin copia). Corregido: se distingue «no existe» de
   «existe pero no se puede leer»; en el segundo caso no se escribe
   nada al cargar, se loguea y se deja copia `.bak-<fecha>`. Tests.

## Media

4. **IPC: clientes ociosos agotaban el pipe.** 8 conexiones sin enviar
   bloqueaban el control indefinidamente y el accept-loop logueaba
   cada 500 ms. Corregido: timeout de lectura de 30 s por línea,
   aviso limitado a uno por minuto y conexiones en curso esperadas
   (acotado) al parar, para que un `saveSettings` en vuelo no aplique
   tras el Dispose.
5. **Bucles de fondo que morían en silencio o giraban en vacío.**
   Limpieza DHCP solo capturaba cancelación; SSDP procesaba fuera de
   try; poller de clientes y vigilante stop-request morían con la
   primera excepción; DNS/UPnP reintentaban errores de socket sin
   pausa (CPU al 100 % si el error persiste); HTTP de UPnP aceptaba
   clientes sin límite. Corregido: try/catch por iteración con log y
   reintento, pausa de 250 ms ante error de socket y tope de 32
   clientes HTTP simultáneos en UPnP.
6. **Ruta de blocklist DNS arbitraria leída como SYSTEM.** Una ruta
   UNC hacía conectar al servicio con la cuenta de máquina y un
   dispositivo/pipe podía bloquear la lectura. Corregido: la
   validación rechaza UNC/dispositivos y pide archivo local. Test.
   Pendiente menor: importar la lista a `%ProgramData%` al guardarla
   y throttle en `reloadDnsBlocklist`.
7. **Carreras de ajustes.** `ReloadSettings` cargaba fuera del gate
   (lost-update) y `SaveSettings` no anotaba el interruptor UPnP en
   el motor (disco/motor/estado divergían). Corregido: carga dentro
   del gate; UPnP se anota sin sesión activa y con sesión se avisa
   en el log de que la vía en caliente es `ohctl upnp on|off`.
8. **Autodetección del dry-run elegía el adaptador equivocado.**
   Primer Wi-Fi Direct de la lista (if18 sin uso en el PC de Leo en
   vez de if16 con el AP). Corregido: puntúa enlace conectado
   (LinkState), IP gateway real y tráfico; sin IP en el elegido ya
   no se asume 192.168.138.1 en silencio, se pide `--downstream-if`.
9. **Spoof de IP y envenenamiento de la tabla MAC de clientes.**
   El router aprendía IP→MAC de cualquier trama/ARP sin contrastar:
   un cliente podía impersonar a otro y recibir sus respuestas.
   Corregido: la MAC sembrada desde la concesión DHCP (incluidas
   las recuperadas de disco al arrancar) es autoritativa —salida
   con esa IP y otra MAC se descarta contada, un ARP no sobrescribe
   MAC conocida ni contradice la sembrada— y se rechazan origen
   red/broadcast/gateway y MAC origen no unicast. Tests.
10. **Agotamiento de recursos en el motor NAT.** Sin cuota por
    cliente (uno ocupaba los 16384 mapeos) y conjunto de IPs
    contactadas sin cota por mapeo; expiración O(n) bajo el lock
    con la tabla llena. Corregido: cuota 2048 mapeos/cliente,
    contactadas FIFO máx. 256/mapeo, expiración amortizada por
    próximo vencimiento. Tests.
11. **UPnP secuestraba servicios del host y lease demasiado largo.**
    Mapear 3389 entregaba el RDP del PC (la IP externa es la suya) y
    ensanchaba el consumo a todo el rango; lease de 7 días ligado
    solo a la IP (podía cambiar de dueño con el puerto abierto).
    Corregido: puertos de servicios del host bloqueados (3389, 5000,
    5900, BD, etc.; 3074 y juegos siguen), lease máximo 24 h como
    el DHCP, límite de cambios de mapeo y búsquedas SSDP por cliente
    y minuto. La solución completa del ensanchado exige rangos
    discretos en el contrato del driver (pendiente, con driver
    nuevo). Tests.

## Baja (corregidas de paso)

- Temporal de escritura atómica con GUID (antes solo PID: dos
  guardados concurrentes compartían temporal).
- Enum por nombre en settings (`"999"` ya no carga como modo válido).
- Reserva DHCP `null` en IPC ya no revienta la normalización.
- Historial de clientes con elemento `null` ya no tumba el poller.
- `DriverNatGateway.GetStatus` sin NRE durante la parada;
  `RefreshConsumeRange` serializado con la parada (ya no puede
  reencender el consumo tras apagarlo) y captura también
  `ObjectDisposedException`; intentos ARP de vecinos acotados.
- NAT: checksum TCP/UDP/ICMP verificado antes de tocar estado (un
  RST con checksum inválido ya no acorta mapeos), puerto 0 y
  source-routing descartados, hairpin ICMP con el identificador
  correcto del emisor, estadísticas como foto independiente
  (antes se leía el objeto vivo fuera del lock). Tests.
- `settings.json` se lee/parsea una sola vez al cargar.

## Pendientes documentados (no corregidos en esta pasada)

- **Reconciliación de sesión huérfana**: ignora el PID guardado (si
  hay sesión viva en modo directo y el servicio arranca, le deshace
  la red debajo); estado corrupto deja huérfanos sin deshacer y
  `null` en listas puede hacer fallar cada arranque. Propuesta: no
  reconciliar si el PID vive y es OpenHotspot, sanear nulls al
  cargar, teardown best-effort por nombres conocidos y cuarentena
  del archivo corrupto.
- **Ventana sin estado persistente** al parar SharedAccess antes de
  escribir `own-network-state.json`, y `SaveState` que falla no
  aborta el montaje. Propuesta: persistir estado mínimo antes de
  parar SharedAccess y abortar si el primer guardado falla; hijos
  PowerShell en job object con kill-on-close.
- **Dos `start` concurrentes con overrides**: lo persistido puede no
  ser lo que corre. Propuesta: serializar guardar+arrancar o error
  `HotspotActive` si difiere de lo en marcha.
- **AP abortado tras arrancar** solo se loguea; el motor sigue
  Activo sin clientes. Propuesta: propagar a Error/parada limpia
  como hace el NAT propio con `OnDriverNatFatal`.
- **Wait-hint del SCM** (30 s) menor que la parada real posible.
  Propuesta: checkpoint periódico durante la parada.
- **Ligadura DHCP chaddr↔MAC Ethernet**: eliminaría el starvation
  de raíz; exige que el driver exponga la MAC real al servicio o
  validar contra la tabla de clientes aprendida por captura.
- **Rangos discretos de consumo en el driver**: hoy un mapeo UPnP
  bajo ensancha el consumo a todo el rango intermedio y los
  servicios del host en ese rango dejan de recibir; con puertos
  discretos en el contrato se consumiría solo lo mapeado. Exige
  driver nuevo (Actions + firma + prueba con riesgo de pantallazo).
- **Fragmentos IP e ICMP no-echo** descartados contados, por diseño
  documentado en `docs/NAT.md`; ojo: en entrada ni siquiera se
  cuentan como descarte NAT (el driver no los consume y el cliente
  nunca ve p. ej. ICMP PTB de su flujo). Sin cambio en esta pasada.
- Crecimiento sin cota de historial/logs y ACL del directorio de
  datos/`stop-request`: revisar en la fase de distribución.

## Cómo observar el ciclo del teléfono tras actualizar

Dejar el teléfono conectado 5 minutos sin tocar nada y mirar la cola
del log (`Get-Content C:\ProgramData\OpenHotspot\logs\openhotspot-*.log
-Tail 60`):

- Si ya no hay ciclo y los avisos «Upstream DNS … no respondió»
  desaparecen o bajan mucho, era el DNS.
- Si el ciclo sigue, buscar en orden: «deja de verse en el hotspot»
  / reaparición con hueco, renovaciones DHCP en cada ciclo, avisos
  DNS justo antes de cada caída y «El AP Wi-Fi Direct se abortó».
  Esa secuencia dice si es validación Android, DHCP o el AP.
- Comparación útil: mismo teléfono en modo ICS y, cuando se pueda,
  en la laptop de casa por cable (sin bucle de tethering).

## Verificación

Compilación Release de la solución completa: 0 errores, 0 avisos.
Tests sintéticos: NAT 104, DHCP/DNS/settings 39, UPnP 56, todos
pasados. Driver e INF intactos (INF 6.564 bytes, mismo SHA-256):
ninguna corrección de esta pasada exigió driver nuevo.

## Seguimiento 2026-12-28 noche: ciclo de 2:16 y clientes en tiempo real

El ciclo siguió con la versión auditada: asociación 21:40:59,
tráfico NAT congelado desde ~21:43:12 (sal/ent fijos, consumidos
upstream y descartes NAT subiendo, mapeos activos 25→14 sin crearse
nuevos) y reasociación 21:43:38. Sin aviso DNS, sin «deja de verse
en ARP» y sin aborto AP en la cola. El DNS lento ya no basta como
explicación. Inventario de temporizadores: ninguno nuestro de
~136-140 s capaz de desasociar (sondeo clientes 2-5 s, contadores
NAT 15 s, limpieza DHCP 60 s, SSDP, expiraciones). El único periodo
del orden del ciclo era el timeout UDP NAT de 120 s: los mapeos
creados al asociarse expiraban si el teléfono en reposo no mandaba
tráfico UDP en 120 s, y el entrante posterior se descartaba sin
mapeo (los +5 descartes con el tráfico congelado), tras lo cual
Android revalida y se reaprovisona («obteniendo IP»). No es prueba
cerrada —el teléfono también dejó de enviar primero, y es a la vez
cliente y fuente del tethering—, así que se aplican las mitigaciones
justificadas y logging que ate la próxima caída:

- Timeout UDP NAT 120 s → **300 s** (el refresco ya era en ambos
  sentidos). Tests NAT actualizados.
- ACK DHCP de renovación: correcto tal cual. El broadcast del log
  era porque el REQUEST venía con ciaddr=0 (init-reboot/rebinding);
  con ciaddr presente y sin flag broadcast ya sale unicast (RFC
  2131). T1/T2 son mitad y 7/8 de 24 h, no ~2 min.
- **Aborto AP en marcha**: ahora detiene el hotspot limpio con aviso
  bloqueante, en vez de quedar «activo» sin red (pendiente de la
  auditoría cerrado).
- **Clientes en tiempo real** (pedido de Leo): asociación Wi-Fi
  Direct y concesión/renovación DHCP crean/actualizan la entrada al
  instante; RELEASE/DECLINE desconecta al instante; ARP solo
  refresca con entradas Reachable/Permanent (Stale ya no finge
  presencia); sonda ARP activa (SendARP) a quien lleva >4 s sin
  verse; ventana de silencio 90 s → 20 s; sondeo del motor 5 s →
  2 s; refresco de la app 3 s → 1 s. Latencias honestas: asociación
  e IP <1 s por evento (app ≤1 s más), desconexión explícita <1 s,
  desconexión silenciosa ~20 s. Wi-Fi Direct legacy no avisa de la
  desasociación: sin RELEASE, el silencio es la única señal.

Verificación de esta pasada: compilación Release 0/0; NAT 104,
DHCP/DNS/settings/clientes-RT 45, UPnP 56. Driver e INF intactos.
T014 sigue abierta (validación en la laptop de casa por cable).

## Seguimiento 2026-12-28 noche (2): ¿es el servidor DHCP?

Corrección de Leo: el teléfono que da tethering USB **no** es el
mismo que se conecta al hotspot. Las secciones anteriores que hablan
de «bucle cliente=fuente» quedan superadas en ese punto.

Con la versión 06980b4 el ciclo siguió: en reposo caída a los 2:14
(timeout UDP ya en 300 s), y con tráfico activo renovaciones DHCP a
las 21:59:31 y 21:59:59 sin desasociación y reasociación a las
22:00:49. Leo sospechó del DHCP. Revisión con evidencia de código:

- **Contenido del ACK/OFFER**: opciones exactas 53, 54, 51
  (86400 s), 58 (43200), 59 (75600), 1, 3, 6, 15 (`home.arpa`) y
  28, con yiaddr/siaddr correctos. Sin 114/160 (captive portal),
  sin 252 (WPAD), sin 42 (NTP), sin 26 (MTU) ni 43: nada que haga
  creer a Android que hay portal o proxy. Comparado con RFC
  2131/2132 y con lo que entrega ICS, no falta ni sobra nada que
  explique un reaprovisionamiento. Test nuevo que fija el conjunto
  exacto de opciones y valores, pidiendo el cliente también
  26/42/114/160/252 en su lista 55.
- **Destino del ACK**: el log decía broadcast con flag cliente
  «no». En código eso solo pasa si el REQUEST viene con ciaddr=0
  (init-reboot/selecting): un cliente sin IP no recibe unicast de
  forma fiable y RFC 2131 contempla broadcast ahí. Con ciaddr
  presente y sin flag (RENEW) el ACK ya va unicast a ciaddr
  (test existente). Conclusión incómoda pero útil: las
  «renovaciones» de las 21:59:31/21:59:59 eran, por el destino
  broadcast, REQUEST con ciaddr=0 — el teléfono ya creía no tener
  IP antes de pedir. El servidor respondió al instante con la
  misma IP; el reaprovisionamiento lo inicia el cliente.
- **Validación de internet**: DNS sin errores ni SERVFAIL en la
  sesión de Leo, hosts estáticos solo `gateway/hotspot.home.arpa`,
  blocklist a 0 dominios, NAT sin captura perdida ni inyección
  fallida. Nada nuestro responde mal a
  `connectivitycheck.gstatic.com/generate_204` por DNS. Blindaje
  añadido: las sondas de conectividad (Android/Apple/Windows)
  quedan exentas de la blocklist para que una lista futura no las
  NXDOMAINee y Android marque «sin internet» (test nuevo).
- **Logging diagnóstico DHCP**: cada mensaje entrante se registra
  con estado clasificado (DISCOVER / REQUEST selecting /
  init-reboot / renew / rebind / DECLINE / RELEASE / INFORM),
  ciaddr, IP pedida, servidor elegido, giaddr, flag broadcast,
  xid, secs, lease pedido y lista 55. La próxima caída se ata a la
  petición exacta: si antes de caer hay init-reboot repetidos, el
  cliente pierde su configuración; si hay RELEASE, se va él; si no
  hay nada y deja de responder ARP, es radio/AP.
- **Ruido IPC**: fuera las líneas conectado/desconectado y el
  «ok» de lecturas rutinarias (status/clients/leases/dnsStats/
  ping…); quedan errores siempre y éxito solo en métodos que
  cambian estado (`IpcProtocol.ShouldLogSuccess`, test nuevo).

Veredicto: **no se encontró causa en nuestro DHCP**; el ACK es
correcto y el cliente inicia el reaprovisionamiento. Quedan como
sospechosas la suspensión/validación del Samsung cliente y el AP
Wi-Fi Direct legacy de Windows expulsando o perdiendo al cliente.
La prueba que lo separa en el PC de Leo: mismo teléfono, mismo
reposo y misma actividad, en modo ICS (hotspot Windows) frente a
red propia; y Xbox sola en reposo en red propia. Si en ICS también
cae, es teléfono/AP de Windows; si solo cae en red propia, el log
diagnóstico nuevo dirá qué petición precede a la caída.

Verificación de esta pasada: compilación Release 0/0; NAT 104,
DHCP/DNS/settings/clientes-RT/IPC 62 (17 nuevos), UPnP 56. Driver e
INF intactos (INF 6.564 bytes). T014 sigue abierta.

## Seguimiento 2026-12-28 noche (3): auditoría externa, Fase 1 (driver 0.5)

Leo trajo una auditoría externa completa (1 crítico, 15 altos, 17
medios, 12 bajos; informe en su poder) y autorizó corregir en el
orden recomendado: «si sigue corrigiendo el driver en mi repo».
Fase 1 = solo driver. Verificado cada hallazgo contra el código
antes de corregirlo:

- **C-01 (crítico) corregido**: el pool NBL de inyección se creaba
  con `ContextSize = 0` (el comentario decía 16) pero INJECT pedía
  16 bytes y escribía el puntero de contexto en
  `NET_BUFFER_LIST_CONTEXT_DATA_START`, violando el contrato de
  NDIS. En el PC de Leo la inyección funcionaba (miles de paquetes
  sin fallos en 0.4), pero era riesgo de corrupción de memoria del
  kernel. Ahora `ContextSize = 16`, INJECT comprueba
  `NET_BUFFER_LIST_CONTEXT_DATA_SIZE >= sizeof(PVOID)` antes de
  escribir y `OhfFreeInjectedNbl` solo lee el contexto si hay sitio.
- **M-13 corregido**: `READ_CAPTURE` copiaba hasta 1 MiB con el
  spinlock global de captura tomado. Ahora copia en lotes de
  16 KiB soltando el lock entre lotes y re-comprobando la cola al
  retomarlo; los registros se retiran solo al copiarlos bajo el
  lock, así ninguno se pierde ni se duplica. Sin dormir ni ceder el
  procesador, para no añadir latencia al drenaje del NAT.
- **M-14 corregido**: la validación del rango de puertos de
  `SET_CONSUME` desbordaba (`PortRangeStart + 1023` con Start
  cercano a 2^32 aceptaba un rango imposible Start>End). Ahora se
  valida Start/End <= 65535, End >= Start y la resta sin
  desbordamiento.
- **B-05 corregido**: `SET_CONSUME` soltaba las referencias a los
  adaptadores antes de publicar la configuración. Ahora las retiene
  hasta publicar y revalida justo antes que ambos siguen en la lista
  global y no están en Detach.
- **B-06 corregido**: el OID interno de MAC se abandonaba al vencer
  el timeout y Detach esperaba el rundown sin cancelar. Ahora al
  vencer se cancela con `NdisFCancelOidRequest` y se espera otro
  plazo; Detach cancela antes de esperar y re-cancela en cada plazo
  acotado de espera. No se libera el adaptador al vencer un plazo:
  la compleción tardía lo tocaría (use-after-free) y el driver
  podría descargarse con la compleción aún por entrar.
- **B-08 parcial**: recurso de versión 0.5.0.0 en el `.sys`
  (`driver/ohfilter/ohfilter.rc`, compilado con el `rc.exe` del
  NuGet del SDK en el build MSVC). El `DriverVer` del INF **no se
  toca**: cambiarlo invalidaría el catálogo firmado byte a byte;
  queda para la fase de distribución con firma oficial.
- **B-13 corregido**: `.gitattributes` protegía
  `driver/ohfilter/package/*.inf` (no versionado) y dejaba el INF
  real sin `eol=lf`. Ahora protege `driver/ohfilter/ohfilter.inf`,
  binarios `driver/**/*.sys|cat|cer` y
  `driver/packages/*.zip.b64`. Verificado con `git check-attr`; los
  bytes del INF no se tocaron (6.564 bytes, mismo SHA-256).

Versión del driver subida a 0.5 (`OHFILTER_DRIVER_MINOR`), sin
cambios de protocolo ni capacidades. Build MSVC/WDK en GitHub
Actions en verde (commit `31c39d6`, run `52433074812`, artefacto
`ohfilter-msvc-unsigned`); cross-compile de comprobación en la VM
OK (solo avisos de cabeceras del kit) y recurso de versión
verificado en el binario. Paquete 0.5 firmado en la VM con
osslsigncode (`verify` OK, cadena hoja+raíz) y catálogo v2 con
`make-cat.py` (`VERIFY OK`, miembros SHA-256+SHA-1 de INF y SYS);
INF intacto (6.564 bytes, SHA-256
`497409bf101d9b2244e39ae2096665c7c75d873fe226ee5e0a9c92993ad9b155`).
Zip del paquete: 45.865 bytes, SHA-256
`ae8b07f33737f8bfe4e9ca2dea73ad6db00200ee558bcbbbe65993361b2f3b72`.
Solución C# Release 0/0 y tests NAT 104, DHCP/DNS/etc 62, UPnP 56.
Pendiente: prueba en el PC de Leo (guardar el paquete 0.4 como
rollback `package-full-0.4`, instalar 0.5, `ohfilterctl version`
debe decir 0.5, `inject-test`, red propia con teléfono/Xbox). Las
fases 2-4 (seguridad
IPC/ACL/scripts, fiabilidad del servicio, medios/bajos restantes)
siguen en el orden del informe externo. T014 sigue abierta.


## Seguimiento 2026-12-28 noche (4): auditoria externa, Fase 2 (seguridad)

Driver 0.5 validado en el PC de Leo (RUNNING, inject-test en ambas
direcciones, telefono con internet en red propia). Fase 2 = IPC, ACL,
scripts y certificado, sin tocar driver ni INF (los scripts dentro del
zip del paquete se actualizaron a los de `scripts/driver/`; INF/SYS/CAT/
CER del zip verificados byte a byte identicos, zip nuevo 47.686 bytes
SHA-256 `ecb18b65431876e487c6dd8b68b0ba20b3ee1ff55ea053630dc1beb547a86597`).

- **A-01 corregido**: `instalar-servicio.ps1` ya no registra el servicio
  LocalSystem apuntando al arbol del proyecto. Publica la salida de
  build en `%ProgramFiles%\OpenHotspot\Service` verificando SHA-256 de
  cada archivo, DACL protegida (SYSTEM/Administradores total, Usuarios
  lectura/ejecucion), registra el SID instalador como propietario,
  DACL de servicio restrictiva con `sc.exe sdset` y rutas absolutas de
  System32 en todos los scripts. `instalar-driver.ps1` hace staging del
  paquete y de ohfilterctl en ProgramFiles (hash verificado) antes de
  instalar/ejecutar elevado. Flujo de Leo: compilar como siempre y
  repetir `instalar-servicio.ps1` para publicar; volver atras con
  `desinstalar-servicio.ps1 -QuitarArchivos`.
- **A-07 corregido**: certificado raiz/hoja leidos una sola vez a
  memoria, huella esperada del proyecto exigida (raiz
  `901939E8...25C8`, hoja `BC630D74...5658`, parametros para rotacion),
  sujeto/emisor y EKU/CA validados, confirmacion explicita antes de
  Raiz de confianza (salvo que ya este), importacion del objeto ya
  validado con X509Store (sin TOCTOU de relectura).
  `desinstalar-driver.ps1 -QuitarCertificado` quita por defecto raiz y
  hoja del proyecto.
- **A-02 corregido**: cada conexion IPC se autentica impersonando al
  cliente (SID, sesion, elevacion) y cada metodo se autoriza con
  `SecurityPolicy`: propietario registrado (`owner-sid.txt` del
  instalador o ACE de usuario concreto en settings.json; migracion por
  reclamacion del primer usuario si no hay ninguno), administrador
  elevado o SYSTEM controlan y ven la clave; otro usuario interactivo
  solo `ping`. `getSettings` ademas redacta la clave si el llamante no
  puede verla. La app/ohctl de Leo sin elevar siguen funcionando como
  propietario.
- **A-03 corregido**: verificacion del servidor del pipe fail-closed.
  Sin PID del servidor, SCM corriendo sin PID coincidente, o servidor
  que no es el propio usuario con el servicio parado: no se envia nada.
  El modo directo sin servicio se sigue ofreciendo igual.
- **A-04/M-02 corregidos**: el temporal restringido nace ya con la DACL
  puesta (CreateFileW con SECURITY_ATTRIBUTES, sin ventana heredada),
  si la ACL no se puede aplicar/verificar la escritura falla y no se
  publica, y solo se preservan cuentas concretas S-1-5-21/S-1-12-1,
  nunca grupos amplios.
- **A-05 corregido**: carpeta base y logs con DACL protegida propia
  concediendo al propietario, rechazo de reparse points en rutas de
  datos, `runtime-state.json`/`stop-request` con escritura restringida
  y lectura acotada, `settings.json` con tope de 256 KiB y rechazo de
  junction, y `own-network-state.json` autenticado con DPAPI y ACL solo
  SYSTEM/Administradores (el formato antiguo en claro ya no se procesa;
  si quedara un NAT huerfano, aviso con Get-NetNat).
- **A-06 corregido**: blocklist DNS rechaza cualquier componente
  junction/symlink, unidad de red y destino final UNC/dispositivo
  verificado sobre el handle abierto (GetFinalPathNameByHandle), y lee
  de ese handle.
- **M-01 corregido**: sin DPAPI, Save falla cerrado y no guarda la clave
  en claro (adios plain-fallback); copias .bak con DACL restrictiva y
  poda a las 3 ultimas.
- **M-03 corregido**: primera instancia del pipe con
  FILE_FLAG_FIRST_PIPE_INSTANCE (si el nombre esta ocupado por otro
  proceso, el servicio no se suma a su pipe), maximo 4 conexiones por
  SID, timeout de escritura 10 s, maximo 15 min y 1000 peticiones por
  conexion (ya existian 8 instancias y 30 s por linea).
- **M-04 corregido (ACL y saneamiento; poda/rotacion sigue en M-12,
  fase 4)**: logs con DACL restrictiva de carpeta y archivo, SSID/clave/
  nombres con caracteres de control rechazados, y el logger sanea
  controles y marca los saltos de linea como continuacion para que no
  inyecten lineas falsas.

Verificacion: solucion Release 0 errores, 0 avisos
(EnableWindowsTargeting en la VM Linux); tests NAT 104, DHCP/DNS/etc
74 (12 nuevos de esta fase: autorizacion IPC, SIDs preservables,
saneamiento, blocklist por symlink, settings gigante, DPAPI
fail-closed), UPnP 56. Sin pwsh en la VM: sintaxis PowerShell revisada
a mano, pendiente de la prueba en el PC de Leo (reinstalar servicio
desde ProgramFiles, app/ohctl sin administrador como propietario,
telefono navegando). T014 sigue abierta. Fases 3-4 pendientes.

### Regresion de la fase 2 y correccion (2026-12-28, noche)

Al probar la fase 2 en el PC de Leo el servicio arranco RUNNING
desde ProgramFiles pero el IPC quedo muerto: el log repetia cada
~0,5 s `EntryPointNotFoundException: Unable to find an entry point
named 'CreateNamedPipe' in DLL 'kernel32.dll'`. Causa: el P/Invoke
nuevo de M-03 declaraba `CreateNamedPipe` con `CharSet.Unicode` +
`ExactSpelling=true` y sin `EntryPoint`; con ExactSpelling el
runtime NO anade el sufijo W y busca el nombre a secas, que no es
un export real (es `CreateNamedPipeW`). Mismo patron que el bug
`timeBeginPeriod` del mismo dia. Corregido con
`EntryPoint="CreateNamedPipeW"`.

Revision de todos los P/Invoke de la fase 2 y del resto de `src/`:
- Mismo bug latente en `RestrictedFileSecurity.CreateFile`
  (Unicode+ExactSpelling sin EntryPoint; export real `CreateFileW`):
  corregido igual. Habria fallado al escribir el primer archivo
  restringido.
- `DnsBlocklist.GetFinalPathNameByHandle` y
  `HotspotIpcClient.ConvertSidToStringSid` dependian del sufijo W
  automatico (sin ExactSpelling, correctos); ahora fijan
  `EntryPoint="...W"` + ExactSpelling.
- Igualados a EntryPoint W explicito los antiguos que dependian del
  sufijo automatico: `OpenSCManager`, `OpenService`,
  `QueryServiceConfig`, `StartServiceCtrlDispatcher`,
  `RegisterServiceCtrlHandlerEx` y `CreateFile` en
  FilterDriverClient/FilterDevice (comportamiento identico).
- Verificados correctos sin sufijo (exports reales): 
  `GetTokenInformation`, `GetNamedPipeClientProcessId`,
  `GetNamedPipeServerProcessId`, `OpenProcess`, `OpenProcessToken`,
  `LocalFree`, `CloseHandle`, `QueryServiceStatusEx`,
  `CloseServiceHandle`, `SetServiceStatus`, `DeviceIoControl`,
  `SendARP`, `GetIpNetTable2`, `FreeMibTable`, `CryptProtectData`,
  `CryptUnprotectData`, `DwmSetWindowAttribute`, `WSASendMsg`,
  `timeBeginPeriod`/`timeEndPeriod`. OwnerSidStore, SecurityPolicy
  y WinNatManager no declaran P/Invoke.
- El bucle de aceptacion IPC ya no inunda el log: primer fallo
  completo, resumen como maximo uno por minuto con la cuenta de
  fallos seguidos, y backoff creciente (500 ms duplicando; tope
  2 s para IOException transitorio, 30 s para el resto). El
  contador se reinicia al aceptar una conexion.
- Test nuevo en OpenHotspot.Dhcp.Tests: escanea las fuentes de
  `src/` y exige que todo DllImport Unicode+ExactSpelling fije
  EntryPoint acabado en W y que las APIs conocidas con sufijo W
  declaren `EntryPoint = nombre + "W"`. Habria cazado esta
  regresion sin Windows real. No prueba que el export exista en la
  DLL; eso solo lo confirma el PC de Leo.

Verificacion: solucion Release 0 errores, 0 avisos; tests NAT 104,
DHCP/DNS/etc 77 (3 nuevos del escaneo P/Invoke), UPnP 56. Driver e
INF intactos. Pendiente: reinstalar servicio en el PC de Leo y
confirmar IPC (start/status/clients y app/ohctl sin administrador).

### Segunda regresion de la fase 2 y correccion (2026-12-28, noche)

Corregido el IPC muerto, el pipe respondia pero `ohctl start/status/
clients` devolvian "Tu sesion no es la propietaria..." incluso en
consola de administrador con el mismo usuario que instalo, con
`owner-sid.txt` registrando su SID (S-1-5-21-...-1001, ASCII).

Causa: el cliente IPC creaba el `NamedPipeClientStream` sin nivel de
impersonacion. El valor por defecto de .NET es
`TokenImpersonationLevel.None` (SECURITY_ANONYMOUS), asi que al
impersonar al cliente para autenticarlo (A-02) el servidor solo veia
un token anonimo: ni el SID propietario ni la elevacion de
administrador llegaban, la clasificacion nunca era Owner ni
Administrator, y hasta la reclamacion de propietario fallaba (el SID
anonimo no es cuenta preservable). El instalador, el formato de
`owner-sid.txt` (ASCII, parseo con Trim) y el orden de comprobaciones
de `SecurityPolicy` eran correctos; el fallo era de transporte de
identidad, no de politica.

Correccion:
- Cliente: `TokenImpersonationLevel.Impersonation` al conectar (no
  Delegation; el servidor se sigue verificando por PID antes de
  enviar la peticion y la primera instancia impide ocupar el nombre
  con el servicio en marcha).
- `ClassifyIpcCaller`: propietario antes que administrador (el
  propietario elevado es Owner), SID anonimo S-1-5-7 = Unknown
  (falla cerrado, ni ping: clientes antiguos sin impersonacion no
  pasan), comparacion con Trim.
- `ParseOwnerSids` puro: tolera BOM/CRLF/espacios/duplicados en
  `owner-sid.txt`; lo usa `OwnerSidStore`.
- Logging diagnostico en cada rechazo IPC: tipo, PID, sesion, SID
  cliente, administrador elevado si/no, propietario(s) registrado(s)
  y motivo exacto (`DescribeIpcDenial`), sin secretos.
- Tests: propietario elevado/no elevado pasa, administrador elevado
  no propietario pasa, otro usuario solo ping, token anonimo falla
  cerrado, parseo owner-sid con BOM/CRLF/espacios, motivo de rechazo,
  y escaneo de fuentes que exige `TokenImpersonationLevel.
  Impersonation` en el cliente IPC.

Verificacion: solucion Release 0 errores, 0 avisos; tests NAT 104,
DHCP/DNS/etc 85 (8 nuevos), UPnP 56. Driver e INF intactos.
Pendiente: reinstalar servicio en el PC de Leo y confirmar
start/status/clients como administrador y sin administrador.

### Fase 3 de la auditoria externa: fiabilidad del servicio y del motor (2026-12-28, noche)

Corregidos A-08 a A-16, M-09 y M-10 de la auditoria completa
externa, verificados vigentes contra el codigo antes de tocarlos.
Driver e INF intactos.

- **A-08 corregido**: el router NAT exige cliente legitimo
  (MAC unicast, IP de cliente) para cualquier salida/hairpin;
  MAC multicast/broadcast/cero, IP de red/broadcast, gateway
  suplantada y origen ajeno se descartan contados antes de
  TranslateOutbound, sin aprender MAC ni crear mapeo. El motor
  NAT tambien excluye red/broadcast en TranslateOutbound y en
  mapeos explicitos (guarda /31 y /32). DHCP/DNS a la gateway,
  cliente-a-cliente, mDNS/SSDP y ARP siguen locales. +25 checks.
- **A-09 corregido**: el apagado UPnP marca parado y borra los
  mapeos explicitos bajo el mismo lock que despacha SOAP; un
  AddPortMapping en vuelo o entra antes (y se borra) o se
  rechaza tras parar. Stop espera handlers HTTP en vuelo con
  deadline de 3 s y restaura el rango de consumo al instante.
  Test de carrera Add vs Stop (8 hilos, 5 vueltas). +9 checks.
- **A-10 corregido**: nuevo ProcessRunner unico: lecturas async
  concurrentes stdout/stderr, WaitForExitAsync con timeout,
  muerte del arbol y espera de las tareas de lectura con limite
  duro. sc.exe (run 30 s, query 10 s) y PowerShell pasan por el;
  ningun proceso hijo puede bloquear el gate sin timeout real.
- **A-11 corregido**: motor IAsyncDisposable/StopAndDisposeAsync
  single-flight; dispose cancela el arranque en vuelo antes de
  esperar el gate y este aborta en su checkpoint revirtiendo.
  Watchers/poller se esperan y sus CTS se disponen al terminar.
  Dispose sincrono acotado a 15 s.
- **A-12 corregido**: la reconciliacion huerfana no deshace si
  el PID sigue vivo y es Open Hotspot (imagen y arranque
  anterior al estado; PID reutilizado no protege). Estado
  saneado (nulls, listas, CIDR, gateway, backend, PID);
  corrupto/no autenticado/oversize/reparse va a cuarentena
  .bak-<fecha> sin procesarse. Mutex de propietario unico
  Global\OpenHotspot.OwnNetworkOwner. Formato DPAPI de la
  fase 2 respetado.
- **A-13 corregido**: SaveState aborta lanzando si no puede
  persistir; persistencia atomica tras cada paso. El motor
  guarda estado minimo (SavePendingSharedAccessStopState)
  ANTES de parar SharedAccess y aborta sin pararlo si no puede;
  ese estado queda como estado de sesion para que el rollback
  lo deshaga si el arranque muere antes de SetupAsync. Hijos
  PowerShell/sc.exe en Job Object kill-on-close
  (CreateJobObjectW con EntryPoint exacto): si el servicio
  muere, el arbol hijo muere con el.
- **A-14 corregido**: single-flight guardar+arrancar en el
  servicio (start/stop/saveSettings/reserve/setUpnp y
  autoarranque serializados). Start con el hotspot activo y
  configuracion distinta devuelve error HotspotActive sin
  persistir overrides; si coincide, devuelve la aplicada. El
  motor repite la comprobacion contra su configuracion real.
  El stop IPC propaga cancelacion.
- **A-15 corregido**: aborto del AP latcheado; en Arrancando
  cancela el arranque con rollback y error WifiApAborted; en
  Activo, parada observada con try/catch. Stop single-flight;
  un start durante la parada espera y arranca sobre estado
  consistente.
- **A-16 corregido**: checkpoint SCM cada 10 s durante la
  parada con wait-hint 30 s; presupuesto global 120 s en el
  runner y 110 s internos (IPC, autoarranque cancelado, motor
  con token). STOPPED solo al terminar o agotar presupuesto
  (exit code 1 y log si se agoto).
- **M-09 corregido**: parada IPC single-flight con deadline;
  no se registran handlers tras la foto, se cancelan y se
  esperan, se cierran pipes si no drenan y el CTS solo se
  dispone cuando accept loop y handlers terminaron.
- **M-10 corregido**: token efectivo (peticion+vida+aborto)
  propagado a preflights, FindDownstream con Task.Delay
  cancelable, LWF, puertos propios, DNS/DHCP, NAT propio y
  checkpoints antes de cada paso irreversible. La espera del
  gate en la parada tiene deadline de 90 s con aviso.
  EnablePair/SetupAsync no aceptan token (firmas en
  IcsManager/WinNatManager): checkpoints antes/despues y
  rollback si la cancelacion llego durante.

Comportamiento visible: start con otra configuracion estando
activo ahora es error (antes exito silencioso con settings
discrepantes); start durante una parada espera; aborto del AP
arrancando cancela con error accionable; parada del servicio
acotada a ~110-120 s con checkpoints.

Verificacion: solucion Release 0 errores, 0 avisos; tests
NAT 129 (104+25), DHCP/DNS/etc 85, UPnP 65 (56+9 en esta VM;
tramo loopback saltado por politica de red). Job Object,
mutex Global, DPAPI y la concurrencia COM/WinRT quedan
pendientes de la prueba en el PC de Leo. T014 sigue abierta.
Fase 4: ver seccion final.

## Fase 4 de la auditoria externa: medios/bajos, CI y versionado (2026-12-28, noche)

Ultima fase del informe externo. Fases 1-3 validadas en el PC
de Leo (driver 0.5, seguridad IPC/ACL, fiabilidad; internet
confirmado tras parada/rearranque). Driver e INF intactos en
esta fase.

- **M-05 corregido**: la tabla IP->MAC solo aprende IPs nuevas
  desde trafico/ARP; cambiar una MAC conocida exige concesion
  DHCP autoritativa. Suplantar a cualquier cliente conocido
  (sembrado o aprendido) se descarta contado sin crear mapeo.
  Compromiso: IP estatica que cambia de MAC sin DHCP queda
  rechazada hasta siembra autoritativa o reinicio (fail-closed).
- **M-06 corregido**: DNS upstream con QDCOUNT=0 solo se acepta
  para FORMERR/SERVFAIL/REFUSED; NXDOMAIN/NOERROR exigen
  pregunta coincidente. ID upstream con RandomNumberGenerator.
- **M-07 corregido**: RefreshConsumeStatus entero bajo
  _consumeRangeGate; el ensanchado por mapeo 3074 ya no puede
  quedar re-estrechado por el refresco de contadores.
- **M-08 corregido**: hairpin ICMP echo reply restaura el
  identificador original sin crear mapeo espurio.
- **M-11 corregido**: EnablePair guarda estado ICS completo
  (habilitado+tipo) y RestorePair lo restaura exacto con
  verificacion final reenumerando.
- **M-12 corregido**: historial con cupo 512 y poda (conserva
  renombrados y recientes), E/S fuera de locks con snapshot y
  debounce, _lastProbe limpio por sesion, logs con retencion
  30 dias/50 MiB y rotacion a 16 MiB. La ACL ya estaba (fase 2).
- **M-15 corregido**: ReadCapture reutiliza buffer persistente
  con lock; sin 256 KiB de basura LOH por sondeo.
- **M-16 corregido**: NatActiveGuard retiene el mismo mutex
  Global del NAT durante todo el comando; si el NAT arranca
  despues, el servicio aborta limpio; con --force y NAT activo
  la herramienta ya no apaga la captura del NAT al terminar.
  Residual: nat-dry-run --force no revalida en su bucle (en modo
  normal el lease lo cubre entero).
- **M-17 corregido**: nombres con prioridad personalizado >
  DHCP > resolvedor > Wi-Fi Direct, coherente sesion/historial.
- **B-01 corregido**: hostnames DHCP con cupo LRU 512 y purga
  con la concesion expirada.
- **B-02 corregido**: oyente pasivo DHCP fail-closed por
  interfaz, rate limit 120/min, dedupe 1 min, LRU 512.
- **B-03 corregido**: HTTP UPnP con cuota 4 conexiones por IP y
  plazo absoluto de cabecera de 5 s, ademas del tope global 32.
- **B-04 corregido**: AddPortMapping con puerto externo 0
  revalida el asignado (rango/reservados/HTTP/SSDP) y borra el
  mapeo si no cumple, rechazo 501 fail-closed.
- **B-07 corregido**: ohctl start --direct valida antes de
  guardar y guarda solo tras arrancar bien.
- **B-08 corregido salvo INF**: Directory.Build.props unico,
  version 0.5.0 en todo src/tests (Core ya no reporta 1.0.0.0).
  DriverVer del INF sigue 0.1.0.0: tocarlo invalida el catalogo
  firmado; solo se actualiza al regenerar el paquete completo
  en la fase de distribucion. El .sys ya lleva 0.5.0.0.
- **B-09 corregido**: los artefactos viejos ya no existen en el
  arbol; .gitignore los pone en cuarentena si reaparecen, sin
  borrar rollbacks, y driver/packages/README.md documenta la
  unica ruta vigente. Extra: excepcion para que driver/packages
  no quede tapado por la regla generica packages/.
- **B-10 parcial**: nuevo workflow build-test.yml (windows,
  build Release + 3 suites, artefacto de resultados) y
  build.ps1 -Test opcional. Acciones quedan en @v4 sin fijar
  por SHA: no se pudo verificar el SHA real desde este entorno
  y un SHA inventado seria peor; pendiente documentado en los
  workflows. Paquetes NuGet del WDK: verificacion estructural
  (firma .signature.p7s + nuspec id/version) y SHA-256 impreso
  en log, con tabla de hashes esperados lista para fijar
  contrastando con nuget.org; hashes no fijados aun.
- **B-11 corregido**: ClientNameResolver con CTS por intento,
  token a cada metodo y tarea abandonada observada.
- **B-12 corregido**: restauracion SharedAccess reintenta y
  limpia el flag solo al exito; timeout de escritura IPC ya
  estaba (fase 2, M-03); listener Wi-Fi Direct se cierra en
  Stop/Cleanup.

### Estado final de la auditoria externa

Corregidos: C-01; A-01 a A-16; M-01 a M-17; B-01 a B-13,
con las salvedades de B-08 (DriverVer INF), B-10 (SHA de
acciones y hashes NuGet sin fijar) y el residual M-16
--force. Las dos regresiones de la fase 2 (CreateNamedPipeW,
impersonacion del cliente IPC) corregidas y validadas.

Pendientes con motivo:

- **Ligadura DHCP chaddr<->MAC Ethernet**: invasivo; exige que
  el driver exponga la MAC real de la trama al servicio o
  validar contra la tabla aprendida por captura, con driver
  nuevo, firma y prueba con riesgo de pantallazo. Mitigado hoy
  por limite de clientes nuevos/min, anti-spoofing NAT (A-08,
  M-05) y siembra DHCP autoritativa. Plan: hacerlo junto al
  siguiente driver que se firme por otra razon.
- **Rangos discretos de consumo en el driver**: mismo motivo;
  hoy un mapeo UPnP bajo ensancha el consumo intermedio
  (documentado en docs/UPNP.md). Plan: contrato nuevo en el
  siguiente driver firmado.
- **Fragmentos IP e ICMP no-echo**: descarte contado por
  diseno documentado en docs/NAT.md; reensamblado y PTB quedan
  para una fase de paridad avanzada si se decide.
- **SHA de acciones CI y hashes NuGet WDK**: fijarlos cuando se
  puedan contrastar con la fuente oficial; el mecanismo ya
  esta en los archivos.
- **T014 sigue abierta**: validacion UPnP/NAT abierto en la
  laptop de casa por cable, donde el NAT de Open Hotspot sea
  el unico NAT (la prueba actual es doble NAT por tethering).

Verificacion fase 4: solucion Release 0 errores, 0 avisos
(EnableWindowsTargeting en la VM Linux); tests NAT 150,
DHCP/DNS/etc 119, UPnP 72 (tramo loopback B-03 saltado en la
VM por politica de red; corre en el PC de Leo). Pendiente la
prueba en el PC de Leo.

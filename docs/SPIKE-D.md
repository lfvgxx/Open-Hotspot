# Spike D — Reenvío sin ICS completo y sin driver: ¿ICS solo-NAT, WinNAT o esperar?

Fecha de la investigación: **2026-12-24**. Alcance: solo investigación
documental; no se ha tocado el PC de Leo ni se ha escrito código.

Contexto asumido (de `docs/PLAN.md`, `docs/decisiones.md`,
`src/OpenHotspot.Core/IcsManager.cs` y `HotspotEngine.cs`): Windows 10 Pro
19045 x64; AP Wi-Fi Direct legacy y modo repetidor ya probados sobre el
Realtek RTL8188FTV; upstream Wi-Fi en 192.168.137.0/24 (repetidor, mismo
adaptador físico, adaptador virtual distinto) o USB tethering en
192.168.224.0/24; `ScopeAddress` de ICS movido a **192.168.138.1** para no
chocar con el upstream; servicio elevado LocalSystem. El objetivo de la
«red propia» es DHCP/DNS nuestros (con nombre de cliente por opción 12,
reservas y bloqueo DNS), manteniendo un NAT interino hasta el driver de la
fase 3.

## Veredicto

1. **(a) ICS como NAT pelado, con DHCP/DNS propios: no hay vía soportada.**
   Microsoft no documenta ningún interruptor —ni API, ni registro, ni
   servicio separado— para apagar el DHCP allocator o el DNS proxy de ICS
   conservando su NAT. Lo que existe es un truco antiguo, explícitamente
   calificado de *unsupported* por la propia respuesta de Microsoft Q&A, y
   en Windows 10 ni siquiera está garantizado que siga funcionando. No
   construir sobre esto.
2. **(b) WinNAT (`New-NetNat`): viable como puente experimental, con
   condiciones.** Es la única vía que deja DHCP y DNS libres por diseño
   (WinNAT no reparte IPs ni DNS). El escenario *documentado* es Hyper-V
   con vSwitch interno, pero el objeto NAT se define por **prefijo IP, no
   por adaptador**, y hay evidencia práctica de que traduce tráfico de
   interfaces que no son vSwitch (USB/Ethernet, túneles) si hay IP estática
   de gateway y forwarding activado. Precio: exige Hyper-V activado según
   la guía oficial (Windows 10 Pro lo permite; reinicio), solo admite **un
   prefijo NAT por host** (conflicto con WSL2/Docker/Default Switch), no
   permite fijar el upstream elegido como hace ICS, y queda por comprobar
   en el PC de Leo si el AP legacy arranca el DHCP *standalone* de ICS y si
   el repetidor sobre el mismo adaptador reenvía bien.
3. **(c) Esperar al driver: es el plan B si cualquiera de las puertas de
   (b) falla** (Hyper-V no deseado o no disponible, NAT ya ocupado por
   WSL2/Docker, DHCP standalone inseparable del AP). En ese caso la fase 2
   entrega DHCP/DNS probados en laboratorio y el modo ICS sigue siendo el
   modo estable, tal como ya prevé el plan.

**Recomendación: intentar (b) como modo experimental opt-in, detrás de
interruptor, manteniendo ICS como modo por defecto**, y solo darlo por
bueno si pasa el protocolo de prueba de la sección 6 en el PC de Leo,
incluidos repetidor y rollback completo. Si una puerta falla, (c) sin
maquillar.

---

## 1. ¿ICS solo como NAT, sin su DHCP ni su DNS?

### 1.1 Lo que Microsoft documenta: un paquete indivisible

- ICS lo presta el servicio **SharedAccess** y opera en dos modos:
  *standalone* (solo servidor DHCPv4, para el SoftAP/hosted network, subred
  clásica 192.168.173.0/24) y *full* («all the features of ICS… such as
  network address translation and DHCP server functions for both IPv4 and
  IPv6», subred clásica 192.168.137.0/24, en nuestro caso 192.168.138.0/24
  por el `ScopeAddress` movido). No existe un tercer modo «NAT sin DHCP»:
  los modos son mutuamente excluyentes y el standalone ni siquiera se
  puede arrancar/parar por APIs públicas o `netsh` [1].
- En modo full hay interfaz pública e interfaz privada, y «a DHCPv4 server
  is running on this private interface» — es parte de la definición del
  modo, no una opción [1]. La documentación de arquitectura añade el
  tercer componente: ICS «provides name resolution to the home network
  through a DNS proxy», y advierte de no usar ICS en una red que ya tenga
  servidores DNS/DHCP o gateways: es decir, Microsoft asume que DHCP y DNS
  de la red privada son suyos [2].
- La API pública HNetCfg (`INetSharingManager` /
  `INetSharingConfiguration`, la que ya usa `IcsManager.cs`) solo permite
  enumerar conexiones, activar/desactivar la compartición por conexión
  (`EnableSharing`/`DisableSharing`) y gestionar mapeos de puertos. No hay
  ningún método para el DHCP allocator ni para el DNS proxy [1][4].
- Puertos: la referencia oficial de puertos de Microsoft lista para
  SharedAccess **UDP 67 (DHCP), UDP 53 y TCP 53 (DNS)** en la interfaz
  interna [3]. Es decir, el DNS proxy escucha en el 53 de la IP gateway
  (192.168.138.1 en nuestro caso) y el allocator en el 67: exactamente los
  puertos que necesitarían nuestro DNS y nuestro DHCP atados a esa misma
  IP. Sin apagarlos, hay conflicto de bind o, si se ata a otra IP alias,
  carrera de ofertas DHCP (ver 1.3).

### 1.2 Registro `SharedAccess\Parameters`: solo la subred, ningún interruptor

- Los valores conocidos de
  `HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters`
  (`ScopeAddress`, `ScopeAddressBackup`, `StandaloneDhcpAddress`, REG_SZ)
  fijan la IP gateway de cada modo; es lo que ya se movió a 192.168.138.1
  en la fase 0. Microsoft solo los ha mencionado públicamente en un
  workaround puntual de una build Insider de 2016 (cambiar
  `StandaloneDhcpAddress` de 192.168.173.1 a 192.168.137.1) [6]; no hay
  documentación oficial que los presente como configuración soportada, ni
  valor alguno tipo `EnableDHCP`/`EnableDnsProxy` en esa clave.
- Ojo con la confusión: el `EnableDHCP` que aparece en internet pertenece
  a otra época/clave (el ICS de Windows 98 SE/ME,
  `Services\ICSharing\Settings\General`) o al *cliente* DHCP por adaptador
  (`Tcpip\Parameters\Interfaces\{GUID}\EnableDHCP`). En el SharedAccess
  moderno no consta ningún equivalente; crear el valor a mano no tiene
  respaldo documental y lo esperable es que se ignore.
- Servicios: DHCP allocator, DNS proxy y NAT viven dentro del mismo
  SharedAccess (con `icssvc` como servicio de Mobile Hotspot por encima).
  Parar SharedAccess apaga también el NAT: no hay sub-servicio que parar
  por separado. La propia doc de WSL2 confirma lo entrelazado que está:
  HNS usa el servicio ICS para NAT, DNS y DHCP de su red virtual, y
  deshabilitar SharedAccess rompe la creación de la red de WSL2 [14].

### 1.3 Los trucos conocidos y por qué no sirven como cimiento

- **Cambiar la IP de la interfaz privada tras activar ICS.** La respuesta
  clásica de Microsoft Q&A a «how to disable DHCP part of ICS» dice
  literalmente que es «an unsupported configuration, not tested or
  suggested by Microsoft», que puede causar problemas de red y que conviene
  punto de restauración; el procedimiento (IP estática temporal en la
  pública → activar ICS → cambiar la privada a otra subred) «will
  automatically disable the DHCP server», dejando clientes con IP estática
  [5]. Problemas para nosotros: es de la era 192.168.0.x; en Windows 10
  ICS tiende a reafirmar su `ScopeAddress` al rearrancar el servicio o
  reactivar la compartición (nuestro propio `IcsManager` ya conoce las
  banderas residuales y los rearranques de SharedAccess); no dice nada del
  DNS proxy, que seguiría ocupando el 53 o quedaría apuntando a una IP que
  ya no es la gateway; y cada arranque del hotspot tendría que repetir la
  coreografía contra el estado que ICS cree tener. Reversible sí,
  soportado no, determinista tampoco.
- **Carrera de DHCP + DNS en IP alias.** Dejar el allocator vivo y que
  nuestro DHCP compita por el broadcast, anunciando gateway 192.168.138.1
  y DNS en un alias 192.168.138.2: el cliente acepta la primera oferta que
  le convence, así que unas veces manda ICS (sin reservas, sin bloqueo
  DNS, pool ajeno) y otras nosotros; los pools tendrían que ser disjuntos
  para no colisionar y aun así la opción 12 solo la veríamos cuando
  ganáramos. No es «red propia», es una lotería por cliente y por
  renovación.
- **Bloquear al allocator/proxy con reglas de firewall por servicio.**
  Teóricamente se podría filtrar UDP 67/53 del servicio SharedAccess,
  pero es una combinación no documentada, frágil (¿pasa el tráfico del
  allocator por el firewall de host en todos los casos?), y colateral:
  el mismo SharedAccess da DHCP/DNS a la red HNS de WSL2 [14]. No se
  recomienda ni como experimento inicial.
- **Parar SharedAccess con ICS «activo».** Sin servicio no hay NAT de ICS;
  es simplemente apagar ICS.

**Conclusión (a): descartada.** No hay forma soportada ni razonablemente
determinista de quedarse solo con el NAT de ICS.

---

## 2. WinNAT / HNS

### 2.1 Lo documentado

- La guía oficial «Set up a NAT network» dice: Windows 10/11 **Hyper-V**
  permite NAT nativo para una red virtual; requisitos, Windows 10
  Anniversary Update o posterior y **Hyper-V activado**; el procedimiento
  crea un **vSwitch interno**, asigna la IP gateway al adaptador virtual
  del host (`New-NetIPAddress`) y crea el NAT con
  `New-NetNat -Name … -InternalIPInterfaceAddressPrefix 192.168.0.0/24`
  [7]. Una respuesta en Microsoft Q&A confirma que en Windows 10 Pro sin
  Hyper-V, `New-NetNat` falla con «Invalid class» (la clase CIM
  `MSFT_NetNat` no existe) y que al activar Hyper-V funciona [9].
  Hyper-V en cliente exige edición Pro/Enterprise x64, SLAT y
  virtualización en BIOS, y activarlo requiere reinicio [10]. Leo tiene
  Pro 19045; falta comprobar SLAT/BIOS y si ya lo tiene activo.
- Limitaciones oficiales, repetidas en la guía y en el blog del equipo de
  virtualización de Microsoft: **una sola red NAT / un solo prefijo
  interno por host** (crear varios deja el sistema «in an unknown
  state»); el prefijo interno no puede solapar las IPs externas del host;
  **WinNAT no asigna IPs, rutas ni DNS** a los extremos (hay que hacerlo
  a mano o, en contenedores, vía HNS); mapeos estáticos de puertos sí,
  dinámicos no; desde el host no se accede a un extremo por su IP/puerto
  externos mapeados (hay que usar la IP interna) [7][8]. Que no reparta
  DHCP/DNS es, para nosotros, la ventaja decisiva: esos puertos quedan
  libres para nuestros servidores.
- Quitar el NAT es `Remove-NetNat`, y la doc advierte de que al hacerlo
  se cortan las conexiones existentes a través de ese objeto [24].

### 2.2 ¿Funciona sobre un adaptador que no es un vSwitch?

Esto es lo que la documentación **no** promete: todo el material oficial
enmarca WinNAT en vSwitch interno de Hyper-V o redes de contenedores.
Pero la mecánica juega a favor:

- `New-NetNat` solo recibe **nombre y prefijo interno**; no recibe
  adaptador interno ni externo [7]. La traducción se aplica al tráfico
  cuyo origen cae en el prefijo y que el host enruta hacia fuera. El
  vSwitch interno de la guía es solo la forma de dar conectividad L2 a
  las VMs y un sitio donde poner la IP gateway; en nuestro caso esa L2 ya
  la da el AP Wi-Fi Direct y la IP gateway iría en el adaptador virtual
  del AP.
- Hay evidencia práctica no oficial de este uso exacto: compartir
  conexión hacia una interfaz física/USB asignándole 10.0.0.1/24,
  activando forwarding y creando el `New-NetNat` del prefijo, sin vSwitch
  de por medio [23]; el mismo patrón se usa para dar NAT a túneles tipo
  WireGuard en Windows. Es evidencia de que el driver traduce por prefijo,
  no una garantía de soporte de Microsoft para este escenario.
- Condiciones que sí hay que cumplir: IP estática de gateway en el
  adaptador downstream (192.168.138.1/24), **forwarding IPv4 activado**
  en las interfaces que reenvían (la propiedad `Forwarding` de la
  interfaz IP determina si reenvía paquetes a otras interfaces [16];
  también existe la API documentada `EnableRouter`/`UnenableRouter` de
  IPHLPAPI, con contador de referencias por proceso, pensada para
  encender el forwarding IPv4 sin tocar registro [15]), prefijo sin
  solape con el upstream (138 contra 137 en repetidor y contra 224 en
  USB tethering: correcto, y es otra razón para conservar el 138), y que
  no exista ya otro NAT en el host.

Veredicto de esta subpregunta: **plausible y con precedentes, pero fuera
del escenario documentado**; por eso es un spike con puerta de paso en el
PC de Leo, no una promesa.

### 2.3 HNS/HCN no es la herramienta

HNS (Host Networking Service) y su API HCN (`HcnCreateNetwork` y
compañía, cliente mínimo Windows 10 1809) crean redes para VMs y
contenedores: cada red HCN incluye típicamente **su propio vSwitch**, un
adaptador virtual de host como gateway, instancia NAT si el tipo lo pide
y pools de subred/MAC [11][12][13]. No hay forma de «enchufar» a una red
HCN los clientes físicos de un AP Wi-Fi Direct como endpoints: los
endpoints son vNICs de VM/contenedor en namespaces. Usar HCN nos daría un
vSwitch y un NAT para nadie. Lo único aprovechable de HNS es indirecto:
si WSL2/Docker ya lo usan, su NAT ocupa el único prefijo disponible y
bloquea el nuestro (ver riesgos).

### 2.4 Riesgos y limitaciones concretas para Open Hotspot

- **Un solo NAT por host.** Si Leo usa WSL2, Docker Desktop o el Default
  Switch de Hyper-V, ya hay un prefijo NAT (y HNS además apoya su
  DHCP/DNS en SharedAccess [14]). Nuestro modo no puede coexistir salvo
  compartiendo un prefijo mayor coordinado, que es justo lo que la doc
  describe como apaño manual entre aplicaciones [7][8]. Regla del modo:
  si `Get-NetNat` devuelve algo que no creamos nosotros, no arrancar y
  explicarlo; jamás borrar el NAT ajeno.
- **Hyper-V como requisito de instalación.** Activarlo es un cambio de
  sistema con reinicio, puede crear el Default Switch (con su HNS/NAT) y
  afecta a otros hipervisores/emuladores. Si el proveedor NetNat ya
  existe por otra característica (p. ej. Virtual Machine Platform/WSL2),
  quizá no haga falta Hyper-V completo, pero la guía oficial pide
  Hyper-V [7][9]: primero se comprueba, no se promete. Para un usuario
  futuro en Windows Home, Hyper-V ni siquiera está disponible [10]: este
  modo nunca podrá ser el único modo del producto.
- **Upstream no fijable.** ICS designa interfaz pública; WinNAT no: el
  tráfico sale por donde diga la tabla de rutas del host. Con un solo
  upstream con ruta por defecto (repetidor o USB) es lo que queremos;
  con dos upstreams o una VPN, los clientes saldrían por la ruta
  preferida del host, no necesariamente por la elegida en la UI. Hay que
  documentarlo como limitación del modo y, como mucho, verificar que la
  ruta por defecto pasa por el upstream elegido antes de arrancar.
- **Repetidor sobre el mismo adaptador.** Downstream (virtual Wi-Fi
  Direct) y upstream (estación Wi-Fi) son interfaces distintas, así que
  el reenvío entre ellas es conceptualmente igual que con USB; pero es el
  caso con más probabilidades de sorpresas del driver Realtek. Se prueba
  por separado y después del USB.
- **DHCP standalone del AP.** La doc del hosted network dice que al
  arrancar el SoftAP, ICS arranca en modo standalone solo-DHCP [1], y el
  valor `StandaloneDhcpAddress` existe precisamente para eso [6]. No está
  documentado si el AP Wi-Fi Direct legacy de Windows 10 19045 hace lo
  mismo; y en el PC de Leo ese valor se movió también a 192.168.138.1, así
  que si el allocator standalone arranca, competirá en la misma IP y
  puerto 67 con nuestro DHCP. Es la primera cosa a observar en la prueba
  (sección 6, fase 1). Si aparece, la única palanca limpia es parar
  SharedAccess durante la sesión (sin cambiar su tipo de inicio) y
  comprobar que el AP sobrevive y el allocator no rearranca; eso deja sin
  servicio a Mobile Hotspot y a la red de WSL2 mientras dure el modo, y
  hay que restaurarlo al parar. Si el AP muere al parar SharedAccess o el
  allocator vuelve solo, el modo WinNAT no es viable en este hardware y
  toca (c).
- **Persistencia y limpieza.** El objeto NetNat persiste entre reinicios;
  la IP estática sobre un adaptador virtual que aparece y desaparece con
  el AP, y el forwarding por interfaz, pueden no persistir igual. El
  servicio tendría que crear todo al arrancar el modo, retirarlo al
  parar y reconciliar al inicio (si queda un NAT nuestro huérfano tras
  un cuelgue, retirarlo; si es ajeno, no tocarlo). Dejar forwarding +
  NAT + IP gateway puestos con el hotspot apagado sería dejar el PC
  actuando de router sin que nadie lo pida: inaceptable.
- **Superficie hacia los clientes.** Con gateway propio, los clientes
  alcanzan los servicios del host que escuchen en todas las interfaces
  (SMB, etc.) y, vía NAT, también la LAN del upstream. Hacen falta reglas
  de firewall de entrada acotadas (UDP 67 y UDP/TCP 53 solo desde la
  subred downstream) y revisar el perfil de red del adaptador virtual.
  Esto también aplica, en menor medida, al modo ICS, pero con red propia
  la responsabilidad es nuestra.
- **IPv6.** Este diseño es IPv4. WinNAT de la guía es para el prefijo
  IPv4; los clientes no recibirían RA/DHCPv6 nuestros en esta entrega y
  el DNS propio devolvería AAAA que luego no tienen ruta (happy eyeballs
  suele caer a IPv4, pero hay que probarlo con el móvil). IPv6 queda
  para la fase 4, como ya dice el plan.
- **API programática.** No hay API Win32 documentada para NetNat: la
  superficie es PowerShell/CIM (`MSFT_NetNat` en `root/StandardCimv2`,
  visible en el error de [9]). El servicio tendría que hablar CIM/WMI o
  invocar PowerShell, con el coste de robustez que eso implica. Es un
  puente, no la arquitectura final; el driver lo sustituye.

---

## 3. Otras alternativas

- **RRAS / NAT de servidor.** Routing and Remote Access con protocolo NAT
  es un rol de **Windows Server** [18]; en cliente no está disponible
  como tal (las respuestas de Microsoft Q&A lo dicen sin rodeos: RRAS
  «is not natively available on Windows 10 or Windows 11», hace falta
  Server) [17]. El servicio `RemoteAccess` que existe en cliente sirve
  para conexiones entrantes/VPN, no para montar un NAT router general.
- **`netsh routing ip nat`.** El contexto existe en la documentación de
  Windows Server 2008/2008 R2 [19]; en Windows 10 cliente ese contexto no
  está (de ahí la pregunta de [9] comparándolo con «old netsh routing ip
  nat install»). No es una vía.
- **Solo IP forwarding, sin NAT.** Activar forwarding (`Forwarding` por
  interfaz [16] o `EnableRouter` [15], o el viejo `IPEnableRouter` del
  registro) convierte el PC en router, pero los clientes saldrían con IP
  192.168.138.x hacia un upstream que no conoce esa subred: sin ruta de
  vuelta en el gateway upstream, no hay internet. Solo funcionaría si el
  router upstream aceptara una ruta estática y hiciera NAT de esa subred,
  que no es el caso general ni el del repetidor (upstream 192.168.137.1
  ajeno) ni el del USB tethering. Forwarding es necesario para WinNAT,
  pero no suficiente solo.
- **Puente L2 (Network Bridge) entre AP y upstream.** Los clientes
  pasarían a la red upstream y recibirían DHCP/DNS de allí: exactamente
  lo contrario de «red propia». Además, puentear sobre una estación Wi-Fi
  cliente choca con el modelo de una sola MAC del enlace 802.11. Es el
  modo bridged de la fase 4, no un sustituto del NAT.
- **Mobile Hotspot API (`NetworkOperatorTetheringManager`).** Permite
  configurar SSID/contraseña/banda, arrancar/parar el tethering y listar
  clientes [20], pero no expone DHCP, DNS ni NAT configurables; por
  debajo es el mismo ICS/SharedAccess, y el namespace está pensado para
  apps de operador con acceso privilegiado [21]. Además Mobile Hotspot y
  el group owner Wi-Fi Direct legacy no pueden convivir: Mobile Hotspot
  tiene precedencia y el legacy «is likely to stop working» [22]. No
  resuelve nada de la fase 2.

---

## 4. Recomendación y puertas de decisión

**Elegida: (b) WinNAT como modo experimental opt-in**, con ICS intacto
como modo estable por defecto y el driver de la fase 3 como destino. El
modo solo se ofrece si se cumplen todas estas puertas, comprobadas en
este orden en el PC de Leo (sección 6):

1. `Get-NetNat` responde (proveedor presente) o Leo acepta activar
   Hyper-V con su reinicio. Si no, **(c)**.
2. No existe ningún NAT ajeno (WSL2/Docker/Default Switch) o Leo acepta
   no usarlos mientras dure el modo. Nunca se borra un NAT ajeno. Si hay
   conflicto permanente, **(c)** para ese PC.
3. El AP legacy no arranca DHCP standalone, o arranca pero parar
   SharedAccess durante la sesión lo elimina sin matar el AP ni
   rearrancar solo. Si no, **(c)**.
4. Con cliente en IP estática, hay NAT saliente por USB tethering y por
   repetidor Wi-Fi, el host sigue navegando y el rollback deja todo como
   estaba (incluido que el modo ICS vuelve a funcionar). Si el repetidor
   falla pero el USB va, el modo puede ofrecerse limitado a upstreams no
   repetidor, diciéndolo en la UI.

La opción (a) queda descartada en cualquier caso: ni siquiera como
experimento merece el tiempo, porque su mejor versión sigue siendo no
soportada e indeterminista.

## 5. Reversibilidad exacta de la vía elegida

En el diseño recomendado **no se toca ningún valor de registro**. En
concreto:

| Qué se toca | Cuándo | Cómo se restaura |
|---|---|---|
| Característica Hyper-V (solo si el proveedor NetNat no existe y Leo lo acepta) | Una vez, fuera del modo, con reinicio | Desactivar la característica y reiniciar. Ojo: el Default Switch/redes HNS creados pueden quedar como artefactos; se revisan con `Get-VMSwitch`/`Get-NetNat` antes y después, sin borrar nada ajeno a ciegas |
| Objeto NAT `OpenHotspot` (`New-NetNat … 192.168.138.0/24`) | Al arrancar el modo | `Remove-NetNat -Name OpenHotspot` al parar; reconciliar al inicio del servicio por si quedó huérfano. Corta las conexiones que lo usen [24] |
| IP estática 192.168.138.1/24 en el adaptador virtual del AP (`New-NetIPAddress`, sin gateway ni DNS en ese adaptador) | Al arrancar el modo | `Remove-NetIPAddress` al parar (si el adaptador ya desapareció con el AP, verificar que no queda en otro) |
| `Forwarding = Enabled` (IPv4) en downstream y upstream, guardando el valor previo de cada interfaz | Al arrancar el modo | Restaurar el valor previo exacto en ambas al parar. Alternativa a evaluar en implementación: `EnableRouter`/`UnenableRouter` [15], que se deshace solo si el proceso muere |
| Servicio `SharedAccess` parado (solo si la fase 1 de la prueba demuestra DHCP standalone; **sin cambiar su tipo de inicio**) | Durante la sesión del modo | `net start SharedAccess` al parar el modo, siempre, aunque la parada falle a medias. Mientras tanto no hay Mobile Hotspot ni red WSL2 nueva [14] |
| Reglas de firewall propias con nombre reconocible (entrada UDP 67, UDP/TCP 53 solo desde 192.168.138.0/24) | Al arrancar el modo (o en instalación, deshabilitadas fuera del modo) | Borrar/deshabilitar las reglas con ese nombre al parar |
| Registro `SharedAccess\Parameters` | **No se toca** en este modo; el 192.168.138.1 ya existente se queda como está y sigue sirviendo al modo ICS | — |
| `IPEnableRouter` y demás registro TCP/IP | **No se toca** en la primera pasada | Solo si la prueba demuestra que el forwarding por interfaz no basta se reevalúa, con exportación previa de la clave y plan de restauración + reinicio; no es parte de la recomendación inicial |

Red de seguridad general: punto de restauración antes de la primera
prueba y exportación de la clave `SharedAccess\Parameters` aunque no se
vaya a tocar, para poder demostrar que el estado final es el inicial.

## 6. Protocolo de prueba en el PC de Leo (sin dejar la red rota)

Requisitos previos: hacerlo con tiempo, con el móvil como cliente de
prueba y, si puede ser, con el USB tethering disponible como upstream
«seguro» para la primera pasada. Hace falta una forma de arrancar **solo
el AP sin ICS** (el spike A de la fase 0 sirve; no improvisar desactivando
la compartición en `ncpa.cpl` mientras la app cree que ICS está activo).
Cerrar WSL2/Docker si los hubiera, y Mobile Hotspot apagado.

### Fase 0 — Foto inicial (no se toca nada)

En PowerShell como administrador, guardar la salida en un log:

```powershell
ipconfig /all
Get-NetAdapter | Format-Table Name, InterfaceDescription, Status, ifIndex
Get-NetIPInterface -AddressFamily IPv4 | Format-Table InterfaceAlias, ifIndex, Forwarding, ConnectionState
Get-NetRoute -DestinationPrefix 0.0.0.0/0
Get-Service SharedAccess, icssvc, hns, winnat -ErrorAction SilentlyContinue
sc.exe qc SharedAccess
reg.exe query "HKLM\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters"
Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All, VirtualMachinePlatform
Get-NetNat            # puede fallar: anotar el error exacto
Get-VMSwitch          # solo si Hyper-V existe
```

- Si `Get-NetNat` devuelve un NAT existente → **parar aquí**: hay
  conflicto de prefijo único; no borrarlo. Decidir con Leo si ese NAT es
  prescindible o si se pasa a (c).
- Si `Get-NetNat` falla con «Invalid class»/«Provider load failure» →
  falta el proveedor: decisión de activar Hyper-V (reinicio) o (c).
  No seguir sin resolver esto.
- Crear punto de restauración y exportar la clave de registro de arriba.

### Fase 1 — ¿El AP arranca DHCP standalone?

1. Arrancar solo el AP (spike A), sin ICS. Conectar el móvil.
2. Observar: IP/gateway/DNS que recibe el móvil (¿192.168.138.x?,
   ¿192.168.173.x?, ¿169.254.x.x = nadie le dio IP?), IP del adaptador
   virtual en el PC, estado de SharedAccess y quién escucha en UDP 67/53:

```powershell
Get-NetUDPEndpoint -LocalPort 67,53 -ErrorAction SilentlyContinue
Get-NetTCPConnection -LocalPort 53 -State Listen -ErrorAction SilentlyContinue
netstat -ano | findstr /R ":67 :53"
Get-Service SharedAccess
```

3. Si nadie escucha en 67 y el móvil no recibe IP útil → perfecto, no hay
   allocator que estorbe; seguir a la fase 2 sin tocar SharedAccess.
4. Si hay allocator (móvil con IP automática y/o escucha en 67):
   `net stop SharedAccess` y comprobar que (i) el AP sigue visible y el
   móvil sigue asociado, (ii) al desconectar/reconectar el móvil ya no
   recibe IP automática, (iii) SharedAccess no rearranca solo en unos
   minutos. Si algo de esto falla → rollback (fase 4) y veredicto (c)
   para este hardware. Si va bien, anotar que el modo exigirá parar
   SharedAccess durante la sesión y restaurarlo al salir.

### Fase 2 — NAT con cliente en IP estática (aislar WinNAT de DHCP/DNS)

Primero con upstream USB tethering; repetir después con repetidor Wi-Fi.

1. Con el AP en marcha y sin ICS, identificar el adaptador virtual
   downstream y el upstream; anotar su `Forwarding` actual.
2. Asignar la gateway y activar forwarding solo en esas dos interfaces:

```powershell
New-NetIPAddress -InterfaceAlias "<downstream>" -IPAddress 192.168.138.1 -PrefixLength 24
Set-NetIPInterface -InterfaceAlias "<downstream>" -AddressFamily IPv4 -Forwarding Enabled
Set-NetIPInterface -InterfaceAlias "<upstream>"   -AddressFamily IPv4 -Forwarding Enabled
New-NetNat -Name OpenHotspotSpikeD -InternalIPInterfaceAddressPrefix 192.168.138.0/24
Get-NetNat
```

3. En el móvil, IP estática 192.168.138.50/24, gateway 192.168.138.1,
   DNS un resolutor público conocido (para esta fase; el DNS propio se
   prueba en la fase 3). Comprobar en orden: ping a 192.168.138.1; ping a
   la gateway del upstream; ping a una IP pública; navegación web real;
   una descarga grande y una llamada/vídeo (UDP sostenido).
4. Comprobar que el PC sigue navegando por el upstream y que desde el
   móvil se alcanza (o no) un equipo de la LAN upstream: anotarlo, es
   información de seguridad para el diseño de firewall.
5. Si el ping a la gateway va pero no sale nada: revisar `Forwarding` en
   ambas interfaces y la ruta por defecto antes de tocar nada más. No
   saltar a `IPEnableRouter` en esta pasada; si con forwarding por
   interfaz no sale, se anota y se reevalúa.

### Fase 3 — DHCP/DNS propios (cuando existan) y ciclo de vida

1. Con el NAT de la fase 2 activo, arrancar DHCP/DNS propios atados a
   192.168.138.1: el móvil en automático debe recibir IP del pool
   nuestro, gateway y DNS 192.168.138.1, y el log debe ver su opción 12.
   Probar reserva por MAC tras reconectar y un dominio bloqueado que no
   resuelve frente a uno legítimo que sí.
2. Repetir la fase 2 con upstream repetidor Wi-Fi (192.168.137.0/24):
   mismo resultado esperado; vigilar rendimiento y caídas del enlace
   estación.
3. Ciclo de vida: parar y rearrancar el AP/modo dos veces; suspender y
   reanudar el PC con el modo activo; cambiar de upstream entre sesiones;
   dos clientes a la vez. Anotar qué sobrevive (NAT, IP, forwarding) y
   qué hay que recrear.

### Fase 4 — Rollback completo (hacerlo siempre, también si todo fue bien)

En orden inverso, sin saltarse pasos aunque algo ya no exista:

```powershell
Remove-NetNat -Name OpenHotspotSpikeD -Confirm:$false
Set-NetIPInterface -InterfaceAlias "<downstream>" -AddressFamily IPv4 -Forwarding <valor previo>
Set-NetIPInterface -InterfaceAlias "<upstream>"   -AddressFamily IPv4 -Forwarding <valor previo>
Remove-NetIPAddress -InterfaceAlias "<downstream>" -IPAddress 192.168.138.1 -Confirm:$false
# parar el AP (spike A)
net start SharedAccess    # solo si se paró en la fase 1
Get-NetNat                # debe quedar como en la foto inicial (vacío o el ajeno de siempre)
ipconfig /all
```

Verificación final obligatoria: el PC navega por su upstream normal; el
modo ICS de Open Hotspot arranca y el móvil recibe IP 192.168.138.x y
navega como antes de la prueba; la clave
`SharedAccess\Parameters` coincide con la foto inicial. Si algo queda
raro, en este orden: apagar/encender el Wi-Fi, reiniciar el PC (el AP y
la IP del adaptador virtual desaparecen; el objeto NetNat **no**, por eso
se retira antes), y solo como último recurso el restablecimiento de red
de Windows, sabiendo que borra configuración de adaptadores.

### Criterios de paso

El spike se da por bueno solo si: NAT saliente funciona con USB **y**
repetidor (o se acota el modo a lo que funcione, por escrito), el DHCP
standalone no compite (o se suprime parando SharedAccess sin efectos
laterales inaceptables), el host no pierde su red en ningún momento y el
rollback devuelve el PC exactamente a la foto inicial, con el modo ICS
funcionando. Cualquier otra cosa es un «no» parcial o total, y la fase 2
se queda en laboratorio hasta el driver.

---

## Fuentes

Documentación oficial de Microsoft salvo donde se indica Q&A/comunidad.
Consultadas el 2026-12-24.

1. Microsoft Learn — Use Wireless Hosted Network, Internet Connection
   Sharing (modos standalone/full de ICS, interfaz privada con DHCPv4,
   API INetSharingManager):
   https://learn.microsoft.com/en-us/windows/win32/nativewifi/using-hosted-network-and-internet-connection-sharing
2. Microsoft Learn — Appendix G: Internet Connection Sharing and Network
   Bridge in Windows Vista (NAT + DHCP + DNS proxy; no usar ICS donde ya
   haya DHCP/DNS):
   https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-vista/cc748895(v=ws.10)
3. Microsoft Learn — Service overview and network port requirements
   (SharedAccess: UDP 67, UDP/TCP 53):
   https://learn.microsoft.com/id-id/troubleshoot/windows-server/networking/service-overview-and-network-port-requirements
4. Microsoft Learn — Internet Connection Sharing and Internet Connection
   Firewall (alcance de la API ICS/ICF):
   https://learn.microsoft.com/en-us/previous-versions/windows/desktop/ics/ics-and-icf-start-page
5. Microsoft Q&A — how to disable DHCP part of ICS service (truco de
   cambiar la IP privada, calificado de unsupported):
   https://learn.microsoft.com/en-us/answers/questions/2599844/how-to-disable-dhcp-part-of-ics-service
6. Windows Insider Blog — Announcing Windows 10 Insider Preview Build
   14295 (valor `StandaloneDhcpAddress` en `SharedAccess\Parameters`):
   https://blogs.windows.com/windows-insider/2016/03/25/announcing-windows-10-insider-preview-build-14295-for-pc-and-mobile/
7. Microsoft Learn — Set up a NAT network (WinNAT en Windows 10/11 con
   Hyper-V, vSwitch interno, `New-NetNat`, un solo NAT por host, WinNAT
   no asigna IPs/DNS):
   https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/setup-nat-network
8. Microsoft Tech Community — Windows NAT (WinNAT): Capabilities and
   limitations (un prefijo interno, sin solapes, sin configuración
   automática de red):
   https://techcommunity.microsoft.com/blog/virtualization/windows-nat-winnat----capabilities-and-limitations/382303
9. Microsoft Q&A — Is WinNAT supported on Win10 Pro? («Invalid class» sin
   Hyper-V; funciona al activarlo):
   https://learn.microsoft.com/en-us/answers/questions/126156/is-winnat-i-e-get-netnat-new-netnat-supported-on-w
10. Microsoft Learn (archivo) — Step-By-Step: Enabling Hyper-V for use on
    Windows 10 (Pro/Enterprise x64, SLAT, virtualización en BIOS,
    reinicio):
    https://learn.microsoft.com/en-us/archive/blogs/canitpro/step-by-step-enabling-hyper-v-for-use-on-windows-10
11. Microsoft Learn — Windows container networking (HNS crea vSwitch,
    NAT y pools por red; endpoints de contenedor):
    https://learn.microsoft.com/en-us/virtualization/windowscontainers/container-networking/architecture
12. Microsoft Learn — RPC context handles for HCN (qué incluye una red
    HCN: vSwitch, adaptador gateway, NAT, pools):
    https://learn.microsoft.com/en-us/windows-server/networking/technologies/hcn/hcn-declaration-handles
13. Microsoft Learn — HcnCreateNetwork (cliente mínimo Windows 10 1809):
    http://learn.microsoft.com/en-us/virtualization/api/hcn/reference/hcncreatenetwork
14. Microsoft Learn — Troubleshooting Windows Subsystem for Linux (ICS es
    componente requerido de WSL2; HNS lo usa para NAT/DNS/DHCP):
    https://learn.microsoft.com/th-th/windows/wsl/troubleshooting
15. Microsoft Learn — EnableRouter function (forwarding IPv4 con contador
    de referencias por proceso):
    https://learn.microsoft.com/en-us/windows/win32/api/iphlpapi/nf-iphlpapi-enablerouter
16. Microsoft Learn — Get-NetIPInterface (propiedad `Forwarding` de la
    interfaz IP):
    https://learn.microsoft.com/en-us/powershell/module/nettcpip/get-netipinterface?view=windowsserver2025-ps
17. Microsoft Q&A — Routing & Remote Access Windows 10 or 11 (RRAS no
    disponible en cliente; hace falta Server):
    https://learn.microsoft.com/en-us/answers/questions/2028084/routing-remote-access-windows-10-or-11
18. Microsoft Learn — How to install and configure Remote Access (RAS) as
    a VPN server (rol de Windows Server):
    https://learn.microsoft.com/en-gb/windows-server/remote/remote-access/get-started-install-ras-as-vpn
19. Microsoft Learn — Netsh Routing IP NAT Context Commands (aplica a
    Windows Server 2008/2008 R2):
    https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2008-r2-and-2008/cc754535(v=ws.10)
20. Microsoft Learn — NetworkOperatorTetheringManager Class (configurar
    AP, arrancar/parar tethering, clientes; sin DHCP/DNS/NAT):
    https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators.networkoperatortetheringmanager?view=winrt-26100
21. Microsoft Learn — Windows.Networking.NetworkOperators Namespace
    (funcionalidad para apps de operador con acceso privilegiado):
    https://learn.microsoft.com/en-us/uwp/api/windows.networking.networkoperators?view=winrt-26100
22. Microsoft Learn — WiFiDirectLegacySettings Class (Mobile Hotspot y
    Wi-Fi Direct legacy no conviven; Mobile Hotspot tiene precedencia):
    https://learn.microsoft.com/en-us/uwp/api/windows.devices.wifidirect.wifidirectlegacysettings?view=winrt-26100
23. Evidencia práctica no oficial — WinNAT sobre interfaz física/USB sin
    vSwitch (IP estática + forwarding + `New-NetNat` por prefijo):
    https://github.com/HighMarck17/Pwnagotchi-Connection-Share-LINUX-WINDOWS
24. Microsoft Learn — Remove-NetNat (retirar el NAT corta sus
    conexiones):
    https://learn.microsoft.com/en-us/powershell/module/netnat/remove-netnat?view=windowsserver2022-ps

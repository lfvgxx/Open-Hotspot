# UPnP IGD (T012–T014)

**Estado**: implementado el 2026-12-28 (tras validar el escalón B y
ver NAT abierta en la Xbox sin UPnP todavía). Probado en la PC de Leo
esa misma noche: la Xbox descubrió el IGD, creó el mapeo
`UDP 3074 -> 192.168.138.101:3074` («Teredo») sin rechazos SOAP y sin
el aviso «UPnP no correcto» del hotspot de Windows, pero reportó
**NAT estricta tres veces**, tras haber dado **abierta tres veces sin
UPnP** en la misma noche (upstream tethering USB, doble NAT por
encima: teléfono + operador). T014 sigue abierta hasta separar la
causa con la comparación A/B del interruptor (abajo). Solo en modo
red propia con backend DriverNat; en ICS manda Windows y en WinNAT
no hay motor propio donde colgar mapeos.

## Qué hay

Proyecto `src/OpenHotspot.Upnp` (sin NuGet, multi-target como el
motor NAT):

- `UpnpIgdProtocol`: lógica pura sin sockets. SSDP (respuestas a
  M-SEARCH, NOTIFY alive/byebye), descripción XML del dispositivo
  (InternetGatewayDevice → WANDevice → WANConnectionDevice →
  WANIPConnection), SCPD y despacho SOAP defensivo (sin DTD/XXE,
  tamaño acotado).
- `UpnpIgdServer`: transporte. Socket SSDP atado a la IP gateway con
  membresía multicast **solo por la interfaz del hotspot** (nada se
  anuncia ni se escucha en el upstream) y HTTP mínimo en
  `gateway:5000` (`/upnp/desc.xml`, `/upnp/WANIPConnection.xml`,
  `/upnp/control/WANIPConnection`). Anuncia al arrancar, refresca
  cada 10 min (max-age 1800) y retira con byebye al parar, borrando
  los mapeos explícitos.
- Acciones WANIPConnection: `AddPortMapping`, `DeletePortMapping`,
  `GetSpecificPortMappingEntry`, `GetGenericPortMappingEntry`,
  `GetExternalIPAddress`, `GetStatusInfo`, `GetNATRSIPStatus`,
  `GetConnectionTypeInfo`. Errores IGD: 402, 501, 713, 714, 718
  (conflicto), 728 (sin hueco), 732.
- Sin eventing: `SUBSCRIBE` responde 501. La Xbox no lo necesita
  para mapear puertos; si un cliente lo exige, se implementa con su
  prueba.

Integración (`HotspotEngine`): arranca tras la puerta NAT y antes
del DHCP, para con el hotspot (antes que el NAT). Fallo suave: si
SSDP 1900/udp o HTTP 5000/tcp están ocupados en la gateway (p. ej.
el servicio SSDP de Windows), queda aviso en el log y en
`ohctl upnp`, y la red propia sigue sin UPnP. Reglas de firewall
`OpenHotspot-UPnP-SSDP`/`-HTTP` acotadas al adaptador downstream y a
la subred de clientes, creadas y retiradas con la sesión como las de
DHCP/DNS. UUID del dispositivo estable por adaptador downstream,
para que la consola reconozca la misma gateway entre sesiones.

## Mapeos explícitos y el rango de consumo

Los mapeos UPnP viven en el motor NAT como mapeos explícitos
(`NatEngine.AddExplicitMapping`): saltan el filtrado dependiente de
dirección (entra tráfico de cualquier IP), su vida la manda el lease
(el tráfico ni lo alarga ni un FIN/RST lo acorta) y el tráfico
saliente del mismo endpoint reusa el puerto externo pedido.

La Xbox pide el **3074** UDP/TCP, por debajo del rango dedicado de
consumo del driver (32768–49151). Sin tocar el driver: el rango de
consumo es configuración del servicio (`SET_CONSUME`), así que al
crear un mapeo explícito bajo, la puerta NAT ensancha el consumo y
la clasificación entrante hasta ese puerto, y al expirar/borrarse el
último mapeo bajo el rango vuelve solo a 32768–49151 (refresco de
contadores cada 15 s). Precio honesto mientras un mapeo bajo vive:
un programa del PC escuchando en ese rango en el upstream deja de
recibir conexiones entrantes (ese tráfico se consume y el NAT lo
descarta sin mapeo), igual que ya pasaba con 32768–49151.

## Seguridad (docs/SEGURIDAD.md)

- Solo clientes de la subred del hotspot; otra IP remota ni recibe
  respuesta SSDP y el SOAP le devuelve rechazo registrado.
- Un cliente solo mapea hacia **su propia IP interna** (vacío = él
  mismo). Mapear o borrar mapeos de otro cliente o de la gateway se
  rechaza y se registra.
- Puertos externos solo **1024–49151**: por debajo, puertos del
  host/servicios; por encima, rango efímero de Windows que el driver
  no consume. `NewExternalPort=0` asigna uno libre.
- Lease con tope de 24 h (0 = el tope, no permanente; como la
  concesión DHCP, para que la IP no cambie de dueño con el puerto
  abierto), máximo 32 mapeos por cliente y 256 en total, descripción
  truncada a 128 caracteres sin controles.
- Puertos de servicios del propio PC bloqueados aunque caigan en el
  rango (3389 RDP, 5000 del propio IGD, 5900, bases de datos, etc.):
  la IP externa es la del PC y mapearlos entregaría el servicio a un
  cliente. Cambios de mapeo y búsquedas SSDP con límite por cliente
  y minuto.
- `NewRemoteHost` debe venir vacío (sin restricción por IP remota,
  como un IGD doméstico) y `NewEnabled` debe ser 1; otra cosa se
  rechaza con 501 en vez de fingir soporte.

## Honestidad sobre la IP externa

`GetExternalIPAddress` devuelve la IP del upstream (con tethering,
una IP privada tipo 192.168.224.x): hay doble NAT por encima y el
mapeo UPnP abre el puerto en **nuestro** NAT, no en el del teléfono
o el ISP. La Xbox ya reportó NAT abierta sin UPnP gracias al mapeo
endpoint-independent; UPnP aporta mapeos explícitos y estables para
juegos que los piden, no una garantía nueva de NAT abierta si el
upstream cambiara de comportamiento.

## Interruptor `ohctl upnp on|off`

Pedido por Leo el 2026-12-28 para comparar A/B en la misma sesión.
Persistente en ajustes (`UpnpEnabled`, defecto activado; un
settings.json anterior carga activado) y aplicado **en caliente**
con el hotspot activo en red propia, sin desconectar clientes:

- `ohctl upnp off`: para SSDP/HTTP (byebye), borra los mapeos
  explícitos y restaura el rango de consumo a 32768–49151 al
  instante. La NAT propia sigue con mapeo endpoint-independent (el
  comportamiento que dio NAT abierta sin UPnP). Al borrar el mapeo
  explícito, la siguiente salida de la Xbox recrea un mapeo
  dinámico en el rango dedicado.
- `ohctl upnp on`: arranca el IGD sobre la misma sesión; la consola
  lo redescubre por SSDP y vuelve a pedir sus puertos.
- `ohctl upnp` sin argumento muestra estado, interruptor y mapeos.
  En modo directo, on|off solo persiste el ajuste para el próximo
  arranque. Cada cambio queda en el log del servicio.

## NAT estricta con UPnP vs abierta sin él: revisión

Observación de hardware (2026-12-28, ver Estado). Revisión del
código sin hardware:

- **Filtrado**: el mapeo explícito salta el filtrado dependiente de
  dirección (acepta entrante de cualquier IP), igual o más abierto
  que el dinámico, como manda IGD. Probado con tests, incluido el
  ciclo borrar/recrear que hace la Xbox en cada prueba: al borrar,
  la salida recrea un dinámico en 32768–49151 que acepta respuestas
  de IPs contactadas y filtra extraños; al recrear el explícito, el
  endpoint vuelve a 3074 sin conflicto y la salida reusa 3074.
- **Rango ensanchado 3074–49151**: mientras un mapeo bajo vive, el
  driver consume todo el entrante upstream a esos puertos y el NAT
  descarta lo que no tiene mapeo; un programa del PC escuchando en
  3074–32767 en el upstream deja de recibir (precio ya documentado
  arriba). No se encontró camino por el que eso quite tráfico a la
  Xbox: su entrante a 3074 se consume y se traduce, y su saliente
  se consume en el downstream como siempre.
- **Borrar/recrear en cada prueba**: ventana de ~0,5 s sin mapeo
  explícito entre Delete y Add; si una sonda entrante cae ahí, se
  descarta, pero la consola recrea antes de probar y reintenta.
  Sin conflicto 718 silencioso en el log de Leo (0 rechazadas).
- **IP externa privada**: `GetExternalIPAddress` anuncia la IP del
  tethering (192.168.224.x). Es lo correcto para nuestro NAT, pero
  la Xbox puede clasificar «doble NAT» al ver un IGD cuya IP
  externa es privada, mientras que sin IGD su prueba Teredo salía
  abierta por el mapeo endpoint-independent a través del doble
  NAT. No se falsea una IP pública: el mapeo abre el puerto en
  nuestro NAT, no en el del teléfono/operador.
- **Causa probable**: el doble NAT por encima (teléfono tethering +
  operador) tratando el puerto externo 3074 distinto que un puerto
  del rango dedicado, o cambiando entre sesiones. El código no
  muestra una regresión propia; la comparación A/B en la misma
  sesión, con el mismo upstream, es la prueba que lo decide.

Corrección aplicada de paso: parar el IGD ahora avisa
`MappingsChanged` y el motor restaura el rango de consumo al
instante (antes podía quedar ensanchado hasta el refresco de
contadores de 15 s, contaminando la comparación A/B).

## Prueba A/B en la PC de Leo (T014)

```powershell
ohctl upnp        # estado, interruptor y mapeos
# Xbox conectada, probar tipo de NAT con UPnP activado
ohctl upnp off    # en caliente, sin desconectar la consola
ohctl upnp        # DESACTIVADO, sin mapeos
# probar tipo de NAT otra vez
ohctl upnp on     # y probar una tercera vez si se quiere cerrar el ciclo
ohctl nat
```

Éxito: el log registra «UPnP IGD en marcha» / el cambio de
interruptor y el rango de consumo ajustado en cada paso, y el tipo
de NAT se anota en cada brazo. Si con off vuelve a abierta y con on
a estricta en la misma sesión, la causa está en cómo el doble NAT
superior trata el 3074 explícito (o en la clasificación de la Xbox
ante la IP externa privada), y dejar UPnP desactivado es una opción
válida para este upstream. Si ambos brazos dan lo mismo, era el
estado del NAT del operador entre sesiones.

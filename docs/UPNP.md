# UPnP IGD (T012–T014)

**Estado**: implementado el 2026-12-28 (tras validar el escalón B y
ver NAT abierta en la Xbox sin UPnP todavía). Pendiente la prueba en
la PC de Leo (T014): ver los mapeos que pide la consola con
`ohctl upnp` y que la NAT siga abierta. Solo en modo red propia con
backend DriverNat; en ICS manda Windows y en WinNAT no hay motor
propio donde colgar mapeos.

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
- Lease con tope de 7 días (0 = el tope, no permanente), máximo 32
  mapeos por cliente y 256 en total, descripción truncada a 128
  caracteres sin controles.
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

## Prueba en la PC de Leo (T014)

```powershell
ohctl upnp        # tras arrancar red propia y conectar la Xbox
```

Éxito: el log registra «UPnP IGD en marcha» y, al probar el tipo de
NAT en la consola, mapeos `UDP 3074 -> 192.168.138.101:3074` (y
quizá TCP) en `ohctl upnp`, con la NAT siguiendo abierta. Si no
aparece ningún mapeo, mirar el log: SSDP sin búsquedas apunta a
descubrimiento (firewall/multicast), búsquedas sin SOAP a la
descripción HTTP, y rechazos SOAP quedan registrados con motivo.

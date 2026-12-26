# ADR-0002: NAT en modo usuario; el driver solo captura e inyecta

## Estado
Aceptada (2026-12-24, a partir del análisis clean-room de Connectify)

## Contexto
El análisis de comportamiento mostró que el driver de Connectify es un LWF
pequeño (modifying/mandatory) que solo captura e inyecta paquetes; todo el
NAT, DHCP, DNS y control por cliente vive en su servicio de modo usuario.

## Decisión
Misma arquitectura con código original: `ohfilter.sys` captura/inyecta y
cuenta; el servicio de Open Hotspot implementa NAT, DHCP, DNS y UPnP.

## Consecuencias
- El kernel hace lo mínimo: menos superficie de BSOD y depuración más fácil
  (la lógica se prueba con tests sintéticos en la VM).
- Coste: cada paquete cruza a modo usuario; hay que cuidar colas acotadas
  y rendimiento, y el driver debe ser fail-open si el servicio cae.

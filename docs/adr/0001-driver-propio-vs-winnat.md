# ADR-0001: Driver NDIS propio en vez de WinNAT/ICS para el NAT

## Estado
Aceptada (2026-12-24, decisión de Leo: hacerlo «como Connectify»)

## Contexto
Open Hotspot necesita NAT con control propio (DHCP/DNS propios, UPnP para
NAT abierta en Xbox, límites por cliente). Opciones evaluadas:
- **ICS**: funciona, pero no expone DHCP/DNS ni mapeos; da NAT estricta.
  El spike D confirmó que no hay forma soportada de quedarse solo con su NAT.
- **WinNAT**: viable en Windows completo, pero la PC de Leo corre MiniOS
  sin componentes Hyper-V/WinNAT: no puede arrancar ahí.
- **Driver propio**: es lo que hacen los productos comerciales de hotspot;
  funciona en MiniOS porque no depende de componentes recortados.

## Decisión
Construir `ohfilter.sys`, un NDIS lightweight filter clean-room, como base
del NAT propio. La ruta WinNAT queda como secundaria para Windows completo.

## Consecuencias
- Hay que mantener un driver kernel: riesgo BSOD real, firma especial,
  escalera de variantes para probar (constitución VI).
- A cambio: control total de la red del hotspot y compatibilidad MiniOS.

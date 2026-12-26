# ADR-0005: ICS como modo seguro permanente con rollback

## Estado
Aceptada (2026-12-24)

## Contexto
El modo ICS (fases 0–2) está verificado en la PC de Leo y es su hotspot
diario. Todo el trabajo de driver/NAT es experimental y ya causó
pantallazos azules en instalación.

## Decisión
ICS queda como modo por defecto y seguro para siempre. La red propia es
opt-in detrás de selector, con estado persistente y rollback a ICS sin
reinstalar. Ninguna fase puede romper el modo ICS (constitución II).

## Consecuencias
- Leo nunca se queda sin hotspot por un experimento.
- Hay que mantener dos rutas de red; el coste se acepta como seguro.

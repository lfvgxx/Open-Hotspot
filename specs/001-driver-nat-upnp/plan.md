# Plan de implementación: Fase 3 — Driver estable, NAT propio y UPnP

**Spec**: `specs/001-driver-nat-upnp/spec.md` · **Creado**: 2026-12-26

## Resumen

Cerrar el driver v0 estable subiendo la escalera de variantes, añadir
captura/inyección driver↔servicio, construir el motor NAT en modo usuario
sobre el DHCP/DNS ya hechos, y exponer UPnP IGD hasta que la Xbox de Leo
reporte NAT abierta. ICS intacto como rollback en todo momento.

## Decisiones de arquitectura

- Driver LWF pequeño que captura/inyecta; lógica en modo usuario (ADR-0002).
- Build MSVC/WDK en GitHub Actions + firma de prueba en la VM (ADR-0003).
- ICS como modo seguro permanente (ADR-0005).
- Checklist de seguridad del driver/servicio en `docs/SEGURIDAD.md`.

## Grafo de dependencias

```
Variantes mínimas estables (escalera)
        │
Driver completo pass-through + contadores
        │
Captura/inyección (IOCTL/colas driver↔servicio)
        │
Motor NAT usuario (TCP/UDP/ICMP) ── DHCP/DNS propios (ya hechos)
        │
UPnP IGD ──► NAT abierta en Xbox
```

## Riesgos y mitigaciones

| Riesgo | Impacto | Mitigación |
|---|---|---|
| BSOD en la PC de Leo | Alto | Escalera de variantes, verificación offline, recuperación documentada |
| Rendimiento captura en modo usuario | Medio | Colas acotadas, lotes, medir con contadores antes de optimizar |
| UPnP abusado por clientes | Medio | Solo red hotspot, mapeos solo para sí mismo, leases con expiración |
| MiniOS sin componentes | Alto | Nada de Hyper-V/WinNAT en la ruta principal (constitución V) |
| Internet lento de Leo | Medio | Artefactos pequeños, un bloque de comandos por ciclo |

## Preguntas abiertas

- ¿Cola de captura por IOCTL bloqueante o memoria compartida? Decidir con
  medición tras el driver completo estable.
- ¿Timeouts NAT estilo RFC 4787 (UDP ≥ 2 min) desde el inicio? Sí por
  defecto; la Xbox lo agradece.

# Decisiones de arquitectura (ADR)

Registro breve del *por qué* de las decisiones grandes de Open Hotspot,
siguiendo la skill documentation-and-adrs. Los ADRs no se borran: si una
decisión cambia, se escribe uno nuevo que reemplaza al anterior.

| ADR | Decisión | Estado |
|---|---|---|
| [0001](0001-driver-propio-vs-winnat.md) | Driver NDIS propio en vez de WinNAT/ICS para el NAT | Aceptada |
| [0002](0002-nat-en-modo-usuario.md) | NAT en modo usuario, driver solo captura/inyecta | Aceptada |
| [0003](0003-build-msvc-github-actions.md) | Build del driver con MSVC/WDK en GitHub Actions | Aceptada |
| [0004](0004-test-signing.md) | Test-signing para desarrollo; EV + Partner Center para distribuir | Aceptada |
| [0005](0005-ics-como-fallback.md) | ICS como modo seguro permanente con rollback | Aceptada |

El detalle cronológico de resultados y gotchas sigue en
`docs/decisiones.md`; estos ADRs resumen las decisiones estructurales.

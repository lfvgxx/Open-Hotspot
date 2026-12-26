# Skills aplicadas a Open Hotspot (2026-12-26)

Leo pidió actualizar el proyecto con las skills instaladas «solo las que
creas necesarias». Esto es lo que se aplicó y lo que se descartó, y por qué.
Solo documentación/estructura: no se tocó código funcional ni el driver.

## Aplicadas

| Skill | Qué se hizo |
|---|---|
| **spec-kit** (GitHub) | `specify init` en el repo (integración claude), constitución rellenada con los principios reales (`.specify/memory/constitution.md`) y primera spec SDD de la fase 3 con plan y tareas (`specs/001-driver-nat-upnp/`) |
| **planning-and-task-breakdown** (agent-skills) | `tasks.md` de la spec: tareas ordenadas por dependencia e historia, con aceptación, checkpoints y la escalera de variantes como ruta crítica |
| **documentation-and-adrs** (agent-skills) | ADRs 0001–0005 en `docs/adr/` con las decisiones ya tomadas (driver propio, NAT en usuario, build en Actions, test-signing, ICS fallback) |
| **security-and-hardening** (agent-skills) | Checklist de seguridad aplicado a driver/servicio/red en `docs/SEGURIDAD.md` (sin tocar código) |
| **graphify** | Ver `docs/graphify/` si se generó; si no, el motivo quedó en el reporte de la sesión |

## Descartadas por ahora (y por qué)

- **Diseño web/UI** (frontend_design, ui-ux-pro-max, taste-skill,
  taste-copywriting, impeccable, emilkowalski/*, MotionSites,
  web-design-guidelines): Open Hotspot es WPF/C# nativo y la UI va en las
  fases 4–5 (constitución, principio III). Se reevaluarán para el rediseño
  de la app, adaptadas a escritorio.
- **Skills de Rust** (rust-*): el proyecto es C#/C; Rust es para Bridgeway
  y Anvil Launcher.
- **react-best-practices / composition-patterns / writing-guidelines**:
  pensadas para frontends Tauri/React de los proyectos futuros.
- Resto de **agent-skills** (TDD, code-review, debugging, etc.): útiles
  durante la implementación de cada tarea, no como actualización del repo;
  se invocan al trabajar, no se «instalan» en el proyecto.

# Constitución de Open Hotspot

Open Hotspot es una app de hotspot para Windows, gratuita y de código abierto,
que busca paridad funcional con Connectify Hotspot. Nació de un problema
concreto de Leo: recibe internet por cable en su laptop, comparte Wi-Fi en
casa, y el hotspot de Windows le da NAT estricta en su Xbox; Connectify le
abría la NAT. El objetivo final es ese: NAT abierta sin pagar.

## Principios fundamentales

### I. Clean-room, siempre (NO NEGOCIABLE)
Se estudia el *comportamiento* de Connectify (qué hace, qué funciones tiene,
cómo se comporta su driver en la pila de red) y se escribe código 100 %
original. Nunca se copia código, assets, textos ni marca de Connectify.
Las referencias a la muestra oficial de Microsoft (ndislwf) y a la
documentación de NDIS sí son fuentes legítimas.

### II. ICS es el modo seguro y no se toca
El modo ICS (fases 0–2) funciona y está verificado en la PC de Leo. Ningún
trabajo de driver/NAT puede romperlo: todo lo experimental vive detrás de un
interruptor de modo con rollback, y si el driver falla, el usuario vuelve a
ICS sin perder el hotspot.

### III. Driver y NAT antes que UI
El orden de fases es ley: primero el driver propio y el motor NAT con UPnP,
después la paridad avanzada y la UI (fases 4–5). No se adelanta rediseño de
interfaz mientras el driver no esté estable. Leo lo decidió así el
2026-12-24 y se respeta hasta que él diga lo contrario.

### IV. UPnP / NAT abierta en Xbox es la prioridad de producto
La paridad con Connectify es el medio, no el fin. En cuanto exista NAT
propio, lo siguiente es UPnP IGD funcionando para que la Xbox de Leo
reporte NAT abierta. Toda decisión de alcance se mide contra ese resultado.

### V. Compatibilidad con MiniOS: nada de Hyper-V ni WinNAT
La PC de Leo corre MiniOS (Windows 10 Pro 19045 recortado, sin componentes
Hyper-V/WinNAT). Ninguna función puede depender de Hyper-V, WinNAT o
componentes que MiniOS no trae. Si una ruta los necesita, es ruta secundaria
para Windows completo, nunca la principal. Los reportes de Leo sobre su PC
son la verdad de referencia.

### VI. Seguridad del driver: la PC de Leo es el banco de pruebas
Un driver malo tumba la PC de Leo con pantallazo azul (ya pasó tres veces el
2026-12-24). Reglas:
- Verificar todo lo verificable offline antes de pedir una instalación.
- Subir por la escalera de variantes mínimas (attach → minimal → una
  capacidad por variante → completo), nunca saltar al driver completo.
- Declarar de antemano qué puede fallar y cómo recuperarse (desinstalar,
  reiniciar, limpieza manual si hace falta).
- Nunca presentar una hipótesis como causa probada hasta que la PC de Leo
  la confirme.
- Toda firma entregada pasa `osslsigncode verify` antes de salir de la VM.

### VII. Pasos manuales mínimos para Leo
Muse no tiene terminal en la PC de Leo: él ejecuta PowerShell y devuelve
logs. Cada ciclo manual le cuesta tiempo e internet lento, así que:
- Se agrupan diagnósticos en un solo bloque por ciclo.
- Muse compila y pre-verifica en su VM; a Leo se le entrega listo para
  probar (artefacto firmado/empaquetado, script con instrucciones exactas).
- "Está en el repo" no prueba que esté en su PC: se verifica la copia que
  él tiene antes de culpar al código.

## Restricciones técnicas

- **Stack**: C#/.NET + WPF (app), servicio Windows con IPC, CLI `ohctl`,
  driver NDIS 6.30 lightweight filter (`ohfilter.sys`, clase
  modifying/compression, solo ethernet para enlazar una vez sobre NWIFI).
- **NAT en modo usuario**: el driver captura e inyecta paquetes; toda la
  lógica NAT/DHCP/DNS/UPnP vive en el servicio (como hace Connectify con su
  driver pequeño). El kernel hace lo mínimo.
- **Build del driver**: MSVC/WDK oficial en GitHub Actions; la firma de
  prueba se hace en la VM de Muse. El build cruzado (clang/lld) quedó
  descartado: producía binarios que no cargaban (error 487).
- **Firma**: test-signing para desarrollo (Secure Boot desactivado en la PC
  de Leo). La distribución pública necesitará certificado EV + firma de
  Microsoft Partner Center para el driver (fase 5); SignPath solo cubriría
  app/instalador.
- **Claves privadas** de firma de prueba viven solo en la VM de Muse,
  nunca en el repo ni en la PC de Leo.

## Flujo de trabajo

- Plan por fases en `docs/PLAN.md`; cada fase se verifica en la PC de Leo
  antes de darla por cerrada.
- Las decisiones de arquitectura se registran como ADRs en `docs/adr/`.
- Las features nuevas se especifican con Spec Kit en `specs/` antes de
  programarlas (constitución → spec → plan → tareas → implementación).
- Commits y push solo cuando Leo lo pide o lo aprueba; el repo es privado
  (`lfvgxx/Open-Hotspot`).

## Gobernanza

Esta constitución manda sobre cualquier práctica contraria. Cambiarla
requiere que Leo lo apruebe y que el cambio quede registrado aquí con fecha.
Toda spec y todo plan deben poder señalar qué principios cumplen; si una
propuesta viola un principio, se dice explícitamente antes de implementarla.

**Versión**: 1.0.0 | **Ratificada**: 2026-12-26 | **Última enmienda**: 2026-12-26

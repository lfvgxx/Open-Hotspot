# ADR-0004: Test-signing en desarrollo; EV + Partner Center para distribuir

## Estado
Aceptada (2026-12-24)

## Contexto
Un driver kernel en Windows 10 exige firma. Para desarrollo personal,
test-signing con Secure Boot desactivado es gratis y suficiente (ya activo
en la PC de Leo). Para distribuir a terceros hace falta certificado EV y
firma de Microsoft vía Partner Center (estimado 350–1.300 USD/año).
SignPath Foundation firmaría gratis app/instalador si el repo se hace
público, pero no cubre drivers kernel.

## Decisión
Desarrollo con test-signing y cadena propia de dos niveles (raíz CA + hoja
code-signing/kernel), claves privadas solo en la VM de Muse. La firma de
distribución se decide en la fase 5.

## Consecuencias
- Hoy solo Leo puede instalar el driver (su PC está preparada).
- Ninguna clave privada entra al repo ni a la PC de Leo.

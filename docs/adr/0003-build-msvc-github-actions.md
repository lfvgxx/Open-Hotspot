# ADR-0003: Build del driver con MSVC/WDK en GitHub Actions

## Estado
Aceptada (2026-12-24, tras el error 487)

## Contexto
El driver se compiló primero cruzado en Linux (clang/lld + kits WDK/SDK por
NuGet) para que Leo no instalara Visual Studio. Con firma válida, el
binario no cargaba: error 487, también en variantes mínimas y con HVCI
desactivado. El mismo código compilado con MSVC/WDK oficial cargó RUNNING
a la primera, probando que el problema era el binario cruzado.

## Decisión
Ruta oficial de build: GitHub Actions (windows-2022, WDK/SDK NuGet
fijados), artefacto sin firmar, y firma de prueba en la VM de Muse. El
build cruzado queda solo como respaldo no entregable.

## Consecuencias
- Dependencia de Actions para cada variante (Leo empujó el workflow porque
  la integración de Muse no tiene permiso de workflows).
- Binarios que sí cargan; cadena de firma verificable con osslsigncode.

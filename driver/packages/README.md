# Paquetes firmados de prueba — driver ohfilter (fase 3 v0)

Paquetes de prueba del driver NDIS `ohfilter.sys`, compilados con MSVC/WDK en
GitHub Actions (commit `6e459b1`) y firmados con **test-signing**. Solo cargan
en un PC con Secure Boot desactivado y test-signing activado. No son builds de
distribución: la firma oficial es de la fase 5.

Cada paquete contiene: `ohfilter.sys` firmado, `ohfilter.inf`, `ohfilter.cat`,
los certificados públicos de prueba (`ohfilter.cer`, `ohfilter-leaf.cer`) y los
scripts `instalar-driver.ps1` / `desinstalar-driver.ps1`. Sin claves privadas.

> Los `.zip` van codificados en base64 (`.zip.b64`) porque la herramienta de
> subida no acepta binarios. El script `desempaquetar.ps1` los decodifica,
> verifica su SHA-256 y los descomprime en `driver\packages\listos\`, sin
> ensuciar la raíz del proyecto ni dejar `.zip` sueltos. La carpeta `listos\`
> está en `.gitignore`: lo extraído no se sube al repo.

## Orden de la escalera de bisección

Cada variante `min-*` prueba un solo grupo de handlers sobre la base minimal:

| Orden | Paquete | Qué prueba | Estado |
|---|---|---|---|
| 1 | `ohfilter-min-oid2-package.zip` | Grupo OID (handler igual al sample ndislwf) | ✅ RUNNING 2026-12-28 |
| 2 | `ohfilter-min-pnp-package.zip` | PnP/Status | Por probar |
| 3 | `ohfilter-min-cancelsend-package.zip` | CancelSend | Por probar |
| 4 | `ohfilter-min-directoid-package.zip` | DirectOid | Por probar |
| 5 | `ohfilter-nomac-package.zip` | Todos los grupos juntos, sin OID interno de MAC | Por probar |
| 6 | `ohfilter-full-package.zip` | Todo + OID interno de MAC | Por probar |

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja las carpetas `package-<variante>\` en `driver\packages\listos\`
(la raíz del proyecto queda limpia). Para cada escalón, en PowerShell como
administrador (sustituir `<anterior>` y `<nueva>`; la primera vez,
anterior = min-oid2):

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-<anterior>\desinstalar-driver.ps1
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-<nueva>\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-<nueva>\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Si de una desempaquetada anterior quedaron carpetas `package-*` o `.zip`
sueltos en la raíz del proyecto, se pueden borrar sin riesgo: el driver
instalado vive en el almacén de Windows, no en su carpeta, y el
desinstalador estará en `driver\packages\listos\package-<variante>\`.

Éxito = servicio **RUNNING** y red intacta; entonces se sigue al siguiente
escalón.

## Aviso de riesgo

**Riesgo de pantallazo azul (BSOD) en cada escalón sin probar.** Instalar sin
clientes conectados al hotspot (puede haber un corte de red de unos segundos al
enlazar el filtro). Si un escalón da pantallazo, **parar ahí**: anotar el
código de parada, desinstalar esa variante con su `desinstalar-driver.ps1` y no
seguir subiendo, porque el grupo nuevo de ese escalón queda como sospechoso
aislado. El modo ICS no se toca en ningún paso.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-min-oid2-package.zip | 38.216 | `7752d3017fe59e3000bc525aa812f5009ffd436215acf85cecd0d4cd0c40e31d` |
| ohfilter-min-pnp-package.zip | 37.319 | `4b3e23351fa75243a02c4894524d5609d52bb807c4ecb3e4db5308aeddf81822` |
| ohfilter-min-cancelsend-package.zip | 37.357 | `9cc94aa7bd9750a1c50568a32b7c2412e3df4fad3c91043394c2a41774c7a5c7` |
| ohfilter-min-directoid-package.zip | 37.901 | `06ea7679ec6eae03c8cff044199856df5b12e13d9660da85e04a8941fa0e1a79` |
| ohfilter-nomac-package.zip | 38.388 | `aad588943a761316e1a687e9a67aecbad4043292a6732c475093224783d1c16e` |
| ohfilter-full-package.zip | 39.144 | `949279ffd90d404d6984beb8a60c0ebebb5fe78f6174d96f008ed7f65a0192ea` |

# Paquetes firmados de prueba — driver ohfilter (fase 3 v0)

Paquetes de prueba del driver NDIS `ohfilter.sys`, compilados con
MSVC/WDK en GitHub Actions (commit `6e459b1`) y firmados con
**test-signing**. Solo cargan en un PC con Secure Boot desactivado y
test-signing activado. No son builds de distribución: la firma oficial
es de la fase 5.

Cada paquete contiene: `ohfilter.sys` firmado, `ohfilter.inf`,
`ohfilter.cat`, los certificados públicos de prueba (`ohfilter.cer`,
`ohfilter-leaf.cer`) y los scripts `instalar-driver.ps1` /
`desinstalar-driver.ps1`. Sin claves privadas.

> Los `.zip` van codificados en base64 (`.zip.b64`) porque la
> herramienta de subida no acepta binarios. El script
> `desempaquetar.ps1` los decodifica, verifica su SHA-256 y los
> descomprime en `driver\packages\listos\`, sin ensuciar la raíz del
> proyecto ni dejar `.zip` sueltos. La carpeta `listos\` está en
> `.gitignore`: lo extraído no se sube al repo.

## Paquetes conservados

La escalera de bisección se completó el 2026-12-28 (min-oid2, min-pnp,
min-cancelsend, min-directoid, nomac y full, todos RUNNING sin
pantallazos en el PC de pruebas). Los paquetes intermedios se retiraron
del repo; quedan dos:

| Paquete | Qué es | Estado |
|---|---|---|
| `ohfilter-full-package.zip` | Driver completo (todos los handlers + OID interno de MAC) | ✅ RUNNING 2026-12-28, vigente |
| `ohfilter-min-oid2-package.zip` | Minimal + grupo OID, referencia histórica de la bisección | ✅ RUNNING 2026-12-28 |

## Cómo probar

```powershell
git pull
powershell -ExecutionPolicy Bypass -File .\driver\packages\desempaquetar.ps1
```

Eso deja las carpetas `package-full\` y `package-min-oid2\` en
`driver\packages\listos\` (la raíz del proyecto queda limpia). Para
instalar el driver vigente, en PowerShell como administrador:

```powershell
cd "D:\Programacion\Mis Proyectos\Open Hotspot"
powershell -ExecutionPolicy Bypass -File .\driver\packages\listos\package-full\instalar-driver.ps1 -RutaInf .\driver\packages\listos\package-full\ohfilter.inf
sc.exe query OpenHotspotFilter
```

Si ya hay una variante instalada, desinstálala antes con su
`desinstalar-driver.ps1`. Éxito = servicio **RUNNING** y red intacta.

## Aviso de riesgo

Instalar sin clientes conectados al hotspot (puede haber un corte de
red de unos segundos al enlazar el filtro). Es un driver de prueba con
test-signing: aunque el full ya cargó estable en el PC de pruebas, en
otro hardware podría dar pantallazo azul. Si pasa, anotar el código de
parada y desinstalar con `desinstalar-driver.ps1`. El modo ICS no se
toca en ningún paso.

## SHA-256 de los zip

| Archivo | Bytes | SHA-256 |
|---|---:|---|
| ohfilter-full-package.zip | 39.144 | `949279ffd90d404d6984beb8a60c0ebebb5fe78f6174d96f008ed7f65a0192ea` |
| ohfilter-min-oid2-package.zip | 38.216 | `7752d3017fe59e3000bc525aa812f5009ffd436215acf85cecd0d4cd0c40e31d` |

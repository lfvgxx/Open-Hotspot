# Open Hotspot - desempaqueta los paquetes firmados de prueba del driver ohfilter.
# Decodifica los .zip.b64 de esta carpeta, verifica su SHA-256 y los
# descomprime en driver\packages\listos\ (quedan las carpetas
# package-<variante> ahi, sin ensuciar la raiz del proyecto ni dejar .zip).
# Idempotente: se puede correr dos veces, sobrescribe lo extraido.
# No instala nada: solo deja los paquetes listos para probar en orden.
# Ver driver\packages\README.md para la escalera y el aviso de riesgo BSOD.

$ErrorActionPreference = 'Stop'

$paquetes = @(
    @{ Zip = 'ohfilter-min-oid2-package.zip';        Sha256 = '7752d3017fe59e3000bc525aa812f5009ffd436215acf85cecd0d4cd0c40e31d' }
    @{ Zip = 'ohfilter-min-pnp-package.zip';         Sha256 = '4b3e23351fa75243a02c4894524d5609d52bb807c4ecb3e4db5308aeddf81822' }
    @{ Zip = 'ohfilter-min-cancelsend-package.zip';  Sha256 = '9cc94aa7bd9750a1c50568a32b7c2412e3df4fad3c91043394c2a41774c7a5c7' }
    @{ Zip = 'ohfilter-min-directoid-package.zip';   Sha256 = '06ea7679ec6eae03c8cff044199856df5b12e13d9660da85e04a8941fa0e1a79' }
    @{ Zip = 'ohfilter-nomac-package.zip';           Sha256 = 'aad588943a761316e1a687e9a67aecbad4043292a6732c475093224783d1c16e' }
    @{ Zip = 'ohfilter-full-package.zip';            Sha256 = '949279ffd90d404d6984beb8a60c0ebebb5fe78f6174d96f008ed7f65a0192ea' }
)

$aqui = $PSScriptRoot
$listos = Join-Path $aqui 'listos'
if (-not (Test-Path $listos)) { New-Item -ItemType Directory -Path $listos | Out-Null }

foreach ($p in $paquetes) {
    $b64 = Join-Path $aqui ($p.Zip + '.b64')
    if (-not (Test-Path $b64)) { throw "Falta $b64 (haz git pull primero)" }

    $bytes = [Convert]::FromBase64String((Get-Content $b64 -Raw))
    $sha = [BitConverter]::ToString(
        [Security.Cryptography.SHA256]::Create().ComputeHash($bytes)
    ).Replace('-', '').ToLowerInvariant()
    if ($sha -ne $p.Sha256) {
        throw "SHA-256 no coincide en $($p.Zip): $sha (esperado $($p.Sha256)). No se desempaqueta."
    }

    $zip = Join-Path $listos $p.Zip
    try {
        [IO.File]::WriteAllBytes($zip, $bytes)
        Expand-Archive -Path $zip -DestinationPath $listos -Force
    }
    finally {
        if (Test-Path $zip) { Remove-Item $zip -Force }
    }
    Write-Host "OK $($p.Zip) -> driver\packages\listos\package-* (SHA-256 verificado, sin .zip suelto)"
}

Write-Host ''
Write-Host 'Paquetes listos en driver\packages\listos\. Orden de prueba: min-pnp -> min-cancelsend -> min-directoid -> nomac -> full'
Write-Host 'Ver driver\packages\README.md (aviso de riesgo BSOD incluido).'

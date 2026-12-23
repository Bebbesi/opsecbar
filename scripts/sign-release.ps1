<#
  Firma le release: con la firma attiva l'app installa solo gli aggiornamenti pubblicati da chi ha la chiave privata,
  anche se qualcun altro riuscisse a entrare nell'account GitHub.

  .\scripts\sign-release.ps1 -NewKey     una volta sola: crea la chiave e attiva la firma
  .\scripts\sign-release.ps1 v1.2.0      firma la bozza di release creata dalla pipeline e la pubblica

  Lo script firma il pacchetto che trova nella bozza, chiunque ce l'abbia messo: prima di confermare controlla di aver
  creato tu il tag e di conoscere tutte le modifiche dall'ultima release, pipeline compresa.
  La chiave privata resta su questo PC, in %USERPROFILE%\.opsecbar: non va messa nel repository né su GitHub.
  Fanne una copia in un posto sicuro: se la perdi, chi ha già l'app dovrà reinstallarla a mano per aggiornarla.
  Serve la GitHub CLI (gh) con l'accesso già fatto.
#>
[CmdletBinding(DefaultParameterSetName = "Sign")]
param(
    [Parameter(ParameterSetName = "NewKey", Mandatory = $true)][switch]$NewKey,
    [Parameter(ParameterSetName = "Sign", Mandatory = $true, Position = 0)][string]$Tag,
    [string]$KeyFile = (Join-Path $env:USERPROFILE ".opsecbar\update-key.private"),
    [string]$Repo = "Bebbesi/opsecbar"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Core
$publicFile = Join-Path (Split-Path -Parent $PSScriptRoot) "src\OpSecBar\Assets\update-key.pub"
$private = [System.Security.Cryptography.CngKeyBlobFormat]::Pkcs8PrivateBlob

# X e Y della chiave pubblica: il blob di Windows li fa precedere da 8 byte di intestazione.
function Get-PublicKey($key) {
    $blob = $key.Export([System.Security.Cryptography.CngKeyBlobFormat]::EccPublicBlob)
    [Convert]::ToBase64String($blob, 8, 64)
}

if ($NewKey) {
    if (Test-Path -LiteralPath $KeyFile) { throw "La chiave esiste già: $KeyFile. Se la sostituisci, le versioni già installate non accetteranno più aggiornamenti." }
    if (Test-Path -LiteralPath $publicFile) { throw "L'app ha già una chiave pubblica ($publicFile): usa la chiave privata corrispondente." }
    $options = New-Object System.Security.Cryptography.CngKeyCreationParameters
    $options.ExportPolicy = [System.Security.Cryptography.CngExportPolicies]::AllowPlaintextExport
    $key = [System.Security.Cryptography.CngKey]::Create([System.Security.Cryptography.CngAlgorithm]::ECDsaP256, [NullString]::Value, $options)
    New-Item -ItemType Directory -Force (Split-Path -Parent $KeyFile) | Out-Null
    [IO.File]::WriteAllText($KeyFile, [Convert]::ToBase64String($key.Export($private)))
    [IO.File]::WriteAllText($publicFile, (Get-PublicKey $key) + "`r`n")
    Write-Host "Chiave privata: $KeyFile" -ForegroundColor Green
    Write-Host "Fanne subito una copia in un posto sicuro (es. un gestore di password) e non darla a nessuno."
    Write-Host "Chiave pubblica: $publicFile (da aggiungere al repository: dalla prossima release la firma è obbligatoria)"
    return
}

if (-not (Test-Path -LiteralPath $KeyFile)) { throw "Chiave privata non trovata: $KeyFile" }
$key = [System.Security.Cryptography.CngKey]::Import([Convert]::FromBase64String([IO.File]::ReadAllText($KeyFile)), $private)
if (-not (Test-Path -LiteralPath $publicFile) -or (Get-PublicKey $key) -ne [IO.File]::ReadAllText($publicFile).Trim()) {
    throw "Questa chiave non è quella inclusa nell'app ($publicFile): gli aggiornamenti firmati così verrebbero rifiutati."
}

$zip = "OpSecBar-win-x64.zip"
$work = Join-Path ([IO.Path]::GetTempPath()) ("opsecbar-sign-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory $work | Out-Null
try {
    gh release view $Tag --repo $Repo
    if ($LASTEXITCODE -ne 0) { throw "Release $Tag non trovata." }
    if ((Read-Host "`nHai creato tu questo tag e conosci tutte le modifiche? Firmo e pubblico la release (s/N)") -notmatch "^[sy]") { return }

    gh release download $Tag --repo $Repo --pattern $zip --dir $work
    if ($LASTEXITCODE -ne 0) { throw "Download di $zip non riuscito." }

    # Lo stesso testo lo ricompone l'app (UpdateSignature.IsValid): tag e impronta dello zip, una riga ciascuno.
    $hash = (Get-FileHash -LiteralPath (Join-Path $work $zip) -Algorithm SHA256).Hash.ToLowerInvariant()
    $message = [Text.Encoding]::UTF8.GetBytes("OpSecBar update`n$Tag`n$hash`n")
    $ecdsa = New-Object System.Security.Cryptography.ECDsaCng $key
    $signature = $ecdsa.SignData($message, [System.Security.Cryptography.HashAlgorithmName]::SHA256)
    [IO.File]::WriteAllText((Join-Path $work "$zip.sig"), [Convert]::ToBase64String($signature))

    gh release upload $Tag (Join-Path $work "$zip.sig") --repo $Repo --clobber
    if ($LASTEXITCODE -ne 0) { throw "Caricamento della firma non riuscito." }
    gh release edit $Tag --repo $Repo --draft=false
    if ($LASTEXITCODE -ne 0) { throw "Firma caricata, ma la release non è stata pubblicata: pubblicala da GitHub." }
    Write-Host "Release $Tag firmata e pubblicata." -ForegroundColor Green
}
finally { Remove-Item -LiteralPath $work -Recurse -Force }

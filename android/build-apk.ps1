# Fabrique l'appli Android et la place dans app\ (le logiciel Windows la contient). Sans Android Studio.
#   powershell -ExecutionPolicy Bypass -File .\android\build-apk.ps1
# Les outils et la cle de signature restent hors du projet, dans PROJETS\_Outils\Outils_Android (les memes que Dragon Remote Control).
param(
    [string]$Outils = (Join-Path (Split-Path (Split-Path (Split-Path $PSScriptRoot))) '_Outils\Outils_Android'),
    [string]$Sortie = (Join-Path (Split-Path $PSScriptRoot) 'app')
)
$ErrorActionPreference = 'Stop'
$t = "$Outils\telechargements"; $android = "$t\android-all.jar"; $cle = "$Outils\cle_signature"
# Jamais de nouvelle cle ici : Android refuserait les mises a jour des telephones deja installes.
if (-not (Test-Path "$cle\dragon.p12")) { throw "Cle de signature introuvable : $cle\dragon.p12" }
$jdk = (Get-ChildItem "$Outils\jdk" -Directory | Select-Object -First 1).FullName + '\bin'
$w = Join-Path $env:TEMP ('dcc_apk_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory "$w\classes", "$w\dex", "$w\gen", "$w\signer" | Out-Null

# Les outils ecrivent des avertissements sur la sortie d'erreur : seul leur code de retour compte.
function Invoke-Tool($name, $exe, $arguments) {
    $ErrorActionPreference = 'Continue'
    $out = & $exe @arguments 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) { $out | Select-Object -First 60 | Out-Host; throw "$name : code $LASTEXITCODE" }
    $out | Where-Object { $_ -match 'warning: \[|error|signature' } | Select-Object -First 10 | Out-Host
}
# javac veut des guillemets autour des chemins, d8 les refuse.
function Write-List($file, $lines, $quote) { [IO.File]::WriteAllLines($file, [string[]]($lines | ForEach-Object { $quote + $_.Replace('\', '/') + $quote })) }

try {
    $m = [IO.File]::ReadAllText("$PSScriptRoot\AndroidManifest.xml")
    $code = [regex]::Match($m, 'versionCode="(\d+)"').Groups[1].Value; $nom = [regex]::Match($m, 'versionName="([^"]+)"').Groups[1].Value
    Invoke-Tool 'aapt2 compile' "$Outils\aapt2.exe" @('compile', '--dir', "$PSScriptRoot\res", '-o', "$w\res.zip")
    Invoke-Tool 'aapt2 link' "$Outils\aapt2.exe" @('link', '-A', "$PSScriptRoot\assets", '-I', $android, '--manifest', "$PSScriptRoot\AndroidManifest.xml", '--java', "$w\gen", '--min-sdk-version', '26', '--target-sdk-version', '34', '-o', "$w\app.apk", "$w\res.zip")
    Write-List "$w\java.txt" (Get-ChildItem "$PSScriptRoot\src", "$w\gen" -Recurse -Filter *.java).FullName '"'
    Invoke-Tool 'javac' "$jdk\javac.exe" @('-nowarn', '-encoding', 'UTF-8', '--release', '8', '-cp', $android, '-d', "$w\classes", "@$w\java.txt")
    Write-List "$w\classes.txt" (Get-ChildItem "$w\classes" -Recurse -Filter *.class).FullName ''
    Invoke-Tool 'd8' "$jdk\java.exe" @('-cp', "$t\r8.jar", 'com.android.tools.r8.D8', '--release', '--min-api', '26', '--lib', $android, '--lib', (Split-Path $jdk), '--output', "$w\dex", "@$w\classes.txt")

    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $z = [IO.Compression.ZipFile]::Open("$w\app.apk", 'Update')
    foreach ($d in Get-ChildItem "$w\dex" -Filter *.dex) { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $d.FullName, $d.Name) }
    $z.Dispose()

    Invoke-Tool 'javac (signature)' "$jdk\javac.exe" @('-encoding', 'UTF-8', '-cp', "$t\apksig.jar", '-d', "$w\signer", "$PSScriptRoot\outils\Signer.java")
    Invoke-Tool 'signature' "$jdk\java.exe" @('-cp', "$t\apksig.jar;$w\signer", 'Signer', "$w\app.apk", "$w\signe.apk", "$cle\dragon.p12", "$cle\mot_de_passe.txt")
    Copy-Item "$w\signe.apk" "$Sortie\telephone.apk" -Force
    [IO.File]::WriteAllText("$Sortie\telephone.txt", "$code $nom")
    "OK : $Sortie\telephone.apk (v$nom, $([math]::Round((Get-Item "$Sortie\telephone.apk").Length / 1KB)) Ko)"
}
finally { Remove-Item $w -Recurse -Force -ErrorAction SilentlyContinue }

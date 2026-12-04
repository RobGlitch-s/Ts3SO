# Builds the Sims3Online desktop app and its installer.
#
#   pwsh -NoProfile -File tools/SimsOnlineApp/build-installer.ps1
#
# 1. publishes the app, the dedicated server and the client controller (self-contained win-x64) into one folder,
# 2. adds the mod files (SimsOnlineServerHostMod.package from make-mod.ps1, the no-intro package and Resource.cfg),
# 3. runs Inno Setup's ISCC on installer.iss -> tools/SimsOnlineApp/out/Sims3Online-Setup-<version>.exe
#
# Needs: .NET 8 SDK, Inno Setup 6, a built mod (scripts/make-mod.ps1 -SkipInstall). No game file goes in the payload.
param([string]$Version = "0.1.0")

$ErrorActionPreference = "Stop"
$Here = $PSScriptRoot
$Repo = Resolve-Path (Join-Path $Here "..\..")
$Payload = Join-Path $Here "payload"

function Step([string]$Text) { Write-Host "[build] $Text" }

if (Test-Path $Payload) { Remove-Item $Payload -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Payload | Out-Null

$publish = @("-c", "Release", "-r", "win-x64", "--self-contained", "true", "-o", $Payload, "--nologo", "-v", "q",
    "-p:DebugType=none")
Step "publishing the server ..."
dotnet publish (Join-Path $Repo "DedicatedServer\SimsOnline.DedicatedServer.csproj") @publish
if ($LASTEXITCODE -ne 0) { throw "server publish failed" }
Step "publishing the client ..."
dotnet publish (Join-Path $Repo "SimsOnline.Client\SimsOnline.Client.csproj") @publish
if ($LASTEXITCODE -ne 0) { throw "client publish failed" }
Step "publishing the app ..."
dotnet publish (Join-Path $Here "SimsOnlineApp.csproj") @publish
if ($LASTEXITCODE -ne 0) { throw "app publish failed" }

Step "adding the mod files ..."
$mod = Join-Path $Payload "mod"
New-Item -ItemType Directory -Force -Path $mod | Out-Null
$built = Join-Path $Repo "SimsOnlineServerHostMod\bin\Release\SimsOnlineServerHostMod.package"
if (-not (Test-Path $built)) { throw "no $built : run scripts/make-mod.ps1 -SkipInstall first" }
Copy-Item $built $mod
& python (Join-Path $Repo "scripts\install_nointro.py") --write (Join-Path $mod "zz-SimsOnlineNoIntro.package")
if ($LASTEXITCODE -ne 0) { throw "install_nointro.py failed" }
@(
    "Priority 500",
    "PackedFile Packages/*.package",
    "PackedFile Packages/*/*.package",
    "PackedFile Packages/*/*/*.package",
    "PackedFile Packages/*/*/*/*.package",
    "PackedFile Packages/*/*/*/*/*.package"
) | Set-Content -Path (Join-Path $mod "Resource.cfg") -Encoding ASCII

$license = Get-Content (Join-Path $Repo "LICENSE") -Raw
$notice = @"
Sims3Online e um projeto independente e nao oficial de fas. Nao e afiliado, endossado nem patrocinado pela
Electronic Arts ou pela Maxis. The Sims e The Sims 3 sao marcas da Electronic Arts Inc.

E preciso ter uma copia legitima de The Sims 3 (Steam, versao 1.67). Este instalador nao contem nenhum arquivo do jogo.
O protocolo de rede nao tem senha nem criptografia: use apenas em redes privadas (ex.: Radmin VPN com senha).

"@
Set-Content -Path (Join-Path $Payload "LICENSE.txt") -Value ($notice + $license) -Encoding UTF8

$iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 not found (winget install JRSoftware.InnoSetup)" }
Step "building the installer ..."
$env:SIMSONLINE_APP_VERSION = $Version
& $iscc /Q (Join-Path $Here "installer.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
$out = Get-ChildItem (Join-Path $Here "out") -Filter "*.exe" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Step ("done: {0} ({1:N1} MB)" -f $out.FullName, ($out.Length / 1MB))

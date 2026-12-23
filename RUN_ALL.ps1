<#
================================================================================
 FlowentraApp - RUN_ALL.ps1
 One-shot local setup + launcher for Windows (PowerShell).

 What it does, end to end:
   1. Checks / installs prerequisites: .NET 8 SDK, Node.js LTS, PostgreSQL
      (via winget when missing).
   2. Detects or installs a local PostgreSQL server.
   3. Asks you for everything it needs (DB name / user / password / ports /
      JWT key) - every prompt has a sensible default, just press Enter.
   4. Creates the database + role.
   5. Writes the backend + frontend configuration.
   6. Starts the backend (which auto-provisions EVERY table at startup via
      DatabaseSchemaSynchronizer + the Program.cs CREATE ... IF NOT EXISTS
      blocks), waits until it is healthy.
   7. Optionally seeds baseline reference data (currencies / numbering /
      lookups) so the app is usable immediately.
   8. Starts the frontend dev server and opens the browser.

 Safe to re-run: every step is idempotent. Nothing is dropped.
 Run from an ordinary (non-admin) PowerShell:  .\RUN_ALL.ps1
 (winget installs may pop a UAC prompt - that is expected.)
================================================================================
#>

[CmdletBinding()]
param(
    [switch]$SkipInstall,   # skip the prerequisite auto-install checks
    [switch]$NoSeed,        # do not offer / run the baseline data seed
    [switch]$NoBrowser      # do not open the browser at the end
)

$ErrorActionPreference = 'Stop'
$script:RepoRoot   = Split-Path -Parent $MyInvocation.MyCommand.Path
$script:BackendDir = Join-Path $RepoRoot 'Backend'

# ---------------------------------------------------------------- helpers -----
function Write-Head($t) { Write-Host "`n==== $t ====" -ForegroundColor Cyan }
function Write-Ok  ($t) { Write-Host "  [ok]   $t"   -ForegroundColor Green }
function Write-Info($t) { Write-Host "  [..]   $t"   -ForegroundColor Gray }
function Write-Warn($t) { Write-Host "  [warn] $t"   -ForegroundColor Yellow }
function Die       ($t) { Write-Host "`n[ERROR] $t`n" -ForegroundColor Red; exit 1 }

function Ask([string]$Prompt, [string]$Default) {
    if ([string]::IsNullOrEmpty($Default)) {
        $a = Read-Host "  $Prompt"
    } else {
        $a = Read-Host "  $Prompt [$Default]"
        if ([string]::IsNullOrWhiteSpace($a)) { $a = $Default }
    }
    return $a.Trim()
}

function Ask-YesNo([string]$Prompt, [bool]$DefaultYes = $true) {
    $d = if ($DefaultYes) { 'Y/n' } else { 'y/N' }
    $a = (Read-Host "  $Prompt [$d]").Trim().ToLower()
    if ([string]::IsNullOrWhiteSpace($a)) { return $DefaultYes }
    return ($a -eq 'y' -or $a -eq 'yes')
}

function Test-Cmd([string]$Name) {
    return [bool](Get-Command $Name -ErrorAction SilentlyContinue)
}

function Refresh-Path {
    $m = [System.Environment]::GetEnvironmentVariable('Path','Machine')
    $u = [System.Environment]::GetEnvironmentVariable('Path','User')
    $env:Path = ($m, $u -join ';')
}

function New-JwtKey {
    # 48 random bytes -> base64 (64 chars), well over the 32-byte minimum the
    # backend enforces (fail-closed) at startup.
    $b = New-Object byte[] 48
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b)
    return [Convert]::ToBase64String($b)
}

function Find-Psql {
    if (Test-Cmd 'psql') { return (Get-Command psql).Source }
    foreach ($v in 18,17,16,15,14,13) {
        $p = "C:\Program Files\PostgreSQL\$v\bin\psql.exe"
        if (Test-Path $p) { return $p }
    }
    return $null
}

# -------------------------------------------------------- 0. environment ------
Write-Head "FlowentraApp - local setup"
Write-Info "Repo:    $RepoRoot"
Write-Info "Backend: $BackendDir"
if (-not (Test-Path (Join-Path $BackendDir 'FlowServiceBackend.csproj'))) {
    Die "Backend/FlowServiceBackend.csproj not found. Run this script from inside the FlowentraApp repo."
}

$hasWinget = Test-Cmd 'winget'
if (-not $hasWinget -and -not $SkipInstall) {
    Write-Warn "winget not found - cannot auto-install prerequisites."
    Write-Warn "Install .NET 8 SDK, Node.js LTS and PostgreSQL manually, then re-run with -SkipInstall."
}

# --------------------------------------------------- 1. prerequisites ---------
Write-Head "1/7  Prerequisites"

# ---- .NET 8 SDK ----
$dotnetOk = $false
if (Test-Cmd 'dotnet') {
    $sdks = (& dotnet --list-sdks) 2>$null
    if ($sdks -match '^8\.') { $dotnetOk = $true }
}
if ($dotnetOk) {
    Write-Ok ".NET 8 SDK present"
} elseif ($SkipInstall) {
    Write-Warn ".NET 8 SDK not detected (install skipped)"
} elseif ($hasWinget) {
    Write-Info "Installing .NET 8 SDK via winget ..."
    winget install -e --id Microsoft.DotNet.SDK.8 --silent --accept-package-agreements --accept-source-agreements
    Refresh-Path
    if (-not (Test-Cmd 'dotnet')) { Die ".NET install finished but 'dotnet' is still not on PATH. Open a new terminal and re-run." }
    Write-Ok ".NET 8 SDK installed"
} else {
    Die ".NET 8 SDK is required."
}

# ---- Node.js ----
if (Test-Cmd 'node') {
    Write-Ok "Node.js present ($(& node -v))"
} elseif ($SkipInstall) {
    Write-Warn "Node.js not detected (install skipped)"
} elseif ($hasWinget) {
    Write-Info "Installing Node.js LTS via winget ..."
    winget install -e --id OpenJS.NodeJS.LTS --silent --accept-package-agreements --accept-source-agreements
    Refresh-Path
    if (-not (Test-Cmd 'node')) { Die "Node install finished but 'node' is still not on PATH. Open a new terminal and re-run." }
    Write-Ok "Node.js installed ($(& node -v))"
} else {
    Die "Node.js is required."
}

# ---- PostgreSQL ----
$psql = Find-Psql
if ($psql) {
    Write-Ok "PostgreSQL client present ($psql)"
} elseif ($SkipInstall) {
    Write-Warn "psql not detected (install skipped) - make sure a server is reachable"
} elseif ($hasWinget) {
    $pgSuperPass = Ask "Choose a PostgreSQL superuser (postgres) password" "postgres"
    $pgPort0     = Ask "PostgreSQL server port to install on" "5432"
    Write-Info "Installing PostgreSQL 17 via winget (unattended) ..."
    $override = "--mode unattended --unattendedmodeui none --superpassword `"$pgSuperPass`" --serverport $pgPort0 --enable-components server,commandlinetools"
    winget install -e --id PostgreSQL.PostgreSQL.17 --silent --accept-package-agreements --accept-source-agreements --override $override
    Refresh-Path
    Start-Sleep -Seconds 3
    $psql = Find-Psql
    if (-not $psql) { Die "PostgreSQL install finished but psql.exe was not found under C:\Program Files\PostgreSQL. Open a new terminal and re-run with -SkipInstall." }
    Write-Ok "PostgreSQL installed ($psql)"
    $script:InstalledPgSuperPass = $pgSuperPass
    $script:InstalledPgPort      = $pgPort0
} else {
    Die "PostgreSQL is required."
}
$pgBin = if ($psql) { Split-Path -Parent $psql } else { $null }

# --------------------------------------------------- 2. gather inputs ---------
Write-Head "2/7  Configuration (press Enter to accept defaults)"

$dbHost  = Ask "Database host"            "localhost"
$dbPort  = Ask "Database port"            ($(if ($script:InstalledPgPort) { $script:InstalledPgPort } else { "5432" }))
$dbName  = Ask "Application database name" "flowentra_local"
$dbUser  = Ask "Application database user" "flowentra"
$dbPass  = Ask "Application database password" "flowentra"

Write-Info "To create the database/role we connect as a PostgreSQL superuser."
$suUser  = Ask "Superuser name" "postgres"
$suPass  = Ask "Superuser password" ($(if ($script:InstalledPgSuperPass) { $script:InstalledPgSuperPass } else { "postgres" }))

$backendPort = Ask "Backend HTTP port"  "5000"
$frontPort   = Ask "Frontend dev port"  "8080"

$jwt = Ask "JWT signing key (Enter = auto-generate a secure one)" ""
if ([string]::IsNullOrWhiteSpace($jwt)) {
    $jwt = New-JwtKey
    Write-Ok "Generated a 48-byte JWT key"
} elseif ([System.Text.Encoding]::UTF8.GetByteCount($jwt) -lt 32) {
    Write-Warn "Provided JWT key is under 32 bytes (backend requires >=32). Auto-generating instead."
    $jwt = New-JwtKey
}

$appUrl = "postgresql://$dbUser`:$dbPass@$dbHost`:$dbPort/$dbName`?sslmode=disable"

# --------------------------------------------------- 3. create database -------
Write-Head "3/7  Create database + role"

function Invoke-PsqlSuper([string]$Sql, [string]$Db = 'postgres', [switch]$Tolerant) {
    $env:PGPASSWORD = $suPass
    $psqlArgs = @('-v','ON_ERROR_STOP=1','-h',$dbHost,'-p',$dbPort,'-U',$suUser,'-d',$Db,'-tAc',$Sql)
    if ($Tolerant) { $psqlArgs[1] = 'ON_ERROR_STOP=0' }
    $out = & $psql @psqlArgs 2>&1
    $code = $LASTEXITCODE
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    return [pscustomobject]@{ Code = $code; Out = ($out -join "`n") }
}

# connectivity check
$ping = Invoke-PsqlSuper "SELECT 1;"
if ($ping.Code -ne 0) {
    Die "Cannot connect to PostgreSQL at $dbHost`:$dbPort as '$suUser'.`n$($ping.Out)"
}
Write-Ok "Connected to PostgreSQL as '$suUser'"

# role
$roleExists = (Invoke-PsqlSuper "SELECT 1 FROM pg_roles WHERE rolname='$dbUser';").Out.Trim()
if ($roleExists -eq '1') {
    Write-Ok "Role '$dbUser' already exists"
    Invoke-PsqlSuper "ALTER ROLE ""$dbUser"" WITH LOGIN PASSWORD '$dbPass';" | Out-Null
} else {
    $r = Invoke-PsqlSuper "CREATE ROLE ""$dbUser"" WITH LOGIN PASSWORD '$dbPass';"
    if ($r.Code -ne 0) { Die "Failed to create role.`n$($r.Out)" }
    Write-Ok "Created role '$dbUser'"
}

# database
$dbExists = (Invoke-PsqlSuper "SELECT 1 FROM pg_database WHERE datname='$dbName';").Out.Trim()
if ($dbExists -eq '1') {
    Write-Ok "Database '$dbName' already exists"
} else {
    $r = Invoke-PsqlSuper "CREATE DATABASE ""$dbName"" OWNER ""$dbUser"" ENCODING 'UTF8';"
    if ($r.Code -ne 0) { Die "Failed to create database.`n$($r.Out)" }
    Write-Ok "Created database '$dbName' (owner '$dbUser')"
}
# make sure the app role can work in the DB
Invoke-PsqlSuper "GRANT ALL PRIVILEGES ON DATABASE ""$dbName"" TO ""$dbUser"";" | Out-Null
Invoke-PsqlSuper "GRANT ALL ON SCHEMA public TO ""$dbUser"";" $dbName -Tolerant | Out-Null
Invoke-PsqlSuper "ALTER SCHEMA public OWNER TO ""$dbUser"";"    $dbName -Tolerant | Out-Null

# --------------------------------------------------- 4. write config ----------
Write-Head "4/7  Write configuration"

# Frontend: write .env.local (Vite loads it with higher priority than .env,
# so we point the app at the local backend WITHOUT touching the existing .env).
$envLocal = Join-Path $RepoRoot '.env.local'
$apiBase  = "http://localhost:$backendPort"
@(
    "# Generated by RUN_ALL.ps1 - local development overrides."
    "# Vite loads .env.local after .env, so these win over the committed .env."
    "VITE_API_URL=$apiBase"
    "REACT_APP_API_URL=$apiBase"
) -join "`n" | Set-Content -Path $envLocal -Encoding utf8
Write-Ok "Wrote $envLocal  (VITE_API_URL=$apiBase)"

# Backend config is passed through environment variables (inherited by the
# child process we launch below). DATABASE_URL overrides appsettings; Jwt__Key
# satisfies the fail-closed JWT check; PORT sets the listen port.
$env:DATABASE_URL          = $appUrl
$env:Jwt__Key              = $jwt
$env:PORT                  = $backendPort
$env:ASPNETCORE_ENVIRONMENT = 'Development'
Write-Ok "Backend env prepared (DATABASE_URL -> $dbName, PORT=$backendPort, Jwt__Key set)"

# --------------------------------------------------- 5. start backend ---------
Write-Head "5/7  Build + start backend (auto-provisions all tables)"

Write-Info "Restoring backend packages (dotnet restore) ..."
Push-Location $BackendDir
& dotnet restore | Out-Host
if ($LASTEXITCODE -ne 0) { Pop-Location; Die "dotnet restore failed." }
Pop-Location
Write-Ok "Packages restored"

# Launch backend in its own window so you can watch the startup / schema logs.
$backendCmd = @"
`$host.UI.RawUI.WindowTitle = 'FlowentraApp Backend :$backendPort'
`$env:DATABASE_URL='$appUrl'
`$env:Jwt__Key='$jwt'
`$env:PORT='$backendPort'
`$env:ASPNETCORE_ENVIRONMENT='Development'
Set-Location '$BackendDir'
Write-Host 'Starting backend on http://localhost:$backendPort ...' -ForegroundColor Cyan
dotnet run --no-launch-profile
Write-Host 'Backend process exited. Press Enter to close.' -ForegroundColor Yellow
Read-Host
"@
$backendProc = Start-Process powershell -ArgumentList '-NoExit','-NoProfile','-Command',$backendCmd -PassThru
Write-Ok "Backend starting in a new window (PID $($backendProc.Id))"

Write-Info "Waiting for the backend to become healthy (first run creates the whole schema - this can take a minute) ..."
$healthy = $false
$healthUrl = "$apiBase/health"
for ($i = 0; $i -lt 90; $i++) {
    if ($backendProc.HasExited) { Die "Backend process exited during startup. Check its window for the error." }
    try {
        $resp = Invoke-WebRequest -Uri $healthUrl -UseBasicParsing -TimeoutSec 3
        if ($resp.StatusCode -eq 200) { $healthy = $true; break }
    } catch { Start-Sleep -Seconds 2 }
}
if ($healthy) {
    Write-Ok "Backend healthy at $healthUrl"
} else {
    Write-Warn "Backend did not answer $healthUrl within the timeout."
    Write-Warn "It may still be finishing schema creation - check the backend window. Continuing."
}

# --------------------------------------------------- 6. seed baseline ---------
if (-not $NoSeed) {
    Write-Head "6/7  Baseline reference data (optional)"
    if (Ask-YesNo "Seed baseline currencies / numbering / lookups now?" $true) {
        $seedSql = @"
INSERT INTO "Currencies" ("Id","Code","Name","Symbol","IsActive") VALUES
 (1,'USD','US Dollar','\$',true),
 (2,'EUR','Euro',chr(8364),true),
 (3,'GBP','British Pound',chr(163),true),
 (4,'CAD','Canadian Dollar','C\$',true),
 (5,'AUD','Australian Dollar','A\$',true)
ON CONFLICT ("Id") DO NOTHING;

INSERT INTO "NumberingSettings" ("Id","EntityName","IsEnabled","Template","Strategy","ResetFrequency","StartValue","Padding","CreatedAt","UpdatedAt") VALUES
 (1,'Offer',false,'OFR-{YEAR}-{SEQ:6}','atomic_counter','yearly',1,6,now(),now()),
 (2,'Sale',false,'SALE-{DATE:yyyyMMdd}-{GUID:5}','guid','never',1,5,now(),now()),
 (3,'ServiceOrder',false,'SO-{DATE:yyyyMMdd}-{GUID:6}','guid','never',1,6,now(),now()),
 (4,'Dispatch',false,'DISP-{TS:yyyyMMddHHmmss}','timestamp_random','never',1,6,now(),now()),
 (5,'Deal',false,'DEAL-{YEAR}-{SEQ:5}','atomic_counter','yearly',1,5,now(),now())
ON CONFLICT ("Id") DO NOTHING;

INSERT INTO "LookupItems" ("Id","LookupType","Name","Description","SortOrder","IsActive","CreatedUser") VALUES
 (3,'ContactStatus','active','Active Contact',1,true,'system'),
 (4,'ContactStatus','inactive','Inactive Contact',2,true,'system'),
 (5,'ContactStatus','prospect','Prospect',3,true,'system'),
 (6,'ContactStatus','customer','Customer',4,true,'system'),
 (7,'ArticleCategory','hardware','Hardware',1,true,'system'),
 (8,'ArticleCategory','software','Software',2,true,'system'),
 (9,'ArticleCategory','service','Service',3,true,'system'),
 (10,'ArticleStatus','active','Active',1,true,'system'),
 (11,'ArticleStatus','inactive','Inactive',2,true,'system'),
 (12,'ArticleStatus','discontinued','Discontinued',3,true,'system')
ON CONFLICT ("Id") DO NOTHING;
"@
        $seedFile = Join-Path $env:TEMP "flowentra_seed_$([guid]::NewGuid().ToString('N')).sql"
        # ON_ERROR_STOP is OFF for the seed: if a table/column differs on an older
        # schema we warn but keep going - the app still works (tables exist).
        Set-Content -Path $seedFile -Value $seedSql -Encoding utf8
        $env:PGPASSWORD = $dbPass
        $out = & $psql '-v','ON_ERROR_STOP=0','-h',$dbHost,'-p',$dbPort,'-U',$dbUser,'-d',$dbName,'-f',$seedFile 2>&1
        $code = $LASTEXITCODE
        Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
        Remove-Item $seedFile -ErrorAction SilentlyContinue
        if ($code -eq 0) {
            Write-Ok "Baseline data seeded (idempotent)"
        } else {
            Write-Warn "Seed finished with warnings (app still works):"
            Write-Host ($out -join "`n") -ForegroundColor DarkGray
        }
    } else {
        Write-Info "Skipped baseline seed."
    }
} else {
    Write-Head "6/7  Baseline reference data - skipped (-NoSeed)"
}

# --------------------------------------------------- 7. start frontend --------
Write-Head "7/7  Install + start frontend"

if (-not (Test-Path (Join-Path $RepoRoot 'node_modules'))) {
    Write-Info "Installing frontend packages (npm install) - first run only ..."
    Push-Location $RepoRoot
    & npm install | Out-Host
    $npmCode = $LASTEXITCODE
    Pop-Location
    if ($npmCode -ne 0) { Die "npm install failed." }
    Write-Ok "Frontend packages installed"
} else {
    Write-Ok "node_modules present (skipping npm install)"
}

$frontCmd = @"
`$host.UI.RawUI.WindowTitle = 'FlowentraApp Frontend :$frontPort'
Set-Location '$RepoRoot'
Write-Host 'Starting frontend on http://localhost:$frontPort ...' -ForegroundColor Cyan
npm run dev -- --port $frontPort
Write-Host 'Frontend process exited. Press Enter to close.' -ForegroundColor Yellow
Read-Host
"@
$frontProc = Start-Process powershell -ArgumentList '-NoExit','-NoProfile','-Command',$frontCmd -PassThru
Write-Ok "Frontend starting in a new window (PID $($frontProc.Id))"

if (-not $NoBrowser) {
    Write-Info "Waiting for the frontend dev server ..."
    $frontUrl = "http://localhost:$frontPort"
    for ($i = 0; $i -lt 40; $i++) {
        try { Invoke-WebRequest -Uri $frontUrl -UseBasicParsing -TimeoutSec 2 | Out-Null; break }
        catch { Start-Sleep -Seconds 1 }
    }
    Start-Process $frontUrl
}

# --------------------------------------------------- done ---------------------
Write-Head "Done"
Write-Host ""
Write-Host "  Frontend : http://localhost:$frontPort"      -ForegroundColor Green
Write-Host "  Backend  : http://localhost:$backendPort"    -ForegroundColor Green
Write-Host "  Health   : http://localhost:$backendPort/health" -ForegroundColor Green
Write-Host "  Database : $dbName @ $dbHost`:$dbPort (user '$dbUser')" -ForegroundColor Green
Write-Host ""
Write-Host "  Two windows opened (backend + frontend). Close them to stop the servers." -ForegroundColor Gray
Write-Host "  Re-running this script is safe - nothing is dropped." -ForegroundColor Gray
Write-Host ""

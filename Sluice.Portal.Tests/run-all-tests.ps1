# Ejecuta Sluice.Portal.Tests y Sluice.Portal.UITests (las que existan) con un SQL Server real,
# para que ningún [SqlFact] se salte (SLUICE_REQUIRE_SQL=1 convierte el skip en fallo).
#
# - Levanta un SQL de tests compartido (proyecto compose `sluice-testsql`, aparte del stack
#   `sluice`) con docker-compose.sql.yml. Es idempotente: si ya está arriba, no hace nada.
# - Crea una base de datos única por ejecución y la borra al final, así varias sesiones o
#   worktrees pueden correr a la vez sin pisarse las tablas.
# - Compila contra el código del repo donde vive el script (../Sluice.Portal).
# - Las UI tests necesitan Chromium una vez: compila en Release y ejecuta
#   pwsh Sluice.Portal.UITests/bin/Release/net10.0/playwright.ps1 install chromium
#
# La contraseña de sa se genera la primera vez y se guarda fuera del repo (en
# %LOCALAPPDATA%\Sluice\testsql-sa.txt): el volumen del contenedor la conserva, así que tiene que
# ser siempre la misma. No se imprime.
#
# Uso: pwsh Sluice.Portal.Tests/run-all-tests.ps1 [argumentos extra para dotnet test, p. ej. --filter X]
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$composeFile = Join-Path $root 'docker-compose.sql.yml'
$project = 'sluice-testsql'
$port = if ($env:SLUICE_TEST_SQL_PORT) { $env:SLUICE_TEST_SQL_PORT } else { '14339' }

$secretFile = Join-Path $env:LOCALAPPDATA 'Sluice\testsql-sa.txt'
if (-not (Test-Path $secretFile)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $secretFile) | Out-Null
    # SQL Server exige 3 de 4 clases: mayúsculas, minúsculas, dígitos y símbolos.
    $chars = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnpqrstuvwxyz23456789'
    $rand = -join (1..24 | ForEach-Object { $chars[[System.Security.Cryptography.RandomNumberGenerator]::GetInt32($chars.Length)] })
    Set-Content -Path $secretFile -Value "Aa1_$rand" -NoNewline
}
$password = (Get-Content -Path $secretFile -Raw).Trim()

$env:MSSQL_ACCEPT_EULA = 'Y'
$env:MSSQL_SA_PASSWORD = $password
$env:SQL_HOST_PORT = $port

function Invoke-Compose {
    & docker compose -p $project -f $composeFile @args
    if ($LASTEXITCODE -ne 0) { throw "docker compose $($args[0]) falló ($LASTEXITCODE)." }
}

# sqlcmd dentro del contenedor, con la contraseña que ya tiene en su entorno: no pasa por la
# línea de comandos de este proceso.
function Invoke-Sql([string]$query) {
    Invoke-Compose exec -T sql bash -c "/opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P `"`$MSSQL_SA_PASSWORD`" -b -Q `"$query`""
}

# Varias sesiones pueden lanzar el script a la vez: el `up` va bajo un mutex con nombre para que no
# compitan creando el mismo contenedor.
$mutex = [System.Threading.Mutex]::new($false, 'Global\sluice-testsql-up')
[void]$mutex.WaitOne()
try {
    Invoke-Compose up -d --wait sql
}
finally {
    $mutex.ReleaseMutex()
    $mutex.Dispose()
}

$database = 'sluice_test_' + (Get-Date -Format 'yyyyMMddHHmmss') + '_' + [guid]::NewGuid().ToString('N').Substring(0, 8)
Invoke-Sql "CREATE DATABASE [$database]"

$failed = @()
try {
    $env:SLUICE_TEST_SQL = "Server=127.0.0.1,$port;Database=$database;User Id=sa;Password=$password;TrustServerCertificate=True;Encrypt=False"
    $env:SLUICE_REQUIRE_SQL = '1'

    foreach ($suite in 'Sluice.Portal.Tests', 'Sluice.Portal.UITests' | Where-Object { Test-Path (Join-Path $root $_) }) {
        Write-Host "`n=== $suite (BD $database) ===" -ForegroundColor Cyan
        & dotnet test (Join-Path $root $suite) -c Release @args
        if ($LASTEXITCODE -ne 0) { $failed += $suite }
    }
}
finally {
    Remove-Item Env:SLUICE_TEST_SQL, Env:SLUICE_REQUIRE_SQL -ErrorAction SilentlyContinue
    try { Invoke-Sql "ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$database]" }
    catch { Write-Warning "No se pudo borrar la BD $database`: $_" }
    Remove-Item Env:MSSQL_SA_PASSWORD -ErrorAction SilentlyContinue
}

if ($failed.Count -gt 0) {
    Write-Host "`nFallaron: $($failed -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "`nTodas las suites en verde." -ForegroundColor Green

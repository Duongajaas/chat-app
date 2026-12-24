param([switch]$Stop)

$ErrorActionPreference = 'Stop'
$projectDirectory = Split-Path -Parent $PSScriptRoot
$databaseDirectory = Join-Path $projectDirectory '.local\postgres\data'
$logDirectory = Join-Path $projectDirectory '.local\postgres'
$pgCtl = Join-Path $env:ProgramFiles 'PostgreSQL\17\bin\pg_ctl.exe'

if (-not (Test-Path -LiteralPath $pgCtl)) {
    throw 'PostgreSQL 17 is required. Update $pgCtl to match your installation.'
}
if (-not (Test-Path -LiteralPath (Join-Path $databaseDirectory 'PG_VERSION'))) {
    throw 'The project database has not been initialized in .local/postgres/data.'
}

& $pgCtl status -D $databaseDirectory *> $null
$isRunning = $LASTEXITCODE -eq 0
if ($Stop -and -not $isRunning) {
    Write-Output 'The project database is already stopped.'
    exit 0
}
if (-not $Stop -and $isRunning) {
    Write-Output 'The project database is already running on 127.0.0.1:5432.'
    exit 0
}

$controlArguments = @('-D', ('"{0}"' -f $databaseDirectory), '-w')
if ($Stop) {
    $controlArguments += @('-m', 'fast', 'stop')
} else {
    $controlArguments += @('-l', ('"{0}"' -f (Join-Path $logDirectory 'server.log')), 'start')
}

$controlProcess = Start-Process -FilePath $pgCtl -ArgumentList $controlArguments `
    -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput (Join-Path $logDirectory 'control.out.log') `
    -RedirectStandardError (Join-Path $logDirectory 'control.err.log')
$controlProcess.WaitForExit()
& $pgCtl status -D $databaseDirectory *> $null
$isRunning = $LASTEXITCODE -eq 0
if (($Stop -and $isRunning) -or (-not $Stop -and -not $isRunning)) {
    throw "PostgreSQL failed. Check the logs in $logDirectory."
}

if ($Stop) {
    Write-Output 'The project database has stopped.'
} else {
    Write-Output 'The project database is running on 127.0.0.1:5432.'
}
exit 0

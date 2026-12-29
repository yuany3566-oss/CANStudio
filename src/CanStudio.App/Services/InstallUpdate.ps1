# Embedded in the currently installed desktop application. Paths are never parsed as commands.
$ErrorActionPreference = 'Stop'
$target = $env:CANSTUDIO_UPDATE_TARGET
$stage = $env:CANSTUDIO_UPDATE_STAGE
$backup = $stage + '.previous'
$log = $stage + '.log'
$exe = Join-Path $target 'CanStudio.exe'
$oldMoved = $false
$newMoved = $false
$started = $null
try {
    $old = [Diagnostics.Process]::GetProcessById([int]$env:CANSTUDIO_UPDATE_PID)
    $ready = [Threading.EventWaitHandle]::OpenExisting($env:CANSTUDIO_UPDATE_READY)
    $boot = [Threading.EventWaitHandle]::OpenExisting($env:CANSTUDIO_UPDATE_BOOT)
    $null = $ready.Set()
    if (!$old.WaitForExit(60000)) { throw 'Desktop did not exit. Update cancelled.' }
    [IO.Directory]::Move($target, $backup)
    $oldMoved = $true
    [IO.Directory]::Move($stage, $target)
    $newMoved = $true
    $started = Start-Process -FilePath $exe -WorkingDirectory $target -PassThru
    for ($i = 0; $i -lt 120; $i++) {
        if ($boot.WaitOne(250)) { exit 0 }
        if ($started.HasExited) { throw 'Updated desktop exited during startup.' }
    }
    throw 'Startup not confirmed. A running process will not be terminated.'
} catch {
    $reason = $_.Exception.Message
    try {
        if ($oldMoved -and (!$started -or $started.HasExited)) {
            if ($newMoved) { [IO.Directory]::Move($target, $stage) }
            [IO.Directory]::Move($backup, $target)
        }
        if ($old -and $old.HasExited -and (!$started -or $started.HasExited) -and [IO.File]::Exists($exe)) {
            $env:CANSTUDIO_UPDATE_BOOT = $null
            $env:CANSTUDIO_UPDATE_ERROR = $log
            [IO.File]::WriteAllText($log, $reason)
            Start-Process -FilePath $exe -WorkingDirectory $target
        }
    } finally {
        [IO.File]::WriteAllText($log, $reason)
    }
    exit 1
}

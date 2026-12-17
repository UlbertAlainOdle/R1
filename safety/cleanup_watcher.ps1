param(
    [Parameter(Mandatory = $true)]
    [string[]]$ProcessNames,
    [Parameter(Mandatory = $true)]
    [string]$TempPluginPath,
    [int]$InitialWaitSeconds = 35
)
$ErrorActionPreference = 'SilentlyContinue'

# Wait for the target game process (or InitSetting -> game handoff) to appear
$appeared = $false
$deadline = (Get-Date).AddSeconds($InitialWaitSeconds)
while ((Get-Date) -lt $deadline) {
    $procs = Get-Process -Name $ProcessNames -ErrorAction SilentlyContinue
    if ($procs) {
        $appeared = $true
        break
    }
    Start-Sleep -Milliseconds 500
}

# Keep waiting while ANY watched game/launcher process is still alive
if ($appeared) {
    while ($true) {
        $procs = Get-Process -Name $ProcessNames -ErrorAction SilentlyContinue
        if (-not $procs) {
            # Brief 3-second grace in case InitSetting.exe just spawned AI-Syoujyo.exe / HoneySelect2.exe
            Start-Sleep -Seconds 3
            $procsAgain = Get-Process -Name $ProcessNames -ErrorAction SilentlyContinue
            if (-not $procsAgain) { break }
        }
        Start-Sleep -Seconds 2
    }
}

# Remove the temporary DearLink plugin DLL so the original game directory returns to 100% pure vanilla!
for ($attempt = 0; $attempt -lt 10; $attempt++) {
    if (-not (Test-Path $TempPluginPath)) { break }
    try {
        Remove-Item -Path $TempPluginPath -Force -ErrorAction Stop
        break
    } catch {
        Start-Sleep -Milliseconds 600
    }
}

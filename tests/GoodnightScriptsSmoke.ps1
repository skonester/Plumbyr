param([string]$ScriptsDirectory = (Join-Path $PSScriptRoot '../plumbyr/Goodnight'))
$ErrorActionPreference = 'Stop'
$scripts = [IO.Path]::GetFullPath($ScriptsDirectory)
foreach ($name in @('SleepDebug.ps1', 'SystemHealth.ps1', 'SleepRecovery.ps1')) {
    $parseErrors = $null
    [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $scripts $name), [ref]$null, [ref]$parseErrors) | Out-Null
    if ($parseErrors.Count -gt 0) { throw ($parseErrors | Out-String) }
}
$powershell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
$check = @(& $powershell -NoProfile -NonInteractive -File (Join-Path $scripts 'SystemHealth.ps1') -Mode Check -ListSteps)
if ($LASTEXITCODE -ne 0 -or ($check -join '|') -ne 'DISM.exe /Online /Cleanup-Image /CheckHealth|DISM.exe /Online /Cleanup-Image /ScanHealth|sfc.exe /verifyonly') {
    throw 'Check mode must only inspect Windows health.'
}
$repair = @(& $powershell -NoProfile -NonInteractive -File (Join-Path $scripts 'SystemHealth.ps1') -Mode Repair -ListSteps)
if ($LASTEXITCODE -ne 0 -or ($repair -join '|') -ne 'DISM.exe /Online /Cleanup-Image /CheckHealth|DISM.exe /Online /Cleanup-Image /ScanHealth|DISM.exe /Online /Cleanup-Image /RestoreHealth|sfc.exe /scannow') {
    throw 'Repair mode command plan differs from Goodnight.'
}
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('Plumbyr-empty-recovery-' + [Guid]::NewGuid().ToString('N') + '.json')
try {
    [IO.File]::WriteAllText($fixture, '{"Processes":[],"Devices":[]}')
    & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $scripts 'SleepRecovery.ps1') -Journal $fixture -RecoverNow
    if ($LASTEXITCODE -ne 0 -or (Test-Path -LiteralPath $fixture)) { throw 'Empty recovery journal was not completed and removed.' }

    # An entry that can't be inspected (the Idle process) and a missing device must not keep
    # a suspended process after them from being resumed. The device ID matches no hardware.
    Add-Type -Name SleepFixture -Namespace Plumbyr -MemberDefinition '[DllImport("ntdll.dll")] public static extern int NtSuspendProcess(IntPtr handle);'
    $child = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/ping.exe') -ArgumentList '-n 60 127.0.0.1' -WindowStyle Hidden -PassThru
    try {
        if ([Plumbyr.SleepFixture]::NtSuspendProcess($child.Handle) -ne 0) { throw 'Could not suspend the fixture process.' }
        $isSuspended = { $child.Refresh(); @($child.Threads | Where-Object { $_.ThreadState -ne 'Wait' -or $_.WaitReason -ne 'Suspended' }).Count -eq 0 }
        if (-not (& $isSuspended)) { throw 'The fixture process was not suspended.' }
        $entries = @(@{ Id = 0; Started = 1 }, @{ Id = $child.Id; Started = $child.StartTime.ToUniversalTime().Ticks })
        [IO.File]::WriteAllText($fixture, (@{ Processes = $entries; Devices = @('PLUMBYR\NO_SUCH_DEVICE\0') } | ConvertTo-Json -Depth 5))
        & $powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File (Join-Path $scripts 'SleepRecovery.ps1') -Journal $fixture -RecoverNow
        if ($LASTEXITCODE -ne 1) { throw "Incomplete recovery should exit with 1, not $LASTEXITCODE." }
        if (& $isSuspended) { throw 'A failed entry kept a later process suspended.' }
        $left = Get-Content -LiteralPath $fixture -Raw | ConvertFrom-Json
        if (@($left.Processes).Count -ne 1 -or $left.Processes[0].Id -ne 0 -or @($left.Devices).Count -ne 1) { throw 'The journal should keep only the entries that failed.' }
    } finally { Stop-Process -Id $child.Id -Force }
} finally {
    if (Test-Path -LiteralPath $fixture) { Remove-Item -LiteralPath $fixture -Force }
}
Write-Host 'PASS: all bundled PowerShell scripts parse; Check/Repair plans match Goodnight; recovery helper compiles and handles an empty journal and entries that fail.'
# The last recovery was meant to fail; don't let its exit code become this script's.
exit 0

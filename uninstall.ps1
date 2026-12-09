# V3PowerMode uninstaller. Run elevated (Uninstall.cmd does that for you).
$ErrorActionPreference = 'Continue'
$dest = 'C:\Program Files\V3PowerMode'

# Ask V3PowerMode to exit cleanly (it unloads the WinRing0 driver); kill it only as a last resort.
# Killing it while the driver is open leaves the driver unusable for a minute or more.
function Stop-V3PowerMode {
    if (-not (Get-Process V3PowerMode -ErrorAction SilentlyContinue)) { return }
    $ev = $null
    try { $ev = [System.Threading.EventWaitHandle]::OpenExisting('Global\V3PowerMode_Exit') } catch { }
    if ($ev) {
        [void]$ev.Set(); $ev.Dispose()
        for ($i = 0; $i -lt 20 -and (Get-Process V3PowerMode -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 250 }
    }
    Get-Process V3PowerMode -ErrorAction SilentlyContinue | Stop-Process -Force
}
Stop-V3PowerMode
Start-Sleep -Milliseconds 500
Unregister-ScheduledTask -TaskName 'V3PowerMode' -Confirm:$false -ErrorAction SilentlyContinue

# Unload and remove the driver service if it is still registered
sc.exe stop WinRing0_1_2_0 2>$null | Out-Null
sc.exe delete WinRing0_1_2_0 2>$null | Out-Null

# The script may live inside $dest: delete the folder from a detached process after we exit
Start-Process cmd.exe -WindowStyle Hidden -ArgumentList '/c', "timeout /t 2 >nul & rmdir /s /q `"$dest`""
Remove-Item "$env:APPDATA\V3PowerMode" -Recurse -Force -ErrorAction SilentlyContinue

Write-Host 'V3PowerMode has been uninstalled.' -ForegroundColor Green
Write-Host 'You may want to turn Memory integrity and the Vulnerable Driver Blocklist back on'
Write-Host 'in Windows Security > Device security > Core isolation (then reboot).'

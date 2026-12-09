# V3PowerMode installer.
# - Copies the app to Program Files, using Minisforum's signed WinRing0 driver from the Minisforum Space install
# - Registers a logon task (elevated, no UAC prompt), disables Minisforum Space autostart, starts the app
# - Warns if Windows security settings will block the driver
# Run elevated (Install.cmd does that for you).
$ErrorActionPreference = 'Stop'
$dest  = 'C:\Program Files\V3PowerMode'
$msDll = 'C:\Program Files\Minisforum Space\resources\assets\dll'

function Find-File($name, [string[]]$dirs) {
    foreach ($d in $dirs) { $p = Join-Path $d $name; if (Test-Path $p) { return $p } }
    return $null
}

Write-Host ''
Write-Host '=== V3PowerMode installer ===' -ForegroundColor Cyan

# 1. Locate files (release zip: next to this script / repo: bin\ after build.cmd)
$here = $PSScriptRoot
$exe  = Find-File 'V3PowerMode.exe' @($here, (Join-Path $here 'bin'))
if (-not $exe) { throw "V3PowerMode.exe not found next to install.ps1 (or in bin\). Download the release zip or run build.cmd." }
$dll = Find-File 'WinRing0x64.dll' @((Join-Path $here 'bin'), $msDll, $dest)
$sys = Find-File 'WinRing0x64.sys' @((Join-Path $here 'bin'), $msDll, $dest)
if (-not $dll -or -not $sys) {
    Write-Host ''
    Write-Host 'Minisforum Space was not found.' -ForegroundColor Red
    Write-Host 'V3PowerMode needs the signed WinRing0 driver that ships with Minisforum Space.'
    Write-Host 'Install Minisforum Space from the Minisforum support site (Minisforum V3 > Downloads),'
    Write-Host 'then run this installer again. You can uninstall Minisforum Space afterwards.'
    exit 1
}

# 2. Stop running instances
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
Get-Process 'Minisforum Space' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
# A killed instance leaves the driver loaded (and WinRing0x64.sys locked): unload it
sc.exe stop WinRing0_1_2_0 2>$null | Out-Null
# wait (up to 10 s) until the driver is fully unloaded, so the new instance can load it again
for ($i = 0; $i -lt 20; $i++) {
    $q = sc.exe query WinRing0_1_2_0 2>$null | Out-String
    if ($LASTEXITCODE -ne 0 -or $q -match 'STOPPED') { break }
    Start-Sleep -Milliseconds 500
}

# 3. Copy files (driver files only when they differ, in case they are still locked)
New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item $exe $dest -Force
foreach ($f in $dll, $sys) {
    $target = Join-Path $dest (Split-Path $f -Leaf)
    if ((Test-Path $target) -and (Get-FileHash $target).Hash -eq (Get-FileHash $f).Hash) { continue }
    Copy-Item $f $dest -Force
}
foreach ($f in 'uninstall.ps1','Uninstall.cmd') {
    $p = Find-File $f @($here)
    if ($p) { Copy-Item $p $dest -Force }
}
Get-ChildItem $dest | Unblock-File
Write-Host "Installed to $dest"

# 4. Disable Minisforum Space autostart (without uninstalling it: we use its driver files only at install time)
foreach ($k in 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run','HKLM:\Software\Microsoft\Windows\CurrentVersion\Run') {
    $p = Get-ItemProperty $k -ErrorAction SilentlyContinue
    if ($p) { $p.PSObject.Properties | Where-Object { $_.Value -is [string] -and $_.Value -match 'Minisforum Space' } |
        ForEach-Object { Remove-ItemProperty $k -Name $_.Name; Write-Host "Disabled Minisforum Space autostart ($($_.Name))" } }
}
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.Actions.Execute -match 'Minisforum' } |
    ForEach-Object { Disable-ScheduledTask -TaskName $_.TaskName -TaskPath $_.TaskPath | Out-Null; Write-Host "Disabled task $($_.TaskName)" }

# 5. Logon task: runs elevated without a UAC prompt, also on battery
$action    = New-ScheduledTaskAction -Execute "$dest\V3PowerMode.exe"
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$trigger.Delay = 'PT5S'
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
Register-ScheduledTask -TaskName 'V3PowerMode' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
Write-Host 'Registered to start at logon'

# 6. Check whether Windows will block the driver
$hvci = $false
try { $hvci = @((Get-CimInstance -Namespace root\Microsoft\Windows\DeviceGuard -ClassName Win32_DeviceGuard).SecurityServicesRunning) -contains 2 } catch {}
$bl = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\CI\Config' -ErrorAction SilentlyContinue).VulnerableDriverBlocklistEnable
$blocklist = ($bl -ne 0)   # missing value = enabled by default on Windows 11

if ($hvci -or $blocklist) {
    Write-Host ''
    Write-Host 'ACTION NEEDED: Windows will block the WinRing0 driver.' -ForegroundColor Yellow
    Write-Host 'In Windows Security > Device security > Core isolation, turn OFF:'
    if ($hvci)      { Write-Host '  - Memory integrity' }
    if ($blocklist) { Write-Host '  - Microsoft Vulnerable Driver Blocklist (may be greyed out until Memory integrity is off and you reboot)' }
    Write-Host 'then reboot. V3PowerMode will start automatically after logon.'
    Write-Host ''
    Write-Host 'WARNING: this lowers your system security. While the driver is loaded, any program could abuse it' -ForegroundColor Yellow
    Write-Host 'to access physical memory. Only do this if you accept that trade-off.' -ForegroundColor Yellow
    Start-Process 'windowsdefender://coreisolation'
} else {
    Start-ScheduledTask -TaskName 'V3PowerMode'
    Write-Host ''
    Write-Host 'Done! V3PowerMode is running: look for the colored badge in the system tray' -ForegroundColor Green
    Write-Host '(it may be hidden under the ^ arrow - drag it to the taskbar to keep it visible).'
}

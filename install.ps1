# Installe V3PowerMode dans Program Files, active le démarrage auto, désactive l'autostart de Minisforum Space.
# À lancer en administrateur.
$ErrorActionPreference = 'Stop'
$src  = Join-Path $PSScriptRoot 'bin'
$dest = 'C:\Program Files\V3PowerMode'

Get-Process V3PowerMode -ErrorAction SilentlyContinue | Stop-Process -Force
Get-Process 'Minisforum Space' -ErrorAction SilentlyContinue | Stop-Process -Force

New-Item -ItemType Directory -Force $dest | Out-Null
Copy-Item "$src\V3PowerMode.exe", "$src\WinRing0x64.dll", "$src\WinRing0x64.sys" $dest -Force

# Désactive le lancement auto de Minisforum Space (sans le désinstaller)
foreach ($k in 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run','HKLM:\Software\Microsoft\Windows\CurrentVersion\Run') {
    $p = Get-ItemProperty $k -ErrorAction SilentlyContinue
    if ($p) { $p.PSObject.Properties | Where-Object { $_.Value -is [string] -and $_.Value -match 'Minisforum Space' } |
        ForEach-Object { Remove-ItemProperty $k -Name $_.Name; "Autostart retiré : $($_.Name)" } }
}
Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object { $_.Actions.Execute -match 'Minisforum' } |
    ForEach-Object { Disable-ScheduledTask -TaskName $_.TaskName -TaskPath $_.TaskPath | Out-Null; "Tâche désactivée : $($_.TaskName)" }

# Tâche planifiée à l'ouverture de session (admin, sans invite UAC, aussi sur batterie)
$action   = New-ScheduledTaskAction -Execute "$dest\V3PowerMode.exe"
$trigger  = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$trigger.Delay = 'PT5S'
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
$principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Highest
Register-ScheduledTask -TaskName 'V3PowerMode' -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null

Start-ScheduledTask -TaskName 'V3PowerMode'
"Installé dans $dest et lancé."

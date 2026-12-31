# Run build.ps1 first. Copies CatPulse to your user folder, starts it with Windows, and runs it now.
$ErrorActionPreference = 'Stop'
$dir = "$env:LOCALAPPDATA\Programs\CatPulse"
$exe = "$dir\CatPulse.exe"
Get-Process CatPulse -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item "$PSScriptRoot\CatPulse.exe" $exe -Force
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name CatPulse -Value "`"$exe`""
Start-Process $exe
Start-Sleep 3
"Installed: $(Test-Path $exe)"
"Run entry: $((Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run').CatPulse)"
Get-Process CatPulse | ForEach-Object { "Running: $($_.Path) pid $($_.Id)" }
"INSTALL DONE"

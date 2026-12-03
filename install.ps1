# RAM Widget installer - downloads the latest release, adds a Start Menu shortcut,
# starts it with Windows and launches it. No admin rights needed.
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$dir  = Join-Path $env:LOCALAPPDATA 'RamWidget'
$exe  = Join-Path $dir 'RamWidget.exe'
$base = 'https://github.com/fahad-poran/RamWidget/releases/latest/download'

Get-Process RamWidget -ErrorAction SilentlyContinue | Stop-Process -Force
New-Item -ItemType Directory -Force $dir | Out-Null

Write-Host 'Downloading RAM Widget...'
Invoke-WebRequest "$base/RamWidget.exe"        -OutFile $exe -UseBasicParsing
Invoke-WebRequest "$base/RamWidget.exe.config" -OutFile "$exe.config" -UseBasicParsing
Unblock-File $exe

$ws  = New-Object -ComObject WScript.Shell
$lnk = $ws.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'RAM Widget.lnk'))
$lnk.TargetPath = $exe
$lnk.Save()

Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name RamWidget -Value "`"$exe`""

Start-Process $exe
Write-Host "RAM Widget installed to $dir and set to start with Windows."

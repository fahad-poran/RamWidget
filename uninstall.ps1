# Removes RAM Widget completely.
Get-Process RamWidget -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name RamWidget -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\RamWidget' -Recurse -ErrorAction SilentlyContinue
Remove-Item (Join-Path ([Environment]::GetFolderPath('Programs')) 'RAM Widget.lnk') -ErrorAction SilentlyContinue
Remove-Item (Join-Path $env:LOCALAPPDATA 'RamWidget') -Recurse -Force -ErrorAction SilentlyContinue
Write-Host 'RAM Widget removed.'

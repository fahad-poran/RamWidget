# Builds RamWidget.exe with the C# compiler that ships with Windows (no installs needed).
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
Set-Location $PSScriptRoot
& $csc /nologo /target:winexe /platform:x64 /optimize+ /out:RamWidget.exe `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll RamWidget.cs
if ($LASTEXITCODE -eq 0) { Write-Host "Built $PSScriptRoot\RamWidget.exe" }

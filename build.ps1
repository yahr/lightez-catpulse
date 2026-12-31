# Builds CatPulse.exe with the compiler included in Windows. Close CatPulse first.
$ErrorActionPreference = 'Stop'
$fw = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$out = "$PSScriptRoot\CatPulse.exe"
$assets = "$PSScriptRoot\assets"
$flags = @('/nologo', '/target:winexe', '/optimize+', '/platform:x64', '/codepage:65001', "/lib:$fw,$fw\WPF",
  '/r:WindowsBase.dll', '/r:PresentationCore.dll', '/r:PresentationFramework.dll', '/r:System.Xaml.dll', '/r:UIAutomationTypes.dll',
  '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Management.dll', '/r:System.Xml.dll', '/r:System.Core.dll')
$source = "$PSScriptRoot\Cat.cs", "$PSScriptRoot\Resident.cs", "$PSScriptRoot\CatPulse.cs"

function Invoke-Compile([string]$target, [string[]]$extra) {
  & "$fw\csc.exe" @flags "/out:$target" @extra @source
  if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
}

# The program draws its own icon and sprites, so a first build renders them for the second.
New-Item -ItemType Directory -Force $assets | Out-Null
$draw = "$assets\draw.exe"
Invoke-Compile $draw @()
$p = Start-Process $draw -ArgumentList '--assets', "`"$assets`"" -Wait -PassThru
if ($p.ExitCode -ne 0) { throw 'Drawing the sprites failed' }
Remove-Item $draw
Invoke-Compile $out @("/win32icon:$assets\CatPulse.ico", "/resource:$assets\cats.png,cats.png", "/resource:$assets\tray.png,tray.png")
"Built $out"

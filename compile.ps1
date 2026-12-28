$ErrorActionPreference='Stop'
New-Item -Force -ItemType Directory -Path "$PSScriptRoot\checks","$PSScriptRoot\payload\OpenSSH" | Out-Null
Copy-Item "$PSScriptRoot\vendor\*" -Destination "$PSScriptRoot\payload\OpenSSH" -Force
Set-Location -LiteralPath "$PSScriptRoot\src"
$net="$env:windir\Microsoft.NET\Framework64\v4.0.30319"
$refs=@("/r:$net\WPF\PresentationFramework.dll","/r:$net\WPF\PresentationCore.dll","/r:$net\WPF\WindowsBase.dll","/r:$net\System.Xaml.dll","/r:$net\System.Windows.Forms.dll","/r:$net\System.Web.Extensions.dll","/r:$net\System.Security.dll","/r:$net\System.IO.Compression.dll","/r:$net\System.IO.Compression.FileSystem.dll")
$common=@('/nologo','/codepage:65001','/platform:x64','/optimize+','/resource:Studio.xaml,main.xaml','/resource:app.ico,app.ico','/resource:..\payload\askpass.exe,askpass.exe','/win32icon:app.ico') + $refs + @('Profiles.cs','SshTools.cs','SshHashes.cs','Vault.cs','DesktopBar.cs','Session.cs','Provision.cs','HyCloud.cs','Transfer.cs','App.cs')
& "$net\csc.exe" /nologo /codepage:65001 /target:exe /platform:x64 /optimize+ "/r:$net\System.Security.dll" '/out:..\payload\askpass.exe' AskPass.cs
if($LASTEXITCODE){throw 'AskPass build failed'}
& "$net\csc.exe" /target:winexe '/out:..\payload\DeskLink.exe' @common
if($LASTEXITCODE){throw 'Build failed'}
if(Test-Path 'Checks.cs'){
 & "$net\csc.exe" /target:exe /define:CHECKS /main:Checks /out:..\checks\Checks.exe @common Checks.cs
 if($LASTEXITCODE){throw 'Tests build failed'}
}



param([ValidatePattern('^[A-Za-z0-9.-]+\.exe$')][string]$InstallerName = 'HHCoverLetterSetup.exe')

$ErrorActionPreference = 'Stop'
$project = $PSScriptRoot
$repo = Split-Path $project
$runtime = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$csc = Join-Path $runtime 'csc.exe'
$wpf = Join-Path $runtime 'WPF'
$out = Join-Path $repo 'dist'
$stage = Join-Path $out 'app'
New-Item -ItemType Directory -Path $out,$stage -Force | Out-Null
$executable = Join-Path $stage 'HHCoverLetter.exe'
function Compile([string[]]$compilerArgs) {
    & $csc /nologo /optimize+ /target:winexe /platform:x64 /codepage:65001 @compilerArgs
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed' }
}
foreach ($name in 'server.mjs','batch.mjs','LICENSE') {
    Copy-Item -LiteralPath (Join-Path $repo $name) -Destination $stage -Force
}
$extension = Join-Path $stage 'extension'
New-Item -ItemType Directory -Path $extension -Force | Out-Null
Get-ChildItem -LiteralPath (Join-Path $repo 'extension') -File | Copy-Item -Destination $extension -Force
Compile @("/out:$executable", "/resource:$project\Window.xaml,Window.xaml", "/win32icon:$project\app.ico",
    "/r:$wpf\WindowsBase.dll", "/r:$wpf\PresentationCore.dll", "/r:$wpf\PresentationFramework.dll",
    '/r:System.Xaml.dll','/r:System.Net.Http.dll','/r:System.Web.Extensions.dll','/r:System.Security.dll',
    "$project\Dependencies.cs","$project\Desktop.cs")
$payload = Join-Path $out 'payload.zip'
Compress-Archive -LiteralPath @($executable,(Join-Path $stage 'server.mjs'),(Join-Path $stage 'batch.mjs'),(Join-Path $stage 'LICENSE'),$extension) -DestinationPath $payload -Force
$installer = Join-Path $out $InstallerName
Compile @("/out:$installer","/resource:$payload,payload.zip","/win32icon:$project\app.ico",
    '/r:System.Windows.Forms.dll','/r:System.IO.Compression.dll','/r:System.IO.Compression.FileSystem.dll','/r:Microsoft.CSharp.dll',
    "$project\Dependencies.cs","$project\Installer.cs")
Write-Output $installer




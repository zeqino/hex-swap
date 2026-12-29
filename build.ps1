param([switch]$Test)
$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
$fx = @('Microsoft.NET\Framework64\v4.0.30319','Microsoft.NET\Framework\v4.0.30319') |
  ForEach-Object { Join-Path $env:windir $_ } |
  Where-Object { Test-Path (Join-Path $_ 'csc.exe') } |
  Select-Object -First 1
if (-not $fx) { throw 'Cannot find .NET Framework 4.x csc.exe' }
$csc = Join-Path $fx 'csc.exe'
$outDir = if ($Test) { 'output' } else { 'dist' }
New-Item -ItemType Directory -Force -Path output,$outDir | Out-Null
& .\scripts\New-AppIcon.ps1 -Destination "$PSScriptRoot\output\HexSwap.ico"
$common = @('/nologo','/warn:4','/utf8output','/codepage:65001','/optimize+','/platform:anycpu',
  '/r:System.Management.dll','/r:System.Web.Extensions.dll','/r:System.Net.Http.dll',
  'src\Client.cs','src\Engine.cs','src\Demo.cs','src\GameLauncher.cs','src\Updater.cs')
if ($Test) {
    & $csc /target:exe /out:output\Tests.exe @common test\Tests.cs
    if ($LASTEXITCODE) { throw 'Test compilation failed' }
    & .\output\Tests.exe
    if ($LASTEXITCODE) { throw 'Tests failed' }
}
$catalog = Get-Content -Raw -Encoding UTF8 champions.json | ConvertFrom-Json
$writer = New-Object System.Resources.ResourceWriter (Join-Path $PSScriptRoot output\Heroes.resources)
try {
    foreach ($hero in $catalog.names.PSObject.Properties) {
        $id = $hero.Name
        $writer.AddResource("n$id", [string]$hero.Value.name)
        $writer.AddResource("t$id", [string]$hero.Value.title)
        $writer.AddResource("p$id", [IO.File]::ReadAllBytes("$PSScriptRoot\ui\icons\$id.png"))
    }
} finally { $writer.Close() }
$wpf = @('PresentationCore','PresentationFramework','WindowsBase') | ForEach-Object { "/r:$fx\WPF\$_.dll" }
$wpf += @('/r:System.Windows.Forms.dll','/r:System.Drawing.dll','src\HeroCatalog.cs','src\WishlistWindow.cs','src\HelpWindow.cs',
  '/win32icon:output\HexSwap.ico','/win32manifest:src\app.manifest')
$appOut = Join-Path $outDir 'HexSwap.exe'
& $csc /target:winexe "/out:$appOut" @common @wpf /r:System.Xaml.dll /resource:output\Heroes.resources,Heroes.resources /resource:src\Main.xaml,Main.xaml src\App.cs
if ($LASTEXITCODE) { throw 'App compilation failed' }
Get-Item $appOut | Format-Table FullName,Length
if ($Test) {
    & $csc /target:exe /main:WindowTests /out:output\WindowTests.exe @common @wpf "/r:$fx\WPF\UIAutomationProvider.dll" "/r:$fx\WPF\UIAutomationTypes.dll" /r:System.Xaml.dll /resource:output\Heroes.resources,Heroes.resources /resource:src\Main.xaml,Main.xaml src\App.cs test\WindowTests.cs
    if ($LASTEXITCODE) { throw 'Window test compilation failed' }
    & .\output\WindowTests.exe
    if ($LASTEXITCODE) { throw 'Window tests failed' }
}

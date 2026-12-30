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

$utf8NoBom = New-Object System.Text.UTF8Encoding $false
$sourceManifestPath = Join-Path $PSScriptRoot 'src\app.manifest'
$sourceManifestText = [IO.File]::ReadAllText($sourceManifestPath, $utf8NoBom)
[xml]$sourceManifestXml = $sourceManifestText
$srcIdentity = $sourceManifestXml.SelectSingleNode("/*[local-name()='assembly']/*[local-name()='assemblyIdentity']")
$srcExecLevel = $sourceManifestXml.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
$srcDpiAware = $sourceManifestXml.SelectSingleNode("//*[local-name()='dpiAwareness']")
if ($null -eq $srcIdentity -or $null -eq $srcExecLevel -or $null -eq $srcDpiAware) {
    throw 'src\app.manifest is missing required assemblyIdentity, requestedExecutionLevel, or dpiAwareness nodes.'
}
$manifestVersion = $srcIdentity.GetAttribute('version')
if ($srcExecLevel.GetAttribute('level') -cne 'requireAdministrator' -or $srcExecLevel.GetAttribute('uiAccess') -cne 'false') {
    throw "src\app.manifest must declare level='requireAdministrator' and uiAccess='false'."
}
if ($srcDpiAware.InnerText -notmatch 'PerMonitorV2') {
    throw 'src\app.manifest must declare PerMonitorV2 dpiAwareness.'
}

if ($Test) {
    $testManifestText = $sourceManifestText.Replace('level="requireAdministrator"', 'level="asInvoker"')
    if ($testManifestText -ceq $sourceManifestText -or $testManifestText -match 'requireAdministrator' -or $testManifestText -notmatch 'level="asInvoker"') {
        throw 'Failed to derive asInvoker test manifest from src\app.manifest.'
    }
    $manifestPath = Join-Path $PSScriptRoot 'output\app.test.manifest'
    [IO.File]::WriteAllText($manifestPath, $testManifestText, $utf8NoBom)
    $manifestArg = '/win32manifest:output\app.test.manifest'
    $expectedExecutionLevel = 'asInvoker'
} else {
    $manifestArg = '/win32manifest:src\app.manifest'
    $expectedExecutionLevel = 'requireAdministrator'
}

function Assert-EmbeddedManifest {
    param(
        [Parameter(Mandatory = $true)][string]$ExePath,
        [Parameter(Mandatory = $true)][string]$ExpectedLevel,
        [Parameter(Mandatory = $true)][string]$ExpectedVersion
    )
    if (-not ('HexSwapManifestInspector' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class HexSwapManifestInspector
{
    const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool FreeLibrary(IntPtr hModule);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr FindResource(IntPtr hModule, IntPtr lpName, IntPtr lpType);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr LockResource(IntPtr hResData);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

    public static string ReadEmbeddedManifest(string path)
    {
        IntPtr hMod = LoadLibraryEx(path, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE);
        if (hMod == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            IntPtr hRes = FindResource(hMod, (IntPtr)1, (IntPtr)24);
            if (hRes == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            uint size = SizeofResource(hMod, hRes);
            if (size == 0) throw new InvalidOperationException("Embedded manifest resource is empty.");
            IntPtr hLoaded = LoadResource(hMod, hRes);
            if (hLoaded == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr ptr = LockResource(hLoaded);
            if (ptr == IntPtr.Zero) throw new InvalidOperationException("Failed to lock manifest resource.");
            byte[] bytes = new byte[size];
            Marshal.Copy(ptr, bytes, 0, (int)size);
            return Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        }
        finally
        {
            FreeLibrary(hMod);
        }
    }
}
'@
    }
    $fullExePath = (Resolve-Path -LiteralPath $ExePath).Path
    $xmlText = [HexSwapManifestInspector]::ReadEmbeddedManifest($fullExePath)
    [xml]$xml = $xmlText
    $idNode = $xml.SelectSingleNode("/*[local-name()='assembly']/*[local-name()='assemblyIdentity']")
    $lvlNode = $xml.SelectSingleNode("//*[local-name()='requestedExecutionLevel']")
    $dpiNode = $xml.SelectSingleNode("//*[local-name()='dpiAwareness']")
    if ($null -eq $idNode -or $null -eq $lvlNode -or $null -eq $dpiNode) {
        throw "Embedded manifest in '$ExePath' is missing required nodes."
    }
    $ver = $idNode.GetAttribute('version')
    $lvl = $lvlNode.GetAttribute('level')
    $uiAccess = $lvlNode.GetAttribute('uiAccess')
    $dpi = $dpiNode.InnerText.Trim()
    if ($ver -cne $ExpectedVersion) {
        throw "Embedded manifest version mismatch in '$ExePath': got '$ver', expected '$ExpectedVersion'."
    }
    if ($lvl -cne $ExpectedLevel -or $uiAccess -cne 'false') {
        throw "Embedded manifest executionLevel mismatch in '$ExePath': got level='$lvl' uiAccess='$uiAccess', expected level='$ExpectedLevel' uiAccess='false'."
    }
    if ($dpi -notmatch 'PerMonitorV2') {
        throw "Embedded manifest in '$ExePath' does not declare PerMonitorV2 (got '$dpi')."
    }
    Write-Host "Verified embedded manifest ($ExePath): version=$ver, level=$lvl, dpiAwareness=$dpi"
}

& .\scripts\New-AppIcon.ps1 -Destination "$PSScriptRoot\output\HexSwap.ico"
$common = @('/nologo','/warn:4','/utf8output','/codepage:65001','/optimize+','/platform:anycpu',
  '/r:System.Management.dll','/r:System.Web.Extensions.dll','/r:System.Net.Http.dll',
  'src\Client.cs','src\Engine.cs','src\Floating.cs','src\Demo.cs','src\GameLauncher.cs','src\Updater.cs')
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
$wpf += @('/r:System.Windows.Forms.dll','/r:System.Drawing.dll','src\FocusCue.cs','src\HeroCatalog.cs','src\WishlistWindow.cs','src\HelpWindow.cs','src\FloatingWindow.cs','src\FloatingHost.cs','/resource:src\Floating.xaml,Floating.xaml',
  '/resource:data\tencent-hero-aliases.json,HeroAliases.json','/win32icon:output\HexSwap.ico',$manifestArg)
$appOut = Join-Path $outDir 'HexSwap.exe'
& $csc /target:winexe "/out:$appOut" @common @wpf /r:System.Xaml.dll /resource:output\Heroes.resources,Heroes.resources /resource:src\Main.xaml,Main.xaml src\App.cs
if ($LASTEXITCODE) { throw 'App compilation failed' }
Assert-EmbeddedManifest -ExePath $appOut -ExpectedLevel $expectedExecutionLevel -ExpectedVersion $manifestVersion
Get-Item $appOut | Format-Table FullName,Length
if ($Test) {
    & $csc /target:exe /main:WindowTests /out:output\WindowTests.exe @common @wpf "/r:$fx\WPF\UIAutomationProvider.dll" "/r:$fx\WPF\UIAutomationTypes.dll" /r:System.Xaml.dll /resource:output\Heroes.resources,Heroes.resources /resource:src\Main.xaml,Main.xaml src\App.cs test\WindowTests.cs
    if ($LASTEXITCODE) { throw 'Window test compilation failed' }
    Assert-EmbeddedManifest -ExePath 'output\WindowTests.exe' -ExpectedLevel 'asInvoker' -ExpectedVersion $manifestVersion
    & .\output\WindowTests.exe
    if ($LASTEXITCODE) { throw 'Window tests failed' }
}

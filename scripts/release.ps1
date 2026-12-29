<#
.SYNOPSIS
    Automated release helper for HexSwap (version validation, test execution,
    binary packaging, SHA256SUMS generation, release notes generation, and
    GitHub Release publishing).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('Check', 'TestDotNet', 'TestFixture', 'Package', 'Publish', 'DryRun')]
    [string]$Action,

    [string]$RepoRoot,
    [string]$AppCsPath,
    [string]$ManifestPath,
    [string]$BinaryPath,
    [string]$OutputDir,
    [string]$GitHubOutput,
    [string]$GitHubStepSummary,
    [string]$Repository,
    [string]$TargetSha,
    [switch]$SkipBuild,
    [switch]$SkipRemoteCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$Utf8NoBom = New-Object System.Text.UTF8Encoding $false

if (-not $RepoRoot) {
    $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
} else {
    $RepoRoot = (Resolve-Path $RepoRoot).Path
}
if (-not $AppCsPath) { $AppCsPath = Join-Path $RepoRoot 'src\App.cs' }
if (-not $ManifestPath) { $ManifestPath = Join-Path $RepoRoot 'src\app.manifest' }
if (-not $BinaryPath) { $BinaryPath = Join-Path $RepoRoot 'dist\HexSwap.exe' }
if (-not $OutputDir) { $OutputDir = Join-Path $RepoRoot 'output' }

function Write-Utf8NoBomFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$Content,
        [switch]$Append
    )
    $parent = Split-Path -Parent $Path
    if ($parent -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Force -Path $parent | Out-Null
    }
    if ($Append) {
        [System.IO.File]::AppendAllText($Path, $Content, $Utf8NoBom)
    } else {
        [System.IO.File]::WriteAllText($Path, $Content, $Utf8NoBom)
    }
}

function Format-CommandLineArg {
    param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Arg)
    if ($Arg.Length -eq 0) { return '""' }
    if ($Arg -notmatch '[\s"]') { return $Arg }
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append('"')
    $backslashes = 0
    for ($i = 0; $i -lt $Arg.Length; $i++) {
        $ch = $Arg[$i]
        if ($ch -eq '\') {
            $backslashes++
        } elseif ($ch -eq '"') {
            [void]$sb.Append('\', $backslashes * 2 + 1)
            [void]$sb.Append('"')
            $backslashes = 0
        } else {
            if ($backslashes -gt 0) {
                [void]$sb.Append('\', $backslashes)
                $backslashes = 0
            }
            [void]$sb.Append($ch)
        }
    }
    if ($backslashes -gt 0) {
        [void]$sb.Append('\', $backslashes * 2)
    }
    [void]$sb.Append('"')
    return $sb.ToString()
}

function Invoke-ProcessUtf8 {
    param(
        [Parameter(Mandatory = $true)][string]$FileName,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $RepoRoot
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FileName
    $psi.Arguments = ($Arguments | ForEach-Object { Format-CommandLineArg $_ }) -join ' '
    $psi.WorkingDirectory = $WorkingDirectory
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $Utf8NoBom
    $psi.StandardErrorEncoding = $Utf8NoBom

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $stdoutTask = $proc.StandardOutput.ReadToEndAsync()
        $stderrTask = $proc.StandardError.ReadToEndAsync()
        $proc.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $stdoutTask.GetAwaiter().GetResult()
            StdErr   = $stderrTask.GetAwaiter().GetResult()
        }
    } finally {
        $proc.Dispose()
    }
}

function Invoke-Git {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    return Invoke-ProcessUtf8 -FileName 'git' -Arguments (@('-c', 'core.quotepath=false', '-c', 'i18n.logOutputEncoding=utf-8') + $Arguments) -WorkingDirectory $RepoRoot
}

function Get-NormalizedTag {
    param([Parameter(Mandatory = $true)][string]$FullVersion)
    if ($FullVersion -notmatch '^(\d+)\.(\d+)\.(\d+)\.(\d+)$') {
        throw "Invalid 4-part version string: '$FullVersion'"
    }
    $major = $Matches[1]
    $minor = $Matches[2]
    $patch = $Matches[3]
    $revision = $Matches[4]
    if ([int]$revision -eq 0) {
        return "v$major.$minor.$patch"
    }
    return "v$major.$minor.$patch.$revision"
}

function Get-VersionInfo {
    if (-not (Test-Path -LiteralPath $AppCsPath)) {
        throw "Cannot find App.cs at '$AppCsPath'"
    }
    if (-not (Test-Path -LiteralPath $ManifestPath)) {
        throw "Cannot find app.manifest at '$ManifestPath'"
    }

    $appText = [System.IO.File]::ReadAllText($AppCsPath, $Utf8NoBom)
    $asmMatches = [regex]::Matches($appText, '\[assembly:\s*AssemblyVersion\("(\d+\.\d+\.\d+\.\d+)"\)\]')
    $fileMatches = [regex]::Matches($appText, '\[assembly:\s*AssemblyFileVersion\("(\d+\.\d+\.\d+\.\d+)"\)\]')

    if ($asmMatches.Count -ne 1) {
        throw "Expected exactly 1 AssemblyVersion attribute in '$AppCsPath', found $($asmMatches.Count)."
    }
    if ($fileMatches.Count -ne 1) {
        throw "Expected exactly 1 AssemblyFileVersion attribute in '$AppCsPath', found $($fileMatches.Count)."
    }

    $asmVersion = $asmMatches[0].Groups[1].Value
    $fileVersion = $fileMatches[0].Groups[1].Value

    $manifestText = [System.IO.File]::ReadAllText($ManifestPath, $Utf8NoBom)
    [xml]$manifestXml = $manifestText
    $identityNode = $manifestXml.SelectSingleNode("/*[local-name()='assembly']/*[local-name()='assemblyIdentity']")
    if ($null -eq $identityNode) {
        throw "Cannot find <assemblyIdentity> node in '$ManifestPath'."
    }
    $manifestVersion = $identityNode.GetAttribute('version')
    if ($manifestVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
        throw "Invalid assemblyIdentity version '$manifestVersion' in '$ManifestPath'."
    }

    if (($asmVersion -ne $fileVersion) -or ($asmVersion -ne $manifestVersion)) {
        throw "Version mismatch: AssemblyVersion='$asmVersion', AssemblyFileVersion='$fileVersion', app.manifest='$manifestVersion'. All three must match."
    }

    $tag = Get-NormalizedTag -FullVersion $asmVersion
    return [pscustomobject]@{
        FullVersion     = $asmVersion
        AssemblyVersion = $asmVersion
        FileVersion     = $fileVersion
        ManifestVersion = $manifestVersion
        Tag             = $tag
        Title           = "海克斯秒换 $tag"
    }
}

function Get-RepositorySlug {
    if ($Repository) { return $Repository.Trim() }
    if ($env:GITHUB_REPOSITORY) { return $env:GITHUB_REPOSITORY.Trim() }

    $remote = Invoke-Git -Arguments @('remote', 'get-url', 'origin')
    if ($remote.ExitCode -eq 0) {
        $url = $remote.StdOut.Trim()
        if ($url -match 'github\.com[:/]([^/]+/[^/\s]+?)(?:\.git)?$') {
            return $Matches[1]
        }
    }
    throw 'Unable to determine GitHub repository slug. Pass -Repository or set GITHUB_REPOSITORY.'
}

function Get-PreviousTag {
    param([Parameter(Mandatory = $true)][string]$CurrentTag)

    $merged = Invoke-Git -Arguments @('tag', '--merged', 'HEAD', '-l', 'v*', '--sort=-v:refname')
    $candidates = @()
    if ($merged.ExitCode -eq 0 -and $merged.StdOut.Trim()) {
        $candidates = $merged.StdOut -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne $CurrentTag }
    }
    if (-not $candidates -or $candidates.Count -eq 0) {
        $all = Invoke-Git -Arguments @('tag', '-l', 'v*', '--sort=-v:refname')
        if ($all.ExitCode -eq 0 -and $all.StdOut.Trim()) {
            $candidates = $all.StdOut -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { $_ -and $_ -ne $CurrentTag }
        }
    }
    if ($candidates -and $candidates.Count -gt 0) {
        return [string]$candidates[0]
    }
    return ''
}

function Test-ReleaseExists {
    param(
        [Parameter(Mandatory = $true)][string]$Tag,
        [Parameter(Mandatory = $true)][string]$RepoSlug
    )

    $localTag = Invoke-Git -Arguments @('rev-parse', '--verify', '--quiet', "refs/tags/$Tag")
    if ($localTag.ExitCode -eq 0) {
        return [pscustomobject]@{
            Exists = $true
            Reason = "Local git tag '$Tag' already exists."
        }
    }

    if ($SkipRemoteCheck) {
        return [pscustomobject]@{
            Exists = $false
            Reason = "Local git tag '$Tag' does not exist (remote check skipped)."
        }
    }

    $remoteTag = Invoke-Git -Arguments @('ls-remote', '--tags', 'origin', "refs/tags/$Tag")
    if ($remoteTag.ExitCode -ne 0) {
        throw "Failed to check remote tags on origin: $($remoteTag.StdErr.Trim())"
    }
    if ($remoteTag.StdOut.Trim()) {
        return [pscustomobject]@{
            Exists = $true
            Reason = "Remote git tag '$Tag' already exists on origin."
        }
    }

    $ghCmd = Get-Command gh -ErrorAction SilentlyContinue
    if (-not $ghCmd) {
        throw "GitHub CLI 'gh' is required to verify existing GitHub Releases."
    }
    $ghRes = Invoke-ProcessUtf8 -FileName $ghCmd.Source -Arguments @('release', 'view', $Tag, '--repo', $RepoSlug, '--json', 'tagName,url') -WorkingDirectory $RepoRoot
    if ($ghRes.ExitCode -eq 0) {
        return [pscustomobject]@{
            Exists = $true
            Reason = "GitHub Release '$Tag' already exists in $RepoSlug."
        }
    }
    $combined = "$($ghRes.StdErr) $($ghRes.StdOut)"
    if ($combined -match 'release not found|HTTP 404|Not Found') {
        return [pscustomobject]@{
            Exists = $false
            Reason = "Neither git tag nor GitHub Release '$Tag' exists yet."
        }
    }
    throw "Failed to check GitHub Release '$Tag' via gh (exit $($ghRes.ExitCode)): $($combined.Trim())"
}

function Resolve-OpenSslPath {
    $cmd = Get-Command openssl.exe -ErrorAction SilentlyContinue
    if (-not $cmd) {
        $cmd = Get-Command openssl -ErrorAction SilentlyContinue
    }
    if ($cmd -and $cmd.Source -and (Test-Path -LiteralPath $cmd.Source)) {
        return $cmd.Source
    }

    $candidates = @(
        'C:\Program Files\Git\usr\bin\openssl.exe',
        'C:\Program Files\Git\mingw64\bin\openssl.exe',
        'C:\Program Files\OpenSSL-Win64\bin\openssl.exe'
    )
    if ($env:ProgramFiles) {
        $candidates += (Join-Path $env:ProgramFiles 'Git\usr\bin\openssl.exe')
        $candidates += (Join-Path $env:ProgramFiles 'Git\mingw64\bin\openssl.exe')
        $candidates += (Join-Path $env:ProgramFiles 'OpenSSL-Win64\bin\openssl.exe')
    }
    foreach ($path in ($candidates | Select-Object -Unique)) {
        if (Test-Path -LiteralPath $path) {
            return $path
        }
    }
    throw 'Cannot locate openssl.exe in PATH or standard Git/OpenSSL installation paths.'
}

function Invoke-BuildScript {
    param([switch]$Test)
    $buildScript = Join-Path $RepoRoot 'build.ps1'
    if (-not (Test-Path -LiteralPath $buildScript)) {
        throw "Cannot find build script at '$buildScript'"
    }
    $argsList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $buildScript)
    if ($Test) { $argsList += '-Test' }

    # Always run build.ps1 under Windows PowerShell 5.1 (.NET Framework 4.x) so
    # New-AppIcon.ps1 can load WPF PresentationCore/WindowsBase assemblies cleanly.
    $ps51 = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $psExe = if (Test-Path -LiteralPath $ps51) { $ps51 } else { 'powershell.exe' }

    Write-Host "Running: $psExe $($argsList -join ' ')"
    & $psExe @argsList
    if ($LASTEXITCODE -ne 0) {
        $label = if ($Test) { 'build.ps1 -Test' } else { 'build.ps1' }
        throw "$label failed with exit code $LASTEXITCODE"
    }
}

function Assert-Sha256SumsFormat {
    param(
        [Parameter(Mandatory = $true)][string]$SumsPath,
        [Parameter(Mandatory = $true)][string]$ExpectedHash
    )
    if (-not (Test-Path -LiteralPath $SumsPath)) {
        throw "SHA256SUMS.txt not found at '$SumsPath'"
    }
    $bytes = [System.IO.File]::ReadAllBytes($SumsPath)
    if ($bytes.Length -ne 78) {
        throw "SHA256SUMS.txt must be exactly 78 bytes, got $($bytes.Length) bytes."
    }
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) {
        throw 'SHA256SUMS.txt must be UTF-8 without BOM.'
    }
    if ($bytes[$bytes.Length - 1] -ne 0x0A -or $bytes[$bytes.Length - 2] -eq 0x0D) {
        throw 'SHA256SUMS.txt must use LF line ending (not CRLF).'
    }
    $text = $Utf8NoBom.GetString($bytes)
    $expectedLine = "$ExpectedHash  HexSwap.exe`n"
    if ($text -cne $expectedLine) {
        throw "SHA256SUMS.txt content mismatch. Expected '$($expectedLine.TrimEnd())', got '$($text.TrimEnd())'."
    }
}

function Build-ReleaseNotes {
    param(
        [Parameter(Mandatory = $true)][string]$Tag,
        [Parameter(Mandatory = $true)][string]$PrevTag,
        [Parameter(Mandatory = $true)][string]$RepoSlug
    )
    $range = if ($PrevTag) { "$PrevTag..HEAD" } else { 'HEAD' }

    $commitsRes = Invoke-Git -Arguments @('log', $range, '--no-merges', '--pretty=format:%h%x09%s')
    if ($commitsRes.ExitCode -ne 0) {
        throw "Failed to collect git commits for range '$range': $($commitsRes.StdErr.Trim())"
    }
    $commitLines = @($commitsRes.StdOut -split "`r?`n" | Where-Object { $_.Trim() -ne '' })
    if ($commitLines.Count -eq 0) {
        $fallbackRes = Invoke-Git -Arguments @('log', $range, '--pretty=format:%h%x09%s')
        if ($fallbackRes.ExitCode -eq 0) {
            $commitLines = @($fallbackRes.StdOut -split "`r?`n" | Where-Object { $_.Trim() -ne '' })
        }
    }

    $mergesRes = Invoke-Git -Arguments @('log', $range, '--merges', '--pretty=format:%s')
    $prNumbers = New-Object System.Collections.Generic.List[string]
    if ($mergesRes.ExitCode -eq 0 -and $mergesRes.StdOut.Trim()) {
        foreach ($line in ($mergesRes.StdOut -split "`r?`n")) {
            if ($line -match '^Merge pull request #(\d+)\b') {
                $pr = $Matches[1]
                if (-not $prNumbers.Contains($pr)) {
                    $prNumbers.Add($pr)
                }
            }
        }
    }

    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add('### 更新内容')
    $lines.Add('')
    if ($commitLines.Count -gt 0) {
        foreach ($entry in $commitLines) {
            $parts = $entry -split "`t", 2
            if ($parts.Count -eq 2) {
                $lines.Add("- $($parts[1].Trim()) (``$($parts[0].Trim())``)")
            } else {
                $lines.Add("- $($entry.Trim())")
            }
        }
    } else {
        $lines.Add("- 发布 $Tag 版本。")
    }

    if ($prNumbers.Count -gt 0) {
        $prLinks = ($prNumbers | ForEach-Object { "[#$_](https://github.com/$RepoSlug/pull/$_)" }) -join '、'
        $lines.Add('')
        $lines.Add("关联 PR：$prLinks")
    }

    $lines.Add('')
    $lines.Add('### 下载与升级')
    $lines.Add('')
    if ($PrevTag) {
        $lines.Add("退出旧版后，下载下方的 ``HexSwap.exe`` 替换原文件。从 $PrevTag 升级会保留已有设置。需要校验文件时，可将 ``Get-FileHash .\HexSwap.exe -Algorithm SHA256`` 的结果与 ``SHA256SUMS.txt`` 比对。")
    } else {
        $lines.Add('退出旧版后，下载下方的 `HexSwap.exe` 替换原文件。需要校验文件时，可将 `Get-FileHash .\HexSwap.exe -Algorithm SHA256` 的结果与 `SHA256SUMS.txt` 比对。')
    }
    $lines.Add('')
    if ($PrevTag) {
        $lines.Add("[使用说明与截图](https://github.com/$RepoSlug/blob/$Tag/README.md) · [与 $PrevTag 对比](https://github.com/$RepoSlug/compare/$PrevTag...$Tag)")
    } else {
        $lines.Add("[使用说明与截图](https://github.com/$RepoSlug/blob/$Tag/README.md)")
    }
    $lines.Add('')
    $lines.Add('本次发布已通过 GitHub Actions 自动构建与检查（覆盖单元测试、WPF 窗口测试与本地 HTTPS 联调测试）。第三方自动化可能带来账号处罚风险，请遵守所在区服的规则。')

    return ($lines -join "`n") + "`n"
}

function Invoke-CheckAction {
    $ver = Get-VersionInfo
    $repoSlug = Get-RepositorySlug
    $prevTag = Get-PreviousTag -CurrentTag $ver.Tag
    $exists = Test-ReleaseExists -Tag $ver.Tag -RepoSlug $repoSlug
    $shouldRelease = -not $exists.Exists

    Write-Host "Version check passed:"
    Write-Host "  AssemblyVersion     : $($ver.AssemblyVersion)"
    Write-Host "  AssemblyFileVersion : $($ver.FileVersion)"
    Write-Host "  app.manifest        : $($ver.ManifestVersion)"
    Write-Host "  Normalized Tag      : $($ver.Tag)"
    Write-Host "  Release Title       : $($ver.Title)"
    Write-Host "  Previous Tag        : $(if ($prevTag) { $prevTag } else { '(none)' })"
    Write-Host "  Repository          : $repoSlug"
    Write-Host "  Release Check       : $($exists.Reason)"
    Write-Host "  Should Release      : $shouldRelease"

    if ($GitHubOutput) {
        $outLines = @(
            "version=$($ver.FullVersion)",
            "tag=$($ver.Tag)",
            "prev_tag=$prevTag",
            "title=$($ver.Title)",
            "should_release=$($shouldRelease.ToString().ToLowerInvariant())"
        )
        Write-Utf8NoBomFile -Path $GitHubOutput -Content (($outLines -join "`n") + "`n") -Append
    }

    if (-not $shouldRelease) {
        Write-Host "Skipping build and release because $($ver.Tag) is already published."
        if ($GitHubStepSummary) {
            $summary = "### Release Skipped`n`n- Target version: ``$($ver.FullVersion)`` (``$($ver.Tag)``)`n- Reason: $($exists.Reason)`n"
            Write-Utf8NoBomFile -Path $GitHubStepSummary -Content $summary -Append
        }
    }

    return [pscustomobject]@{
        Version       = $ver
        RepoSlug      = $repoSlug
        PrevTag       = $prevTag
        Exists        = $exists.Exists
        Reason        = $exists.Reason
        ShouldRelease = $shouldRelease
    }
}

function Invoke-TestDotNetAction {
    Invoke-BuildScript -Test
    Write-Host 'PASS .NET unit tests and WPF window tests.'
}

function Invoke-TestFixtureAction {
    $testsExe = Join-Path $RepoRoot 'output\Tests.exe'
    if (-not (Test-Path -LiteralPath $testsExe)) {
        throw "Expected '$testsExe' to exist before running fixture tests. Run -Action TestDotNet first."
    }

    $assetsScript = Join-Path $RepoRoot 'scripts\assets.js'
    $fixtureScript = Join-Path $RepoRoot 'test\fixture.js'
    $openssl = Resolve-OpenSslPath
    Write-Host "Using OpenSSL: $openssl"

    Push-Location $RepoRoot
    try {
        Write-Host 'Running: node --check scripts/assets.js'
        & node --check $assetsScript
        if ($LASTEXITCODE -ne 0) {
            throw "node --check scripts/assets.js failed with exit code $LASTEXITCODE"
        }

        Write-Host "Running: node test/fixture.js `"$openssl`""
        & node $fixtureScript $openssl
        if ($LASTEXITCODE -ne 0) {
            throw "node test/fixture.js failed with exit code $LASTEXITCODE"
        }

        Write-Host "Running: node test/fixture.js --reject-early `"$openssl`""
        & node $fixtureScript --reject-early $openssl
        if ($LASTEXITCODE -ne 0) {
            throw "node test/fixture.js --reject-early failed with exit code $LASTEXITCODE"
        }
    } finally {
        Pop-Location
    }

    Write-Host 'PASS Node.js syntax check and HTTPS fixture tests.'
}

function Invoke-PackageAction {
    $ver = Get-VersionInfo
    $repoSlug = Get-RepositorySlug
    $prevTag = Get-PreviousTag -CurrentTag $ver.Tag

    if (-not (Test-Path -LiteralPath $OutputDir)) {
        New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
    }

    if (-not $SkipBuild) {
        Invoke-BuildScript
    }

    if (-not (Test-Path -LiteralPath $BinaryPath)) {
        throw "Release binary not found at '$BinaryPath'"
    }

    $exeVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($BinaryPath).FileVersion
    if ($exeVersion -ne $ver.FullVersion) {
        throw "Binary FileVersion mismatch: '$BinaryPath' has FileVersion='$exeVersion', expected '$($ver.FullVersion)'."
    }
    Write-Host "Verified binary FileVersion: $exeVersion ($BinaryPath)"

    $sha256 = (Get-FileHash -LiteralPath $BinaryPath -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sha256 -notmatch '^[0-9a-f]{64}$') {
        throw "Unexpected SHA-256 format: '$sha256'"
    }

    $sumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'
    $sumsContent = "$sha256  HexSwap.exe`n"
    Write-Utf8NoBomFile -Path $sumsPath -Content $sumsContent
    Assert-Sha256SumsFormat -SumsPath $sumsPath -ExpectedHash $sha256
    Write-Host "Generated and verified $sumsPath (78 bytes, UTF-8 no BOM, LF): $($sumsContent.TrimEnd())"

    $notesPath = Join-Path $OutputDir 'release-notes.md'
    $notesContent = Build-ReleaseNotes -Tag $ver.Tag -PrevTag $prevTag -RepoSlug $repoSlug
    Write-Utf8NoBomFile -Path $notesPath -Content $notesContent
    Write-Host "Generated release notes at $notesPath"

    return [pscustomobject]@{
        Version    = $ver
        RepoSlug   = $repoSlug
        PrevTag    = $prevTag
        BinaryPath = $BinaryPath
        Sha256     = $sha256
        SumsPath   = $sumsPath
        NotesPath  = $notesPath
    }
}

function Invoke-PublishAction {
    $ver = Get-VersionInfo
    $repoSlug = Get-RepositorySlug
    $sumsPath = Join-Path $OutputDir 'SHA256SUMS.txt'
    $notesPath = Join-Path $OutputDir 'release-notes.md'

    if (-not (Test-Path -LiteralPath $BinaryPath)) {
        throw "Release binary not found at '$BinaryPath'"
    }
    if (-not (Test-Path -LiteralPath $notesPath)) {
        throw "Release notes not found at '$notesPath'"
    }

    $exeVersion = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($BinaryPath).FileVersion
    if ($exeVersion -ne $ver.FullVersion) {
        throw "Binary FileVersion mismatch before publish: '$exeVersion' != '$($ver.FullVersion)'."
    }
    $sha256 = (Get-FileHash -LiteralPath $BinaryPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Assert-Sha256SumsFormat -SumsPath $sumsPath -ExpectedHash $sha256

    if (-not $TargetSha) {
        $headRes = Invoke-Git -Arguments @('rev-parse', 'HEAD')
        if ($headRes.ExitCode -ne 0) {
            throw "Failed to resolve HEAD commit SHA: $($headRes.StdErr.Trim())"
        }
        $TargetSha = $headRes.StdOut.Trim()
    }

    Write-Host "Creating GitHub Release '$($ver.Title)' (tag: $($ver.Tag), target: $TargetSha)..."
    & gh release create $ver.Tag $BinaryPath $sumsPath `
        --repo $repoSlug `
        --target $TargetSha `
        --title $ver.Title `
        --notes-file $notesPath
    if ($LASTEXITCODE -ne 0) {
        throw "gh release create failed with exit code $LASTEXITCODE"
    }

    if ($GitHubStepSummary) {
        $summary = @(
            '### Release Published',
            '',
            "- Title: $($ver.Title)",
            "- Tag: ``$($ver.Tag)``",
            "- Version: ``$($ver.FullVersion)``",
            "- Target SHA: ``$TargetSha``",
            "- SHA-256: ``$sha256``",
            "- URL: https://github.com/$repoSlug/releases/tag/$($ver.Tag)",
            ''
        ) -join "`n"
        Write-Utf8NoBomFile -Path $GitHubStepSummary -Content $summary -Append
    }
}

switch ($Action) {
    'Check' {
        [void](Invoke-CheckAction)
    }
    'TestDotNet' {
        Invoke-TestDotNetAction
    }
    'TestFixture' {
        Invoke-TestFixtureAction
    }
    'Package' {
        [void](Invoke-PackageAction)
    }
    'Publish' {
        Invoke-PublishAction
    }
    'DryRun' {
        $check = Invoke-CheckAction
        $SkipBuild = $true
        $pkg = Invoke-PackageAction
        Write-Host ''
        Write-Host '=== DryRun Release Notes Preview ==='
        Write-Host ([System.IO.File]::ReadAllText($pkg.NotesPath, $Utf8NoBom))
        Write-Host '=== DryRun Publish Command (NOT executed) ==='
        Write-Host "gh release create $($pkg.Version.Tag) `"$($pkg.BinaryPath)`" `"$($pkg.SumsPath)`" --repo $($pkg.RepoSlug) --target <GITHUB_SHA> --title `"$($pkg.Version.Title)`" --notes-file `"$($pkg.NotesPath)`""
    }
}

$global:LASTEXITCODE = 0

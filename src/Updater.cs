using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace HexSwap
{
    internal enum UpdateCheckStatus
    {
        UpToDate,
        UpdateAvailable,
        Failed
    }

    internal enum UpdateApplyStatus
    {
        ReadyToRestart,
        PermissionDenied,
        Failed,
        Cancelled
    }

    internal enum UpdateStage
    {
        CheckingPermission,
        DownloadingChecksum,
        DownloadingBinary,
        Verifying,
        LaunchingUpdater
    }

    internal sealed class UpdateInfo
    {
        public string TagName { get; set; }
        public Version Version { get; set; }
        public string ReleaseUrl { get; set; }
        public string ExeDownloadUrl { get; set; }
        public long ExeSize { get; set; }
        public string SumsDownloadUrl { get; set; }
    }

    internal sealed class UpdateCheckResult
    {
        public UpdateCheckStatus Status { get; set; }
        public Version CurrentVersion { get; set; }
        public UpdateInfo Latest { get; set; }
        public string ErrorMessage { get; set; }
    }

    internal sealed class UpdateProgress
    {
        public UpdateStage Stage { get; set; }
        public int Percent { get; set; }
        public long BytesReceived { get; set; }
        public long TotalBytes { get; set; }
    }

    internal sealed class UpdateApplyResult
    {
        public UpdateApplyStatus Status { get; set; }
        public string ErrorMessage { get; set; }
        public string StagedPath { get; set; }
        public string FallbackUrl { get; set; }
    }

    internal interface IUpdater : IDisposable
    {
        Version CurrentVersion { get; }
        Task<UpdateCheckResult> CheckLatestAsync(CancellationToken token);
        Task<UpdateApplyResult> DownloadAndPrepareAsync(
            UpdateInfo release,
            string targetExePath,
            Action<UpdateProgress> onProgress,
            CancellationToken token);
        bool LaunchReplacement(
            string targetExePath,
            string stagedPath,
            int currentPid,
            out string errorMessage);
    }

    internal sealed class Updater : IUpdater
    {
        internal const string DefaultLatestReleaseApiUrl = "https://api.github.com/repos/zeqino/hex-swap/releases/latest";
        internal const string DefaultReleasesPageUrl = "https://github.com/zeqino/hex-swap/releases/latest";
        internal const string ExpectedExeAssetName = "HexSwap.exe";
        internal const string ExpectedSumsAssetName = "SHA256SUMS.txt";

        internal const int MaxReleaseJsonBytes = 512 * 1024;
        internal const int MaxChecksumBytes = 16 * 1024;
        internal const long MinBinaryBytes = 64 * 1024;
        internal const long MaxBinaryBytes = 32L * 1024 * 1024;

        static readonly HashSet<string> OfficialGitHubHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "api.github.com",
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com"
        };

        static readonly Regex Sha256LineRegex = new Regex(
            @"^([0-9a-fA-F]{64})(?:  \*| \*|  )(.+)$",
            RegexOptions.Compiled);

        static readonly Regex PrereleaseTagRegex = new Regex(
            @"^[vV]?\d+\.\d+\.\d+(?:\.\d+)?-[0-9A-Za-z.\-]+$",
            RegexOptions.Compiled);

        readonly HttpClient http;
        readonly string latestReleaseApiUrl;
        readonly Uri allowedTestOrigin;
        bool disposed;

        internal TimeSpan CheckTimeout = TimeSpan.FromSeconds(8);
        internal TimeSpan DownloadTimeout = TimeSpan.FromSeconds(90);
        internal Func<string, bool> WritePermissionTester = CanWriteToDirectory;

        public Version CurrentVersion { get; private set; }

        public Updater()
            : this(GetCurrentAppVersion(), DefaultLatestReleaseApiUrl, null)
        {
        }

        internal Updater(Version currentVersion, string latestReleaseApiUrl, Uri allowedTestOrigin)
        {
            CurrentVersion = NormalizeVersion(currentVersion ?? GetCurrentAppVersion());
            this.latestReleaseApiUrl = String.IsNullOrEmpty(latestReleaseApiUrl)
                ? DefaultLatestReleaseApiUrl
                : latestReleaseApiUrl;
            this.allowedTestOrigin = allowedTestOrigin;

            // Strictly standard HTTPS client, completely isolated from LCU loopback TLS bypass.
            var handler = new HttpClientHandler
            {
                SslProtocols = SslProtocols.None,
                UseProxy = true,
                AllowAutoRedirect = true,
                UseCookies = false
            };
            http = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            http.DefaultRequestHeaders.UserAgent.Clear();
            http.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("HexSwap", FormatVersionNumber(CurrentVersion)));
        }

        internal static Version GetCurrentAppVersion()
        {
            var asm = Assembly.GetExecutingAssembly();
            var attr = Attribute.GetCustomAttribute(asm, typeof(AssemblyFileVersionAttribute)) as AssemblyFileVersionAttribute;
            if (attr != null)
            {
                Version parsed;
                string unused;
                if (TryParseVersionTag(attr.Version, out parsed, out unused))
                    return parsed;
            }
            return NormalizeVersion(asm.GetName().Version);
        }

        internal static Version NormalizeVersion(Version version)
        {
            if (version == null) return new Version(0, 0, 0, 0);
            return new Version(
                Math.Max(0, version.Major),
                Math.Max(0, version.Minor),
                Math.Max(0, version.Build),
                Math.Max(0, version.Revision));
        }

        internal static string FormatVersionNumber(Version version)
        {
            var v = NormalizeVersion(version);
            if (v.Revision == 0)
                return v.Major.ToString(CultureInfo.InvariantCulture) + "." +
                    v.Minor.ToString(CultureInfo.InvariantCulture) + "." +
                    v.Build.ToString(CultureInfo.InvariantCulture);
            return v.Major.ToString(CultureInfo.InvariantCulture) + "." +
                v.Minor.ToString(CultureInfo.InvariantCulture) + "." +
                v.Build.ToString(CultureInfo.InvariantCulture) + "." +
                v.Revision.ToString(CultureInfo.InvariantCulture);
        }

        internal static string FormatVersionTag(Version version)
        {
            return "v" + FormatVersionNumber(version);
        }

        internal static bool IsPrereleaseTag(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            return PrereleaseTagRegex.IsMatch(raw.Trim());
        }

        internal static bool TryParseVersionTag(string raw, out Version version, out string normalizedTag)
        {
            version = null;
            normalizedTag = null;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s.IndexOf('-') >= 0 || s.IndexOf('+') >= 0) return false;
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
                s = s.Substring(1);
            if (s.Length == 0) return false;

            string[] parts = s.Split('.');
            if (parts.Length != 3 && parts.Length != 4) return false;
            int[] nums = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                string part = parts[i];
                if (part.Length == 0 || part.Length > 9) return false;
                for (int j = 0; j < part.Length; j++)
                {
                    if (part[j] < '0' || part[j] > '9') return false;
                }
                int value;
                if (!Int32.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) || value < 0)
                    return false;
                nums[i] = value;
            }
            version = new Version(nums[0], nums[1], nums[2], nums[3]);
            normalizedTag = FormatVersionTag(version);
            return true;
        }

        internal static bool TryNormalizeVersionTag(string raw, out string normalizedTag)
        {
            Version unused;
            return TryParseVersionTag(raw, out unused, out normalizedTag);
        }

        internal static bool IsSameVersionTag(string a, string b)
        {
            Version va, vb;
            string na, nb;
            if (TryParseVersionTag(a, out va, out na) && TryParseVersionTag(b, out vb, out nb))
                return va == vb;
            return false;
        }

        internal static bool IsOfficialGitHubUrl(string url)
        {
            if (String.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            return IsOfficialGitHubUri(uri);
        }

        internal static bool IsOfficialGitHubUri(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (!String.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!uri.IsDefaultPort || !String.IsNullOrEmpty(uri.UserInfo))
                return false;
            return OfficialGitHubHosts.Contains(uri.Host);
        }

        internal bool IsAllowedUrl(string url)
        {
            if (String.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            return IsAllowedUri(uri);
        }

        internal bool IsAllowedUri(Uri uri)
        {
            if (IsOfficialGitHubUri(uri)) return true;
            if (allowedTestOrigin != null && uri != null && uri.IsAbsoluteUri)
            {
                bool isLoopbackTest =
                    String.Equals(allowedTestOrigin.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(allowedTestOrigin.Host, "localhost", StringComparison.OrdinalIgnoreCase);
                if (isLoopbackTest &&
                    String.Equals(uri.Scheme, allowedTestOrigin.Scheme, StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(uri.Host, allowedTestOrigin.Host, StringComparison.OrdinalIgnoreCase) &&
                    uri.Port == allowedTestOrigin.Port)
                {
                    return true;
                }
            }
            return false;
        }

        internal static bool TryParseSha256Sums(string content, string targetFileName, out string sha256Hex)
        {
            sha256Hex = null;
            if (String.IsNullOrWhiteSpace(content) || String.IsNullOrWhiteSpace(targetFileName))
                return false;

            string cleaned = content.TrimStart('\uFEFF');
            string[] lines = cleaned.Split('\n');
            string found = null;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                if (String.IsNullOrWhiteSpace(line)) continue;
                var match = Sha256LineRegex.Match(line);
                if (!match.Success) continue;

                string entryName = match.Groups[2].Value.TrimEnd(' ', '\t');
                if (entryName.StartsWith("./", StringComparison.Ordinal))
                    entryName = entryName.Substring(2);
                if (!String.Equals(entryName, targetFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                string hash = match.Groups[1].Value.ToLowerInvariant();
                if (found != null && !String.Equals(found, hash, StringComparison.Ordinal))
                    return false;
                found = hash;
            }
            if (found == null) return false;
            sha256Hex = found;
            return true;
        }

        internal static bool CanWriteToDirectory(string directory)
        {
            if (String.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return false;
            string probe = Path.Combine(directory,
                ExpectedExeAssetName + ".writecheck." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0);
                    stream.Flush();
                }
                File.Delete(probe);
                return true;
            }
            catch (UnauthorizedAccessException) { DeleteQuiet(probe); return false; }
            catch (IOException) { DeleteQuiet(probe); return false; }
            catch (SecurityException) { DeleteQuiet(probe); return false; }
        }

        internal static bool VerifyStagedExecutable(string filePath, string expectedSha256Hex, out string errorMessage)
        {
            errorMessage = null;
            if (String.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                errorMessage = "下载的临时文件不存在";
                return false;
            }
            if (String.IsNullOrWhiteSpace(expectedSha256Hex) || expectedSha256Hex.Length != 64)
            {
                errorMessage = "校验值格式无效";
                return false;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.Length <= MinBinaryBytes)
                {
                    errorMessage = "安装包体积异常，已取消更新";
                    return false;
                }
                if (info.Length > MaxBinaryBytes)
                {
                    errorMessage = "安装包体积超出 32 MB 限制，已取消更新";
                    return false;
                }

                using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    int b0 = stream.ReadByte();
                    int b1 = stream.ReadByte();
                    if (b0 != 0x4D || b1 != 0x5A)
                    {
                        errorMessage = "下载文件不是有效的 Windows 可执行程序（PE 文件头无效）";
                        return false;
                    }
                    stream.Position = 0;
                    using (var sha = SHA256.Create())
                    {
                        byte[] digest = sha.ComputeHash(stream);
                        string actual = ToLowerHex(digest);
                        if (!String.Equals(actual, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            errorMessage = "SHA-256 校验未通过，已删除临时文件";
                            return false;
                        }
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = "校验安装包失败：" + ex.Message;
                return false;
            }
        }

        static string ToLowerHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        static void DeleteQuiet(string path)
        {
            if (String.IsNullOrEmpty(path)) return;
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception) { }
        }

        internal static void CleanupResidualFiles(string currentExePath)
        {
            if (String.IsNullOrWhiteSpace(currentExePath)) return;
            try
            {
                string dir = Path.GetDirectoryName(currentExePath);
                string exeName = Path.GetFileName(currentExePath);
                if (String.IsNullOrEmpty(dir) || String.IsNullOrEmpty(exeName) || !Directory.Exists(dir))
                    return;

                DeleteQuiet(Path.Combine(dir, exeName + ".old"));
                foreach (string pattern in new[] { exeName + ".update.*.tmp", exeName + ".writecheck.*.tmp" })
                {
                    try
                    {
                        string[] files = Directory.GetFiles(dir, pattern);
                        for (int i = 0; i < files.Length; i++)
                            DeleteQuiet(files[i]);
                    }
                    catch (Exception) { }
                }
            }
            catch (Exception) { }
        }

        // Static pure-ASCII replacement script. All dynamic paths and PID are passed strictly
        // through ProcessStartInfo.EnvironmentVariables (never interpolated into source code).
        internal static string BuildReplacementScript()
        {
            return
                "$ErrorActionPreference = 'Stop'\r\n" +
                "$pidRaw = $env:HEXSWAP_PID\r\n" +
                "$target = $env:HEXSWAP_TARGET\r\n" +
                "$staged = $env:HEXSWAP_STAGED\r\n" +
                "$backup = $env:HEXSWAP_BACKUP\r\n" +
                "$noLaunch = ($env:HEXSWAP_NO_LAUNCH -eq '1')\r\n" +
                "$self = $MyInvocation.MyCommand.Path\r\n" +
                "function Remove-Quiet([string]$p) {\r\n" +
                "  if ($p -and (Test-Path -LiteralPath $p)) {\r\n" +
                "    try { Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue } catch {}\r\n" +
                "  }\r\n" +
                "}\r\n" +
                "try {\r\n" +
                "  $oldPid = 0\r\n" +
                "  if ([int]::TryParse($pidRaw, [ref]$oldPid) -and $oldPid -gt 0) {\r\n" +
                "    $deadline = [DateTime]::UtcNow.AddSeconds(15)\r\n" +
                "    while ([DateTime]::UtcNow -lt $deadline) {\r\n" +
                "      $proc = Get-Process -Id $oldPid -ErrorAction SilentlyContinue\r\n" +
                "      if ($null -eq $proc) { break }\r\n" +
                "      Start-Sleep -Milliseconds 150\r\n" +
                "    }\r\n" +
                "    if ($null -ne (Get-Process -Id $oldPid -ErrorAction SilentlyContinue)) {\r\n" +
                "      exit 1\r\n" +
                "    }\r\n" +
                "  }\r\n" +
                "  if (-not $target -or -not $staged -or -not $backup) { exit 2 }\r\n" +
                "  if (-not (Test-Path -LiteralPath $staged)) { exit 3 }\r\n" +
                "  $movedOld = $false\r\n" +
                "  if (Test-Path -LiteralPath $target) {\r\n" +
                "    for ($i = 0; $i -lt 20; $i++) {\r\n" +
                "      try {\r\n" +
                "        Remove-Quiet $backup\r\n" +
                "        Move-Item -LiteralPath $target -Destination $backup -Force\r\n" +
                "        $movedOld = $true\r\n" +
                "        break\r\n" +
                "      } catch {\r\n" +
                "        Start-Sleep -Milliseconds 200\r\n" +
                "      }\r\n" +
                "    }\r\n" +
                "    if (-not $movedOld) { exit 4 }\r\n" +
                "  }\r\n" +
                "  $movedNew = $false\r\n" +
                "  for ($i = 0; $i -lt 10; $i++) {\r\n" +
                "    try {\r\n" +
                "      Move-Item -LiteralPath $staged -Destination $target -Force\r\n" +
                "      $movedNew = $true\r\n" +
                "      break\r\n" +
                "    } catch {\r\n" +
                "      Start-Sleep -Milliseconds 200\r\n" +
                "    }\r\n" +
                "  }\r\n" +
                "  if (-not $movedNew) {\r\n" +
                "    if ($movedOld -and (Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $target)) {\r\n" +
                "      try { Move-Item -LiteralPath $backup -Destination $target -Force } catch {}\r\n" +
                "    }\r\n" +
                "    exit 5\r\n" +
                "  }\r\n" +
                "  if (-not $noLaunch) {\r\n" +
                "    $workDir = Split-Path -Parent $target\r\n" +
                "    Start-Process -FilePath $target -WorkingDirectory $workDir\r\n" +
                "  }\r\n" +
                "  Remove-Quiet $backup\r\n" +
                "} finally {\r\n" +
                "  Remove-Quiet $self\r\n" +
                "}\r\n";
        }

        internal static ProcessStartInfo CreateReplacementStartInfo(
            string scriptPath,
            string targetExePath,
            string stagedPath,
            string backupPath,
            int currentPid,
            bool noLaunch = false)
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string ps51 = String.IsNullOrEmpty(sysDir)
                ? "powershell.exe"
                : Path.Combine(sysDir, @"WindowsPowerShell\v1.0\powershell.exe");
            string fileName = File.Exists(ps51) ? ps51 : "powershell.exe";

            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.EnvironmentVariables["HEXSWAP_PID"] = currentPid.ToString(CultureInfo.InvariantCulture);
            psi.EnvironmentVariables["HEXSWAP_TARGET"] = targetExePath;
            psi.EnvironmentVariables["HEXSWAP_STAGED"] = stagedPath;
            psi.EnvironmentVariables["HEXSWAP_BACKUP"] = backupPath;
            if (noLaunch)
                psi.EnvironmentVariables["HEXSWAP_NO_LAUNCH"] = "1";
            else if (psi.EnvironmentVariables.ContainsKey("HEXSWAP_NO_LAUNCH"))
                psi.EnvironmentVariables.Remove("HEXSWAP_NO_LAUNCH");
            return psi;
        }

        public bool LaunchReplacement(
            string targetExePath,
            string stagedPath,
            int currentPid,
            out string errorMessage)
        {
            errorMessage = null;
            if (String.IsNullOrWhiteSpace(targetExePath) || String.IsNullOrWhiteSpace(stagedPath) || !File.Exists(stagedPath))
            {
                errorMessage = "缺少已校验的更新文件";
                return false;
            }
            string scriptPath = Path.Combine(Path.GetTempPath(),
                "HexSwap-update-" + Guid.NewGuid().ToString("N") + ".ps1");
            string backupPath = targetExePath + ".old";
            try
            {
                File.WriteAllText(scriptPath, BuildReplacementScript(), new UTF8Encoding(false));
                var psi = CreateReplacementStartInfo(scriptPath, targetExePath, stagedPath, backupPath, currentPid, false);
                var proc = Process.Start(psi);
                if (proc == null)
                {
                    DeleteQuiet(scriptPath);
                    errorMessage = "无法启动更新替换进程";
                    return false;
                }
                proc.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                DeleteQuiet(scriptPath);
                errorMessage = "启动替换脚本失败：" + ex.Message;
                return false;
            }
        }

        internal UpdateCheckResult ParseReleaseJson(string json)
        {
            if (String.IsNullOrWhiteSpace(json))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "服务器返回空的更新信息"
                };
            }

            Dictionary<string, object> root;
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = MaxReleaseJsonBytes };
                root = serializer.DeserializeObject(json.TrimStart('\uFEFF')) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "无法解析版本信息"
                };
            }
            if (root == null)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "版本信息格式无效"
                };
            }

            if (ReadBool(root, "draft") || ReadBool(root, "prerelease"))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentVersion = CurrentVersion
                };
            }

            string rawTag = ReadString(root, "tag_name");
            if (String.IsNullOrWhiteSpace(rawTag))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "发布信息缺少版本号"
                };
            }

            if (IsPrereleaseTag(rawTag))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentVersion = CurrentVersion
                };
            }

            Version latestVersion;
            string normalizedTag;
            if (!TryParseVersionTag(rawTag, out latestVersion, out normalizedTag))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "无法识别发布版本号"
                };
            }

            if (latestVersion <= CurrentVersion)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.UpToDate,
                    CurrentVersion = CurrentVersion
                };
            }

            string releaseUrl = ReadString(root, "html_url");
            if (String.IsNullOrWhiteSpace(releaseUrl))
                releaseUrl = DefaultReleasesPageUrl;
            else if (!IsAllowedUrl(releaseUrl))
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "发布页链接未通过官方域名校验"
                };
            }

            string exeUrl = null;
            long exeSize = 0;
            string sumsUrl = null;

            object rawAssets;
            if (root.TryGetValue("assets", out rawAssets))
            {
                var assets = rawAssets as object[];
                if (assets != null)
                {
                    for (int i = 0; i < assets.Length; i++)
                    {
                        var asset = assets[i] as Dictionary<string, object>;
                        if (asset == null) continue;
                        string name = ReadString(asset, "name");
                        string url = ReadString(asset, "browser_download_url");
                        if (String.Equals(name, ExpectedExeAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!String.IsNullOrWhiteSpace(url) && !IsAllowedUrl(url))
                            {
                                return new UpdateCheckResult
                                {
                                    Status = UpdateCheckStatus.Failed,
                                    CurrentVersion = CurrentVersion,
                                    ErrorMessage = "安装包链接未通过官方域名校验"
                                };
                            }
                            exeUrl = url;
                            exeSize = ReadLong(asset, "size");
                        }
                        else if (String.Equals(name, ExpectedSumsAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!String.IsNullOrWhiteSpace(url) && !IsAllowedUrl(url))
                            {
                                return new UpdateCheckResult
                                {
                                    Status = UpdateCheckStatus.Failed,
                                    CurrentVersion = CurrentVersion,
                                    ErrorMessage = "校验文件链接未通过官方域名校验"
                                };
                            }
                            sumsUrl = url;
                        }
                    }
                }
            }

            return new UpdateCheckResult
            {
                Status = UpdateCheckStatus.UpdateAvailable,
                CurrentVersion = CurrentVersion,
                Latest = new UpdateInfo
                {
                    TagName = normalizedTag,
                    Version = latestVersion,
                    ReleaseUrl = releaseUrl,
                    ExeDownloadUrl = exeUrl,
                    ExeSize = exeSize,
                    SumsDownloadUrl = sumsUrl
                }
            };
        }

        static bool ReadBool(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict.TryGetValue(key, out val) && val is bool && (bool)val;
        }

        static string ReadString(Dictionary<string, object> dict, string key)
        {
            object val;
            return dict.TryGetValue(key, out val) ? val as string : null;
        }

        static long ReadLong(Dictionary<string, object> dict, string key)
        {
            object val;
            if (!dict.TryGetValue(key, out val) || val == null) return 0;
            try { return Convert.ToInt64(val, CultureInfo.InvariantCulture); }
            catch (Exception) { return 0; }
        }

        static string DescribeHttpStatus(HttpStatusCode code, HttpResponseHeaders headers)
        {
            int numeric = (int)code;
            if (numeric == 429) return "请求过于频繁，请稍后重试";
            if (code == HttpStatusCode.Forbidden)
            {
                IEnumerable<string> remaining;
                if (headers != null && headers.TryGetValues("X-RateLimit-Remaining", out remaining))
                {
                    foreach (string val in remaining)
                    {
                        if (String.Equals(val, "0", StringComparison.Ordinal))
                            return "GitHub API 访问频率受限，请稍后重试";
                    }
                }
                return "访问受限（HTTP 403）";
            }
            if (code == HttpStatusCode.NotFound) return "未找到发布记录（HTTP 404）";
            return "服务器返回 HTTP " + numeric.ToString(CultureInfo.InvariantCulture);
        }

        async Task<string> FetchLimitedTextAsync(string url, string acceptHeader, int maxBytes, TimeSpan timeout, CancellationToken token)
        {
            if (!IsAllowedUrl(url))
                throw new InvalidOperationException("请求链接未通过官方域名白名单校验");

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                cts.CancelAfter(timeout);
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (!String.IsNullOrEmpty(acceptHeader))
                        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptHeader));

                    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (response.RequestMessage != null && response.RequestMessage.RequestUri != null &&
                            !IsAllowedUri(response.RequestMessage.RequestUri))
                            throw new InvalidOperationException("重定向目标不在官方域名白名单内");

                        if (!response.IsSuccessStatusCode)
                            throw new HttpRequestException(DescribeHttpStatus(response.StatusCode, response.Headers));

                        long? declaredLength = response.Content.Headers.ContentLength;
                        if (declaredLength.HasValue && declaredLength.Value > maxBytes)
                            throw new InvalidOperationException("响应内容超出体积上限");

                        using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var bufferStream = new MemoryStream())
                        {
                            byte[] chunk = new byte[4096];
                            int total = 0;
                            while (true)
                            {
                                int read = await stream.ReadAsync(chunk, 0, chunk.Length, cts.Token).ConfigureAwait(false);
                                if (read <= 0) break;
                                total += read;
                                if (total > maxBytes)
                                    throw new InvalidOperationException("响应内容超出体积上限");
                                bufferStream.Write(chunk, 0, read);
                            }
                            return Encoding.UTF8.GetString(bufferStream.GetBuffer(), 0, (int)bufferStream.Length);
                        }
                    }
                }
            }
        }

        public async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken token)
        {
            if (disposed)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "更新服务已关闭"
                };
            }
            try
            {
                string json = await FetchLimitedTextAsync(
                    latestReleaseApiUrl,
                    "application/vnd.github+json",
                    MaxReleaseJsonBytes,
                    CheckTimeout,
                    token).ConfigureAwait(false);
                return ParseReleaseJson(json);
            }
            catch (OperationCanceledException)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = token.IsCancellationRequested ? "已取消检查" : "检查超时"
                };
            }
            catch (HttpRequestException ex)
            {
                string msg = String.IsNullOrWhiteSpace(ex.Message) ? "网络连接失败" : ex.Message;
                if (msg.IndexOf("An error occurred while sending", StringComparison.OrdinalIgnoreCase) >= 0)
                    msg = "网络连接失败";
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = msg
                };
            }
            catch (InvalidOperationException ex)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = ex.Message
                };
            }
            catch (Exception)
            {
                return new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = CurrentVersion,
                    ErrorMessage = "网络连接失败"
                };
            }
        }

        public async Task<UpdateApplyResult> DownloadAndPrepareAsync(
            UpdateInfo release,
            string targetExePath,
            Action<UpdateProgress> onProgress,
            CancellationToken token)
        {
            string fallbackUrl = release != null && !String.IsNullOrWhiteSpace(release.ReleaseUrl)
                ? release.ReleaseUrl
                : DefaultReleasesPageUrl;

            if (disposed)
            {
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "更新服务已关闭",
                    FallbackUrl = fallbackUrl
                };
            }
            if (release == null || String.IsNullOrWhiteSpace(release.ExeDownloadUrl) ||
                String.IsNullOrWhiteSpace(release.SumsDownloadUrl))
            {
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "发布版本缺少安装包或 SHA256SUMS.txt 校验文件",
                    FallbackUrl = fallbackUrl
                };
            }
            if (!IsAllowedUrl(release.ExeDownloadUrl) || !IsAllowedUrl(release.SumsDownloadUrl))
            {
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "下载地址未通过官方域名白名单校验",
                    FallbackUrl = fallbackUrl
                };
            }
            if (String.IsNullOrWhiteSpace(targetExePath))
            {
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "无法确定当前程序路径",
                    FallbackUrl = fallbackUrl
                };
            }

            string targetDir = Path.GetDirectoryName(targetExePath);
            string exeName = Path.GetFileName(targetExePath);

            if (onProgress != null)
                onProgress(new UpdateProgress { Stage = UpdateStage.CheckingPermission, Percent = 0 });

            Func<string, bool> checkWrite = WritePermissionTester ?? CanWriteToDirectory;
            if (!checkWrite(targetDir))
            {
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.PermissionDenied,
                    ErrorMessage = "当前目录无写入权限，已为你打开发布页手动下载替换",
                    FallbackUrl = fallbackUrl
                };
            }

            string stagedPath = null;
            try
            {
                if (onProgress != null)
                    onProgress(new UpdateProgress { Stage = UpdateStage.DownloadingChecksum, Percent = 0 });

                string sumsContent = await FetchLimitedTextAsync(
                    release.SumsDownloadUrl,
                    null,
                    MaxChecksumBytes,
                    CheckTimeout,
                    token).ConfigureAwait(false);

                string expectedHash;
                if (!TryParseSha256Sums(sumsContent, ExpectedExeAssetName, out expectedHash))
                {
                    return new UpdateApplyResult
                    {
                        Status = UpdateApplyStatus.Failed,
                        ErrorMessage = "SHA256SUMS.txt 格式无效或缺少 HexSwap.exe 校验值",
                        FallbackUrl = fallbackUrl
                    };
                }

                stagedPath = Path.Combine(targetDir,
                    exeName + ".update." + Guid.NewGuid().ToString("N") + ".tmp");

                if (onProgress != null)
                    onProgress(new UpdateProgress { Stage = UpdateStage.DownloadingBinary, Percent = 0, BytesReceived = 0, TotalBytes = release.ExeSize });

                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    cts.CancelAfter(DownloadTimeout);
                    using (var request = new HttpRequestMessage(HttpMethod.Get, release.ExeDownloadUrl))
                    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (response.RequestMessage != null && response.RequestMessage.RequestUri != null &&
                            !IsAllowedUri(response.RequestMessage.RequestUri))
                        {
                            DeleteQuiet(stagedPath);
                            return new UpdateApplyResult
                            {
                                Status = UpdateApplyStatus.Failed,
                                ErrorMessage = "下载重定向目标不在官方域名白名单内",
                                FallbackUrl = fallbackUrl
                            };
                        }

                        if (!response.IsSuccessStatusCode)
                        {
                            DeleteQuiet(stagedPath);
                            return new UpdateApplyResult
                            {
                                Status = UpdateApplyStatus.Failed,
                                ErrorMessage = "下载安装包失败（" + DescribeHttpStatus(response.StatusCode, response.Headers) + "）",
                                FallbackUrl = fallbackUrl
                            };
                        }

                        long totalBytes = response.Content.Headers.ContentLength ?? release.ExeSize;
                        if (totalBytes > MaxBinaryBytes)
                        {
                            DeleteQuiet(stagedPath);
                            return new UpdateApplyResult
                            {
                                Status = UpdateApplyStatus.Failed,
                                ErrorMessage = "安装包体积超过 32 MB 上限",
                                FallbackUrl = fallbackUrl
                            };
                        }

                        using (var netStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fileStream = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
                        {
                            byte[] buffer = new byte[8192];
                            long received = 0;
                            int lastReportedPercent = -1;
                            while (true)
                            {
                                int read = await netStream.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false);
                                if (read <= 0) break;
                                received += read;
                                if (received > MaxBinaryBytes)
                                {
                                    fileStream.Close();
                                    DeleteQuiet(stagedPath);
                                    return new UpdateApplyResult
                                    {
                                        Status = UpdateApplyStatus.Failed,
                                        ErrorMessage = "安装包体积超过 32 MB 上限",
                                        FallbackUrl = fallbackUrl
                                    };
                                }
                                await fileStream.WriteAsync(buffer, 0, read, cts.Token).ConfigureAwait(false);
                                if (onProgress != null && totalBytes > 0)
                                {
                                    int pct = (int)Math.Min(100L, received * 100L / totalBytes);
                                    if (pct != lastReportedPercent)
                                    {
                                        lastReportedPercent = pct;
                                        onProgress(new UpdateProgress
                                        {
                                            Stage = UpdateStage.DownloadingBinary,
                                            Percent = pct,
                                            BytesReceived = received,
                                            TotalBytes = totalBytes
                                        });
                                    }
                                }
                            }
                            await fileStream.FlushAsync(cts.Token).ConfigureAwait(false);
                        }
                    }
                }

                if (onProgress != null)
                    onProgress(new UpdateProgress { Stage = UpdateStage.Verifying, Percent = 100 });

                string verifyError;
                if (!VerifyStagedExecutable(stagedPath, expectedHash, out verifyError))
                {
                    DeleteQuiet(stagedPath);
                    return new UpdateApplyResult
                    {
                        Status = UpdateApplyStatus.Failed,
                        ErrorMessage = verifyError,
                        FallbackUrl = fallbackUrl
                    };
                }

                if (onProgress != null)
                    onProgress(new UpdateProgress { Stage = UpdateStage.LaunchingUpdater, Percent = 100 });

                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.ReadyToRestart,
                    StagedPath = stagedPath,
                    FallbackUrl = fallbackUrl
                };
            }
            catch (OperationCanceledException)
            {
                DeleteQuiet(stagedPath);
                if (token.IsCancellationRequested)
                {
                    return new UpdateApplyResult
                    {
                        Status = UpdateApplyStatus.Cancelled,
                        ErrorMessage = "已取消更新",
                        FallbackUrl = fallbackUrl
                    };
                }
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "下载更新超时，请稍后重试或手动下载",
                    FallbackUrl = fallbackUrl
                };
            }
            catch (HttpRequestException ex)
            {
                DeleteQuiet(stagedPath);
                string msg = String.IsNullOrWhiteSpace(ex.Message) ? "网络下载失败" : ex.Message;
                if (msg.IndexOf("An error occurred while sending", StringComparison.OrdinalIgnoreCase) >= 0)
                    msg = "网络下载失败";
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = msg,
                    FallbackUrl = fallbackUrl
                };
            }
            catch (InvalidOperationException ex)
            {
                DeleteQuiet(stagedPath);
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = ex.Message,
                    FallbackUrl = fallbackUrl
                };
            }
            catch (Exception ex)
            {
                DeleteQuiet(stagedPath);
                return new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = "更新失败：" + ex.Message,
                    FallbackUrl = fallbackUrl
                };
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            http.Dispose();
        }
    }
}

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HexSwap
{
    internal enum LaunchResult { Requested, AlreadyRunning, NotInstalled, Cancelled, Failed }

    internal static class GameLauncher
    {
        const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\";

        internal static bool IsRunning()
        {
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            foreach (var name in new[] { "LeagueClientUx", "LeagueClient", "League of Legends" })
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    foreach (var process in processes)
                    {
                        try { if (process.SessionId == session) return true; }
                        catch (InvalidOperationException) { } // Exited during discovery.
                    }
                }
                finally { foreach (var process in processes) process.Dispose(); }
            }
            return false;
        }

        // Extract only the executable. Never forward arguments from registry commands.
        internal static string ParseWeGamePath(string value)
        {
            var match = Regex.Match(value ?? "",
                @"^\s*""?([a-z]:\\[^""\r\n]*\\wegame\.exe)""?(?:\s*,\s*-?\d+|\s+""?%1""?)?\s*$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return match.Success ? match.Groups[1].Value : null;
        }

        static string FindWeGame()
        {
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
            {
                foreach (var name in new[] { "WeGame", "WeGameFormal" })
                using (var key = machine.OpenSubKey(Uninstall + name))
                {
                    if (key == null) continue;
                    var path = ParseWeGamePath(key.GetValue("DisplayIcon") as string);
                    if (File.Exists(path)) return path;
                }
                using (var key = machine.OpenSubKey(@"SOFTWARE\Classes\wegame\shell\open\command"))
                {
                    if (key == null) continue;
                    var path = ParseWeGamePath(key.GetValue(null) as string);
                    if (File.Exists(path)) return path;
                }
            }
            return null;
        }

        internal static string NormalizeInstallRoot(string root)
        {
            if (String.IsNullOrWhiteSpace(root) || !Regex.IsMatch(root, @"^[A-Za-z]:\\") ||
                root.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
                return null;
            string normalized = root.TrimEnd('\\', '/');
            if (normalized.Length == 2 && normalized[1] == ':') normalized += "\\";
            return normalized;
        }

        internal static ProcessStartInfo BuildStartInfo(string weGame, string root)
        {
            if (weGame == null) return null;
            // StartFor selects League in WeGame. AutoLaunch requests the actual game start.
            string args = "--StartFor=26";
            string normalized = NormalizeInstallRoot(root);
            if (normalized != null && File.Exists(Path.Combine(normalized, @"LeagueClient\LeagueClient.exe")))
            {
                string addPath = normalized.EndsWith("\\", StringComparison.Ordinal) ? normalized + "\\" : normalized;
                args += " --AddPath=\"" + addPath + "\"";
            }
            return new ProcessStartInfo(weGame, args + " --AutoLaunch=1") {
                WorkingDirectory = Path.GetDirectoryName(weGame), UseShellExecute = true
            };
        }

        internal static ProcessStartInfo Resolve()
        {
            var root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Tencent\LOL", "InstallPath", null) as string;
            return BuildStartInfo(FindWeGame(), root);
        }

        internal static LaunchResult Start()
        {
            try
            {
                if (IsRunning()) return LaunchResult.AlreadyRunning;
                var info = Resolve();
                if (info == null) return LaunchResult.NotInstalled;
                using (Process.Start(info)) { }
                return LaunchResult.Requested;
            }
            catch (Win32Exception ex)
            {
                return ex.NativeErrorCode == 1223 ? LaunchResult.Cancelled : LaunchResult.Failed;
            }
            catch (Exception) { return LaunchResult.Failed; }
        }
    }
}

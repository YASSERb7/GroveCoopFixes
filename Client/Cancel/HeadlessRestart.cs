using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace GroveCoopFixes
{
    // Headless only. After a CANCEL RAID the headless closes for a clean start. Fika's Headless Manager starts it again by
    // itself; a headless started by hand (no manager) would stay closed. Then a small helper script starts it again:
    //  - only when no FikaHeadlessManager process runs (with a manager: nothing new happens);
    //  - the script waits until THIS headless process has fully closed (max 2 min), then waits 5 s more;
    //  - right before starting it checks again: no manager, and no other game started with the same -token (profile);
    //    if either is there it does nothing;
    //  - it starts the same program with the same command line (same profile, same server, same settings).
    // Worst case if every check failed: a second headless copy starts and can't connect; no raid or player is touched.
    internal static class HeadlessRestart
    {
        internal static bool ManagerRunning()
        {
            try { return Process.GetProcessesByName("FikaHeadlessManager").Length > 0; }
            catch { return true; }   // can't tell: behave like before (no restart)
        }

        // Called once at start: a warning for server owners whose CANCEL RAID would close the headless for good before 1.1.0.
        internal static void CheckAtStart()
        {
            if (!ManagerRunning())
                Plugin.Log.LogInfo("Headless started without Fika's Headless Manager: after a CANCEL RAID this headless restarts itself.");
        }

        internal static void StartAfterExit()
        {
            try
            {
                var exe = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) throw new FileNotFoundException("own program not found");
                var args = ArgsOf(Environment.CommandLine);
                var token = TokenOf(args);
                if (string.IsNullOrEmpty(token)) throw new InvalidOperationException("no -token in the command line");
                var dir = Path.GetDirectoryName(exe);
                var script = Path.Combine(Path.GetTempPath(), "grove-coop-fixes-headless-restart.ps1");
                var pid = Process.GetCurrentProcess().Id;
                // literal here-strings: no part of the command line is read as PowerShell code
                var ps = new StringBuilder()
                    .AppendLine("$ErrorActionPreference = 'SilentlyContinue'")
                    .AppendLine($"Wait-Process -Id {pid} -Timeout 120")
                    .AppendLine("Start-Sleep -Seconds 5")
                    .AppendLine("if (Get-Process -Name FikaHeadlessManager) { exit }")
                    .AppendLine("$token = @'").AppendLine(token).AppendLine("'@")
                    .AppendLine("$same = Get-CimInstance Win32_Process -Filter \"Name='EscapeFromTarkov.exe'\" | Where-Object { $_.CommandLine -and $_.CommandLine.Contains('-token=' + $token) }")
                    .AppendLine("if ($same) { exit }")
                    .AppendLine("$exe = @'").AppendLine(exe).AppendLine("'@")
                    .AppendLine("$dir = @'").AppendLine(dir).AppendLine("'@")
                    .AppendLine("$args0 = @'").AppendLine(args).AppendLine("'@")
                    .AppendLine("Start-Process -FilePath $exe -WorkingDirectory $dir -ArgumentList $args0 -WindowStyle Minimized")
                    .ToString();
                File.WriteAllText(script, ps, new UTF8Encoding(false));
                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                Plugin.Log.LogInfo("Cancel raid: closing the headless - no Fika Headless Manager found, it starts itself again in a few seconds.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("Cancel raid: closing the headless - it could not plan its own restart (" + ex.Message + "). Start it again by hand.");
            }
        }

        // The command line without the program path (kept exactly as it was given).
        internal static string ArgsOf(string commandLine)
        {
            var c = (commandLine ?? "").TrimStart();
            if (c.StartsWith("\""))
            {
                var end = c.IndexOf('"', 1);
                return end < 0 ? "" : c.Substring(end + 1).Trim();
            }
            var space = c.IndexOf(' ');
            return space < 0 ? "" : c.Substring(space + 1).Trim();
        }

        private static string TokenOf(string args)
        {
            var i = args.IndexOf("-token=", StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            var start = i + 7;
            var end = start;
            while (end < args.Length && !char.IsWhiteSpace(args[end]) && args[end] != '"') end++;
            return args.Substring(start, end - start);
        }
    }
}

#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace VideoCutter.Services
{
    public static class TempWorkspaceManager
    {
        private const string SessionPrefix = "BCUT_run_";
        private static readonly object Sync = new object();
        private static string _sessionDir;

        public static string GetSessionDir()
        {
            lock (Sync)
            {
                if (!string.IsNullOrEmpty(_sessionDir) && Directory.Exists(_sessionDir))
                    return _sessionDir;

                SweepOrphanSessions();
                _sessionDir = Path.Combine(Path.GetTempPath(), $"{SessionPrefix}{Environment.ProcessId}");
                Directory.CreateDirectory(_sessionDir);
                return _sessionDir;
            }
        }

        public static string CreateSameDriveExportTemp(string preferredDir)
        {
            string name = ".bcut_tmp_" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                if (!string.IsNullOrEmpty(preferredDir) && Directory.Exists(preferredDir))
                {
                    string p = Path.Combine(preferredDir, name);
                    Directory.CreateDirectory(p);
                    return p;
                }
            }
            catch { }

            string fallback = Path.Combine(GetSessionDir(), name);
            Directory.CreateDirectory(fallback);
            return fallback;
        }

        public static void CleanupCurrentSession()
        {
            lock (Sync)
            {
                if (string.IsNullOrEmpty(_sessionDir)) return;
                try
                {
                    if (Directory.Exists(_sessionDir))
                        Directory.Delete(_sessionDir, true);
                }
                catch { }
                _sessionDir = null;
            }
        }

        public static void SweepOrphanSessions()
        {
            try
            {
                string tempRoot = Path.GetTempPath();
                foreach (string dir in Directory.GetDirectories(tempRoot, SessionPrefix + "*"))
                {
                    string folderName = Path.GetFileName(dir);
                    var m = Regex.Match(folderName, @"^BCUT_run_(\d+)$");
                    if (!m.Success) continue;

                    if (int.TryParse(m.Groups[1].Value, out int pid) && pid != Environment.ProcessId)
                    {
                        bool alive = false;
                        try { using var proc = Process.GetProcessById(pid); alive = !proc.HasExited; }
                        catch { alive = false; }

                        if (!alive)
                        {
                            try { Directory.Delete(dir, true); } catch { }
                        }
                    }
                }
            }
            catch { }
        }
    }
}
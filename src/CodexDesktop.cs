using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodexQuotaAutopilot
{
    internal static class DesktopCodex
    {
        private sealed class Installation
        {
            public string Exe;
            public string Aumid;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PROCESSENTRY32W
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetApplicationUserModelId(IntPtr hProcess, ref uint appModelIdLength, StringBuilder appModelId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool QueryFullProcessImageNameW(IntPtr hProcess, uint flags, StringBuilder filename, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

        private static Installation cachedInst;
        private static readonly object InstLock = new object();

        private static Installation Discover()
        {
            lock (InstLock)
            {
                if (cachedInst != null && File.Exists(cachedInst.Exe)) return cachedInst;
            }

            Installation found = null;
            try
            {
                string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                if (File.Exists(ps))
                {
                    string script =
                        "[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false); " +
                        "$p = Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1; " +
                        "if ($p) { [xml]$m = Get-Content -LiteralPath (Join-Path $p.InstallLocation 'AppxManifest.xml'); " +
                        "$a = @($m.Package.Applications.Application)[0]; " +
                        "[Console]::Out.WriteLine((Join-Path $p.InstallLocation $a.Executable)); " +
                        "[Console]::Out.WriteLine($p.PackageFamilyName + '!' + $a.Id) }";
                    string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
                    ProcessStartInfo psi = new ProcessStartInfo(ps, "-NoProfile -NonInteractive -EncodedCommand " + encoded);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.StandardOutputEncoding = Encoding.UTF8;
                    using (Process p = Process.Start(psi))
                    {
                        if (p != null)
                        {
                            bool exited = p.WaitForExit(15000);
                            string output = exited ? p.StandardOutput.ReadToEnd() : "";
                            if (!exited) { try { p.Kill(); } catch { } }
                            string[] lines = output.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                            if (lines.Length >= 1)
                            {
                                string exe = lines[0].Trim();
                                string aumid = lines.Length >= 2 ? lines[1].Trim() : null;
                                if (exe.Length > 0 && File.Exists(exe))
                                {
                                    found = new Installation { Exe = exe, Aumid = string.IsNullOrEmpty(aumid) ? null : aumid };
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            if (found == null)
            {
                try
                {
                    string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string[] rels = new string[] { @"Programs\Codex\Codex.exe", @"OpenAI\Codex\Codex.exe", @"Programs\ChatGPT\ChatGPT.exe" };
                    foreach (string rel in rels)
                    {
                        string path = Path.Combine(local, rel);
                        if (File.Exists(path))
                        {
                            found = new Installation { Exe = path };
                            break;
                        }
                    }
                }
                catch
                {
                }
            }

            if (found != null)
            {
                lock (InstLock) { cachedInst = found; }
            }
            return found;
        }

        public static HashSet<int> FindRunningPids(string preferredProcessName)
        {
            HashSet<int> pids = new HashSet<int>();
            string primary = NormalizeProcName(preferredProcessName);
            if (!string.IsNullOrEmpty(primary))
            {
                CollectPidsByName(primary, pids);
            }
            if (pids.Count == 0 && !string.Equals(primary, "Codex", StringComparison.OrdinalIgnoreCase))
            {
                CollectPidsByName("Codex", pids);
            }
            if (pids.Count == 0 && !string.Equals(primary, "ChatGPT", StringComparison.OrdinalIgnoreCase))
            {
                CollectPidsByName("ChatGPT", pids);
            }
            return pids;
        }

        public static bool IsRunning(string preferredProcessName)
        {
            return FindRunningPids(preferredProcessName).Count > 0;
        }

        private static string NormalizeProcName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "";
            string trimmed = name.Trim();
            if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - 4);
            return trimmed;
        }

        private static void CollectPidsByName(string procName, HashSet<int> pids)
        {
            Process[] all = null;
            try
            {
                all = Process.GetProcessesByName(procName);
                foreach (Process p in all)
                {
                    try
                    {
                        if (!p.HasExited) pids.Add(p.Id);
                    }
                    catch { }
                }
            }
            catch
            {
            }
            finally
            {
                if (all != null)
                {
                    foreach (Process p in all)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
        }

        private static bool MatchesInstallation(Process process, Installation inst)
        {
            IntPtr h = OpenProcess(0x1000, false, process.Id);
            if (h == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!string.IsNullOrEmpty(inst.Aumid))
                {
                    try
                    {
                        uint len = 0;
                        int r = GetApplicationUserModelId(h, ref len, null);
                        if (r == 122 && len > 0)
                        {
                            StringBuilder sb = new StringBuilder((int)len);
                            if (GetApplicationUserModelId(h, ref len, sb) == 0)
                                return string.Equals(sb.ToString(), inst.Aumid, StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    catch (EntryPointNotFoundException)
                    {
                    }
                }
                StringBuilder fn = new StringBuilder(1024);
                uint n = (uint)fn.Capacity;
                if (QueryFullProcessImageNameW(h, 0, fn, ref n))
                    return string.Equals(fn.ToString(), inst.Exe, StringComparison.OrdinalIgnoreCase);
                return false;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        private static bool HasExited(Process p)
        {
            try { return p.HasExited; }
            catch { return false; }
        }

        private static List<Process> FindDesktopProcesses(Installation inst)
        {
            List<Process> result = new List<Process>();
            string procName = Path.GetFileNameWithoutExtension(inst.Exe);
            Process[] all;
            try { all = Process.GetProcessesByName(procName); }
            catch { return result; }
            foreach (Process p in all)
            {
                try
                {
                    if (HasExited(p)) { p.Dispose(); continue; }
                    if (MatchesInstallation(p, inst)) result.Add(p);
                    else p.Dispose();
                }
                catch { try { p.Dispose(); } catch { } }
            }
            return result;
        }

        private static int CountRunning(Installation inst)
        {
            List<Process> list = FindDesktopProcesses(inst);
            int count = list.Count;
            foreach (Process p in list) { try { p.Dispose(); } catch { } }
            return count;
        }

        private static void IncludeDescendants(List<Process> processes)
        {
            List<int[]> pairs = new List<int[]>();
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap != IntPtr.Zero && snap != new IntPtr(-1))
            {
                try
                {
                    PROCESSENTRY32W entry = new PROCESSENTRY32W();
                    entry.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32W));
                    if (Process32FirstW(snap, ref entry))
                    {
                        do { pairs.Add(new int[] { (int)entry.th32ProcessID, (int)entry.th32ParentProcessID }); }
                        while (Process32NextW(snap, ref entry));
                    }
                }
                finally { CloseHandle(snap); }
            }

            Dictionary<int, List<int>> children = new Dictionary<int, List<int>>();
            foreach (int[] pair in pairs)
            {
                List<int> list;
                if (!children.TryGetValue(pair[1], out list))
                {
                    list = new List<int>();
                    children[pair[1]] = list;
                }
                list.Add(pair[0]);
            }

            Dictionary<int, bool> included = new Dictionary<int, bool>();
            foreach (Process p in processes) included[p.Id] = true;
            int myPid = Process.GetCurrentProcess().Id;
            for (int index = 0; index < processes.Count; index++)
            {
                Process parent = processes[index];
                if (parent.Id == myPid) continue;
                DateTime parentStart;
                try
                {
                    if (HasExited(parent)) continue;
                    parentStart = parent.StartTime;
                }
                catch { continue; }
                List<int> childIds;
                if (!children.TryGetValue(parent.Id, out childIds)) continue;
                foreach (int id in childIds)
                {
                    if (included.ContainsKey(id)) continue;
                    Process child = null;
                    try
                    {
                        child = Process.GetProcessById(id);
                        if (HasExited(child) || child.StartTime < parentStart) { child.Dispose(); continue; }
                        processes.Add(child);
                        included[id] = true;
                        child = null;
                    }
                    catch { }
                    finally { if (child != null) { try { child.Dispose(); } catch { } } }
                }
            }
        }

        public static string Stop(out bool wasRunning)
        {
            wasRunning = false;
            Installation inst = Discover();
            if (inst == null) return "未找到 Codex 桌面版安装。";
            List<Process> procs;
            try { procs = FindDesktopProcesses(inst); }
            catch (Exception ex) { return "无法检查 Codex 客户端进程：" + ex.Message; }

            wasRunning = procs.Count > 0;
            try
            {
                if (wasRunning)
                {
                    IncludeDescendants(procs);
                    foreach (Process p in procs)
                    {
                        try { if (!HasExited(p)) p.Kill(); } catch { }
                    }
                    DateTime deadline = DateTime.Now.AddSeconds(30);
                    while (DateTime.Now < deadline)
                    {
                        bool anyAlive = false;
                        foreach (Process p in procs) { if (!HasExited(p)) { anyAlive = true; break; } }
                        if (!anyAlive && CountRunning(inst) == 0) break;
                        Thread.Sleep(150);
                    }
                    if (CountRunning(inst) > 0)
                        return "Codex 客户端未能在 30 秒内退出，请手动结束后再试。";
                }
            }
            finally
            {
                foreach (Process p in procs) { try { p.Dispose(); } catch { } }
            }
            return null;
        }

        public static string Start()
        {
            Installation inst = Discover();
            if (inst == null) return "未找到 Codex 桌面版安装。";
            try
            {
                ProcessStartInfo psi;
                if (!string.IsNullOrEmpty(inst.Aumid))
                {
                    string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                    psi = new ProcessStartInfo(explorer, "shell:AppsFolder\\" + inst.Aumid);
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                }
                else
                {
                    psi = new ProcessStartInfo(inst.Exe);
                    psi.UseShellExecute = true;
                }
                using (Process launched = Process.Start(psi)) { }
            }
            catch (Exception ex)
            {
                return "无法启动 Codex 客户端：" + ex.Message;
            }
            DateTime deadline = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < deadline)
            {
                if (CountRunning(inst) > 0) return null;
                Thread.Sleep(250);
            }
            return "Codex 客户端未能在 20 秒内启动。";
        }

        public static string StartWithRetry()
        {
            string err = null;
            for (int i = 0; i < 3; i++)
            {
                err = Start();
                if (err == null) return null;
                Thread.Sleep(2000);
            }
            return err;
        }

        public static string Restart(out bool wasRunning)
        {
            string err = Stop(out wasRunning);
            if (err != null) return err;
            return StartWithRetry();
        }
    }
}

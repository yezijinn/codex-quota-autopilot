using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CodexQuotaAutopilot
{
    internal sealed class AutoContinueEngine
    {
        private sealed class BusyPauseException : Exception { }
        private sealed class StopEngineException : Exception { }

        private struct WindowInfo
        {
            public IntPtr Hwnd;
            public int Left, Top, Width, Height;
            public string Title;
            public long Area;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X, Y;
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT point);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;
        private const int SW_MINIMIZE = 6;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const byte VK_CONTROL = 0x11;
        private const byte VK_V = 0x56;
        private const byte VK_RETURN = 0x0D;

        private readonly Func<List<AccountData>> getAccounts;
        private readonly Func<List<AccountData>> refreshAccountsSync;
        private readonly Func<string, string, bool> switchAndRestartSync;
        private readonly Func<string, string> displayNameOf;
        private readonly Action<string> onLog;
        private readonly Action<string> onStatus;
        private readonly Func<IntPtr> getWidgetHwnd;

        private readonly object stateLock = new object();
        private volatile bool running;
        private volatile bool stopRequested;
        private Thread workerThread;

        private static string CooldownPath
        {
            get { return Path.Combine(AppPaths.DataDir, "cooldown.json"); }
        }

        private static string LogPath
        {
            get { return Path.Combine(AppPaths.DataDir, "auto_continue.log"); }
        }

        public bool IsRunning { get { return running; } }

        public AutoContinueEngine(
            Func<List<AccountData>> getAccounts,
            Func<List<AccountData>> refreshAccountsSync,
            Func<string, string, bool> switchAndRestartSync,
            Func<string, string> displayNameOf,
            Action<string> onLog,
            Action<string> onStatus,
            Func<IntPtr> getWidgetHwnd)
        {
            this.getAccounts = getAccounts;
            this.refreshAccountsSync = refreshAccountsSync;
            this.switchAndRestartSync = switchAndRestartSync;
            this.displayNameOf = displayNameOf;
            this.onLog = onLog;
            this.onStatus = onStatus;
            this.getWidgetHwnd = getWidgetHwnd;
        }

        public void Start()
        {
            lock (stateLock)
            {
                if (running) return;
                stopRequested = false;
                running = true;
                workerThread = new Thread(ThreadMain);
                workerThread.IsBackground = true;
                workerThread.Name = "AutoContinueEngine";
                workerThread.Start();
            }
        }

        public void Stop()
        {
            Thread toJoin = null;
            lock (stateLock)
            {
                stopRequested = true;
                toJoin = workerThread;
            }
            if (toJoin != null && toJoin != Thread.CurrentThread)
            {
                try { toJoin.Join(1500); } catch { }
            }
        }

        private void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;
            try
            {
                File.AppendAllText(LogPath, line + "\r\n", new UTF8Encoding(false));
            }
            catch
            {
            }
            if (onLog != null)
            {
                try { onLog(line); } catch { }
            }
        }

        private void SetStatus(string text)
        {
            if (onStatus != null)
            {
                try { onStatus(text); } catch { }
            }
        }

        private static long NowUnix()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        private void CheckStop()
        {
            if (stopRequested) throw new StopEngineException();
        }

        private void ThreadMain()
        {
            try
            {
                AutoConfig cfg = AutoConfig.Load();
                string info;
                string initialText = cfg.LoadContinueText(out info);
                Log("============================================================");
                Log("原生自动续跑已启动（OCR引擎：" + WinRtOcr.EngineLanguage + "），目标对话「" + cfg.ConversationKeyword + "」，文本：" + info);
                if (string.IsNullOrEmpty(initialText)) Log("警告：继续文本为空，将回退发送“继续”");

                while (!stopRequested)
                {
                    try
                    {
                        RunCycle(cfg);
                        if (stopRequested) break;
                        // Codex 未运行或单轮结束时，每 5 秒检测一次
                        SleepChecked(5, null);
                    }
                    catch (BusyPauseException)
                    {
                        Log("停止识别已结束，重新开始识别流程");
                    }
                    catch (StopEngineException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Log("自动续跑异常：" + ex.Message);
                        if (!SleepChecked(5, "出现异常，5 秒后重试")) break;
                    }
                }
            }
            finally
            {
                lock (stateLock)
                {
                    running = false;
                    workerThread = null;
                }
                SetStatus("自动续跑未运行");
                Log("自动续跑已停止");
            }
        }

        private void RunCycle(AutoConfig cfg)
        {
            // 步骤 1：检查 Codex 客户端是否正在运行
            HashSet<int> pids = DesktopCodex.FindRunningPids(cfg.CodexProcess);
            if (pids.Count == 0)
            {
                SetStatus("步骤1：等待 Codex 客户端启动");
                return;
            }

            WindowInfo win;
            if (!FindMainWindow(pids, out win))
            {
                Log("步骤1：已检测到 Codex 进程，等待主窗口出现…");
                SleepChecked(3, "等待 Codex 主窗口");
                return;
            }

            Log("步骤1：Codex 正在运行（窗口 " + win.Width + "x" + win.Height + "）");
            EnsureForeground(win, 6);
            Thread.Sleep(350);
            FindMainWindow(DesktopCodex.FindRunningPids(cfg.CodexProcess), out win);

            List<AccountData> accounts = getAccounts();
            if (accounts == null || accounts.Count == 0)
            {
                accounts = refreshAccountsSync();
            }
            AccountData current = FindCurrent(accounts);
            if (current == null)
            {
                Log("未识别到当前活跃账号，请确认 ~/.codex/auth.json 存在且已在账号列表中");
                SleepChecked(5, "等待当前账号信息");
                return;
            }

            Dictionary<string, long> cooldown = LoadCooldown();
            long now = NowUnix();

            // 步骤 2：判断当前 5 小时额度是否已耗尽（客户端底部提示优先，其次 API 数据）
            SetStatus("步骤2：检查当前额度");
            List<OcrLineItem> lines = RecognizeChecked(win, cfg, "步骤2检查额度");
            if (lines.Count == 0)
            {
                Log("步骤2：未能识别到窗口文字，稍后重试");
                SleepChecked(2, "识别为空，等待重试");
                return;
            }

            OcrLineItem banner = DetectExhaustedBanner(lines);
            bool needSwitch = false;
            if (banner != null)
            {
                Log("步骤2：客户端窗口提示额度已用完（" + banner.Text + "），记录账号 " + Label(current) + " 冷却 " + cfg.ExhaustedCooldownSec + " 秒");
                cooldown[CooldownKey(current)] = now + cfg.ExhaustedCooldownSec;
                SaveCooldown(cooldown);
                needSwitch = true;
            }
            else if (IsAccountUnusableOrExhausted(current))
            {
                string reason = IsFreePlan(current)
                    ? "免费账号（无额度）"
                    : (current.NeedsReauth ? "登录已失效" : (!string.IsNullOrEmpty(current.Error) ? current.Error : "额度已用完"));
                Log("步骤2：当前账号 " + Label(current) + " 不可用（" + reason + "），直接进入切号");
                needSwitch = true;
            }

            if (!needSwitch)
            {
                Log("步骤2：当前账号 " + Label(current) + " 5 小时额度仍可用，进入目标对话");
                if (!EnsureConversation(win, cfg))
                {
                    Log("未能进入目标对话「" + cfg.ConversationKeyword + "」，5 秒后重试");
                    SleepChecked(5, "未找到目标对话，等待重试");
                    return;
                }
                FindMainWindow(DesktopCodex.FindRunningPids(cfg.CodexProcess), out win);
                if (!EnsureFullAccess(win, cfg))
                {
                    Log("未能切换到「完全访问」，5 秒后重试");
                    SleepChecked(5, "切换完全访问失败，等待重试");
                    return;
                }

                // 发送前再次核验底部实时耗尽横幅
                lines = RecognizeChecked(win, cfg, "发送前检查额度");
                banner = DetectExhaustedBanner(lines);
                if (banner != null)
                {
                    Log("发送前发现客户端提示额度已用完（" + banner.Text + "），记录冷却");
                    cooldown[CooldownKey(current)] = NowUnix() + cfg.ExhaustedCooldownSec;
                    SaveCooldown(cooldown);
                    needSwitch = true;
                }
                else
                {
                    if (!SendContinueText(win, cfg))
                    {
                        Log("发送文本失败，5 秒后重试");
                        SleepChecked(5, "发送失败，等待重试");
                        return;
                    }
                    Log("已发送继续文本，进入等待额度耗尽轮询期…");
                    string waitResult = WaitUntilExhausted(win, cfg, current);
                    if (waitResult == "closed") return;
                    if (waitResult == "client")
                    {
                        cooldown[CooldownKey(current)] = NowUnix() + cfg.ExhaustedCooldownSec;
                        SaveCooldown(cooldown);
                        Log("客户端确认额度耗尽：账号 " + Label(current) + " 进入 " + cfg.ExhaustedCooldownSec + " 秒冷却");
                    }
                    needSwitch = true;
                }
            }

            if (!needSwitch) return;

            // 步骤 3：等待后挑选一个额度可用且最快重置 5 小时额度的账号切号重启
            Log("步骤3：先等待 " + cfg.WaitBeforeSwitchSec + " 秒再切号");
            if (!SleepWhileCodexRunning(cfg.WaitBeforeSwitchSec, cfg, "步骤3：等待后切号")) return;

            AccountData chosen = null;
            while (!stopRequested)
            {
                CheckStop();
                if (!DesktopCodex.IsRunning(cfg.CodexProcess))
                {
                    Log("步骤3：Codex 客户端已退出");
                    return;
                }
                accounts = refreshAccountsSync();
                cooldown = LoadCooldown();
                long nowTs = NowUnix();
                AccountData curNow = FindCurrent(accounts);
                long cdEnd;
                cooldown.TryGetValue(CooldownKey(current), out cdEnd);

                if (curNow != null && IsSameAccount(curNow, current)
                    && !IsAccountUnusableOrExhausted(curNow) && cdEnd <= nowTs)
                {
                    Log("步骤3：等待期间当前账号 " + Label(curNow) + " 的 5 小时额度已恢复，回到步骤2继续使用");
                    return;
                }

                chosen = ChooseNextAccount(accounts, current, cooldown, nowTs);
                if (chosen != null) break;

                Log("步骤3：当前没有可用账号（其他账号失效、报错、为免费账号、冷却中或无额度），继续等待，绝不单纯结束 Codex");
                if (!SleepWhileCodexRunning(30, cfg, "步骤3：等待出现可用账号")) return;
            }

            if (chosen == null) return;
            string resetText = (chosen.FiveHour != null && chosen.FiveHour.ResetAt.HasValue)
                ? chosen.FiveHour.ResetAt.Value.ToString("MM-dd HH:mm")
                : "未知";
            Log("步骤3：选择账号 " + Label(chosen) + "（5h 重置 " + resetText + "，已用 " + chosen.FiveHour.Used.ToString("0.#") + "%，剩余 " + chosen.FiveHour.Remaining.ToString("0.#") + "%）");
            SetStatus("步骤3：正在切换账号至 " + Label(chosen));

            bool ok = switchAndRestartSync(!string.IsNullOrEmpty(chosen.AccountId) ? chosen.AccountId : chosen.Email, Label(chosen));
            if (!ok)
            {
                Log("切换/重启失败，15 秒后重试");
                SleepWhileCodexRunning(15, cfg, "切换/重启失败，等待重试");
                return;
            }

            // 步骤 4：等待客户端完全启动后再返回步骤 2
            Log("步骤4：等待 " + cfg.WaitAfterSwitchSec + " 秒让 Codex 客户端完全启动");
            if (!SleepWhileCodexRunning(cfg.WaitAfterSwitchSec, cfg, "步骤4：等待 Codex 客户端启动")) return;
            Log("步骤4：返回步骤 2");
        }

        private List<OcrLineItem> RecognizeChecked(WindowInfo win, AutoConfig cfg, string where)
        {
            CheckStop();
            if (!EnsureForeground(win, 6))
            {
                Log("警告：" + where + "时 Codex 窗口未能置于前台，跳过本次识别");
                return new List<OcrLineItem>();
            }
            List<OcrLineItem> lines = RecognizeWindow(win);
            OcrLineItem busy = FindBusyLine(lines);
            if (busy != null)
            {
                Log(where + "：识别到“" + busy.Text + "”，停止全部识别 " + cfg.BusyPauseSec + " 秒后再继续");
                if (!SleepWhileCodexRunning(cfg.BusyPauseSec, cfg, "Codex 正在工作，暂停全部识别"))
                    throw new StopEngineException();
                throw new BusyPauseException();
            }
            return lines;
        }

        private static List<OcrLineItem> RecognizeWindow(WindowInfo win)
        {
            Rectangle rect = new Rectangle(win.Left, win.Top, win.Width, win.Height);
            using (Bitmap bmp = WinRtOcr.CaptureWindowBitmap(win.Hwnd, rect))
            {
                if (bmp == null) return new List<OcrLineItem>();
                return WinRtOcr.RecognizeBitmap(bmp, win.Width, win.Height);
            }
        }

        private static OcrLineItem FindBusyLine(List<OcrLineItem> lines)
        {
            foreach (OcrLineItem ln in lines)
            {
                if (ln.Compact.Contains("正在思考") || ln.Compact.Contains("处理中"))
                    return ln;
            }
            return null;
        }

        private static OcrLineItem DetectExhaustedBanner(List<OcrLineItem> lines)
        {
            // 仅以“使用额度已用完”为判据；明确排除“你已达到使用上限”
            OcrLineItem best = null;
            foreach (OcrLineItem ln in lines)
            {
                if (ln.Compact.Contains("使用额度已用完"))
                {
                    if (best == null || ln.CY > best.CY) best = ln;
                }
            }
            return best;
        }

        private static bool IsSidebar(OcrLineItem ln)
        {
            return ln.X2 <= ln.WinW * 0.34;
        }

        private static OcrLineItem FindSidebarContains(List<OcrLineItem> lines, string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return null;
            string kw = keyword.Replace(" ", "").ToLowerInvariant();
            OcrLineItem best = null;
            foreach (OcrLineItem ln in lines)
            {
                if (!IsSidebar(ln)) continue;
                if (!ln.Compact.ToLowerInvariant().Contains(kw)) continue;
                if (best == null || ln.X1 < best.X1 || (Math.Abs(ln.X1 - best.X1) < 1 && ln.Y1 < best.Y1))
                    best = ln;
            }
            if (best != null || kw.Length < 4) return best;

            // 容错：WinRT OCR 偶发漏识别生僻字（如“骁”->“戈”、“高”漏字），允许侧栏行按有序字符匹配 >=60%
            double bestScore = 0;
            foreach (OcrLineItem ln in lines)
            {
                if (!IsSidebar(ln)) continue;
                string c = ln.Compact.ToLowerInvariant();
                if (c.Length < 3) continue;
                int matched = 0;
                int pos = 0;
                for (int i = 0; i < kw.Length; i++)
                {
                    int idx = c.IndexOf(kw[i], pos);
                    if (idx >= 0)
                    {
                        matched++;
                        pos = idx + 1;
                    }
                }
                double ratio = (double)matched / kw.Length;
                if (matched >= 3 && ratio >= 0.6 && ratio > bestScore)
                {
                    bestScore = ratio;
                    best = ln;
                }
            }
            return best;
        }

        private static bool IsApproveOrFullAccessText(string compact)
        {
            if (string.IsNullOrEmpty(compact)) return false;
            if (compact.Contains("完全访问") || compact.Contains("帮我批准") || compact.Contains("请求批准")) return true;
            // 兼容 WinRT OCR 偶发将“批”拆字识别为“扌比”的情况
            if ((compact.Contains("帮我") || compact.Contains("请求")) && compact.Contains("准")) return true;
            return false;
        }

        private static OcrLineItem FindComposerAccess(List<OcrLineItem> lines)
        {
            foreach (OcrLineItem ln in lines)
            {
                if (IsApproveOrFullAccessText(ln.Compact) && ln.X1 < ln.WinW * 0.38 && ln.CY > ln.WinH * 0.80)
                {
                    return ln;
                }
            }
            return null;
        }

        private static OcrLineItem FindAccessMarker(List<OcrLineItem> lines)
        {
            OcrLineItem btn = FindComposerAccess(lines);
            if (btn != null) return btn;
            foreach (OcrLineItem ln in lines)
            {
                if (IsApproveOrFullAccessText(ln.Compact))
                    return ln;
            }
            return null;
        }

        private static OcrLineItem FindConfirmButton(List<OcrLineItem> lines)
        {
            OcrLineItem best = null;
            foreach (OcrLineItem ln in lines)
            {
                string c = ln.Compact;
                bool match = c == "确认" || c == "确定" || ((c.StartsWith("确认") || c.StartsWith("确定")) && c.Length <= 5);
                if (!match || ln.CY < ln.WinH * 0.30) continue;
                if (best == null || ln.CY > best.CY) best = ln;
            }
            return best;
        }

        private bool EnsureConversation(WindowInfo win, AutoConfig cfg)
        {
            string kw = cfg.ConversationKeyword;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                List<OcrLineItem> lines = RecognizeChecked(win, cfg, "进入对话");
                if (lines.Count == 0)
                {
                    Thread.Sleep(800);
                    continue;
                }
                OcrLineItem item = FindSidebarContains(lines, kw);
                if (item != null)
                {
                    ClickInWindow(win, item.CX, item.CY, "侧栏对话「" + item.Text + "」");
                    Thread.Sleep(1400);
                    lines = RecognizeChecked(win, cfg, "确认工作窗口");
                    OcrLineItem marker = FindAccessMarker(lines);
                    if (marker != null)
                    {
                        Log("已确认进入工作窗口（识别到：" + marker.Text + "）");
                        return true;
                    }
                    Log("点击「" + kw + "」后未识别到权限标记，重试（" + (attempt + 1) + "/5）");
                    Thread.Sleep(800);
                    continue;
                }
                OcrLineItem recent = FindSidebarContains(lines, "最近");
                if (recent != null)
                {
                    Log("左侧未识别到「" + kw + "」，点击“最近”展开列表");
                    ClickInWindow(win, recent.CX, recent.CY, "最近");
                    Thread.Sleep(1300);
                    continue;
                }
                if (attempt == 0)
                {
                    Log("未见“最近”和目标对话，尝试点击左上角展开侧栏");
                    ClickInWindow(win, win.Width * 0.02, win.Height * 0.025, "侧栏展开图标");
                    Thread.Sleep(1200);
                    continue;
                }
                Thread.Sleep(1000);
            }
            return false;
        }

        private bool EnsureFullAccess(WindowInfo win, AutoConfig cfg)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                List<OcrLineItem> lines = RecognizeChecked(win, cfg, "检查完全访问");
                if (lines.Count == 0)
                {
                    Thread.Sleep(900);
                    continue;
                }
                OcrLineItem btn = FindComposerAccess(lines);
                if (btn == null)
                {
                    Log("底部未识别到权限按钮，重试（" + (attempt + 1) + "/5）");
                    Thread.Sleep(900);
                    continue;
                }
                if (btn.Compact.Contains("完全访问") && !btn.Compact.Contains("权限"))
                {
                    Log("底部权限已确认为：" + btn.Text);
                    return true;
                }
                Log("底部权限为“" + btn.Text + "”，切换为完全访问");
                ClickInWindow(win, btn.CX, btn.CY, "权限按钮「" + btn.Text + "」");
                Thread.Sleep(1000);

                lines = RecognizeChecked(win, cfg, "选择完全访问");
                OcrLineItem menu = null;
                foreach (OcrLineItem ln in lines)
                {
                    if (ln.Compact.Contains("完全访问"))
                    {
                        if (menu == null || ln.Y1 < menu.Y1) menu = ln;
                    }
                }
                if (menu == null)
                {
                    Log("未识别到“完全访问”菜单项，重试");
                    continue;
                }
                ClickInWindow(win, menu.CX, menu.CY, "菜单「" + menu.Text + "」");
                Thread.Sleep(900);

                lines = RecognizeChecked(win, cfg, "确认完全访问");
                OcrLineItem confirm = FindConfirmButton(lines);
                if (confirm != null)
                {
                    ClickInWindow(win, confirm.CX, confirm.CY, "确认按钮「" + confirm.Text + "」");
                    Thread.Sleep(1000);
                }
                else
                {
                    Thread.Sleep(500);
                }
            }
            return false;
        }

        private bool SendContinueText(WindowInfo win, AutoConfig cfg)
        {
            string info;
            string text = cfg.LoadContinueText(out info);
            Log("发送前实时读取 " + info);

            List<OcrLineItem> lines = new List<OcrLineItem>();
            for (int i = 0; i < 3; i++)
            {
                lines = RecognizeChecked(win, cfg, "检查输入框");
                if (lines.Count > 0) break;
                Thread.Sleep(600);
            }
            if (lines.Count == 0)
            {
                Log("无法识别输入框");
                return false;
            }

            OcrLineItem anchor = FindComposerAccess(lines);
            if (anchor == null)
            {
                foreach (OcrLineItem ln in lines)
                {
                    if ((ln.Compact.Contains("和Codex一起工作") || ln.Compact.Contains("一起工作")) && ln.CY > ln.WinH * 0.70)
                    {
                        anchor = ln;
                        break;
                    }
                }
            }
            if (anchor == null)
            {
                Log("未找到输入框定位锚点");
                return false;
            }

            double x = anchor.CX;
            double y = (IsApproveOrFullAccessText(anchor.Compact) || anchor.Compact.Contains("批准") || anchor.Compact.Contains("完全访问"))
                ? anchor.Y1 - Math.Max(22.0, win.Height * 0.040)
                : anchor.CY;
            y = Math.Max(win.Height * 0.70, Math.Min(win.Height - 12, y));

            if (!ClickInWindow(win, x, y, "输入框")) return false;
            Thread.Sleep(350);

            if (!SetClipboardTextSta(text))
            {
                Log("写入剪贴板失败");
                return false;
            }
            Thread.Sleep(150);
            SendPasteAndEnter();
            Log("已粘贴并发送文本（" + text.Length + " 字，首行：" + AutoConfig.Preview(text, 28) + "）");
            Thread.Sleep(1000);
            return true;
        }

        private string WaitUntilExhausted(WindowInfo win, AutoConfig cfg, AccountData current)
        {
            DateTime lastApiCheck = DateTime.MinValue;
            while (!stopRequested)
            {
                SetStatus("步骤2：等待额度耗尽（每 " + cfg.PollIntervalSec + " 秒识别）");
                HashSet<int> pids = DesktopCodex.FindRunningPids(cfg.CodexProcess);
                if (pids.Count == 0)
                {
                    Log("等待期间 Codex 客户端已退出");
                    return "closed";
                }
                WindowInfo w2;
                if (FindMainWindow(pids, out w2)) win = w2;
                List<OcrLineItem> lines = RecognizeChecked(win, cfg, "等待额度耗尽");
                OcrLineItem banner = DetectExhaustedBanner(lines);
                if (banner != null)
                {
                    Log("客户端提示：" + banner.Text);
                    return "client";
                }
                if ((DateTime.Now - lastApiCheck).TotalSeconds >= 20)
                {
                    lastApiCheck = DateTime.Now;
                    List<AccountData> accs = getAccounts();
                    AccountData cur = FindCurrent(accs);
                    if (cur != null && IsSameAccount(cur, current)
                        && IsAccountExhaustedApi(cur))
                    {
                        Log("API 数据显示账号 " + Label(cur) + " 的 5 小时额度已用完");
                        return "api";
                    }
                }
                if (!SleepWhileCodexRunning(cfg.PollIntervalSec, cfg, null)) return "closed";
            }
            return "closed";
        }

        private bool SleepChecked(int seconds, string statusPrefix)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                if (stopRequested) return false;
                double remain = Math.Max(0, (end - DateTime.Now).TotalSeconds);
                if (!string.IsNullOrEmpty(statusPrefix))
                    SetStatus(statusPrefix + " · 剩余 " + (int)Math.Ceiling(remain) + " 秒");
                Thread.Sleep(Math.Min(1000, Math.Max(150, (int)(remain * 1000))));
            }
            return true;
        }

        private bool SleepWhileCodexRunning(int seconds, AutoConfig cfg, string statusPrefix)
        {
            DateTime end = DateTime.Now.AddSeconds(seconds);
            while (DateTime.Now < end)
            {
                if (stopRequested) return false;
                if (!DesktopCodex.IsRunning(cfg.CodexProcess))
                {
                    Log("Codex 客户端已不在运行，停止当前等待");
                    return false;
                }
                double remain = Math.Max(0, (end - DateTime.Now).TotalSeconds);
                if (!string.IsNullOrEmpty(statusPrefix))
                    SetStatus(statusPrefix + " · 剩余 " + (int)Math.Ceiling(remain) + " 秒");
                Thread.Sleep(Math.Min(1000, Math.Max(150, (int)(remain * 1000))));
            }
            return true;
        }

        private bool ClickInWindow(WindowInfo win, double x, double y, string note)
        {
            int sx = (int)Math.Round(win.Left + x);
            int sy = (int)Math.Round(win.Top + y);
            if (!EnsureForeground(win, 4))
            {
                Log("警告：Codex 窗口未能置于前台，取消点击 " + note);
                return false;
            }

            IntPtr widgetHwnd = getWidgetHwnd != null ? getWidgetHwnd() : IntPtr.Zero;
            bool minimizedWidget = false;
            try
            {
                if (widgetHwnd != IntPtr.Zero && IsPointInWindow(sx, sy, widgetHwnd))
                {
                    ShowWindow(widgetHwnd, SW_MINIMIZE);
                    minimizedWidget = true;
                    Thread.Sleep(120);
                }
                SetCursorPos(sx, sy);
                Thread.Sleep(80);
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                Thread.Sleep(35);
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                Log("点击 " + note + " @(" + sx + "," + sy + ")");
                Thread.Sleep(150);
                return true;
            }
            finally
            {
                if (minimizedWidget && widgetHwnd != IntPtr.Zero)
                {
                    try { ShowWindow(widgetHwnd, SW_SHOWNOACTIVATE); } catch { }
                }
            }
        }

        private static bool IsPointInWindow(int x, int y, IntPtr targetHwnd)
        {
            if (targetHwnd == IntPtr.Zero || IsIconic(targetHwnd)) return false;
            IntPtr h = WindowFromPoint(new POINT { X = x, Y = y });
            if (h == targetHwnd) return true;
            RECT r;
            if (!GetWindowRect(targetHwnd, out r)) return false;
            return x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;
        }

        private static bool SetClipboardTextSta(string text)
        {
            bool ok = false;
            Thread t = new Thread(delegate()
            {
                for (int i = 0; i < 3; i++)
                {
                    try
                    {
                        Clipboard.SetText(text ?? "");
                        ok = true;
                        break;
                    }
                    catch
                    {
                        Thread.Sleep(80);
                    }
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.IsBackground = true;
            t.Start();
            t.Join(3000);
            return ok;
        }

        private static void SendPasteAndEnter()
        {
            keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
            keybd_event(VK_V, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            keybd_event(VK_V, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            keybd_event(VK_CONTROL, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
            Thread.Sleep(350);
            keybd_event(VK_RETURN, 0, 0, UIntPtr.Zero);
            Thread.Sleep(30);
            keybd_event(VK_RETURN, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }

        private static bool EnsureForeground(WindowInfo win, int retries)
        {
            for (int i = 0; i < retries; i++)
            {
                if (GetForegroundWindow() == win.Hwnd && !IsIconic(win.Hwnd)) return true;
                try
                {
                    if (IsIconic(win.Hwnd)) ShowWindow(win.Hwnd, SW_RESTORE);
                    else ShowWindow(win.Hwnd, SW_SHOW);

                    IntPtr fg = GetForegroundWindow();
                    uint curTid = GetCurrentThreadId();
                    uint p1, p2;
                    uint fgTid = GetWindowThreadProcessId(fg, out p1);
                    uint winTid = GetWindowThreadProcessId(win.Hwnd, out p2);
                    bool attFg = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
                    bool attWin = winTid != 0 && winTid != curTid && winTid != fgTid && AttachThreadInput(curTid, winTid, true);
                    try
                    {
                        BringWindowToTop(win.Hwnd);
                        SetForegroundWindow(win.Hwnd);
                        if (GetForegroundWindow() != win.Hwnd) SwitchToThisWindow(win.Hwnd, true);
                    }
                    finally
                    {
                        if (attWin) AttachThreadInput(curTid, winTid, false);
                        if (attFg) AttachThreadInput(curTid, fgTid, false);
                    }
                }
                catch { }
                Thread.Sleep(250);
            }
            return GetForegroundWindow() == win.Hwnd && !IsIconic(win.Hwnd);
        }

        private static bool FindMainWindow(HashSet<int> pids, out WindowInfo best)
        {
            best = new WindowInfo();
            if (pids == null || pids.Count == 0) return false;
            WindowInfo localBest = new WindowInfo();
            bool found = false;
            EnumWindows(delegate(IntPtr hwnd, IntPtr lParam)
            {
                if (!IsWindowVisible(hwnd)) return true;
                uint pid;
                GetWindowThreadProcessId(hwnd, out pid);
                if (!pids.Contains((int)pid)) return true;
                RECT rect;
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf(typeof(RECT))) != 0)
                {
                    GetWindowRect(hwnd, out rect);
                }
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (w < 300 || h < 200) return true;
                long area = (long)w * h;
                if (!found || area > localBest.Area)
                {
                    int len = GetWindowTextLength(hwnd);
                    StringBuilder sb = new StringBuilder(len + 2);
                    GetWindowText(hwnd, sb, sb.Capacity);
                    localBest = new WindowInfo
                    {
                        Hwnd = hwnd,
                        Left = rect.Left,
                        Top = rect.Top,
                        Width = w,
                        Height = h,
                        Title = sb.ToString(),
                        Area = area
                    };
                    found = true;
                }
                return true;
            }, IntPtr.Zero);
            best = localBest;
            return found;
        }

        private string Label(AccountData acc)
        {
            if (acc == null) return "未知账号";
            return displayNameOf != null ? displayNameOf(acc.Email) : acc.Email;
        }

        private static AccountData FindCurrent(List<AccountData> accounts)
        {
            if (accounts == null) return null;
            foreach (AccountData a in accounts)
            {
                if (a != null && a.IsCurrent) return a;
            }
            return null;
        }

        internal static bool IsFreePlan(AccountData acc)
        {
            return acc != null && string.Equals((acc.Plan ?? "").Trim(), "Free", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSameAccount(AccountData a, AccountData b)
        {
            if (a == null || b == null) return false;
            if (!string.IsNullOrEmpty(a.AccountId) && !string.IsNullOrEmpty(b.AccountId))
                return string.Equals(a.AccountId, b.AccountId, StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(a.Email, b.Email, StringComparison.OrdinalIgnoreCase)) return false;
            if (!string.IsNullOrEmpty(a.ChatGptAccountId) && !string.IsNullOrEmpty(b.ChatGptAccountId))
                return string.Equals(a.ChatGptAccountId, b.ChatGptAccountId, StringComparison.OrdinalIgnoreCase);
            return true;
        }

        internal static bool IsAccountUnusableOrExhausted(AccountData acc)
        {
            if (acc == null) return true;
            if (acc.NeedsReauth) return true;
            if (!string.IsNullOrEmpty(acc.Error)) return true;
            if (IsFreePlan(acc)) return true;
            if (acc.FiveHour == null || !acc.FiveHour.HasData) return true;
            if (acc.FiveHour.Exhausted || acc.FiveHour.Used >= 99.5 || acc.FiveHour.Remaining <= 0.5) return true;
            if (acc.Weekly != null && acc.Weekly.HasData && (acc.Weekly.Exhausted || acc.Weekly.Used >= 99.5 || acc.Weekly.Remaining <= 0.5))
                return true;
            return false;
        }

        private static bool IsAccountExhaustedApi(AccountData acc)
        {
            return IsAccountUnusableOrExhausted(acc);
        }

        internal static string CooldownKey(AccountData acc)
        {
            if (acc == null) return "";
            if (!string.IsNullOrEmpty(acc.AccountId)) return acc.AccountId.ToLowerInvariant();
            return (acc.Email ?? "").ToLowerInvariant() + "|" + (acc.ChatGptAccountId ?? "").ToLowerInvariant();
        }

        internal static AccountData ChooseNextAccount(List<AccountData> accounts, AccountData current, Dictionary<string, long> cooldown, long nowUnix)
        {
            if (accounts == null) return null;
            AccountData best = null;
            DateTime bestReset = DateTime.MaxValue;
            foreach (AccountData acc in accounts)
            {
                if (acc == null || string.IsNullOrEmpty(acc.Email)) continue;
                if (IsSameAccount(acc, current)) continue;
                long cd;
                if (cooldown != null)
                {
                    if (cooldown.TryGetValue(CooldownKey(acc), out cd) && cd > nowUnix) continue;
                    if (string.IsNullOrEmpty(acc.AccountId) && cooldown.TryGetValue(acc.Email.ToLowerInvariant(), out cd) && cd > nowUnix) continue;
                }
                if (IsAccountUnusableOrExhausted(acc)) continue;
                DateTime rt = acc.FiveHour.ResetAt.HasValue ? acc.FiveHour.ResetAt.Value : DateTime.MaxValue;
                if (best == null || rt < bestReset)
                {
                    best = acc;
                    bestReset = rt;
                }
            }
            return best;
        }

        private static Dictionary<string, long> LoadCooldown()
        {
            Dictionary<string, long> map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(CooldownPath)) return map;
                string raw = File.ReadAllText(CooldownPath, Encoding.UTF8);
                Dictionary<string, object> d = JsonHelper.ParseObject(raw);
                if (d == null) return map;
                foreach (KeyValuePair<string, object> kv in d)
                {
                    try { map[kv.Key.ToLowerInvariant()] = Convert.ToInt64(kv.Value); } catch { }
                }
            }
            catch { }
            return map;
        }

        private static void SaveCooldown(Dictionary<string, long> map)
        {
            try
            {
                long now = NowUnix();
                Dictionary<string, object> clean = new Dictionary<string, object>();
                foreach (KeyValuePair<string, long> kv in map)
                {
                    if (kv.Value > now - 86400) clean[kv.Key.ToLowerInvariant()] = kv.Value;
                }
                string json = JsonHelper.Serialize(clean);
                string path = CooldownPath;
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null, true); }
                    catch { File.Delete(path); File.Move(tmp, path); }
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch { }
        }

        public static string RunProbeReport()
        {
            AutoConfig cfg = AutoConfig.Load();
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("WinRT OCR Language: " + WinRtOcr.EngineLanguage);
            HashSet<int> pids = DesktopCodex.FindRunningPids(cfg.CodexProcess);
            WindowInfo win;
            if (pids.Count > 0 && FindMainWindow(pids, out win))
            {
                sb.AppendLine("Mode: Live Codex Window (" + win.Width + "x" + win.Height + ") Title=" + win.Title);
                EnsureForeground(win, 3);
                List<OcrLineItem> lines = RecognizeWindow(win);
                sb.AppendLine("Lines: " + lines.Count);
                foreach (OcrLineItem ln in lines)
                {
                    sb.AppendLine(string.Format("  [{0,4:0},{1,4:0} {2,4:0},{3,4:0}] {4} (compact={5})", ln.X1, ln.Y1, ln.X2, ln.Y2, ln.Text, ln.Compact));
                }
            }
            else
            {
                sb.AppendLine("Mode: Synthetic Self-Test Bitmap (Codex window not running)");
                using (Bitmap bmp = WinRtOcr.BuildSelfTestBitmap())
                {
                    List<OcrLineItem> lines = WinRtOcr.RecognizeBitmap(bmp, bmp.Width, bmp.Height);
                    sb.AppendLine("Lines: " + lines.Count);
                    foreach (OcrLineItem ln in lines)
                    {
                        sb.AppendLine(string.Format("  [{0,4:0},{1,4:0} {2,4:0},{3,4:0}] {4} (compact={5})", ln.X1, ln.Y1, ln.X2, ln.Y2, ln.Text, ln.Compact));
                    }
                    sb.AppendLine("Hit ExhaustedBanner: " + (DetectExhaustedBanner(lines) != null));
                    sb.AppendLine("Hit BusyLine: " + (FindBusyLine(lines) != null));
                    sb.AppendLine("Hit Sidebar(最近): " + (FindSidebarContains(lines, "最近") != null));
                    sb.AppendLine("Hit Sidebar(示例对话项目): " + (FindSidebarContains(lines, "示例对话项目") != null));
                    sb.AppendLine("Hit ComposerAccess: " + (FindComposerAccess(lines) != null));
                    sb.AppendLine("Hit Confirm: " + (FindConfirmButton(lines) != null));
                }
            }
            return sb.ToString();
        }
    }
}

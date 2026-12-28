using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace CodexQuotaAutopilot
{
    internal enum CliTurnOutcome
    {
        Completed,
        QuotaExhausted,
        AuthRevoked,
        TransientError,
        Stopped
    }

    internal sealed class CliTurnResult
    {
        public CliTurnOutcome Outcome;
        public string ThreadId;
        public string Summary;
        public int ExitCode;
    }

    internal sealed class CliAutopilotEngine
    {
        internal static string TestCliExecutableOverride;
        internal static string TestCliExtraPrefixArgs;
        internal static int TestMaxCycles;

        private readonly CodexAccountStore store;
        private readonly Func<List<AccountData>> getAccounts;
        private readonly Func<string> getActiveAccountId;
        private readonly Action<string> setActiveAccountId;
        private readonly Func<bool, List<AccountData>> refreshAccountsSync;
        private readonly Func<string, string> displayNameOf;
        private readonly Action<string> onLog;
        private readonly Action<string> onStatus;
        private readonly Action<string> onCircuitBreakerTrip;
        private readonly Action onLocalUpdated;

        private readonly object stateLock = new object();
        private readonly object procLock = new object();
        private volatile bool running;
        private volatile bool stopRequested;
        private Thread workerThread;
        private Process activeProcess;
        private readonly Dictionary<string, string> accountThreadIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private string customCooldownPath;

        private string CooldownPath
        {
            get { return !string.IsNullOrEmpty(customCooldownPath) ? customCooldownPath : Path.Combine(AppPaths.DataDir, "cooldown.json"); }
        }

        private static string LogPath
        {
            get { return Path.Combine(AppPaths.DataDir, "auto_continue.log"); }
        }

        public bool IsRunning { get { return running; } }

        public CliAutopilotEngine(
            CodexAccountStore store,
            Func<List<AccountData>> getAccounts,
            Func<string> getActiveAccountId,
            Action<string> setActiveAccountId,
            Func<bool, List<AccountData>> refreshAccountsSync,
            Func<string, string> displayNameOf,
            Action<string> onLog,
            Action<string> onStatus,
            Action<string> onCircuitBreakerTrip,
            Action onLocalUpdated,
            string customCooldownPath = null)
        {
            this.store = store;
            this.getAccounts = getAccounts;
            this.getActiveAccountId = getActiveAccountId;
            this.setActiveAccountId = setActiveAccountId;
            this.refreshAccountsSync = refreshAccountsSync;
            this.displayNameOf = displayNameOf;
            this.onLog = onLog;
            this.onStatus = onStatus;
            this.onCircuitBreakerTrip = onCircuitBreakerTrip;
            this.onLocalUpdated = onLocalUpdated;
            this.customCooldownPath = customCooldownPath;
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
                workerThread.Name = "CliAutopilotEngine";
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
            KillActiveProcess();
            if (toJoin != null && toJoin != Thread.CurrentThread)
            {
                try { toJoin.Join(2500); } catch { }
            }
        }

        private void KillActiveProcess()
        {
            Process p = null;
            lock (procLock) { p = activeProcess; }
            if (p != null)
            {
                try
                {
                    if (!p.HasExited) p.Kill();
                }
                catch { }
            }
        }

        public static string DiscoverCodexCli(string preferredPath)
        {
            if (!string.IsNullOrEmpty(TestCliExecutableOverride))
                return TestCliExecutableOverride;
            if (!string.IsNullOrEmpty(preferredPath) && File.Exists(preferredPath))
                return preferredPath;

            // 1. 优先定位 npm 全局安装的原生 codex.exe（避开 cmd.exe 包装层的转义与信号问题）
            try
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string[] npmNativeCandidates = new string[]
                {
                    Path.Combine(appData, @"npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe"),
                    Path.Combine(appData, @"npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-arm64\vendor\aarch64-pc-windows-msvc\bin\codex.exe")
                };
                foreach (string c in npmNativeCandidates)
                {
                    if (File.Exists(c)) return c;
                }
            }
            catch { }

            // 2. 在 PATH 中查找 codex.exe / codex.cmd
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string dir in pathEnv.Split(';'))
                {
                    string d = (dir ?? "").Trim().Trim('"');
                    if (d.Length == 0 || !Directory.Exists(d)) continue;
                    string exe = Path.Combine(d, "codex.exe");
                    if (File.Exists(exe)) return exe;
                    string cmd = Path.Combine(d, "codex.cmd");
                    if (File.Exists(cmd)) return cmd;
                }
            }
            catch { }

            // 3. 回退到 WindowsApps 内置 codex.exe
            try
            {
                string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                if (File.Exists(ps))
                {
                    ProcessStartInfo psi = new ProcessStartInfo(ps, "-NoProfile -NonInteractive -Command \"(Get-AppxPackage -Name OpenAI.Codex | Select-Object -First 1).InstallLocation\"");
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardOutput = true;
                    using (Process p = Process.Start(psi))
                    {
                        if (p != null && p.WaitForExit(5000))
                        {
                            string loc = (p.StandardOutput.ReadToEnd() ?? "").Trim();
                            if (loc.Length > 0)
                            {
                                string bundled = Path.Combine(loc, @"app\resources\codex.exe");
                                if (File.Exists(bundled)) return bundled;
                            }
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        public static string LaunchInteractiveTerminal(CodexAccountStore store, StoredAccount acc, AutoConfig cfg, out string error)
        {
            error = null;
            if (acc == null) { error = "请先选择一个有效账号。"; return null; }
            string cli = DiscoverCodexCli(cfg != null ? cfg.CodexCliPath : null);
            if (string.IsNullOrEmpty(cli))
            {
                error = "未找到 codex-cli，请确认已安装 @openai/codex。";
                return null;
            }
            string homeDir;
            string authErr = store.EnsureAccountHomeAuth(acc.AccountId, !CodexAccountStore.IsCcSwitchRunning(), out homeDir);
            if (authErr != null)
            {
                error = authErr;
                return null;
            }
            string workDir = (cfg != null && !string.IsNullOrEmpty(cfg.WorkingDir) && Directory.Exists(cfg.WorkingDir))
                ? cfg.WorkingDir
                : AppPaths.BaseDir;

            string proxy = CodexOAuthClient.ResolveEffectiveProxy(acc.ProxyUrl);
            try
            {
                string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                StringBuilder initCmd = new StringBuilder();
                initCmd.Append("$Host.UI.RawUI.WindowTitle = 'Codex CLI - ").Append(acc.Email.Replace("'", "''")).Append("'; ");
                initCmd.Append("$env:CODEX_HOME = '").Append(homeDir.Replace("'", "''")).Append("'; ");
                if (!string.IsNullOrEmpty(proxy))
                {
                    string ep = proxy.Replace("'", "''");
                    initCmd.Append("$env:HTTP_PROXY = '").Append(ep).Append("'; $env:HTTPS_PROXY = '").Append(ep).Append("'; $env:ALL_PROXY = '").Append(ep).Append("'; ");
                }
                initCmd.Append("Set-Location -LiteralPath '").Append(workDir.Replace("'", "''")).Append("'; ");
                initCmd.Append("Write-Host '[CodexQuotaAutopilot] 独立 CODEX_HOME 已隔离加载: $env:CODEX_HOME' -ForegroundColor Green; ");
                initCmd.Append("& '").Append(cli.Replace("'", "''")).Append("'");
                if (cfg != null && !string.IsNullOrEmpty(cfg.Model))
                    initCmd.Append(" -m '").Append(cfg.Model.Replace("'", "''")).Append("'");

                ProcessStartInfo psi = new ProcessStartInfo(ps, "-NoExit -Command \"" + initCmd.ToString().Replace("\"", "\\\"") + "\"");
                psi.UseShellExecute = true;
                psi.WorkingDirectory = workDir;
                Process.Start(psi);
                return homeDir;
            }
            catch (Exception ex)
            {
                error = "无法启动终端：" + ex.Message;
                return null;
            }
        }

        private void Log(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;
            if (string.IsNullOrEmpty(customCooldownPath))
            {
                try { File.AppendAllText(LogPath, line + "\r\n", new UTF8Encoding(false)); } catch { }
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

        private string Label(AccountData acc)
        {
            if (acc == null) return "未知账号";
            return displayNameOf != null ? displayNameOf(acc.Email) : acc.Email;
        }

        private void ThreadMain()
        {
            try
            {
                AutoConfig cfg = AutoConfig.Load();
                string cliExe = DiscoverCodexCli(cfg.CodexCliPath);
                if (string.IsNullOrEmpty(cliExe))
                {
                    Log("错误：未找到 codex-cli，请确认已全局安装 @openai/codex 或在 config.json 配置 codex_cli_path。");
                    SetStatus("未找到 codex-cli");
                    return;
                }
                if (string.IsNullOrEmpty(cfg.WorkingDir) || !Directory.Exists(cfg.WorkingDir))
                {
                    Log("错误：未设置有效的目标项目目录（working_dir）。请点击「设置」选择项目目录后再开启自动续跑。");
                    SetStatus("请先在设置中选择项目目录");
                    return;
                }

                string info;
                cfg.LoadContinueText(out info);
                Log("============================================================");
                Log("纯 CLI 自动续跑已启动（独立 CODEX_HOME 隔离 + token_revoked 熔断保护）");
                Log("CLI: " + cliExe);
                Log("项目目录: " + cfg.WorkingDir);
                Log("续跑指令: " + info);

                int cycles = 0;
                while (!stopRequested)
                {
                    if (TestMaxCycles > 0 && cycles >= TestMaxCycles) break;
                    cycles++;

                    bool shouldContinue = RunOneCycle(cfg, cliExe);
                    if (!shouldContinue || stopRequested) break;
                }
            }
            catch (Exception ex)
            {
                Log("CLI 自动续跑异常：" + ex.Message);
            }
            finally
            {
                KillActiveProcess();
                lock (stateLock)
                {
                    running = false;
                    workerThread = null;
                }
                SetStatus("CLI 自动续跑未运行");
                Log("CLI 自动续跑已停止");
            }
        }

        internal bool RunOneCycle(AutoConfig cfg, string cliExe)
        {
            List<AccountData> accounts = getAccounts != null ? getAccounts() : new List<AccountData>();
            if (accounts == null || accounts.Count == 0)
            {
                accounts = refreshAccountsSync != null ? refreshAccountsSync(false) : new List<AccountData>();
            }
            if (accounts == null || accounts.Count == 0)
            {
                Log("本地账号库为空，请先在设置中添加账号。");
                return false;
            }

            string activeId = getActiveAccountId != null ? getActiveAccountId() : null;
            AccountData current = FindById(accounts, activeId) ?? FindCurrent(accounts);
            Dictionary<string, long> cooldown = LoadCooldown();
            long now = NowUnix();

            // 若当前选中账号本身就是已失效状态，绝不静默切换其他号；先熔断提示用户处理
            if (current != null && current.NeedsReauth)
            {
                TripCircuitBreaker("当前选中账号 " + Label(current) + " 已失效，已停止自动续跑。请先更换代理/排查风控或手动选定其他健康账号后再启动。");
                return false;
            }

            // 若当前账号为 Free 或已耗尽或冷却中，尝试选择健康可用账号
            if (current == null || IsFreePlan(current) || IsQuotaExhausted(current) || IsInCooldown(current, cooldown, now))
            {
                AccountData next = ChooseNextAccount(accounts, current, cooldown, now);
                if (next == null)
                {
                    Log("当前暂无可用健康账号（其余账号为免费/失效/冷却中/无额度），30 秒后重试…");
                    return SleepChecked(30, "等待可用账号");
                }
                Log("切换 CLI 目标账号为：" + Label(next) + "（使用独立 CODEX_HOME 新会话）");
                if (setActiveAccountId != null) setActiveAccountId(next.AccountId);
                current = next;
            }

            // 准备该账号专属隔离 CODEX_HOME 与 auth.json（绝不触碰 ~/.codex/auth.json）
            string homeDir;
            string prepErr = store.EnsureAccountHomeAuth(current.AccountId, !CodexAccountStore.IsCcSwitchRunning(), out homeDir);
            if (prepErr != null)
            {
                StoredAccount freshAcc = store.FindById(current.AccountId);
                if (freshAcc != null && freshAcc.NeedsReauth)
                {
                    TripCircuitBreaker("账号 " + Label(current) + " 认证失效：" + prepErr + "。已熔断停机，保护其余账号！");
                    return false;
                }
                Log("准备独立凭据失败：" + prepErr + "，30 秒后重试");
                return SleepChecked(30, "准备凭据失败，等待重试");
            }

            string promptInfo;
            string promptText = cfg.LoadContinueText(out promptInfo);
            string resumeThreadId = null;
            if (cfg.ResumeSameAccountSession)
            {
                accountThreadIds.TryGetValue(current.AccountId, out resumeThreadId);
            }

            StoredAccount storedCur = store.FindById(current.AccountId);
            string proxyUrl = CodexOAuthClient.ResolveEffectiveProxy(storedCur != null ? storedCur.ProxyUrl : null);

            SetStatus("CLI 运行中 · " + Label(current));
            Log("启动 CLI 轮次 [" + Label(current) + "]" + (string.IsNullOrEmpty(resumeThreadId) ? "（新会话）" : "（续接 " + ShortId(resumeThreadId) + "）")
                + (string.IsNullOrEmpty(proxyUrl) ? "" : " [代理已启用]"));

            CliTurnResult turn = ExecuteCliTurn(cliExe, cfg, homeDir, proxyUrl, resumeThreadId, promptText);

            // 轮次结束后立刻回读该独立 CODEX_HOME 中可能轮换的新令牌
            store.SyncFromHomeAuth(current.AccountId, homeDir);
            if (!string.IsNullOrEmpty(turn.ThreadId) && cfg.ResumeSameAccountSession)
            {
                accountThreadIds[current.AccountId] = turn.ThreadId;
            }

            // 零网络读取该独立 CODEX_HOME 的最新 rate_limits 更新界面
            TierData fh, wk;
            string localPlan;
            bool hasLocalRl = CodexSessionStats.TryReadLatestRateLimitsForHome(homeDir, out fh, out wk, out localPlan);
            if (onLocalUpdated != null)
            {
                try { onLocalUpdated(); } catch { }
            }

            if (turn.Outcome == CliTurnOutcome.Stopped || stopRequested)
            {
                return false;
            }

            // 熔断保护：遇到 token_revoked / 401 / refresh_token 被吊销 -> 立刻停机！绝不切下一个号！
            if (turn.Outcome == CliTurnOutcome.AuthRevoked)
            {
                store.MarkNeedsReauth(current.AccountId, "认证被服务端吊销 (token_revoked)，请更换节点后重新登录");
                if (onLocalUpdated != null) { try { onLocalUpdated(); } catch { } }
                TripCircuitBreaker("熔断停机：" + Label(current) + " 触发认证失效（" + turn.Summary + "）。为防止连环掉号，已立即停止自动续跑，未切换其他账号！");
                return false;
            }

            bool localExhausted = hasLocalRl && (
                (fh != null && fh.HasData && (fh.Exhausted || fh.Used >= 99.5 || fh.Remaining <= 0.5)) ||
                (wk != null && wk.HasData && (wk.Exhausted || wk.Used >= 99.5 || wk.Remaining <= 0.5))
            );

            if (turn.Outcome == CliTurnOutcome.QuotaExhausted || localExhausted)
            {
                Log("账号 " + Label(current) + " 5 小时额度已用完（" + (turn.Summary ?? "本地 rate_limits 耗尽") + "），记录冷却 " + cfg.ExhaustedCooldownSec + " 秒");
                cooldown = LoadCooldown();
                cooldown[CooldownKey(current)] = NowUnix() + cfg.ExhaustedCooldownSec;
                SaveCooldown(cooldown);
                // 切号时清除旧账号会话绑定，下一轮新账号强制开新会话
                accountThreadIds.Remove(current.AccountId);

                if (cfg.WaitBeforeSwitchSec > 0)
                {
                    Log("等待 " + cfg.WaitBeforeSwitchSec + " 秒后选择下一个健康可用账号…");
                    if (!SleepChecked(cfg.WaitBeforeSwitchSec, "等待切号")) return false;
                }

                List<AccountData> refreshed = refreshAccountsSync != null ? refreshAccountsSync(false) : getAccounts();
                AccountData chosen = ChooseNextAccount(refreshed, current, LoadCooldown(), NowUnix());
                if (chosen == null)
                {
                    Log("当前没有其他可用健康账号（其余账号失效、免费、无额度或冷却中），30 秒后复查");
                    return SleepChecked(30, "等待可用账号");
                }
                Log("自动切换至下一个独立隔离账号：" + Label(chosen));
                if (setActiveAccountId != null) setActiveAccountId(chosen.AccountId);
                return true;
            }

            if (turn.Outcome == CliTurnOutcome.TransientError)
            {
                Log("本轮 CLI 出现临时错误（" + turn.Summary + "），保持当前账号不切号，30 秒后重试");
                return SleepChecked(30, "临时错误，等待重试");
            }

            // 正常完成一轮，等待 TurnIntervalSec 后继续下一轮
            string rlNote = (hasLocalRl && fh != null && fh.HasData)
                ? (" · 5h 剩余 " + fh.Remaining.ToString("0.#") + "%")
                : "";
            Log("本轮完成 [" + Label(current) + "]" + rlNote + "，" + cfg.TurnIntervalSec + " 秒后继续下一轮");
            return SleepChecked(cfg.TurnIntervalSec, "等待下一轮" + rlNote);
        }

        private void TripCircuitBreaker(string message)
        {
            Log("!!! " + message);
            SetStatus("已熔断停机（防连环掉号）");
            if (onCircuitBreakerTrip != null)
            {
                try { onCircuitBreakerTrip(message); } catch { }
            }
        }

        private CliTurnResult ExecuteCliTurn(string cliExe, AutoConfig cfg, string homeDir, string proxyUrl, string resumeThreadId, string promptText)
        {
            CliTurnResult res = new CliTurnResult { Outcome = CliTurnOutcome.Completed };
            StringBuilder args = new StringBuilder();

            if (!string.IsNullOrEmpty(TestCliExtraPrefixArgs))
            {
                args.Append(TestCliExtraPrefixArgs).Append(' ');
            }

            bool isResume = !string.IsNullOrEmpty(resumeThreadId);
            if (isResume)
            {
                args.Append("exec resume --json ");
            }
            else
            {
                args.Append("exec --json -C ").Append(QuoteArg(cfg.WorkingDir)).Append(' ');
            }

            if (cfg.FullAccess)
                args.Append("--dangerously-bypass-approvals-and-sandbox ");
            else if (!isResume)
                args.Append("-s workspace-write ");

            if (cfg.SkipGitRepoCheck)
                args.Append("--skip-git-repo-check ");

            if (!string.IsNullOrEmpty(cfg.Model))
                args.Append("-m ").Append(QuoteArg(cfg.Model)).Append(' ');

            if (!string.IsNullOrEmpty(cfg.ReasoningEffort))
                args.Append("--effort ").Append(QuoteArg(cfg.ReasoningEffort)).Append(' ');

            if (isResume)
            {
                args.Append(QuoteArg(resumeThreadId)).Append(' ');
            }
            // 使用 "-" 从 UTF-8 stdin 读取多行续跑文本，彻底避免 Windows 命令行长度和引号转义问题
            args.Append("-");

            bool useCmdWrapper = cliExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || cliExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

            ProcessStartInfo psi = new ProcessStartInfo();
            if (useCmdWrapper)
            {
                psi.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                psi.Arguments = "/c \"\"" + cliExe + "\" " + args.ToString() + "\"";
            }
            else
            {
                psi.FileName = cliExe;
                psi.Arguments = args.ToString();
            }
            psi.WorkingDirectory = cfg.WorkingDir;
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            // 强制注入每账号独立隔离的 CODEX_HOME 与可选代理
            psi.EnvironmentVariables["CODEX_HOME"] = homeDir;
            if (!string.IsNullOrEmpty(proxyUrl))
            {
                psi.EnvironmentVariables["HTTP_PROXY"] = proxyUrl;
                psi.EnvironmentVariables["HTTPS_PROXY"] = proxyUrl;
                psi.EnvironmentVariables["ALL_PROXY"] = proxyUrl;
            }

            StringBuilder diagText = new StringBuilder();
            bool sawAuthRevoked = false;
            bool sawQuotaExhausted = false;
            string lastErrorLine = null;

            Process proc = new Process();
            proc.StartInfo = psi;

            proc.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                string line = e.Data.Trim();
                if (line.Length == 0) return;

                if (ClassifyAuthRevoked(line)) { sawAuthRevoked = true; lastErrorLine = TrimLine(line, 180); }
                else if (ClassifyQuotaExhausted(line)) { sawQuotaExhausted = true; lastErrorLine = TrimLine(line, 180); }

                Dictionary<string, object> obj = JsonHelper.ParseObject(line);
                if (obj != null)
                {
                    string type = JsonHelper.GetString(obj, "type") ?? "";
                    if (type == "thread.started")
                    {
                        string tid = JsonHelper.GetString(obj, "thread_id");
                        if (!string.IsNullOrEmpty(tid)) res.ThreadId = tid;
                    }
                    else if (type == "error" || type == "turn.failed")
                    {
                        string msg = JsonHelper.GetString(obj, "message");
                        Dictionary<string, object> errObj = JsonHelper.GetDict(obj, "error");
                        if (string.IsNullOrEmpty(msg) && errObj != null) msg = JsonHelper.GetString(errObj, "message");
                        if (!string.IsNullOrEmpty(msg))
                        {
                            lastErrorLine = TrimLine(msg, 180);
                            if (ClassifyAuthRevoked(msg)) sawAuthRevoked = true;
                            else if (ClassifyQuotaExhausted(msg)) sawQuotaExhausted = true;
                            Log("CLI 错误事件: " + lastErrorLine);
                        }
                    }
                    else if (type == "item.completed")
                    {
                        Dictionary<string, object> item = JsonHelper.GetDict(obj, "item");
                        string itype = JsonHelper.GetString(item, "type") ?? "";
                        if (itype == "agent_message")
                        {
                            string txt = JsonHelper.GetString(item, "text");
                            if (!string.IsNullOrEmpty(txt))
                                Log("Codex: " + AutoConfig.Preview(txt, 90));
                        }
                    }
                    else if (type == "turn.completed")
                    {
                        Dictionary<string, object> usage = JsonHelper.GetDict(obj, "usage");
                        if (usage != null)
                        {
                            long inp = JsonHelper.GetLong(usage, "input_tokens");
                            long outp = JsonHelper.GetLong(usage, "output_tokens");
                            Log("本轮用量: input=" + inp + ", output=" + outp);
                        }
                    }
                }
                else
                {
                    if (diagText.Length < 2000) diagText.AppendLine(line);
                }
            };

            proc.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                string line = e.Data.Trim();
                if (line.Length == 0) return;
                if (ClassifyAuthRevoked(line)) { sawAuthRevoked = true; lastErrorLine = TrimLine(line, 180); }
                else if (ClassifyQuotaExhausted(line)) { sawQuotaExhausted = true; lastErrorLine = TrimLine(line, 180); }
                if (diagText.Length < 2000) diagText.AppendLine(line);
            };

            try
            {
                lock (procLock) { activeProcess = proc; }
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                try
                {
                    using (StreamWriter sw = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)))
                    {
                        sw.Write(promptText ?? "继续");
                        sw.Flush();
                    }
                }
                catch { }

                while (!proc.WaitForExit(300))
                {
                    if (stopRequested)
                    {
                        try { proc.Kill(); } catch { }
                        res.Outcome = CliTurnOutcome.Stopped;
                        return res;
                    }
                }
                proc.WaitForExit();
                res.ExitCode = proc.ExitCode;
            }
            catch (Exception ex)
            {
                res.Outcome = CliTurnOutcome.TransientError;
                res.Summary = ex.Message;
                return res;
            }
            finally
            {
                lock (procLock)
                {
                    if (activeProcess == proc) activeProcess = null;
                }
                try { proc.Dispose(); } catch { }
            }

            if (stopRequested)
            {
                res.Outcome = CliTurnOutcome.Stopped;
                return res;
            }
            if (sawAuthRevoked)
            {
                res.Outcome = CliTurnOutcome.AuthRevoked;
                res.Summary = !string.IsNullOrEmpty(lastErrorLine) ? lastErrorLine : "token_revoked / 401";
                return res;
            }
            if (sawQuotaExhausted)
            {
                res.Outcome = CliTurnOutcome.QuotaExhausted;
                res.Summary = !string.IsNullOrEmpty(lastErrorLine) ? lastErrorLine : "5h 额度已耗尽";
                return res;
            }
            if (res.ExitCode != 0)
            {
                string diag = diagText.ToString().Trim();
                if (ClassifyAuthRevoked(diag))
                {
                    res.Outcome = CliTurnOutcome.AuthRevoked;
                    res.Summary = TrimLine(diag, 180);
                    return res;
                }
                if (ClassifyQuotaExhausted(diag))
                {
                    res.Outcome = CliTurnOutcome.QuotaExhausted;
                    res.Summary = TrimLine(diag, 180);
                    return res;
                }
                res.Outcome = CliTurnOutcome.TransientError;
                res.Summary = !string.IsNullOrEmpty(lastErrorLine) ? lastErrorLine : ("退出码 " + res.ExitCode + (diag.Length > 0 ? " · " + TrimLine(diag, 120) : ""));
                return res;
            }

            res.Outcome = CliTurnOutcome.Completed;
            return res;
        }

        internal static bool ClassifyAuthRevoked(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.ToLowerInvariant();
            return s.Contains("token_revoked")
                || s.Contains("refresh_token_reused")
                || s.Contains("refresh_token_invalidated")
                || s.Contains("refresh_token_expired")
                || s.Contains("invalid_grant")
                || s.Contains("refresh token was revoked")
                || s.Contains("invalidated oauth token")
                || s.Contains("401 unauthorized")
                || s.Contains("log out and sign in again")
                || s.Contains("please sign in again");
        }

        internal static bool ClassifyQuotaExhausted(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            string s = text.ToLowerInvariant();
            return s.Contains("usage limit")
                || s.Contains("usage_limit")
                || s.Contains("rate_limit_exceeded")
                || s.Contains("rate limit reached")
                || s.Contains("too many requests")
                || s.Contains("quota exceeded")
                || s.Contains("使用额度已用完")
                || s.Contains("额度已用完");
        }

        private static string QuoteArg(string value)
        {
            if (string.IsNullOrEmpty(value)) return "\"\"";
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static string ShortId(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            return id.Length > 8 ? id.Substring(0, 8) : id;
        }

        private static string TrimLine(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string flat = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length > max ? flat.Substring(0, max) + "…" : flat;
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

        private static AccountData FindById(List<AccountData> accounts, string id)
        {
            if (accounts == null || string.IsNullOrEmpty(id)) return null;
            foreach (AccountData a in accounts)
            {
                if (a != null && string.Equals(a.AccountId, id, StringComparison.OrdinalIgnoreCase))
                    return a;
            }
            return null;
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

        internal static bool IsQuotaExhausted(AccountData acc)
        {
            if (acc == null) return true;
            if (acc.FiveHour != null && acc.FiveHour.HasData && (acc.FiveHour.Exhausted || acc.FiveHour.Used >= 99.5 || acc.FiveHour.Remaining <= 0.5))
                return true;
            if (acc.Weekly != null && acc.Weekly.HasData && (acc.Weekly.Exhausted || acc.Weekly.Used >= 99.5 || acc.Weekly.Remaining <= 0.5))
                return true;
            return false;
        }

        internal static bool IsAccountUnusableOrExhausted(AccountData acc)
        {
            if (acc == null) return true;
            if (acc.NeedsReauth) return true;
            if (!string.IsNullOrEmpty(acc.Error)) return true;
            if (IsFreePlan(acc)) return true;
            if (acc.FiveHour == null || !acc.FiveHour.HasData) return true;
            if (IsQuotaExhausted(acc)) return true;
            return false;
        }

        internal static bool IsInCooldown(AccountData acc, Dictionary<string, long> cooldown, long nowUnix)
        {
            if (acc == null || cooldown == null) return false;
            long cd;
            if (cooldown.TryGetValue(CooldownKey(acc), out cd) && cd > nowUnix) return true;
            if (string.IsNullOrEmpty(acc.AccountId) && cooldown.TryGetValue((acc.Email ?? "").ToLowerInvariant(), out cd) && cd > nowUnix) return true;
            return false;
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
                if (IsInCooldown(acc, cooldown, nowUnix)) continue;
                if (acc.NeedsReauth || !string.IsNullOrEmpty(acc.Error) || IsFreePlan(acc)) continue;
                if (IsQuotaExhausted(acc)) continue;

                // 若候选账号尚未有 5h 额度数据（例如零网络启动态），也允许作为备选（排在已知最早重置的健康号之后）
                DateTime rt = (acc.FiveHour != null && acc.FiveHour.HasData && acc.FiveHour.ResetAt.HasValue)
                    ? acc.FiveHour.ResetAt.Value
                    : DateTime.MaxValue;
                if (best == null || rt < bestReset)
                {
                    best = acc;
                    bestReset = rt;
                }
            }
            return best;
        }

        private Dictionary<string, long> LoadCooldown()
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

        private void SaveCooldown(Dictionary<string, long> map)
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
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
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
    }
}

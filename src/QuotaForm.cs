using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Threading;
using System.Windows.Forms;

namespace CodexQuotaAutopilot
{
    internal class QuotaForm : Form
    {
        private const int DefaultWinW = 376;
        private const int DefaultWinH = 820;
        private const int TopBarH = 40;
        private const int ListTop = 48;
        private const int MinRowH = 66;
        private const int MaxRowH = 104;
        private const int StatsBlockH = 74;
        private const int LogBlockH = 176;
        private const int BottomBlockH = StatsBlockH + LogBlockH;
        private const int SideMargin = 14;
        private const int MaxLogLines = 500;

        private int W { get { return ClientSize.Width; } }
        private int H { get { return ClientSize.Height; } }

        private Font fTitle;
        private Font fEmail;
        private Font fLabel;
        private Font fValue;
        private Font fBoldValue;
        private Font fSmall;
        private Font fPill;
        private Font fButton;

        private readonly WidgetConfig config;
        private readonly CodexAccountStore accountStore;
        private readonly CliAutopilotEngine autoEngine;
        private readonly object accountsLock = new object();

        private List<AccountData> accounts = new List<AccountData>();
        private UsageStats stats = new UsageStats();
        private bool loading;
        private bool topMost = true;
        private BackgroundWorker worker;
        private System.Windows.Forms.Timer localTimer;
        private System.Windows.Forms.Timer tickTimer;
        private DateTime lastManualRefresh = DateTime.MinValue;
        private string conflictWarning;
        private string hoverButton = null;
        private int hoverSwitchIndex = -1;
        private int hoverHeaderIndex = -1;

        private string transientStatus;
        private bool transientError;
        private DateTime transientUntil = DateTime.MinValue;
        private string autoStatusText = "CLI 自动续跑未运行";

        private readonly Dictionary<string, DateTime> pendingResets = new Dictionary<string, DateTime>();

        private Rectangle btnTerm;
        private Rectangle btnAuto;
        private Rectangle btnRefresh;
        private Rectangle btnPin;
        private Rectangle btnMin;
        private Rectangle btnClose;
        private Rectangle btnSettings;

        private Rectangle[] switchRects = new Rectangle[0];
        private Rectangle[] renameRects = new Rectangle[0];

        private TextBox txtAutoLog;
        private readonly List<string> logLines = new List<string>();

        private bool dragging;
        private Point dragStart;

        public QuotaForm()
        {
            AutoConfig.EnsureDefaultFiles();
            config = WidgetConfig.Load();
            accountStore = new CodexAccountStore();
            accountStore.EnsureLoaded();

            Text = "CodexQuotaAutopilot";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ClientSize = new Size(DefaultWinW, DefaultWinH);
            MinimumSize = new Size(350, 680);
            BackColor = UiStyles.Bg;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            ShowInTaskbar = true;
            TopMost = true;

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int left = wa.Right - DefaultWinW - 24;
            int top = wa.Top + Math.Max(16, (wa.Height - DefaultWinH) / 4);
            Location = new Point(Math.Max(wa.Left, left), top);

            fTitle = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold);
            fEmail = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            fLabel = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);
            fValue = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Regular);
            fBoldValue = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold);
            fSmall = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular);
            fPill = new Font("Microsoft YaHei UI", 7.5f, FontStyle.Bold);
            fButton = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular);

            txtAutoLog = new TextBox();
            txtAutoLog.Multiline = true;
            txtAutoLog.ReadOnly = true;
            txtAutoLog.ScrollBars = ScrollBars.Vertical;
            txtAutoLog.WordWrap = false;
            txtAutoLog.BorderStyle = BorderStyle.FixedSingle;
            txtAutoLog.BackColor = UiStyles.Card;
            txtAutoLog.ForeColor = UiStyles.TextMuted;
            txtAutoLog.Font = new Font("Consolas", 8f, FontStyle.Regular);
            Controls.Add(txtAutoLog);

            autoEngine = new CliAutopilotEngine(
                accountStore,
                GetAccountsCopy,
                GetActiveAccountIdSafe,
                SetActiveAccountIdSafe,
                RefreshAccountsBlocking,
                delegate(string email) { return config.DisplayName(email); },
                AppendAutoLogSafe,
                SetAutoStatusSafe,
                OnCircuitBreakerTrippedSafe,
                RefreshLocalOnly);

            UpdateRects();

            // 手动点击「刷新」时才发起串行联网查询，彻底取消后台多号高频齐步轮询
            worker = new BackgroundWorker();
            worker.DoWork += delegate(object s, DoWorkEventArgs e)
            {
                bool isManual = (e.Argument is bool) && (bool)e.Argument;
                ReadResult rr = CodexQuotaClient.FetchAll(accountStore, isManual, config.ActiveAccountId);
                UsageStats st = CodexSessionStats.ReadToday();
                e.Result = new object[] { rr, st };
            };
            worker.RunWorkerCompleted += delegate(object s, RunWorkerCompletedEventArgs e)
            {
                loading = false;
                object[] pair = e.Result as object[];
                ReadResult res = pair != null ? pair[0] as ReadResult : null;
                UsageStats st = pair != null ? pair[1] as UsageStats : null;
                if (st != null) stats = st;
                if (res != null)
                {
                    conflictWarning = res.Warning;
                    if (!string.IsNullOrEmpty(res.Error))
                    {
                        ShowStatus(res.Error, true, 20);
                    }
                    else
                    {
                        ApplyAccountSnapshot(res.Accounts ?? new List<AccountData>());
                        if (!string.IsNullOrEmpty(res.Warning))
                        {
                            ShowStatus(res.Warning, true, 25);
                        }
                        else if (transientStatus != null && transientError)
                        {
                            transientStatus = null;
                            transientError = false;
                        }
                    }
                }
                Invalidate();
            };

            // 每 30 秒仅读取本地各账号独立 CODEX_HOME/sessions 与 ~/.codex/sessions（零网络请求）
            localTimer = new System.Windows.Forms.Timer();
            localTimer.Interval = 30000;
            localTimer.Tick += delegate { RefreshLocalOnly(); };

            tickTimer = new System.Windows.Forms.Timer();
            tickTimer.Interval = 1000;
            tickTimer.Tick += delegate { OnTick(); };

            Shown += delegate
            {
                localTimer.Start();
                tickTimer.Start();
                // 启动时零网络加载本地账号与隔离 sessions，避免冷启动向 OpenAI 批量请求
                RefreshLocalOnly();
                SyncAutoEngine(false);
            };
        }

        private List<AccountData> GetAccountsCopy()
        {
            lock (accountsLock)
            {
                return new List<AccountData>(accounts);
            }
        }

        private string GetActiveAccountIdSafe()
        {
            return config.ActiveAccountId;
        }

        private void SetActiveAccountIdSafe(string accountId)
        {
            config.ActiveAccountId = accountId ?? "";
            config.Save();
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        lock (accountsLock)
                        {
                            foreach (AccountData a in accounts)
                            {
                                a.IsCurrent = !string.IsNullOrEmpty(config.ActiveAccountId)
                                    && string.Equals(a.AccountId, config.ActiveAccountId, StringComparison.OrdinalIgnoreCase);
                            }
                        }
                        Invalidate();
                    });
                }
            }
            catch { }
        }

        private void OnCircuitBreakerTrippedSafe(string message)
        {
            try
            {
                if (config.SoundEnabled) SoundHelper.Play(config.SoundFile);
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        config.AutoContinue = false;
                        config.Save();
                        ShowStatus(message, true, 0);
                        RefreshLocalOnly();
                        Invalidate();
                    });
                }
            }
            catch { }
        }

        private List<AccountData> RefreshAccountsBlocking(bool useNetwork)
        {
            ReadResult rr = useNetwork
                ? CodexQuotaClient.FetchAll(accountStore, false, config.ActiveAccountId)
                : CodexQuotaClient.ReadLocalSnapshot(accountStore, config.ActiveAccountId);
            List<AccountData> list = (rr != null && rr.Accounts != null) ? rr.Accounts : GetAccountsCopy();
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        ApplyAccountSnapshot(list);
                        if (rr != null && !string.IsNullOrEmpty(rr.Warning))
                            ShowStatus(rr.Warning, true, 20);
                        Invalidate();
                    });
                }
            }
            catch { }
            return list;
        }

        private void RefreshLocalOnly()
        {
            if (loading) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReadResult rr = CodexQuotaClient.ReadLocalSnapshot(accountStore, config.ActiveAccountId);
                UsageStats st = CodexSessionStats.ReadToday();
                try
                {
                    if (!IsHandleCreated || IsDisposed) return;
                    BeginInvoke((MethodInvoker)delegate
                    {
                        if (st != null) stats = st;
                        if (rr != null)
                        {
                            conflictWarning = rr.Warning;
                            if (!string.IsNullOrEmpty(rr.Error) && (rr.Accounts == null || rr.Accounts.Count == 0))
                            {
                                ApplyAccountSnapshot(new List<AccountData>());
                                ShowStatus(rr.Error, false, 15);
                            }
                            else
                            {
                                ApplyAccountSnapshot(rr.Accounts ?? new List<AccountData>());
                                if (!string.IsNullOrEmpty(rr.Warning))
                                {
                                    ShowStatus(rr.Warning, true, 20);
                                }
                            }
                        }
                        Invalidate();
                    });
                }
                catch { }
            });
        }

        private void ApplyAccountSnapshot(List<AccountData> list)
        {
            string curId = null;
            foreach (AccountData a in list)
            {
                if (a != null && a.IsCurrent) { curId = a.AccountId; break; }
            }
            if (!string.IsNullOrEmpty(curId) && string.IsNullOrEmpty(config.ActiveAccountId))
            {
                config.ActiveAccountId = curId;
                config.Save();
            }
            lock (accountsLock)
            {
                accounts = list;
            }
            BuildHitRects();
            CheckDueResets(DateTime.Now);
            UpdatePendingResets(list);
        }

        private void AppendAutoLogSafe(string line)
        {
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    logLines.Add(line);
                    if (logLines.Count > MaxLogLines)
                        logLines.RemoveRange(0, logLines.Count - MaxLogLines);
                    txtAutoLog.Lines = logLines.ToArray();
                    txtAutoLog.SelectionStart = txtAutoLog.TextLength;
                    txtAutoLog.ScrollToCaret();
                });
            }
            catch { }
        }

        private void SetAutoStatusSafe(string text)
        {
            try
            {
                if (!IsHandleCreated || IsDisposed) return;
                BeginInvoke((MethodInvoker)delegate
                {
                    autoStatusText = string.IsNullOrEmpty(text) ? "CLI 自动续跑未运行" : text;
                    Invalidate(new Rectangle(0, H - LogBlockH, W, 24));
                });
            }
            catch { }
        }

        private static Size MeasureTextTight(string text, Font font)
        {
            return TextRenderer.MeasureText(text, font, new Size(4000, 400), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        private static Rectangle MakeFlatRect(string text, Font font, int right, int centerY)
        {
            Size sz = MeasureTextTight(text, font);
            int bw = sz.Width + 8;
            int bh = sz.Height + 4;
            return new Rectangle(right - bw, centerY - bh / 2, bw, bh);
        }

        private void UpdateRects()
        {
            if (fButton == null) return;
            int w = W;
            int h = H;
            int topCy = TopBarH / 2;
            int right = w - 12;
            btnClose = MakeFlatRect("×", fButton, right, topCy);
            btnMin = MakeFlatRect("—", fButton, btnClose.Left - 5, topCy);
            btnPin = MakeFlatRect("置顶", fButton, btnMin.Left - 5, topCy);
            btnRefresh = MakeFlatRect("刷新", fButton, btnPin.Left - 5, topCy);
            btnAuto = MakeFlatRect("自动", fButton, btnRefresh.Left - 5, topCy);
            btnTerm = MakeFlatRect("终端", fButton, btnAuto.Left - 5, topCy);
            btnSettings = MakeFlatRect("设置", fButton, w - SideMargin, h - LogBlockH - 14);

            if (txtAutoLog != null)
            {
                int logTop = h - LogBlockH + 24;
                int logH = Math.Max(80, LogBlockH - 34);
                txtAutoLog.SetBounds(SideMargin, logTop, Math.Max(120, w - SideMargin * 2), logH);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRects();
            BuildHitRects();
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0084)
            {
                base.WndProc(ref m);
                if (m.Result.ToInt64() == 1)
                {
                    long lp = m.LParam.ToInt64();
                    int sx = (short)(lp & 0xFFFF);
                    int sy = (short)((lp >> 16) & 0xFFFF);
                    Point p = PointToClient(new Point(sx, sy));
                    int edge = 5;
                    bool left = p.X <= edge;
                    bool right = p.X >= W - edge;
                    bool top = p.Y <= edge;
                    bool bottom = p.Y >= H - edge;
                    if (left && top) m.Result = new IntPtr(13);
                    else if (right && top) m.Result = new IntPtr(14);
                    else if (left && bottom) m.Result = new IntPtr(16);
                    else if (right && bottom) m.Result = new IntPtr(17);
                    else if (left) m.Result = new IntPtr(10);
                    else if (right) m.Result = new IntPtr(11);
                    else if (top) m.Result = new IntPtr(12);
                    else if (bottom) m.Result = new IntPtr(15);
                }
                return;
            }
            base.WndProc(ref m);
        }

        private void GetRowMetrics(out int rowH)
        {
            int count = Math.Max(1, accounts.Count);
            int area = (H - BottomBlockH - 4) - ListTop;
            int fit = area / count;
            if (fit < MinRowH) fit = MinRowH;
            if (fit > MaxRowH) fit = MaxRowH;
            rowH = fit;
        }

        private static void GetRowLayout(int index, int rowH, out int y, out int headerY, out int row1Y, out int row2Y)
        {
            y = ListTop + index * rowH;
            if (rowH >= 74)
            {
                headerY = y + 6;
                row1Y = y + 29;
                row2Y = y + 49;
            }
            else
            {
                headerY = y + 4;
                row1Y = y + 24;
                row2Y = y + 42;
            }
        }

        private void BuildHitRects()
        {
            if (fSmall == null) return;
            int rowH;
            GetRowMetrics(out rowH);
            int n = accounts.Count;
            switchRects = new Rectangle[n];
            renameRects = new Rectangle[n];
            int swW = MeasureTextTight("选用", fSmall).Width;
            int useW = MeasureTextTight("当前", fSmall).Width;
            int swH = MeasureTextTight("选用", fSmall).Height;
            int slotW = Math.Max(swW, useW) + 8;
            int slotH = swH + 4;
            for (int i = 0; i < n; i++)
            {
                int y, headerY, row1Y, row2Y;
                GetRowLayout(i, rowH, out y, out headerY, out row1Y, out row2Y);
                switchRects[i] = new Rectangle(W - SideMargin - slotW, headerY + (20 - slotH) / 2, slotW, slotH);
                renameRects[i] = new Rectangle(SideMargin, headerY - 2, Math.Max(80, W - SideMargin - slotW - 12 - SideMargin - 80), 24);
            }
            if (hoverSwitchIndex >= n) hoverSwitchIndex = -1;
            if (hoverHeaderIndex >= n) hoverHeaderIndex = -1;
        }

        private void UpdatePendingResets(List<AccountData> list)
        {
            DateTime now = DateTime.Now;
            foreach (AccountData acc in list)
            {
                if (acc == null || string.IsNullOrEmpty(acc.Email)) continue;
                string keyBase = !string.IsNullOrEmpty(acc.AccountId) ? acc.AccountId.ToLowerInvariant() : acc.Email.ToLowerInvariant();
                if (acc.FiveHour != null && acc.FiveHour.ResetAt.HasValue && acc.FiveHour.ResetAt.Value > now)
                    pendingResets[keyBase + "|5h"] = acc.FiveHour.ResetAt.Value;
                if (acc.Weekly != null && acc.Weekly.ResetAt.HasValue && acc.Weekly.ResetAt.Value > now)
                    pendingResets[keyBase + "|7d"] = acc.Weekly.ResetAt.Value;
            }
        }

        private void FireResetAlert(List<string> due, List<DateTime> dueTimes)
        {
            if (config.SoundEnabled) SoundHelper.Play(config.SoundFile);
            string key0 = due[due.Count - 1];
            DateTime rt0 = dueTimes[dueTimes.Count - 1];
            int sep = key0.LastIndexOf('|');
            string accKey = sep > 0 ? key0.Substring(0, sep) : key0;
            string label = accKey;
            lock (accountsLock)
            {
                foreach (AccountData a in accounts)
                {
                    if (!string.IsNullOrEmpty(a.AccountId) && string.Equals(a.AccountId, accKey, StringComparison.OrdinalIgnoreCase))
                    {
                        label = config.DisplayName(a.Email);
                        break;
                    }
                    if (string.Equals(a.Email, accKey, StringComparison.OrdinalIgnoreCase))
                    {
                        label = config.DisplayName(a.Email);
                        break;
                    }
                }
            }
            string tierName = key0.EndsWith("|7d", StringComparison.Ordinal) ? "每周" : "5 小时";
            ShowStatus(label + " · " + tierName + "额度已重置（" + rt0.ToString("HH:mm") + "）", false, 15);
        }

        private void CheckDueResets(DateTime now)
        {
            List<string> due = new List<string>();
            List<DateTime> dueTimes = new List<DateTime>();
            foreach (string key in new List<string>(pendingResets.Keys))
            {
                DateTime rt = pendingResets[key];
                if (now >= rt)
                {
                    pendingResets.Remove(key);
                    if ((now - rt).TotalMinutes <= 2.5)
                    {
                        due.Add(key);
                        dueTimes.Add(rt);
                    }
                }
            }
            if (due.Count > 0) FireResetAlert(due, dueTimes);
        }

        private void OnTick()
        {
            DateTime now = DateTime.Now;
            bool needPaint = false;
            CheckDueResets(now);
            if (transientStatus != null && now >= transientUntil)
            {
                transientStatus = null;
                transientError = false;
                needPaint = true;
            }
            if (needPaint) Invalidate();
        }

        private void ShowStatus(string message, bool error, int seconds)
        {
            transientStatus = message;
            transientError = error;
            transientUntil = seconds <= 0 ? DateTime.MaxValue : DateTime.Now.AddSeconds(seconds);
            Invalidate();
        }

        private void SyncAutoEngine(bool fromUser)
        {
            if (config.AutoContinue)
            {
                autoEngine.Start();
                if (fromUser) ShowStatus("已开启纯 CLI 自动续跑（独立 CODEX_HOME 隔离）", false, 6);
            }
            else
            {
                autoEngine.Stop();
                if (fromUser) ShowStatus("已停止 CLI 自动续跑", false, 6);
            }
        }

        private void StartManualRefresh(bool bypassDebounce = false)
        {
            if (loading) return;
            if (!bypassDebounce)
            {
                double elapsed = (DateTime.Now - lastManualRefresh).TotalSeconds;
                if (elapsed < 10.0)
                {
                    ShowStatus("刷新过于频繁，请 " + (int)Math.Ceiling(10.0 - elapsed) + " 秒后再试", false, 3);
                    return;
                }
                lastManualRefresh = DateTime.Now;
            }
            loading = true;
            ShowStatus("正在按需串行查询额度（低频防风控）…", false, 0);
            Invalidate();
            worker.RunWorkerAsync(true);
        }

        private void SelectCliAccount(int idx)
        {
            if (idx < 0 || idx >= accounts.Count) return;
            AccountData acc = accounts[idx];
            if (acc.IsCurrent)
            {
                ShowStatus(config.DisplayName(acc.Email) + " 已是当前 CLI 目标账号", false, 4);
                return;
            }
            if (acc.NeedsReauth)
            {
                ShowStatus(config.DisplayName(acc.Email) + " 登录已失效，请在设置中重新登录", true, 8);
                return;
            }
            SetActiveAccountIdSafe(acc.AccountId);
            ShowStatus("已选定 CLI 账号：" + config.DisplayName(acc.Email) + "（独立隔离，未改动桌面端）", false, 8);
        }

        private void OpenCliTerminal()
        {
            StoredAccount target = accountStore.FindById(config.ActiveAccountId);
            if (target == null)
            {
                List<StoredAccount> all = accountStore.Snapshot();
                foreach (StoredAccount a in all)
                {
                    if (!a.NeedsReauth && !string.Equals((a.Plan ?? "").Trim(), "Free", StringComparison.OrdinalIgnoreCase))
                    {
                        target = a;
                        break;
                    }
                }
            }
            if (target == null)
            {
                ShowStatus("没有可用的健康账号，请先在设置中添加或重新登录。", true, 8);
                return;
            }
            AutoConfig ac = AutoConfig.Load();
            string err;
            string homeDir = CliAutopilotEngine.LaunchInteractiveTerminal(accountStore, target, ac, out err);
            if (err != null)
            {
                ShowStatus(err, true, 10);
            }
            else
            {
                ShowStatus("已启动独立 CLI 终端：" + config.DisplayName(target.Email), false, 8);
                AppendAutoLogSafe("[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] 已打开交互式 CLI 终端 [" + config.DisplayName(target.Email) + "] CODEX_HOME=" + homeDir);
            }
        }

        private void OpenRename(int idx)
        {
            if (idx < 0 || idx >= accounts.Count) return;
            AccountData acc = accounts[idx];
            using (RenameDialog dlg = new RenameDialog(acc.Email, config.AliasFor(acc.Email)))
            {
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    string val = (dlg.ResultName ?? "").Trim();
                    if (val.Length == 0) config.Aliases.Remove(acc.Email);
                    else config.Aliases[acc.Email] = val;
                    config.Save();
                    Invalidate();
                }
            }
        }

        private void OpenSettings()
        {
            using (SettingsDialog dlg = new SettingsDialog(config, accountStore))
            {
                DialogResult dr = dlg.ShowDialog(this);
                if (dr == DialogResult.OK)
                {
                    config.SoundEnabled = dlg.SoundEnabled;
                    config.SoundFile = dlg.SoundFile ?? "";
                    config.HideEmail = dlg.HideEmail;
                    config.AutoContinue = dlg.AutoContinue;
                    config.Save();
                    SyncAutoEngine(false);
                    ShowStatus("设置与 CLI 配置已保存", false, 6);
                }
                if (dlg.AccountsChanged)
                {
                    RefreshLocalOnly();
                }
                Invalidate();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(UiStyles.Bg);

            DrawTopBar(g);
            DrawRows(g);
            DrawBottomStatsAndLogHeader(g);
        }

        private void DrawFlatButton(Graphics g, Rectangle r, string text, bool active)
        {
            bool hover = hoverButton == text;
            Color border = (active || hover) ? UiStyles.Accent : Color.FromArgb(55, 64, 86);
            Color fg = (active || hover) ? Color.FromArgb(253, 186, 116) : UiStyles.TextMain;
            using (Pen p = new Pen(border, 1f))
            {
                g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
            }
            TextRenderer.DrawText(g, text, fButton, r, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        private void DrawTopBar(Graphics g)
        {
            using (SolidBrush dot = new SolidBrush(UiStyles.Accent))
                g.FillEllipse(dot, 14, TopBarH / 2 - 4, 8, 8);
            TextRenderer.DrawText(g, "Codex CLI", fTitle, new Rectangle(28, 0, 110, TopBarH), UiStyles.TextMain, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);

            DrawFlatButton(g, btnTerm, "终端", false);
            DrawFlatButton(g, btnAuto, "自动", config.AutoContinue);
            DrawFlatButton(g, btnRefresh, "刷新", loading);
            DrawFlatButton(g, btnPin, "置顶", topMost);
            DrawFlatButton(g, btnMin, "—", false);
            DrawFlatButton(g, btnClose, "×", false);

            using (Pen sep = new Pen(Color.FromArgb(28, 34, 48), 1f))
                g.DrawLine(sep, 0, TopBarH - 1, W, TopBarH - 1);
        }

        private Color TierColor(TierData t)
        {
            if (t == null || !t.HasData) return UiStyles.TextMuted;
            if (t.Exhausted || t.Remaining <= 0.1) return UiStyles.Red;
            if (t.Remaining < 20) return UiStyles.Orange;
            return UiStyles.Green;
        }

        private static string FormatPercent(double v)
        {
            if (Math.Abs(v - Math.Round(v)) < 0.05) return ((int)Math.Round(v)).ToString();
            return v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static string FormatReset(DateTime? resetAt)
        {
            if (!resetAt.HasValue) return "重置 —";
            return "重置 " + resetAt.Value.ToString("MM-dd HH:mm");
        }

        private void DrawTierRow(Graphics g, int x, int y, string label, TierData t, string err)
        {
            using (SolidBrush sb = new SolidBrush(UiStyles.TextMuted))
                g.DrawString(label, fLabel, sb, x, y + 1);

            string valText;
            Color color;
            if (t != null && t.HasData)
            {
                if (string.Equals(label, "5 小时", StringComparison.Ordinal) && !string.IsNullOrEmpty(err))
                {
                    valText = err;
                    color = UiStyles.Red;
                }
                else
                {
                    valText = "已用 " + FormatPercent(t.Used) + "% · 剩余 " + FormatPercent(t.Remaining) + "%";
                    color = TierColor(t);
                }
            }
            else if (!string.IsNullOrEmpty(err))
            {
                valText = err;
                color = UiStyles.Red;
            }
            else
            {
                valText = "本地待刷新（点右上角刷新）";
                color = UiStyles.TextMuted;
            }

            using (SolidBrush sb = new SolidBrush(color))
                g.DrawString(valText, fValue, sb, x + 52, y);

            string rt = FormatReset(t != null ? t.ResetAt : null);
            Color rColor = (t != null && t.ResetAt.HasValue) ? UiStyles.TextMain : UiStyles.TextMuted;
            using (SolidBrush sb = new SolidBrush(rColor))
            using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Far })
                g.DrawString(rt, fBoldValue, sb, new RectangleF(x, y - 1, W - SideMargin - x, 20), sf);
        }

        private void DrawSwitchCell(Graphics g, Rectangle r, bool current, bool hover)
        {
            string text = current ? "当前" : "选用";
            if (current)
            {
                TextRenderer.DrawText(g, text, fSmall, r, UiStyles.Green, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                return;
            }
            Color border = hover ? UiStyles.Accent : Color.FromArgb(55, 64, 86);
            Color fg = hover ? Color.FromArgb(253, 186, 116) : UiStyles.TextMain;
            using (Pen p = new Pen(border, 1f))
                g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
            TextRenderer.DrawText(g, text, fSmall, r, fg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        }

        private void DrawRows(Graphics g)
        {
            if (accounts.Count == 0)
            {
                string msg = !string.IsNullOrEmpty(transientStatus) ? transientStatus : "尚未添加账号，请点击右下角「设置」登录或导入。";
                using (StringFormat sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (SolidBrush main = new SolidBrush(transientError ? UiStyles.Red : UiStyles.TextMuted))
                    g.DrawString(msg, fValue, main, new RectangleF(SideMargin, ListTop, W - SideMargin * 2, 120), sf);
                return;
            }

            BuildHitRects();
            int rowH;
            GetRowMetrics(out rowH);

            for (int i = 0; i < accounts.Count; i++)
            {
                AccountData acc = accounts[i];
                int y, headerY, row1Y, row2Y;
                GetRowLayout(i, rowH, out y, out headerY, out row1Y, out row2Y);
                if (i > 0)
                {
                    using (Pen sep = new Pen(Color.FromArgb(30, 36, 50), 1f))
                        g.DrawLine(sep, SideMargin, y, W - SideMargin, y);
                }

                Rectangle sw = switchRects[i];
                string alias = config.AliasFor(acc.Email);
                string primary;
                string secondary = null;
                if (config.HideEmail)
                {
                    primary = string.IsNullOrEmpty(alias) ? WidgetConfig.MaskEmail(acc.Email) : alias;
                }
                else
                {
                    primary = string.IsNullOrEmpty(alias) ? acc.Email : alias;
                    secondary = string.IsNullOrEmpty(alias) ? null : acc.Email;
                }

                string plan = string.IsNullOrEmpty(acc.Plan) ? "" : acc.Plan;
                if (!string.IsNullOrEmpty(acc.ProxyUrl))
                    plan = plan.Length > 0 ? (plan + "·代理") : "代理";
                int planLeft = sw.X - 8;
                if (plan.Length > 0)
                {
                    Size psz = MeasureTextTight(plan, fPill);
                    planLeft = sw.X - 8 - psz.Width;
                    TextRenderer.DrawText(g, plan, fPill, new Rectangle(planLeft, headerY + 1, psz.Width, 18), Color.FromArgb(196, 181, 253), TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }

                int textMaxX = (plan.Length > 0 ? planLeft : sw.X) - 6;
                int textMaxW = Math.Max(60, textMaxX - SideMargin);
                Color nameColor = (hoverHeaderIndex == i) ? UiStyles.Accent : (acc.IsCurrent ? Color.FromArgb(253, 186, 116) : UiStyles.TextMain);

                using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    if (secondary == null)
                    {
                        using (SolidBrush eb = new SolidBrush(nameColor))
                            g.DrawString(primary, fEmail, eb, new RectangleF(SideMargin, headerY, textMaxW, 20), sf);
                    }
                    else
                    {
                        using (SolidBrush eb = new SolidBrush(nameColor))
                        {
                            float pw = g.MeasureString(primary, fEmail).Width;
                            int aw = (int)Math.Ceiling(Math.Min(pw, textMaxW));
                            g.DrawString(primary, fEmail, eb, new RectangleF(SideMargin, headerY, aw, 20), sf);
                            int emailX = SideMargin + aw + 6;
                            int emailW = textMaxX - emailX;
                            if (emailW > 40)
                            {
                                using (SolidBrush mb = new SolidBrush(UiStyles.TextMuted))
                                    g.DrawString(secondary, fSmall, mb, new RectangleF(emailX, headerY + 2, emailW, 18), sf);
                            }
                        }
                    }
                }

                DrawSwitchCell(g, sw, acc.IsCurrent, hoverSwitchIndex == i);
                string fhErr = !string.IsNullOrEmpty(acc.Error)
                    ? acc.Error
                    : (CliAutopilotEngine.IsFreePlan(acc) ? "免费账号（无额度）" : null);
                DrawTierRow(g, SideMargin, row1Y, "5 小时", acc.FiveHour, fhErr);
                DrawTierRow(g, SideMargin, row2Y, "每周", acc.Weekly, null);
            }
        }

        private static string FormatTokensYi(long value)
        {
            if (value <= 0) return "0 亿";
            double yi = value / 100000000.0;
            if (yi < 0.01) return "<0.01 亿";
            return yi.ToString("0.##", CultureInfo.InvariantCulture) + " 亿";
        }

        private static string FormatHitRate(double rate)
        {
            double percent = Math.Max(0, Math.Min(100, rate * 100));
            if (percent >= 99.95) return "100%";
            return percent.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        private void DrawBottomStatsAndLogHeader(Graphics g)
        {
            int statsSepY = H - BottomBlockH;
            using (Pen sep = new Pen(Color.FromArgb(28, 34, 48), 1f))
                g.DrawLine(sep, 0, statsSepY, W, statsSepY);

            string[] labels = new string[] { "今天消耗", "缓存命中率", "总请求数", "总成本" };
            string[] values = new string[4];
            if (stats.Ok)
            {
                values[0] = FormatTokensYi(stats.RealTokens);
                values[1] = stats.Requests > 0 ? FormatHitRate(stats.CacheHitRate) : "0%";
                values[2] = stats.Requests.ToString("0", CultureInfo.InvariantCulture);
                values[3] = Math.Round(stats.CostCny, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "元";
            }
            else
            {
                values[0] = values[1] = values[2] = values[3] = "—";
            }

            int colW = (W - SideMargin * 2) / 2;
            for (int i = 0; i < 4; i++)
            {
                int col = i % 2;
                int row = i / 2;
                int x = SideMargin + col * colW;
                int ly = statsSepY + 8 + row * 20;
                int lw = MeasureTextTight(labels[i], fSmall).Width;
                TextRenderer.DrawText(g, labels[i], fSmall, new Rectangle(x, ly, lw, 18), UiStyles.TextMuted, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(g, values[i], fBoldValue, new Rectangle(x + lw + 4, ly, Math.Max(40, colW - lw - 4), 18), UiStyles.TextMain, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            }

            int statusY = H - LogBlockH - 24;
            if (!string.IsNullOrEmpty(transientStatus))
            {
                Color fc = transientError ? UiStyles.Red : UiStyles.TextMuted;
                using (SolidBrush sb = new SolidBrush(fc))
                using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                    g.DrawString(transientStatus, fSmall, sb, new RectangleF(SideMargin, statusY, W - SideMargin * 2 - 64, 20), sf);
            }
            DrawFlatButton(g, btnSettings, "设置", false);

            int logSepY = H - LogBlockH;
            using (Pen sep = new Pen(Color.FromArgb(28, 34, 48), 1f))
                g.DrawLine(sep, 0, logSepY, W, logSepY);

            string logTitle = "CLI 日志 · " + autoStatusText;
            Color titleColor = autoEngine.IsRunning ? UiStyles.Orange : UiStyles.TextMuted;
            using (SolidBrush sb = new SolidBrush(titleColor))
            using (StringFormat sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center })
                g.DrawString(logTitle, fSmall, sb, new RectangleF(SideMargin, logSepY + 2, W - SideMargin * 2, 20), sf);
        }

        private string HitButton(Point p)
        {
            if (btnTerm.Contains(p)) return "终端";
            if (btnAuto.Contains(p)) return "自动";
            if (btnRefresh.Contains(p)) return "刷新";
            if (btnPin.Contains(p)) return "置顶";
            if (btnMin.Contains(p)) return "—";
            if (btnClose.Contains(p)) return "×";
            if (btnSettings.Contains(p)) return "设置";
            return null;
        }

        private int HitSwitch(Point p)
        {
            for (int i = 0; i < switchRects.Length && i < accounts.Count; i++)
                if (switchRects[i].Contains(p)) return i;
            return -1;
        }

        private int HitRename(Point p)
        {
            for (int i = 0; i < renameRects.Length && i < accounts.Count; i++)
                if (renameRects[i].Contains(p)) return i;
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Point screen = PointToScreen(e.Location);
                Location = new Point(screen.X - dragStart.X, screen.Y - dragStart.Y);
                return;
            }
            string hb = HitButton(e.Location);
            int oldSwitch = hoverSwitchIndex;
            int oldHeader = hoverHeaderIndex;
            hoverSwitchIndex = -1;
            hoverHeaderIndex = -1;
            if (hb == null)
            {
                int si = HitSwitch(e.Location);
                if (si >= 0 && si < accounts.Count && !accounts[si].IsCurrent) hoverSwitchIndex = si;
                else if (si < 0)
                {
                    int hi = HitRename(e.Location);
                    if (hi >= 0 && hi < accounts.Count) hoverHeaderIndex = hi;
                }
            }
            if (hb != hoverButton || oldSwitch != hoverSwitchIndex || oldHeader != hoverHeaderIndex)
            {
                hoverButton = hb;
                Cursor = (hb != null || hoverSwitchIndex >= 0 || hoverHeaderIndex >= 0) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            string hb = HitButton(e.Location);
            if (hb == "终端") { OpenCliTerminal(); return; }
            if (hb == "自动")
            {
                config.AutoContinue = !config.AutoContinue;
                config.Save();
                SyncAutoEngine(true);
                Invalidate();
                return;
            }
            if (hb == "刷新") { StartManualRefresh(false); return; }
            if (hb == "置顶") { topMost = !topMost; TopMost = topMost; Invalidate(); return; }
            if (hb == "—") { WindowState = FormWindowState.Minimized; return; }
            if (hb == "×") { Close(); return; }
            if (hb == "设置") { OpenSettings(); return; }
            int si = HitSwitch(e.Location);
            if (si >= 0) { SelectCliAccount(si); return; }
            int hi = HitRename(e.Location);
            if (hi >= 0) { OpenRename(hi); return; }
            if (e.Y <= TopBarH)
            {
                dragging = true;
                dragStart = e.Location;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            dragging = false;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                using (ConfirmCloseDialog dlg = new ConfirmCloseDialog(autoEngine != null && autoEngine.IsRunning))
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK)
                    {
                        e.Cancel = true;
                        return;
                    }
                }
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (localTimer != null) { localTimer.Stop(); localTimer.Dispose(); localTimer = null; }
            if (tickTimer != null) { tickTimer.Stop(); tickTimer.Dispose(); tickTimer = null; }
            autoEngine.Stop();
            Font[] fonts = new Font[] { fTitle, fEmail, fLabel, fValue, fBoldValue, fSmall, fPill, fButton };
            foreach (Font f in fonts)
            {
                if (f != null) { try { f.Dispose(); } catch { } }
            }
            base.OnFormClosed(e);
        }
    }
}

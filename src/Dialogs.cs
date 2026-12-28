using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace CodexQuotaAutopilot
{
    internal static class UiStyles
    {
        public static readonly Color Bg = Color.FromArgb(15, 17, 23);
        public static readonly Color Card = Color.FromArgb(22, 27, 38);
        public static readonly Color Border = Color.FromArgb(36, 43, 58);
        public static readonly Color TextMain = Color.FromArgb(229, 231, 235);
        public static readonly Color TextMuted = Color.FromArgb(139, 147, 167);
        public static readonly Color Accent = Color.FromArgb(249, 115, 22);
        public static readonly Color Green = Color.FromArgb(52, 211, 153);
        public static readonly Color Orange = Color.FromArgb(245, 158, 11);
        public static readonly Color Red = Color.FromArgb(248, 113, 113);
        public static readonly Color ButtonBg = Color.FromArgb(30, 36, 51);

        public static Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(52, 61, 82);
            b.FlatAppearance.MouseOverBackColor = Color.FromArgb(45, 53, 72);
            b.BackColor = ButtonBg;
            b.ForeColor = TextMain;
            b.TabStop = false;
            return b;
        }
    }

    internal class RenameDialog : Form
    {
        public string ResultName;
        private TextBox txt;

        public RenameDialog(string email, string currentAlias)
        {
            Text = "重命名账号";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(420, 148);
            BackColor = UiStyles.Bg;
            ForeColor = UiStyles.TextMain;
            Font = new Font("Microsoft YaHei UI", 9f);
            KeyPreview = true;

            Label lbl = new Label();
            lbl.Text = "为 " + email + " 设置别名：";
            lbl.AutoSize = false;
            lbl.SetBounds(16, 14, 388, 22);
            lbl.ForeColor = UiStyles.TextMuted;
            Controls.Add(lbl);

            txt = new TextBox();
            txt.SetBounds(16, 42, 388, 26);
            txt.Text = currentAlias ?? "";
            txt.MaxLength = 24;
            txt.BackColor = UiStyles.Card;
            txt.ForeColor = UiStyles.TextMain;
            txt.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(txt);

            Button btnOk = UiStyles.MakeButton("保存", 104, 100, 96, 30);
            Button btnClear = UiStyles.MakeButton("清除别名", 208, 100, 96, 30);
            Button btnCancel = UiStyles.MakeButton("取消", 312, 100, 92, 30);
            Controls.Add(btnOk);
            Controls.Add(btnClear);
            Controls.Add(btnCancel);

            btnOk.Click += delegate { ResultName = txt.Text; DialogResult = DialogResult.OK; Close(); };
            btnClear.Click += delegate { ResultName = ""; DialogResult = DialogResult.OK; Close(); };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Shown += delegate { txt.Focus(); txt.SelectAll(); };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DialogResult = DialogResult.Cancel;
                Close();
            }
            else if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                ResultName = txt.Text;
                DialogResult = DialogResult.OK;
                Close();
            }
        }
    }

    internal class ProxyDialog : Form
    {
        public string ResultProxy;
        private TextBox txt;

        public ProxyDialog(string email, string currentProxy)
        {
            Text = "设置单账号独立代理";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(440, 160);
            BackColor = UiStyles.Bg;
            ForeColor = UiStyles.TextMain;
            Font = new Font("Microsoft YaHei UI", 9f);
            KeyPreview = true;

            Label lbl = new Label();
            lbl.Text = "为 " + email + " 指定独立代理（如 http://127.0.0.1:7891，留空使用全局代理）：";
            lbl.AutoSize = false;
            lbl.SetBounds(16, 14, 408, 36);
            lbl.ForeColor = UiStyles.TextMuted;
            Controls.Add(lbl);

            txt = new TextBox();
            txt.SetBounds(16, 56, 408, 26);
            txt.Text = currentProxy ?? "";
            txt.BackColor = UiStyles.Card;
            txt.ForeColor = UiStyles.TextMain;
            txt.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(txt);

            Button btnOk = UiStyles.MakeButton("保存", 124, 112, 96, 30);
            Button btnClear = UiStyles.MakeButton("清除代理", 228, 112, 96, 30);
            Button btnCancel = UiStyles.MakeButton("取消", 332, 112, 92, 30);
            Controls.Add(btnOk);
            Controls.Add(btnClear);
            Controls.Add(btnCancel);

            btnOk.Click += delegate { ResultProxy = (txt.Text ?? "").Trim(); DialogResult = DialogResult.OK; Close(); };
            btnClear.Click += delegate { ResultProxy = ""; DialogResult = DialogResult.OK; Close(); };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
            Shown += delegate { txt.Focus(); txt.SelectAll(); };
        }
    }

    internal class SettingsDialog : Form
    {
        public bool SoundEnabled;
        public string SoundFile;
        public bool HideEmail;
        public bool AutoContinue;
        public bool AccountsChanged;

        private CheckBox chkHide;
        private CheckBox chkSound;
        private CheckBox chkAuto;
        private TextBox txtSound;
        private TextBox txtWorkDir;
        private TextBox txtModel;
        private ComboBox cmbEffort;
        private TextBox txtProxy;
        private ListBox lstAccounts;
        private Label lblAccStatus;
        private Button btnBrowserLogin;
        private Button btnRelogin;
        private Button btnImport;
        private Button btnProxy;
        private Button btnDelete;
        private bool loginInProgress;
        private string currentFile;
        private readonly CodexAccountStore store;
        private readonly WidgetConfig config;
        private readonly AutoConfig autoConfig;
        private ManualResetEvent loginCancel;

        public SettingsDialog(WidgetConfig cfg, CodexAccountStore accountStore)
        {
            config = cfg;
            store = accountStore;
            autoConfig = AutoConfig.Load();
            currentFile = cfg.SoundFile ?? "";

            Text = "设置与 CLI 账号管理";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(560, 686);
            BackColor = UiStyles.Bg;
            ForeColor = UiStyles.TextMain;
            Font = new Font("Microsoft YaHei UI", 9f);
            KeyPreview = true;

            chkHide = new CheckBox();
            chkHide.Text = "隐藏账号邮箱地址（卡片上只显示别名）";
            chkHide.Checked = cfg.HideEmail;
            chkHide.SetBounds(16, 12, 528, 22);
            chkHide.ForeColor = UiStyles.TextMain;
            Controls.Add(chkHide);

            chkSound = new CheckBox();
            chkSound.Text = "额度重置或触发熔断停机时播放提示音";
            chkSound.Checked = cfg.SoundEnabled;
            chkSound.SetBounds(16, 38, 528, 22);
            chkSound.ForeColor = UiStyles.TextMain;
            Controls.Add(chkSound);

            chkAuto = new CheckBox();
            chkAuto.Text = "纯 CLI 自动续跑（独立 CODEX_HOME 隔离，遇 token_revoked 立即熔断停机）";
            chkAuto.Checked = cfg.AutoContinue;
            chkAuto.SetBounds(16, 64, 528, 22);
            chkAuto.ForeColor = UiStyles.TextMain;
            Controls.Add(chkAuto);

            // 目标项目目录
            Label lblDir = new Label();
            lblDir.Text = "项目目录：";
            lblDir.SetBounds(16, 98, 78, 22);
            lblDir.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblDir);

            txtWorkDir = new TextBox();
            txtWorkDir.SetBounds(98, 96, 360, 24);
            txtWorkDir.BackColor = UiStyles.Card;
            txtWorkDir.ForeColor = UiStyles.TextMain;
            txtWorkDir.BorderStyle = BorderStyle.FixedSingle;
            txtWorkDir.Text = autoConfig.WorkingDir ?? "";
            Controls.Add(txtWorkDir);

            Button btnBrowseDir = UiStyles.MakeButton("浏览…", 464, 95, 80, 26);
            Controls.Add(btnBrowseDir);

            // 模型 & 思考强度 & 全局代理
            Label lblModel = new Label();
            lblModel.Text = "模型：";
            lblModel.SetBounds(16, 130, 50, 22);
            lblModel.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblModel);

            txtModel = new TextBox();
            txtModel.SetBounds(98, 128, 180, 24);
            txtModel.BackColor = UiStyles.Card;
            txtModel.ForeColor = UiStyles.TextMain;
            txtModel.BorderStyle = BorderStyle.FixedSingle;
            txtModel.Text = autoConfig.Model ?? "";
            Controls.Add(txtModel);

            Label lblEffort = new Label();
            lblEffort.Text = "思考强度：";
            lblEffort.SetBounds(290, 130, 74, 22);
            lblEffort.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblEffort);

            cmbEffort = new ComboBox();
            cmbEffort.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbEffort.SetBounds(368, 128, 176, 24);
            cmbEffort.BackColor = UiStyles.Card;
            cmbEffort.ForeColor = UiStyles.TextMain;
            cmbEffort.Items.AddRange(new object[] { "默认", "low", "medium", "high" });
            int eIdx = cmbEffort.Items.IndexOf(string.IsNullOrEmpty(autoConfig.ReasoningEffort) ? "默认" : autoConfig.ReasoningEffort);
            cmbEffort.SelectedIndex = eIdx >= 0 ? eIdx : 0;
            Controls.Add(cmbEffort);

            Label lblProxy = new Label();
            lblProxy.Text = "全局代理：";
            lblProxy.SetBounds(16, 162, 78, 22);
            lblProxy.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblProxy);

            txtProxy = new TextBox();
            txtProxy.SetBounds(98, 160, 446, 24);
            txtProxy.BackColor = UiStyles.Card;
            txtProxy.ForeColor = UiStyles.TextMain;
            txtProxy.BorderStyle = BorderStyle.FixedSingle;
            txtProxy.Text = autoConfig.DefaultProxyUrl ?? "";
            Controls.Add(txtProxy);

            // 提示音
            Label lblSound = new Label();
            lblSound.Text = "音频文件：";
            lblSound.SetBounds(16, 196, 78, 22);
            lblSound.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblSound);

            txtSound = new TextBox();
            txtSound.SetBounds(98, 194, 446, 24);
            txtSound.ReadOnly = true;
            txtSound.BackColor = UiStyles.Card;
            txtSound.ForeColor = UiStyles.TextMain;
            txtSound.BorderStyle = BorderStyle.FixedSingle;
            txtSound.Text = currentFile.Length > 0 ? currentFile : "内置提示音";
            Controls.Add(txtSound);

            Button btnPick = UiStyles.MakeButton("选择音频…", 98, 224, 110, 26);
            Button btnTest = UiStyles.MakeButton("试听", 214, 224, 72, 26);
            Button btnDefault = UiStyles.MakeButton("使用内置", 292, 224, 92, 26);
            Controls.Add(btnPick);
            Controls.Add(btnTest);
            Controls.Add(btnDefault);

            // 配置文件快捷入口
            Button btnConfig = UiStyles.MakeButton("打开 config.json", 16, 262, 258, 28);
            Button btnContinue = UiStyles.MakeButton("打开发送文本 continue.txt", 286, 262, 258, 28);
            Controls.Add(btnConfig);
            Controls.Add(btnContinue);

            Label accLabel = new Label();
            accLabel.Text = "Codex CLI 账号管理（每账号独立 CODEX_HOME，DPAPI 本地加密）：";
            accLabel.SetBounds(16, 302, 528, 20);
            accLabel.ForeColor = UiStyles.TextMuted;
            Controls.Add(accLabel);

            lstAccounts = new ListBox();
            lstAccounts.SetBounds(16, 326, 528, 190);
            lstAccounts.BackColor = UiStyles.Card;
            lstAccounts.ForeColor = UiStyles.TextMain;
            lstAccounts.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(lstAccounts);

            btnBrowserLogin = UiStyles.MakeButton("浏览器添加账号", 16, 526, 114, 30);
            btnRelogin = UiStyles.MakeButton("重新登录选中", 136, 526, 106, 30);
            btnImport = UiStyles.MakeButton("导入当前登录", 248, 526, 106, 30);
            btnProxy = UiStyles.MakeButton("单号代理", 360, 526, 86, 30);
            btnDelete = UiStyles.MakeButton("删除选中", 452, 526, 92, 30);
            Controls.Add(btnBrowserLogin);
            Controls.Add(btnRelogin);
            Controls.Add(btnImport);
            Controls.Add(btnProxy);
            Controls.Add(btnDelete);

            lblAccStatus = new Label();
            lblAccStatus.Text = "";
            lblAccStatus.AutoSize = false;
            lblAccStatus.SetBounds(16, 564, 528, 56);
            lblAccStatus.ForeColor = UiStyles.Orange;
            Controls.Add(lblAccStatus);

            Button btnSave = UiStyles.MakeButton("保存", 354, 636, 90, 30);
            Button btnCancel = UiStyles.MakeButton("取消", 454, 636, 90, 30);
            Controls.Add(btnSave);
            Controls.Add(btnCancel);

            ReloadAccountList();

            btnBrowseDir.Click += delegate
            {
                using (FolderBrowserDialog fbd = new FolderBrowserDialog())
                {
                    fbd.Description = "选择 Codex CLI 要开发的目标项目根目录";
                    if (!string.IsNullOrEmpty(txtWorkDir.Text) && Directory.Exists(txtWorkDir.Text))
                        fbd.SelectedPath = txtWorkDir.Text;
                    if (fbd.ShowDialog(this) == DialogResult.OK)
                    {
                        txtWorkDir.Text = fbd.SelectedPath;
                    }
                }
            };
            btnPick.Click += delegate
            {
                using (OpenFileDialog ofd = new OpenFileDialog())
                {
                    ofd.Title = "选择提示音音频";
                    ofd.Filter = "音频文件|*.wav;*.mp3;*.m4a;*.wma|所有文件|*.*";
                    if (ofd.ShowDialog(this) == DialogResult.OK)
                    {
                        currentFile = ofd.FileName;
                        txtSound.Text = currentFile;
                    }
                }
            };
            btnTest.Click += delegate { SoundHelper.Play(currentFile); };
            btnDefault.Click += delegate { currentFile = ""; txtSound.Text = "内置提示音"; };
            btnConfig.Click += delegate { OpenLocalFile("config.json"); };
            btnContinue.Click += delegate { OpenLocalFile("continue.txt"); };

            btnBrowserLogin.Click += delegate
            {
                if (loginInProgress) { CancelBrowserLogin(); return; }
                StartBrowserLogin(null, btnBrowserLogin);
            };
            btnRelogin.Click += delegate
            {
                if (loginInProgress) { CancelBrowserLogin(); return; }
                AccountItem sel = lstAccounts.SelectedItem as AccountItem;
                if (sel == null)
                {
                    lblAccStatus.ForeColor = UiStyles.Orange;
                    lblAccStatus.Text = "请先在列表中选择需要重新登录的账号。";
                    return;
                }
                StartBrowserLogin(sel.AccountId, btnRelogin);
            };
            btnImport.Click += delegate
            {
                string importedEmail;
                string err = store.ImportCurrentAuthJson(out importedEmail);
                if (err != null)
                {
                    lblAccStatus.ForeColor = UiStyles.Red;
                    lblAccStatus.Text = err;
                }
                else
                {
                    AccountsChanged = true;
                    ReloadAccountList();
                    lblAccStatus.ForeColor = UiStyles.Green;
                    lblAccStatus.Text = "已从 ~/.codex/auth.json 导入账号：" + importedEmail;
                }
            };
            btnProxy.Click += delegate
            {
                AccountItem sel = lstAccounts.SelectedItem as AccountItem;
                if (sel == null)
                {
                    lblAccStatus.ForeColor = UiStyles.Orange;
                    lblAccStatus.Text = "请先在列表中选择要配置代理的账号。";
                    return;
                }
                StoredAccount acc = store.FindById(sel.AccountId);
                using (ProxyDialog pd = new ProxyDialog(sel.Email, acc != null ? acc.ProxyUrl : ""))
                {
                    if (pd.ShowDialog(this) == DialogResult.OK)
                    {
                        store.UpdateAccountProxy(sel.AccountId, pd.ResultProxy);
                        AccountsChanged = true;
                        ReloadAccountList();
                        lblAccStatus.ForeColor = UiStyles.Green;
                        lblAccStatus.Text = string.IsNullOrEmpty(pd.ResultProxy)
                            ? ("已清除 " + sel.Email + " 的独立代理设置")
                            : ("已为 " + sel.Email + " 设置独立代理：" + pd.ResultProxy);
                    }
                }
            };
            btnDelete.Click += delegate
            {
                AccountItem sel = lstAccounts.SelectedItem as AccountItem;
                if (sel == null)
                {
                    lblAccStatus.ForeColor = UiStyles.Orange;
                    lblAccStatus.Text = "请先在列表中选择要删除的账号。";
                    return;
                }
                DialogResult dr = MessageBox.Show(this, "确定从本地账号库删除「" + sel.Email + "」吗？", "删除账号", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (dr == DialogResult.Yes && store.RemoveAccountById(sel.AccountId))
                {
                    AccountsChanged = true;
                    ReloadAccountList();
                    lblAccStatus.ForeColor = UiStyles.Green;
                    lblAccStatus.Text = "已删除账号：" + sel.Email;
                }
            };

            btnSave.Click += delegate
            {
                autoConfig.WorkingDir = (txtWorkDir.Text ?? "").Trim();
                autoConfig.Model = (txtModel.Text ?? "").Trim();
                string eff = cmbEffort.SelectedItem != null ? cmbEffort.SelectedItem.ToString() : "默认";
                autoConfig.ReasoningEffort = eff == "默认" ? "" : eff;
                autoConfig.DefaultProxyUrl = (txtProxy.Text ?? "").Trim();
                autoConfig.Save();

                SoundEnabled = chkSound.Checked;
                SoundFile = currentFile;
                HideEmail = chkHide.Checked;
                AutoContinue = chkAuto.Checked;
                DialogResult = DialogResult.OK;
                Close();
            };
            btnCancel.Click += delegate
            {
                DialogResult = DialogResult.Cancel;
                Close();
            };
            FormClosing += delegate
            {
                if (loginCancel != null) { try { loginCancel.Set(); } catch { } }
            };
            FormClosed += delegate
            {
                if (loginCancel != null) { try { loginCancel.Dispose(); } catch { } loginCancel = null; }
            };
        }

        private sealed class AccountItem
        {
            public string AccountId;
            public string Email;
            public string Display;
            public override string ToString() { return Display; }
        }

        private void ReloadAccountList()
        {
            lstAccounts.Items.Clear();
            List<StoredAccount> list = store.Snapshot();
            foreach (StoredAccount a in list)
            {
                string alias = config.AliasFor(a.Email);
                bool isCur = !string.IsNullOrEmpty(config.ActiveAccountId)
                    && string.Equals(a.AccountId, config.ActiveAccountId, StringComparison.OrdinalIgnoreCase);
                string label = (string.IsNullOrEmpty(alias) ? "" : "[" + alias + "] ") + a.Email
                    + (string.IsNullOrEmpty(a.Plan) ? "" : " (" + a.Plan + ")")
                    + (string.IsNullOrEmpty(a.ProxyUrl) ? "" : " [代理]")
                    + (a.NeedsReauth ? " · 已失效" : "")
                    + (isCur ? " · 当前" : "");
                lstAccounts.Items.Add(new AccountItem { AccountId = a.AccountId, Email = a.Email, Display = label });
            }
        }

        private void CancelBrowserLogin()
        {
            try
            {
                if (loginCancel != null) loginCancel.Set();
                lblAccStatus.ForeColor = UiStyles.Orange;
                lblAccStatus.Text = "正在取消登录并释放端口…";
            }
            catch { }
        }

        private void SetAccountButtonsState(bool busy, Button activeBtn)
        {
            loginInProgress = busy;
            if (busy)
            {
                btnBrowserLogin.Enabled = (activeBtn == btnBrowserLogin);
                btnRelogin.Enabled = (activeBtn == btnRelogin);
                btnImport.Enabled = false;
                btnProxy.Enabled = false;
                btnDelete.Enabled = false;
                if (activeBtn != null) activeBtn.Text = "取消登录";
            }
            else
            {
                btnBrowserLogin.Enabled = true;
                btnRelogin.Enabled = true;
                btnImport.Enabled = true;
                btnProxy.Enabled = true;
                btnDelete.Enabled = true;
                btnBrowserLogin.Text = "浏览器添加账号";
                btnRelogin.Text = "重新登录选中";
            }
        }

        private void StartBrowserLogin(string targetAccountId, Button triggerBtn)
        {
            SetAccountButtonsState(true, triggerBtn);
            lblAccStatus.ForeColor = UiStyles.Orange;
            lblAccStatus.Text = "正在启动本地回调 (127.0.0.1:1455) 并打开浏览器…";
            if (loginCancel != null) { try { loginCancel.Dispose(); } catch { } }
            loginCancel = new ManualResetEvent(false);

            Thread t = new Thread(delegate()
            {
                string err;
                StoredAccount acc = CodexOAuthClient.LoginWithBrowser(
                    delegate(string msg)
                    {
                        try
                        {
                            if (IsHandleCreated && !IsDisposed)
                                BeginInvoke((MethodInvoker)delegate { lblAccStatus.Text = msg; });
                        }
                        catch { }
                    },
                    loginCancel,
                    out err);
                try
                {
                    if (IsHandleCreated && !IsDisposed)
                    {
                        BeginInvoke((MethodInvoker)delegate
                        {
                            SetAccountButtonsState(false, null);
                            if (acc != null)
                            {
                                if (!string.IsNullOrEmpty(targetAccountId))
                                {
                                    string repErr = store.ReplaceAccountTokens(targetAccountId, acc);
                                    if (repErr != null)
                                    {
                                        lblAccStatus.ForeColor = UiStyles.Red;
                                        lblAccStatus.Text = repErr;
                                        return;
                                    }
                                    AccountsChanged = true;
                                    ReloadAccountList();
                                    lblAccStatus.ForeColor = UiStyles.Green;
                                    lblAccStatus.Text = "已重新登录并修复：" + acc.Email;
                                }
                                else
                                {
                                    store.AddOrUpdateAccount(acc);
                                    AccountsChanged = true;
                                    ReloadAccountList();
                                    lblAccStatus.ForeColor = UiStyles.Green;
                                    lblAccStatus.Text = "登录成功并已添加：" + acc.Email;
                                }
                            }
                            else
                            {
                                lblAccStatus.ForeColor = UiStyles.Red;
                                lblAccStatus.Text = err ?? "登录失败";
                            }
                        });
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        private static void OpenLocalFile(string fileName)
        {
            AutoConfig.EnsureDefaultFiles();
            string path = Path.Combine(AppPaths.BaseDir, fileName);
            if (!File.Exists(path))
            {
                MessageBox.Show("找不到文件：\n" + path, "打开文件", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("无法打开文件：\n" + path + "\n\n" + ex.Message, "打开文件", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }
    }

    internal class ConfirmCloseDialog : Form
    {
        public ConfirmCloseDialog(bool autoRunning)
        {
            Text = "确认关闭";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(340, 134);
            BackColor = UiStyles.Bg;
            ForeColor = UiStyles.TextMain;
            Font = new Font("Microsoft YaHei UI", 9f);
            KeyPreview = true;

            Label lbl = new Label();
            lbl.Text = autoRunning
                ? "确定要关闭 CodexQuotaAutopilot 吗？\n关闭后正在运行的 CLI 自动续跑将随之停止。"
                : "确定要关闭 CodexQuotaAutopilot 吗？";
            lbl.AutoSize = false;
            lbl.SetBounds(20, 20, 300, 48);
            lbl.ForeColor = UiStyles.TextMain;
            lbl.TextAlign = ContentAlignment.MiddleLeft;
            Controls.Add(lbl);

            Button btnClose = UiStyles.MakeButton("确定关闭", 126, 84, 96, 32);
            btnClose.FlatAppearance.BorderColor = UiStyles.Red;
            btnClose.FlatAppearance.MouseOverBackColor = Color.FromArgb(68, 30, 34);
            btnClose.ForeColor = UiStyles.Red;
            Button btnCancel = UiStyles.MakeButton("取消", 232, 84, 88, 32);
            Controls.Add(btnClose);
            Controls.Add(btnCancel);

            CancelButton = btnCancel;
            btnClose.Click += delegate { DialogResult = DialogResult.OK; Close(); };
            btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DialogResult = DialogResult.Cancel;
                Close();
            }
        }
    }
}

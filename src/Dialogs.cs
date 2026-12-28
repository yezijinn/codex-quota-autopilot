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
        private ListBox lstAccounts;
        private Label lblAccStatus;
        private Button btnBrowserLogin;
        private Button btnRelogin;
        private Button btnImport;
        private Button btnDelete;
        private bool loginInProgress;
        private string currentFile;
        private readonly CodexAccountStore store;
        private readonly WidgetConfig config;
        private ManualResetEvent loginCancel;

        public SettingsDialog(WidgetConfig cfg, CodexAccountStore accountStore)
        {
            config = cfg;
            store = accountStore;
            currentFile = cfg.SoundFile ?? "";

            Text = "设置与账号管理";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(520, 578);
            BackColor = UiStyles.Bg;
            ForeColor = UiStyles.TextMain;
            Font = new Font("Microsoft YaHei UI", 9f);
            KeyPreview = true;

            chkHide = new CheckBox();
            chkHide.Text = "隐藏账号邮箱地址（卡片上只显示别名）";
            chkHide.Checked = cfg.HideEmail;
            chkHide.SetBounds(16, 14, 488, 24);
            chkHide.ForeColor = UiStyles.TextMain;
            Controls.Add(chkHide);

            chkSound = new CheckBox();
            chkSound.Text = "额度重置时播放提示音（5 小时 / 每周）";
            chkSound.Checked = cfg.SoundEnabled;
            chkSound.SetBounds(16, 44, 488, 24);
            chkSound.ForeColor = UiStyles.TextMain;
            Controls.Add(chkSound);

            chkAuto = new CheckBox();
            chkAuto.Text = "自动续跑/切号（内置 WinRT OCR，无外部依赖）";
            chkAuto.Checked = cfg.AutoContinue;
            chkAuto.SetBounds(16, 74, 488, 24);
            chkAuto.ForeColor = UiStyles.TextMain;
            Controls.Add(chkAuto);

            Label lblSound = new Label();
            lblSound.Text = "音频文件：";
            lblSound.SetBounds(16, 114, 80, 22);
            lblSound.ForeColor = UiStyles.TextMuted;
            Controls.Add(lblSound);

            txtSound = new TextBox();
            txtSound.SetBounds(100, 112, 404, 24);
            txtSound.ReadOnly = true;
            txtSound.BackColor = UiStyles.Card;
            txtSound.ForeColor = UiStyles.TextMain;
            txtSound.BorderStyle = BorderStyle.FixedSingle;
            txtSound.Text = currentFile.Length > 0 ? currentFile : "内置提示音";
            Controls.Add(txtSound);

            Button btnPick = UiStyles.MakeButton("选择音频…", 100, 144, 110, 28);
            Button btnTest = UiStyles.MakeButton("试听", 218, 144, 72, 28);
            Button btnDefault = UiStyles.MakeButton("使用内置", 298, 144, 96, 28);
            Controls.Add(btnPick);
            Controls.Add(btnTest);
            Controls.Add(btnDefault);

            Label filesLabel = new Label();
            filesLabel.Text = "自动续跑文件（位于主程序同目录）：";
            filesLabel.SetBounds(16, 186, 488, 20);
            filesLabel.ForeColor = UiStyles.TextMuted;
            Controls.Add(filesLabel);

            Button btnConfig = UiStyles.MakeButton("打开配置文件 config.json", 16, 212, 238, 30);
            Button btnContinue = UiStyles.MakeButton("打开发送文本 continue.txt", 266, 212, 238, 30);
            Controls.Add(btnConfig);
            Controls.Add(btnContinue);

            Label accLabel = new Label();
            accLabel.Text = "Codex 账号管理（DPAPI 加密本地保存，独立于 CC Switch）：";
            accLabel.SetBounds(16, 258, 488, 20);
            accLabel.ForeColor = UiStyles.TextMuted;
            Controls.Add(accLabel);

            lstAccounts = new ListBox();
            lstAccounts.SetBounds(16, 284, 488, 140);
            lstAccounts.BackColor = UiStyles.Card;
            lstAccounts.ForeColor = UiStyles.TextMain;
            lstAccounts.BorderStyle = BorderStyle.FixedSingle;
            Controls.Add(lstAccounts);

            btnBrowserLogin = UiStyles.MakeButton("浏览器添加账号", 16, 434, 120, 30);
            btnRelogin = UiStyles.MakeButton("重新登录选中", 142, 434, 114, 30);
            btnImport = UiStyles.MakeButton("导入当前登录", 262, 434, 118, 30);
            btnDelete = UiStyles.MakeButton("删除选中", 386, 434, 118, 30);
            Controls.Add(btnBrowserLogin);
            Controls.Add(btnRelogin);
            Controls.Add(btnImport);
            Controls.Add(btnDelete);

            lblAccStatus = new Label();
            lblAccStatus.Text = "";
            lblAccStatus.AutoSize = false;
            lblAccStatus.SetBounds(16, 472, 488, 40);
            lblAccStatus.ForeColor = UiStyles.Orange;
            Controls.Add(lblAccStatus);

            Button btnSave = UiStyles.MakeButton("保存", 314, 530, 90, 30);
            Button btnCancel = UiStyles.MakeButton("取消", 414, 530, 90, 30);
            Controls.Add(btnSave);
            Controls.Add(btnCancel);

            ReloadAccountList();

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
                StartBrowserLogin(null, btnBrowserLogin, "浏览器添加账号");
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
                StartBrowserLogin(sel.AccountId, btnRelogin, "重新登录选中");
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
                    lblAccStatus.Text = "已导入账号：" + importedEmail;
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
            string ws;
            string liveEmail = store.GetCurrentLiveEmail(out ws);
            List<StoredAccount> list = store.Snapshot();
            foreach (StoredAccount a in list)
            {
                string alias = config.AliasFor(a.Email);
                bool isCur = CodexAccountStore.MatchesAccount(a, liveEmail, ws);
                string label = (string.IsNullOrEmpty(alias) ? "" : "[" + alias + "] ") + a.Email
                    + (string.IsNullOrEmpty(a.Plan) ? "" : " (" + a.Plan + ")")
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
                btnDelete.Enabled = false;
                if (activeBtn != null) activeBtn.Text = "取消登录";
            }
            else
            {
                btnBrowserLogin.Enabled = true;
                btnRelogin.Enabled = true;
                btnImport.Enabled = true;
                btnDelete.Enabled = true;
                btnBrowserLogin.Text = "浏览器添加账号";
                btnRelogin.Text = "重新登录选中";
            }
        }

        private void StartBrowserLogin(string targetAccountId, Button triggerBtn, string originalText)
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
                ? "确定要关闭 CodexQuotaAutopilot 吗？\n关闭后自动续跑也将随之停止。"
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

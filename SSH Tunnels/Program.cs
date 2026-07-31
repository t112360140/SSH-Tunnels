using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml.Serialization;
using Renci.SshNet;

namespace SSH_Tunnels
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TunnelForm());
        }
    }

    public class TunnelForm : Form
    {
        // === UI 元件 ===
        TextBox txtTargetHost, txtTargetPort, txtTargetUser, txtTargetPass;
        ComboBox cmbCipher;
        CheckBox chkAutoReconnect;
        FlowLayoutPanel pnlJumps, pnlRules;
        Button btnConnect;
        Label lblStatus;
        TextBox txtLog;
        NotifyIcon trayIcon;

        // === 核心狀態 ===
        List<SshClient> activeClients = new List<SshClient>();
        List<ForwardedPortLocal> activeJumpTunnels = new List<ForwardedPortLocal>();
        SshClient targetClient;

        System.Windows.Forms.Timer reconnectTimer;
        bool shouldBeConnected = false;
        bool isConnecting = false;
        bool intentionalExit = false;

        string configPath = Path.Combine(Application.StartupPath, "config.xml");

        public TunnelForm()
        {
            Text = "SSH Tunnel";
            ClientSize = new Size(620, 720);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

            InitializeUI();
            SetupTrayIcon();
            SetupReconnectTimer();

            LoadSettings(); // 啟動時自動讀取存檔
        }

        private void InitializeUI()
        {
            Controls.Add(new Label { Text = "目標 IP:", Location = new Point(10, 13), AutoSize = true, Font = new Font("Arial", 9, FontStyle.Bold) });
            Controls.Add(txtTargetHost = new TextBox { Location = new Point(70, 10), Width = 100 });
            Controls.Add(new Label { Text = "埠:", Location = new Point(175, 13), AutoSize = true });
            Controls.Add(txtTargetPort = new TextBox { Location = new Point(200, 10), Width = 40, Text = "22" });
            Controls.Add(new Label { Text = "帳號:", Location = new Point(245, 13), AutoSize = true });
            Controls.Add(txtTargetUser = new TextBox { Location = new Point(285, 10), Width = 70 });
            Controls.Add(new Label { Text = "密碼:", Location = new Point(360, 13), AutoSize = true });
            Controls.Add(txtTargetPass = new TextBox { Location = new Point(400, 10), Width = 70, PasswordChar = '*' });

            Controls.Add(new Label { Text = "加密協定:", Location = new Point(10, 43), AutoSize = true });
            cmbCipher = new ComboBox { Location = new Point(70, 40), Width = 170, DropDownStyle = ComboBoxStyle.DropDownList };
            cmbCipher.Items.Add("預設加密 (高安全性)");
            cmbCipher.Items.Add("輕量加密 (低延遲/低負載)");
            cmbCipher.SelectedIndex = 0;
            Controls.Add(cmbCipher);

            chkAutoReconnect = new CheckBox { Text = "斷線自動重連", Location = new Point(255, 43), AutoSize = true, Checked = true };
            Controls.Add(chkAutoReconnect);

            Controls.Add(new Label { Text = "多層跳板機 (ProxyJump / -J)", Location = new Point(10, 75), AutoSize = true, ForeColor = Color.Purple });
            var btnAddJump = new Button { Text = "+ 新增跳板", Location = new Point(510, 70), Width = 80 };
            btnAddJump.Click += (s, e) => AddJumpUI("", "22", "", "");
            Controls.Add(btnAddJump);
            pnlJumps = new FlowLayoutPanel { Location = new Point(10, 95), Size = new Size(585, 90), AutoScroll = true, BorderStyle = BorderStyle.FixedSingle };
            Controls.Add(pnlJumps);

            Controls.Add(new Label { Text = "通訊埠轉發規則 (-L)", Location = new Point(10, 195), AutoSize = true, ForeColor = Color.Blue });
            var btnAddRule = new Button { Text = "+ 新增規則", Location = new Point(510, 190), Width = 80 };
            btnAddRule.Click += (s, e) => AddRuleUI("0", "127.0.0.1", "80");
            Controls.Add(btnAddRule);
            pnlRules = new FlowLayoutPanel { Location = new Point(10, 215), Size = new Size(585, 150), AutoScroll = true, BorderStyle = BorderStyle.FixedSingle };
            Controls.Add(pnlRules);

            Controls.Add(new Label { Text = "系統日誌 (Logs):", Location = new Point(10, 375), AutoSize = true });
            var btnClearLog = new Button { Text = "清除", Location = new Point(545, 370), Width = 50 };
            btnClearLog.Click += (s, e) => txtLog.Clear();
            Controls.Add(btnClearLog);
            txtLog = new TextBox { Location = new Point(10, 395), Size = new Size(585, 230), Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.Black, ForeColor = Color.Lime, Font = new Font("Consolas", 9) };
            Controls.Add(txtLog);

            btnConnect = new Button { Text = "建立連線", Location = new Point(10, 635), Size = new Size(150, 40), Font = new Font("Arial", 10, FontStyle.Bold) };
            btnConnect.Click += async (s, e) => {
                if (shouldBeConnected) { shouldBeConnected = false; DisconnectAll(); }
                else { SaveSettings(); shouldBeConnected = true; await PerformConnection(); }
            };
            Controls.Add(btnConnect);
            lblStatus = new Label { Text = "狀態: 未連線", Location = new Point(170, 647), AutoSize = true, ForeColor = Color.Red, Font = new Font("Arial", 10) };
            Controls.Add(lblStatus);
        }

        // ================= 縮小至系統匣與背景機制 =================
        private void SetupTrayIcon()
        {
            trayIcon = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath), Text = "SSH Tunnel (運行中)", Visible = true };
            var menu = new ContextMenuStrip();
            menu.Items.Add("顯示視窗", null, (s, e) => ShowWindow());
            menu.Items.Add("離開", null, (s, e) => { intentionalExit = true; SaveSettings(); Application.Exit(); });
            trayIcon.ContextMenuStrip = menu;
            trayIcon.DoubleClick += (s, e) => ShowWindow();
        }

        private void ShowWindow()
        {
            Show();
            WindowState = FormWindowState.Normal;
            ShowInTaskbar = true;
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (WindowState == FormWindowState.Minimized) { Hide(); ShowInTaskbar = false; }
        }

        private void SetupReconnectTimer()
        {
            reconnectTimer = new System.Windows.Forms.Timer { Interval = 3000 };
            reconnectTimer.Tick += async (s, e) =>
            {
                if (shouldBeConnected && chkAutoReconnect.Checked && !isConnecting)
                {
                    if (targetClient == null || !targetClient.IsConnected)
                    {
                        LogMsg("[系統] 偵測到斷線，準備自動重連...");
                        DisconnectAll();
                        await PerformConnection();
                    }
                }
            };
            reconnectTimer.Start();
        }

        // ================= 連線邏輯 =================
        private async Task PerformConnection()
        {
            if (isConnecting) return;
            isConnecting = true;
            btnConnect.Text = "連線中..."; btnConnect.Enabled = false;
            lblStatus.Text = "狀態: 鏈路建立中..."; lblStatus.ForeColor = Color.Orange;

            bool useLightCipher = (cmbCipher.SelectedIndex == 1);
            var jumps = pnlJumps.Controls.OfType<JumpRow>().Select(j => new {
                Host = j.txtHost.Text,
                Port = int.Parse(j.txtPort.Text),
                User = j.txtUser.Text,
                Pass = j.txtPass.Text
            }).ToList();
            string tHost = txtTargetHost.Text; int tPort = int.Parse(txtTargetPort.Text);
            string tUser = txtTargetUser.Text; string tPass = txtTargetPass.Text;

            await Task.Run(() =>
            {
                try
                {
                    string currentSshHost = jumps.Count > 0 ? jumps[0].Host : tHost;
                    int currentSshPort = jumps.Count > 0 ? jumps[0].Port : tPort;
                    SshClient currentClient = null;

                    for (int i = 0; i <= jumps.Count; i++)
                    {
                        bool isTarget = (i == jumps.Count);
                        string user = isTarget ? tUser : jumps[i].User;
                        string pass = isTarget ? tPass : jumps[i].Pass;
                        var info = new ConnectionInfo(currentSshHost, currentSshPort, user, new PasswordAuthenticationMethod(user, pass)) { Timeout = TimeSpan.FromSeconds(10) };

                        if (useLightCipher)
                        {
                            var allEnc = info.Encryptions.ToDictionary(k => k.Key, v => v.Value);
                            info.Encryptions.Clear();
                            foreach (var c in new[] { "aes128-ctr", "aes128-cbc", "arcfour256", "blowfish-cbc" })
                                if (allEnc.ContainsKey(c)) info.Encryptions.Add(c, allEnc[c]);
                            foreach (var c in allEnc) if (!info.Encryptions.ContainsKey(c.Key)) info.Encryptions.Add(c.Key, c.Value);
                        }

                        currentClient = new SshClient(info);
                        currentClient.KeepAliveInterval = TimeSpan.FromSeconds(20);
                        currentClient.Connect();
                        activeClients.Add(currentClient);

                        if (!isTarget)
                        {
                            string nextHost = (i + 1 == jumps.Count) ? tHost : jumps[i + 1].Host;
                            int nextPort = (i + 1 == jumps.Count) ? tPort : jumps[i + 1].Port;
                            var tunnel = new ForwardedPortLocal("127.0.0.1", 0, nextHost, (uint)nextPort);
                            currentClient.AddForwardedPort(tunnel);
                            tunnel.Start();
                            activeJumpTunnels.Add(tunnel);
                            currentSshHost = "127.0.0.1"; currentSshPort = (int)tunnel.BoundPort;
                        }
                    }

                    targetClient = currentClient;

                    Invoke((MethodInvoker)delegate {
                        lblStatus.Text = "狀態: 已連線"; lblStatus.ForeColor = Color.Green;
                        btnConnect.Text = "斷開連線 (停止重連)"; btnConnect.Enabled = true;
                        LogMsg("=== 鏈路就緒，啟動轉發規則 ===");
                        foreach (RuleRow row in pnlRules.Controls) StartRule(row);
                    });
                }
                catch (Exception ex)
                {
                    LogMsg($"[錯誤] {ex.Message}");
                    Invoke((MethodInvoker)delegate { DisconnectAll(false); btnConnect.Text = "建立連線"; btnConnect.Enabled = true; });
                }
            });
            isConnecting = false;
        }

        private void DisconnectAll(bool updateUI = true)
        {
            foreach (RuleRow row in pnlRules.Controls) StopRule(row);
            for (int i = activeClients.Count - 1; i >= 0; i--) { activeClients[i].Dispose(); }
            for (int i = activeJumpTunnels.Count - 1; i >= 0; i--) { activeJumpTunnels[i].Dispose(); }
            activeClients.Clear(); activeJumpTunnels.Clear(); targetClient = null;

            if (updateUI)
            {
                lblStatus.Text = "狀態: 未連線"; lblStatus.ForeColor = Color.Red;
                btnConnect.Text = "建立連線";
            }
        }

        // ================= 存檔與讀檔邏輯 =================
        private void SaveSettings()
        {
            try
            {
                var config = new AppConfig
                {
                    T_Host = txtTargetHost.Text,
                    T_Port = txtTargetPort.Text,
                    T_User = txtTargetUser.Text,
                    T_Pass = Convert.ToBase64String(Encoding.UTF8.GetBytes(txtTargetPass.Text)),
                    CipherIdx = cmbCipher.SelectedIndex,
                    AutoReconnect = chkAutoReconnect.Checked
                };
                foreach (JumpRow j in pnlJumps.Controls) config.Jumps.Add(new JumpConfig { Host = j.txtHost.Text, Port = j.txtPort.Text, User = j.txtUser.Text, Pass = Convert.ToBase64String(Encoding.UTF8.GetBytes(j.txtPass.Text)) });
                foreach (RuleRow r in pnlRules.Controls) config.Rules.Add(new RuleConfig { Local = r.txtLocal.Text, DestIP = r.txtDestIP.Text, DestPort = r.txtDestPort.Text });

                using (var fs = new FileStream(configPath, FileMode.Create))
                    new XmlSerializer(typeof(AppConfig)).Serialize(fs, config);
                LogMsg("[系統] 設定已自動儲存");
            }
            catch { }
        }

        private void LoadSettings()
        {
            if (!File.Exists(configPath)) { AddRuleUI("8080", "127.0.0.1", "80"); return; }
            try
            {
                using (var fs = new FileStream(configPath, FileMode.Open))
                {
                    var config = (AppConfig)new XmlSerializer(typeof(AppConfig)).Deserialize(fs);
                    txtTargetHost.Text = config.T_Host; txtTargetPort.Text = config.T_Port;
                    txtTargetUser.Text = config.T_User; txtTargetPass.Text = string.IsNullOrEmpty(config.T_Pass) ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(config.T_Pass));
                    cmbCipher.SelectedIndex = config.CipherIdx; chkAutoReconnect.Checked = config.AutoReconnect;
                    foreach (var j in config.Jumps) AddJumpUI(j.Host, j.Port, j.User, string.IsNullOrEmpty(j.Pass) ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(j.Pass)));
                    foreach (var r in config.Rules) AddRuleUI(r.Local, r.DestIP, r.DestPort);
                }
                LogMsg("[系統] 已載入上次設定檔");
            }
            catch { AddRuleUI("8080", "127.0.0.1", "80"); }
        }

        // ================= UI 輔助 =================
        private void AddJumpUI(string h, string p, string u, string pw)
        {
            var row = new JumpRow { txtHost = { Text = h }, txtPort = { Text = p }, txtUser = { Text = u }, txtPass = { Text = pw } };
            row.btnDelete.Click += (s, e) => pnlJumps.Controls.Remove(row);
            pnlJumps.Controls.Add(row);
        }
        private void AddRuleUI(string l, string dip, string dp)
        {
            var row = new RuleRow { txtLocal = { Text = l }, txtDestIP = { Text = dip }, txtDestPort = { Text = dp } };
            row.btnToggle.Click += (s, e) => { if (row.PortObj != null && row.PortObj.IsStarted) StopRule(row); else StartRule(row); };
            row.btnDelete.Click += (s, e) => { StopRule(row); pnlRules.Controls.Remove(row); };
            pnlRules.Controls.Add(row);
        }
        private void StartRule(RuleRow r)
        {
            if (targetClient == null || !targetClient.IsConnected) return;
            try
            {
                r.PortObj = new ForwardedPortLocal("127.0.0.1", uint.Parse(r.txtLocal.Text), r.txtDestIP.Text, uint.Parse(r.txtDestPort.Text));
                targetClient.AddForwardedPort(r.PortObj); r.PortObj.Start();
                r.txtLocal.Enabled = r.txtDestIP.Enabled = r.txtDestPort.Enabled = false; r.btnToggle.Text = "■"; r.btnToggle.ForeColor = Color.Red; r.lblStatus.Text = "● 轉發中"; r.lblStatus.ForeColor = Color.Green;
            }
            catch (Exception ex) { LogMsg($"[規則錯誤] {ex.Message}"); }
        }
        private void StopRule(RuleRow r)
        {
            if (r.PortObj != null) { r.PortObj.Stop(); if (targetClient != null && targetClient.IsConnected) targetClient.RemoveForwardedPort(r.PortObj); r.PortObj.Dispose(); r.PortObj = null; }
            r.txtLocal.Enabled = r.txtDestIP.Enabled = r.txtDestPort.Enabled = true; r.btnToggle.Text = "▶"; r.btnToggle.ForeColor = Color.Black; r.lblStatus.Text = "○ 已停止"; r.lblStatus.ForeColor = Color.Gray;
        }
        private void LogMsg(string msg)
        {
            if (txtLog.InvokeRequired) { txtLog.Invoke(new Action<string>(LogMsg), msg); return; }
            txtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}\r\n"); txtLog.SelectionStart = txtLog.Text.Length; txtLog.ScrollToCaret();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!intentionalExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true; Hide(); ShowInTaskbar = false;
                trayIcon.ShowBalloonTip(2000, "SSH Tunnel", "程式已縮小至系統匣繼續在背景運行。", ToolTipIcon.Info);
            }
            else
            {
                shouldBeConnected = false; DisconnectAll(); trayIcon.Dispose(); base.OnFormClosing(e);
            }
        }
    }

    // === 設定檔模型 ===
    [Serializable]
    public class AppConfig
    {
        public string T_Host, T_Port, T_User, T_Pass;
        public int CipherIdx; public bool AutoReconnect;
        public List<JumpConfig> Jumps = new List<JumpConfig>();
        public List<RuleConfig> Rules = new List<RuleConfig>();
    }
    [Serializable] public class JumpConfig { public string Host, Port, User, Pass; }
    [Serializable] public class RuleConfig { public string Local, DestIP, DestPort; }

    // === 自訂控制項 ===
    public class JumpRow : FlowLayoutPanel
    {
        public TextBox txtHost = new TextBox { Width = 110 }; public TextBox txtPort = new TextBox { Width = 35 }; public TextBox txtUser = new TextBox { Width = 70 }; public TextBox txtPass = new TextBox { Width = 70, PasswordChar = '*' }; public Button btnDelete = new Button { Text = "✖", Width = 25 };
        public JumpRow() { AutoSize = true; Margin = new Padding(0, 0, 0, 3); Controls.Add(new Label { Text = "IP:", Width = 20, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtHost); Controls.Add(new Label { Text = "埠:", Width = 25, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtPort); Controls.Add(new Label { Text = "帳號:", Width = 35, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtUser); Controls.Add(new Label { Text = "密碼:", Width = 35, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtPass); Controls.Add(btnDelete); }
    }
    public class RuleRow : FlowLayoutPanel
    {
        public TextBox txtLocal = new TextBox { Width = 55 }; public TextBox txtDestIP = new TextBox { Width = 110 }; public TextBox txtDestPort = new TextBox { Width = 50 }; public Button btnToggle = new Button { Text = "▶", Width = 30, Font = new Font("Arial", 8) }; public Button btnDelete = new Button { Text = "✖", Width = 30, Font = new Font("Arial", 8) }; public Label lblStatus = new Label { Text = "○ 未啟動", Width = 65, ForeColor = Color.Gray, TextAlign = ContentAlignment.MiddleLeft }; public ForwardedPortLocal PortObj;
        public RuleRow() { AutoSize = true; Margin = new Padding(0, 0, 0, 3); Controls.Add(new Label { Text = "本機", Width = 35, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtLocal); Controls.Add(new Label { Text = "-> 目標內網", Width = 70, TextAlign = ContentAlignment.MiddleRight }); Controls.Add(txtDestIP); Controls.Add(new Label { Text = ":", Width = 10, TextAlign = ContentAlignment.MiddleCenter }); Controls.Add(txtDestPort); Controls.Add(btnToggle); Controls.Add(btnDelete); Controls.Add(lblStatus); }
    }
}
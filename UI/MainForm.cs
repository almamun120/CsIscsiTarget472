using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

sealed class MainForm : Form
{
    readonly ServerConfig cfg = ServerConfig.Load();
    readonly IscsiServer srv;
    readonly PxeService pxe;
    readonly ListView lvT, lvS;
    readonly TextBox log;
    readonly ToolStripButton bStart, bStop;
    readonly ToolStripStatusLabel status;
    readonly NotifyIcon tray;
    readonly ToolStripMenuItem trayToggle;
    readonly System.Windows.Forms.Timer timer;
    readonly SplitContainer outer, top;
    string addrs = "";
    bool exiting;

    public MainForm()
    {
        srv = new IscsiServer(cfg);
        pxe = new PxeService(cfg, srv);
        Text = "CsIscsi Target - iSCSI Target Server";
        Size = new Size(1100, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = SystemIcons.Application;

        // ---- toolbar
        var ts = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4, 2, 4, 2) };
        ToolStripButton Tb(string text, EventHandler h)
        {
            var b = new ToolStripButton(text) { DisplayStyle = ToolStripItemDisplayStyle.Text, Margin = new Padding(2, 1, 2, 2) };
            b.Click += h;
            ts.Items.Add(b);
            return b;
        }
        bStart = Tb("▶ Start Server", (s, e) => StartServer());
        bStop = Tb("■ Stop Server", (s, e) => StopServer());
        ts.Items.Add(new ToolStripSeparator());
        Tb("Add Target", (s, e) => AddTarget());
        Tb("Edit", (s, e) => EditTarget());
        Tb("Delete", (s, e) => DeleteTarget());
        Tb("iPXE Script", (s, e) => ShowIpxe());
        Tb("PXE / DHCP", (s, e) => ShowPxe());
        Tb("Snapshots", (s, e) => ShowSnapshots());
        ts.Items.Add(new ToolStripSeparator());
        Tb("Create Image", (s, e) => { using var d = new CreateImageDialog(); d.ShowDialog(this); });
        Tb("Convert Image", (s, e) => { using var d = new ConvertDialog(); d.ShowDialog(this); });
        ts.Items.Add(new ToolStripSeparator());
        var more = new ToolStripDropDownButton("More") { DisplayStyle = ToolStripItemDisplayStyle.Text };
        more.DropDownItems.Add("Settings...", null, (s, e) => ShowSettings());
        more.DropDownItems.Add("Export configuration...", null, (s, e) => ExportConfig());
        more.DropDownItems.Add("Import configuration...", null, (s, e) => ImportConfig());
        more.DropDownItems.Add("Open configuration folder", null, (s, e) =>
        {
            Directory.CreateDirectory(ServerConfig.ConfigDir);
            Process.Start(new ProcessStartInfo("explorer.exe", ServerConfig.ConfigDir) { UseShellExecute = true });
        });
        ts.Items.Add(more);

        // ---- status bar
        var ss = new StatusStrip();
        status = new ToolStripStatusLabel { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
        ss.Items.Add(status);

        // ---- lists
        lvT = NewList();
        lvT.Columns.Add("Target name (IQN)", 340);
        lvT.Columns.Add("On", 40);
        lvT.Columns.Add("LUNs", 260);
        lvT.Columns.Add("Auth", 90);
        lvT.Columns.Add("Access", 60);
        lvT.DoubleClick += (s, e) => EditTarget();
        var cmT = new ContextMenuStrip();
        cmT.Items.Add("Edit...", null, (s, e) => EditTarget());
        cmT.Items.Add("Duplicate", null, (s, e) => DuplicateTarget());
        cmT.Items.Add("Enable / Disable", null, (s, e) => ToggleTarget());
        cmT.Items.Add("iPXE script...", null, (s, e) => ShowIpxe());
        cmT.Items.Add(new ToolStripSeparator());
        cmT.Items.Add("Delete", null, (s, e) => DeleteTarget());
        lvT.ContextMenuStrip = cmT;

        lvS = NewList();
        lvS.Columns.Add("Client", 130);
        lvS.Columns.Add("Initiator", 230);
        lvS.Columns.Add("Target", 230);
        lvS.Columns.Add("Read", 70);
        lvS.Columns.Add("Written", 70);
        lvS.Columns.Add("Since", 70);
        var cmS = new ContextMenuStrip();
        cmS.Items.Add("Disconnect", null, (s, e) => DisconnectSession());
        lvS.ContextMenuStrip = cmS;

        log = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Font = new Font("Consolas", 9f), BackColor = Color.White
        };

        top = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Vertical };
        top.Panel1.Controls.Add(GroupOf("iSCSI Targets", lvT));
        top.Panel2.Controls.Add(GroupOf("Connected sessions", lvS));
        outer = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        outer.Panel1.Controls.Add(top);
        outer.Panel2.Controls.Add(GroupOf("Log", log));

        Controls.Add(outer);
        Controls.Add(ts);
        Controls.Add(ss);

        // ---- tray
        var tm = new ContextMenuStrip();
        tm.Items.Add("Show window", null, (s, e) => ShowFromTray());
        trayToggle = new ToolStripMenuItem("Start / Stop server", null, (s, e) => { if (srv.Running) StopServer(); else StartServer(); });
        tm.Items.Add(trayToggle);
        tm.Items.Add(new ToolStripSeparator());
        tm.Items.Add("Exit", null, (s, e) => { exiting = true; Close(); });
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "CsIscsi Target", Visible = true, ContextMenuStrip = tm };
        tray.DoubleClick += (s, e) => ShowFromTray();

        srv.Log += msg =>
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => AppendLog(msg))); } catch { }
        };

        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += (s, e) => RefreshSessions();

        Load += (s, e) =>
        {
            try { outer.SplitterDistance = Math.Max(100, (int)(outer.Height * 0.62)); top.SplitterDistance = Math.Max(100, (int)(top.Width * 0.5)); } catch { }
            RefreshTargets();
            try { addrs = IscsiServer.LocalAddresses(); } catch { addrs = ""; }
            AppendLog($"{DateTime.Now:HH:mm:ss}  CsIscsi Target ready. Config: {ServerConfig.ConfigPath}");
            if (cfg.StartServerOnLaunch) StartServer();
            UpdateButtons();
            timer.Start();
        };
        FormClosing += OnClosing;
    }

    static ListView NewList() => new ListView
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true, HideSelection = false, MultiSelect = false
    };

    static Control GroupOf(string title, Control c)
    {
        var g = new GroupBox { Text = title, Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 6) };
        g.Controls.Add(c);
        return g;
    }

    // ------------------------------------------------------------ helpers
    TargetConfig Selected => lvT.SelectedItems.Count > 0 ? lvT.SelectedItems[0].Tag as TargetConfig : null;

    void Save()
    {
        try { cfg.Save(); } catch (Exception ex) { Ui.Err(this, "Cannot save configuration: " + ex.Message); }
    }

    void AppendLog(string s)
    {
        if (log.TextLength > 300000) log.Text = log.Text.Substring(log.TextLength - 150000);
        log.AppendText(s + "\r\n");
    }

    void RefreshTargets()
    {
        var sel = Selected;
        lvT.BeginUpdate();
        lvT.Items.Clear();
        foreach (var t in cfg.Targets)
        {
            string luns = string.Join("; ", t.Luns.Select(l => $"{l.Id}:{Path.GetFileName(l.Path)}"));
            string auth = !t.UseChap ? "None" : t.UseMutual ? "CHAP (mutual)" : "CHAP";
            string acl = (t.AllowedInitiators.Trim().Length > 0 || t.AllowedIps.Trim().Length > 0) ? "Limited" : "Open";
            var it = new ListViewItem(new[] { t.Name, t.Enabled ? "Yes" : "No", luns, auth, acl }) { Tag = t };
            if (!t.Enabled) it.ForeColor = Color.Gray;
            if (t == sel) it.Selected = true;
            lvT.Items.Add(it);
        }
        lvT.EndUpdate();
    }

    void RefreshSessions()
    {
        var snap = srv.Snapshot();
        int selId = lvS.SelectedItems.Count > 0 ? (int)lvS.SelectedItems[0].Tag : -1;
        lvS.BeginUpdate();
        lvS.Items.Clear();
        foreach (var s in snap)
        {
            var it = new ListViewItem(new[]
            {
                s.Remote, s.Initiator, s.Target, Ui.Size(s.BytesRead), Ui.Size(s.BytesWritten), s.Started.ToString("HH:mm:ss")
            }) { Tag = s.Id };
            if (s.Id == selId) it.Selected = true;
            lvS.Items.Add(it);
        }
        lvS.EndUpdate();
        status.Text = srv.Running
            ? $"Running on {cfg.BindAddress}:{cfg.Port}   |   {snap.Count} connection(s)   |   PXE: {(pxe.Running ? "on" : "off")}   |   RAM cache: {ReadCache.Instance.Describe()}   |   This PC: {addrs}"
            : "Server stopped";
    }

    void UpdateButtons()
    {
        bStart.Enabled = !srv.Running;
        bStop.Enabled = srv.Running;
        trayToggle.Text = srv.Running ? "Stop server" : "Start server";
        tray.Text = srv.Running ? $"CsIscsi Target - running on port {cfg.Port}" : "CsIscsi Target - stopped";
        RefreshSessions();
    }

    // ------------------------------------------------------------ server
    void StartServer()
    {
        try { srv.Start(); }
        catch (Exception ex) { Ui.Err(this, "Cannot start the server: " + ex.Message + "\n\n(Is the port already in use by another iSCSI server?)"); }
        if (srv.Running) StartPxe();
        UpdateButtons();
    }

    void StartPxe()
    {
        try { pxe.Start(); }
        catch (Exception ex)
        {
            pxe.Stop();
            Ui.Err(this, "Cannot start PXE services: " + ex.Message +
                         "\n\n(UDP 67/69 may be in use by another DHCP/TFTP server on this PC, or the firewall/permissions block it.)");
        }
    }

    void ShowSnapshots()
    {
        var t = Selected;
        if (t == null) { Ui.Msg(this, "Select a target first."); return; }
        using (var d = new SnapshotDialog(cfg, t, srv, Save)) d.ShowDialog(this);
        RefreshTargets();
    }

    void ShowPxe()
    {
        using var d = new PxeDialog(cfg);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        Save();
        pxe.Stop();
        if (srv.Running) StartPxe();
        UpdateButtons();
    }

    void StopServer()
    {
        if (srv.Snapshot().Count > 0 && !Ui.Ask(this, "Clients are connected. Stop the server and disconnect them?")) return;
        pxe.Stop();
        srv.Stop();
        UpdateButtons();
    }

    void DisconnectSession()
    {
        if (lvS.SelectedItems.Count > 0) srv.Disconnect((int)lvS.SelectedItems[0].Tag);
    }

    // ------------------------------------------------------------ targets
    void AddTarget()
    {
        using var d = new TargetDialog(cfg, null, cfg.Targets.Select(t => t.Name));
        if (d.ShowDialog(this) != DialogResult.OK) return;
        cfg.Targets.Add(d.Result);
        Save(); RefreshTargets();
    }

    void EditTarget()
    {
        var t = Selected;
        if (t == null) return;
        using var d = new TargetDialog(cfg, t, cfg.Targets.Where(x => x != t).Select(x => x.Name));
        if (d.ShowDialog(this) != DialogResult.OK) return;
        cfg.Targets[cfg.Targets.IndexOf(t)] = d.Result;
        Save(); RefreshTargets();
        if (srv.Snapshot().Any(s => s.Target == t.Name))
            Ui.Msg(this, "Changes apply to new connections. Disconnect and reconnect the client to use them.");
    }

    void DeleteTarget()
    {
        var t = Selected;
        if (t == null || !Ui.Ask(this, "Delete target\n" + t.Name + "?\n\n(Image files are not deleted.)")) return;
        cfg.Targets.Remove(t);
        Save(); RefreshTargets();
    }

    void DuplicateTarget()
    {
        var t = Selected;
        if (t == null) return;
        var c = t.Clone();
        string baseName = t.Name + "-copy", name = baseName;
        int n = 2;
        while (cfg.Targets.Any(x => x.Name == name)) name = baseName + n++;
        c.Name = name;
        cfg.Targets.Add(c);
        Save(); RefreshTargets();
    }

    void ToggleTarget()
    {
        var t = Selected;
        if (t == null) return;
        t.Enabled = !t.Enabled;
        Save(); RefreshTargets();
    }

    void ShowIpxe()
    {
        var t = Selected;
        if (t == null) { Ui.Msg(this, "Select a target first."); return; }
        using var d = new IpxeDialog(cfg, t);
        d.ShowDialog(this);
    }

    // ------------------------------------------------------------ settings / config
    void ShowSettings()
    {
        int oldPort = cfg.Port; string oldBind = cfg.BindAddress;
        using var d = new SettingsDialog(cfg);
        if (d.ShowDialog(this) != DialogResult.OK) return;
        Save();
        ReadCache.Instance.Configure(cfg.ReadCacheEnabled ? cfg.ReadCacheMB : 0);
        VhdxDisk.ReplayLog = cfg.VhdxReplayLog;
        if (srv.Running && (oldPort != cfg.Port || oldBind != cfg.BindAddress))
        {
            srv.Stop();
            StartServer();
        }
        UpdateButtons();
    }

    void ExportConfig()
    {
        using var d = new SaveFileDialog { Filter = "JSON|*.json", FileName = "csiscsi-config.json" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(d.FileName, Json.Serialize(cfg)); }
        catch (Exception ex) { Ui.Err(this, ex.Message); }
    }

    void ImportConfig()
    {
        using var d = new OpenFileDialog { Filter = "JSON|*.json|All files|*.*" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var n = Json.Deserialize<ServerConfig>(File.ReadAllText(d.FileName));
            if (n == null) throw new InvalidDataException("Empty configuration");
            if (!Ui.Ask(this, "Replace the current configuration with the imported one?")) return;
            cfg.Targets.Clear();
            cfg.Targets.AddRange(n.Targets);
            cfg.Port = n.Port; cfg.BindAddress = n.BindAddress; cfg.IqnPrefix = n.IqnPrefix;
            cfg.Pxe = n.Pxe ?? new PxeConfig();
            cfg.ReadCacheEnabled = n.ReadCacheEnabled; cfg.ReadCacheMB = n.ReadCacheMB; cfg.VhdxReplayLog = n.VhdxReplayLog;
            cfg.StartServerOnLaunch = n.StartServerOnLaunch; cfg.MinimizeToTray = n.MinimizeToTray;
            Save(); RefreshTargets();
        }
        catch (Exception ex) { Ui.Err(this, "Import failed: " + ex.Message); }
    }

    // ------------------------------------------------------------ window / tray
    void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    void OnClosing(object s, FormClosingEventArgs e)
    {
        if (!exiting && cfg.MinimizeToTray && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            tray.ShowBalloonTip(2000, "CsIscsi Target", "Still running in the system tray.", ToolTipIcon.Info);
            return;
        }
        if (exiting && srv.Snapshot().Count > 0 && !Ui.Ask(this, "Clients are connected. Exit and disconnect them?"))
        {
            e.Cancel = true; exiting = false; return;
        }
        timer.Stop();
        pxe.Stop();
        srv.Stop();
        tray.Visible = false;
        tray.Dispose();
        try { cfg.Save(); } catch { }
    }
}

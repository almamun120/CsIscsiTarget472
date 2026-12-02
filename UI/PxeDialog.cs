using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

sealed class BindingDialog : Form
{
    public PxeBinding Result;
    readonly TextBox tMac, tIp, tIqn;
    readonly ComboBox cTarget;

    public BindingDialog(IEnumerable<string> targets, PxeBinding src)
    {
        Ui.Setup(this, src == null ? "Add PXE client" : "Edit PXE client", 520, 220);
        Ui.L(this, "MAC address", 15, 15, 120);
        tMac = Ui.T(this, 140, 15, 200, src?.Mac ?? "");
        Ui.L(this, "Fixed IP (optional)", 15, 50, 120);
        tIp = Ui.T(this, 140, 50, 200, src?.Ip ?? "");
        Ui.L(this, "Boot from target", 15, 85, 120);
        cTarget = new ComboBox { Location = new Point(140, 85), Width = 365, DropDownStyle = ComboBoxStyle.DropDownList };
        cTarget.Items.Add("(default target)");
        foreach (var t in targets) cTarget.Items.Add(t);
        cTarget.SelectedIndex = Math.Max(0, cTarget.FindStringExact(src?.Target ?? ""));
        Controls.Add(cTarget);
        Ui.L(this, "Client IQN (optional)", 15, 120, 125);
        tIqn = Ui.T(this, 140, 120, 365, src?.ClientIqn ?? "");
        Ui.OkCancel(this, 180, OkClick);
    }

    void OkClick(object s, EventArgs e)
    {
        string n = PxeBinding.Norm(tMac.Text);
        if (n.Length != 12) { Ui.Err(this, "MAC address must have 12 hex digits (aa:bb:cc:dd:ee:ff)."); return; }
        if (tIp.Text.Trim().Length > 0 && !System.Net.IPAddress.TryParse(tIp.Text.Trim(), out _))
        { Ui.Err(this, "Invalid IP address."); return; }
        Result = new PxeBinding
        {
            Mac = string.Join(":", Enumerable.Range(0, 6).Select(i => n.Substring(i * 2, 2))),
            Ip = tIp.Text.Trim(),
            Target = cTarget.SelectedIndex > 0 ? (string)cTarget.SelectedItem : "",
            ClientIqn = tIqn.Text.Trim()
        };
        DialogResult = DialogResult.OK;
    }
}

sealed class PxeDialog : Form
{
    readonly ServerConfig cfg;
    readonly List<PxeBinding> bindings;

    readonly CheckBox cEnable, cDhcp, cTftp;
    readonly ComboBox cMode, cIp, cTarget;
    readonly TextBox tRoot, tBios, tUefi, tStart, tEnd, tMask, tGw, tDns, tLease;
    readonly ListView lv;
    readonly Label lblStatus;

    public PxeDialog(ServerConfig cfg)
    {
        this.cfg = cfg;
        var p = cfg.Pxe;
        bindings = p.Bindings.Select(b => new PxeBinding { Mac = b.Mac, Ip = b.Ip, Target = b.Target, ClientIqn = b.ClientIqn }).ToList();
        Ui.Setup(this, "PXE / DHCP / TFTP network boot", 660, 520);

        var tabs = new TabControl { Location = new Point(10, 10), Size = new Size(640, 460) };
        var pg = new TabPage("General"); var pd = new TabPage("DHCP pool"); var pc = new TabPage("Clients (per-PC target)");
        tabs.TabPages.AddRange(new[] { pg, pd, pc });
        Controls.Add(tabs);

        // ---- General
        cEnable = Ui.C(pg, "Enable PXE boot services (starts together with the iSCSI server)", 15, 12, 560, p.Enabled);
        cDhcp = Ui.C(pg, "Run DHCP service (turn off if you use your own DHCP server)", 15, 38, 560, p.EnableDhcp);
        cTftp = Ui.C(pg, "Run TFTP service", 15, 62, 300, p.EnableTftp);

        Ui.L(pg, "DHCP mode", 15, 95, 110);
        cMode = new ComboBox { Location = new Point(130, 95), Width = 470, DropDownStyle = ComboBoxStyle.DropDownList };
        cMode.Items.AddRange(new object[]
        {
            "ProxyDHCP - keep my router's DHCP, only add boot info (recommended)",
            "Full DHCP server - hand out IP addresses (needs the router's DHCP OFF)"
        });
        cMode.SelectedIndex = p.ProxyMode ? 0 : 1;
        pg.Controls.Add(cMode);

        Ui.L(pg, "Server IP", 15, 130, 110);
        cIp = new ComboBox { Location = new Point(130, 130), Width = 200 };
        try { foreach (var a in IscsiServer.LocalAddresses().Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries)) cIp.Items.Add(a); } catch { }
        cIp.Text = p.ServerIp;
        pg.Controls.Add(cIp);
        Ui.L(pg, "(empty = auto)", 340, 130, 150);

        Ui.L(pg, "TFTP folder", 15, 165, 110);
        tRoot = Ui.T(pg, 130, 165, 380, p.TftpRoot);
        Ui.B(pg, "Browse...", 517, 164, 80, (s, e) =>
        {
            using var d = new FolderBrowserDialog { SelectedPath = tRoot.Text };
            if (d.ShowDialog(this) == DialogResult.OK) tRoot.Text = d.SelectedPath;
        });
        Ui.L(pg, "BIOS boot file", 15, 200, 110);
        tBios = Ui.T(pg, 130, 200, 200, p.BiosFile);
        Ui.L(pg, "UEFI boot file", 340, 200, 90);
        tUefi = Ui.T(pg, 435, 200, 160, p.UefiFile);

        Ui.L(pg, "Default target", 15, 235, 110);
        cTarget = new ComboBox { Location = new Point(130, 235), Width = 470, DropDownStyle = ComboBoxStyle.DropDownList };
        cTarget.Items.Add("(none)");
        foreach (var t in cfg.Targets) cTarget.Items.Add(t.Name);
        cTarget.SelectedIndex = Math.Max(0, cTarget.FindStringExact(p.DefaultTarget ?? ""));
        pg.Controls.Add(cTarget);

        Ui.B(pg, "Download iPXE boot files", 15, 280, 170, Download);
        Ui.B(pg, "Open firewall ports", 195, 280, 140, OpenFirewall);
        Ui.B(pg, "Open TFTP folder", 345, 280, 130, (s, e) =>
        {
            try
            {
                Directory.CreateDirectory(tRoot.Text);
                Process.Start(new ProcessStartInfo("explorer.exe", tRoot.Text) { UseShellExecute = true });
            }
            catch (Exception ex) { Ui.Err(this, ex.Message); }
        });
        lblStatus = new Label { Location = new Point(15, 312), Size = new Size(600, 20), AutoSize = false };
        pg.Controls.Add(lblStatus);
        pg.Controls.Add(new Label
        {
            Location = new Point(15, 340), Size = new Size(600, 90), AutoSize = false, ForeColor = Color.DimGray,
            Text = "How it works: the PC's network card PXE-boots, loads iPXE (undionly.kpxe for BIOS, ipxe.efi for UEFI) from this TFTP server, " +
                   "then iPXE gets a generated script and boots the iSCSI target.\r\n" +
                   "Own DHCP server instead: turn off 'Run DHCP', set option 66 = this PC and option 67 = undionly.kpxe (BIOS) / ipxe.efi (UEFI). " +
                   "For iPXE clients (user-class 'iPXE') set option 67 = boot.ipxe."
        });

        // ---- DHCP pool
        Ui.L(pd, "Pool start", 15, 15, 120); tStart = Ui.T(pd, 140, 15, 160, p.PoolStart);
        Ui.L(pd, "Pool end", 15, 50, 120); tEnd = Ui.T(pd, 140, 50, 160, p.PoolEnd);
        Ui.L(pd, "Subnet mask", 15, 85, 120); tMask = Ui.T(pd, 140, 85, 160, p.SubnetMask);
        Ui.L(pd, "Gateway (router)", 15, 120, 120); tGw = Ui.T(pd, 140, 120, 160, p.Gateway);
        Ui.L(pd, "DNS server", 15, 155, 120); tDns = Ui.T(pd, 140, 155, 160, p.Dns);
        Ui.L(pd, "Lease (seconds)", 15, 190, 120); tLease = Ui.T(pd, 140, 190, 160, p.LeaseSeconds.ToString());
        pd.Controls.Add(new Label
        {
            Location = new Point(15, 235), Size = new Size(600, 80), AutoSize = false, ForeColor = Color.DimGray,
            Text = "Only used in 'Full DHCP server' mode. Never run two DHCP servers on one network: turn off the router's DHCP first, " +
                   "or use ProxyDHCP mode. Clients with a fixed IP (Clients tab) always get that address."
        });

        // ---- Clients
        lv = new ListView { Location = new Point(10, 10), Size = new Size(520, 400), View = View.Details, FullRowSelect = true, GridLines = true, HideSelection = false };
        lv.Columns.Add("MAC", 130); lv.Columns.Add("Fixed IP", 100); lv.Columns.Add("Target", 190); lv.Columns.Add("Client IQN", 100);
        lv.DoubleClick += (s, e) => EditBinding();
        pc.Controls.Add(lv);
        Ui.B(pc, "Add...", 540, 10, 85, (s, e) => AddBinding());
        Ui.B(pc, "Edit...", 540, 44, 85, (s, e) => EditBinding());
        Ui.B(pc, "Remove", 540, 78, 85, (s, e) =>
        {
            if (lv.SelectedItems.Count > 0) { bindings.Remove((PxeBinding)lv.SelectedItems[0].Tag); RefreshBindings(); }
        });
        RefreshBindings();

        Ui.OkCancel(this, 480, OkClick);
    }

    void RefreshBindings()
    {
        lv.Items.Clear();
        foreach (var b in bindings)
            lv.Items.Add(new ListViewItem(new[] { b.Mac, b.Ip, string.IsNullOrEmpty(b.Target) ? "(default)" : b.Target, b.ClientIqn }) { Tag = b });
    }

    void AddBinding()
    {
        using var d = new BindingDialog(cfg.Targets.Select(t => t.Name), null);
        if (d.ShowDialog(this) == DialogResult.OK) { bindings.Add(d.Result); RefreshBindings(); }
    }

    void EditBinding()
    {
        if (lv.SelectedItems.Count == 0) return;
        var cur = (PxeBinding)lv.SelectedItems[0].Tag;
        using var d = new BindingDialog(cfg.Targets.Select(t => t.Name), cur);
        if (d.ShowDialog(this) == DialogResult.OK) { bindings[bindings.IndexOf(cur)] = d.Result; RefreshBindings(); }
    }

    async void Download(object s, EventArgs e)
    {
        try
        {
            string root = tRoot.Text.Trim();
            Directory.CreateDirectory(root);
            System.Net.ServicePointManager.SecurityProtocol |= (System.Net.SecurityProtocolType)3072;   // TLS 1.2
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            foreach (var f in new[] { "undionly.kpxe", "ipxe.efi" })
            {
                lblStatus.Text = "Downloading " + f + " ...";
                var data = await http.GetByteArrayAsync("https://boot.ipxe.org/" + f);
                string target = System.IO.Path.Combine(root, f);
                await Task.Run(() => File.WriteAllBytes(target, data));
            }
            lblStatus.ForeColor = Color.DarkGreen;
            lblStatus.Text = "Done: undionly.kpxe and ipxe.efi saved to " + root;
        }
        catch (Exception ex)
        {
            lblStatus.ForeColor = Color.Firebrick;
            lblStatus.Text = "Download failed: " + ex.Message;
        }
    }

    void OpenFirewall(object s, EventArgs e)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh",
                "advfirewall firewall add rule name=\"CsIscsi PXE\" dir=in action=allow protocol=UDP localport=67,69,4011")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var pr = Process.Start(psi);
            string o = pr.StandardOutput.ReadToEnd();
            pr.WaitForExit();
            Ui.Msg(this, pr.ExitCode == 0 ? "Firewall rule added for UDP 67, 69 and 4011." : "netsh failed:\n" + o);
        }
        catch (Exception ex) { Ui.Err(this, ex.Message); }
    }

    void OkClick(object s, EventArgs e)
    {
        if (cIp.Text.Trim().Length > 0 && !System.Net.IPAddress.TryParse(cIp.Text.Trim(), out _))
        { Ui.Err(this, "Server IP is not a valid address."); return; }
        if (!int.TryParse(tLease.Text.Trim(), out int lease) || lease < 60) { Ui.Err(this, "Lease must be at least 60 seconds."); return; }
        if (cEnable.Checked && cDhcp.Checked && cMode.SelectedIndex == 1)
        {
            if (!System.Net.IPAddress.TryParse(tStart.Text.Trim(), out _) || !System.Net.IPAddress.TryParse(tEnd.Text.Trim(), out _) ||
                !System.Net.IPAddress.TryParse(tMask.Text.Trim(), out _))
            { Ui.Err(this, "DHCP pool start/end and subnet mask must be valid IP addresses."); return; }
        }
        var p = cfg.Pxe;
        p.Enabled = cEnable.Checked; p.EnableDhcp = cDhcp.Checked; p.EnableTftp = cTftp.Checked;
        p.ProxyMode = cMode.SelectedIndex == 0;
        p.ServerIp = cIp.Text.Trim();
        p.TftpRoot = tRoot.Text.Trim();
        p.BiosFile = tBios.Text.Trim(); p.UefiFile = tUefi.Text.Trim();
        p.DefaultTarget = cTarget.SelectedIndex > 0 ? (string)cTarget.SelectedItem : "";
        p.PoolStart = tStart.Text.Trim(); p.PoolEnd = tEnd.Text.Trim(); p.SubnetMask = tMask.Text.Trim();
        p.Gateway = tGw.Text.Trim(); p.Dns = tDns.Text.Trim(); p.LeaseSeconds = lease;
        p.Bindings = bindings;
        DialogResult = DialogResult.OK;
    }
}

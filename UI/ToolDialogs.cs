using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace CsIscsi;

sealed class SettingsDialog : Form
{
    readonly ServerConfig cfg;
    readonly NumericUpDown nPort;
    readonly TextBox tBind, tPrefix;
    readonly CheckBox cAuto, cTray, cCache, cReplay;
    readonly NumericUpDown nCache;

    public SettingsDialog(ServerConfig cfg)
    {
        this.cfg = cfg;
        Ui.Setup(this, "Settings", 470, 330);
        Ui.L(this, "Port", 15, 15);
        nPort = new NumericUpDown { Location = new Point(150, 15), Width = 80, Minimum = 1, Maximum = 65535, Value = cfg.Port };
        Controls.Add(nPort);
        Ui.L(this, "Bind address", 15, 50);
        tBind = Ui.T(this, 150, 50, 150, cfg.BindAddress);
        Ui.L(this, "(0.0.0.0 = all adapters)", 310, 50, 150);
        Ui.L(this, "IQN prefix", 15, 85);
        tPrefix = Ui.T(this, 150, 85, 300, cfg.IqnPrefix);
        cAuto = Ui.C(this, "Start the server when the program starts", 150, 120, 300, cfg.StartServerOnLaunch);
        cTray = Ui.C(this, "Close button minimizes to system tray", 150, 145, 300, cfg.MinimizeToTray);
        cCache = Ui.C(this, "Read cache in RAM (shared boot images)", 150, 175, 300, cfg.ReadCacheEnabled);
        Ui.L(this, "Cache size (MB)", 170, 203, 110);
        nCache = new NumericUpDown { Location = new Point(285, 203), Width = 80, Minimum = 16, Maximum = 262144, Increment = 128,
            Value = Math.Min(262144, Math.Max(16, cfg.ReadCacheMB)) };
        Controls.Add(nCache);
        cReplay = Ui.C(this, "Replay VHDX log after power loss (in memory only)", 150, 235, 310, cfg.VhdxReplayLog);
        Ui.B(this, "Open firewall port", 15, 285, 130, OpenFirewall);
        Ui.OkCancel(this, 285, OkClick);
    }

    void OpenFirewall(object s, EventArgs e)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh",
                $"advfirewall firewall add rule name=\"CsIscsi Target\" dir=in action=allow protocol=TCP localport={(int)nPort.Value}")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Ui.Msg(this, p.ExitCode == 0 ? "Firewall rule added for TCP port " + (int)nPort.Value : "netsh failed:\n" + o);
        }
        catch (Exception ex) { Ui.Err(this, ex.Message); }
    }

    void OkClick(object s, EventArgs e)
    {
        if (!System.Net.IPAddress.TryParse(tBind.Text.Trim(), out _)) { Ui.Err(this, "Invalid bind address."); return; }
        cfg.Port = (int)nPort.Value;
        cfg.BindAddress = tBind.Text.Trim();
        cfg.IqnPrefix = tPrefix.Text.Trim();
        cfg.StartServerOnLaunch = cAuto.Checked;
        cfg.MinimizeToTray = cTray.Checked;
        cfg.ReadCacheEnabled = cCache.Checked;
        cfg.ReadCacheMB = (int)nCache.Value;
        cfg.VhdxReplayLog = cReplay.Checked;
        DialogResult = DialogResult.OK;
    }
}

sealed class CreateImageDialog : Form
{
    readonly TextBox tPath;
    readonly ComboBox cType, cUnit;
    readonly NumericUpDown nSize;

    public CreateImageDialog()
    {
        Ui.Setup(this, "Create empty disk image", 520, 190);
        Ui.L(this, "File", 15, 15, 80);
        tPath = Ui.T(this, 100, 15, 330);
        Ui.B(this, "Browse...", 437, 14, 70, (s, e) =>
        {
            using var d = new SaveFileDialog { Filter = "Fixed VHD|*.vhd|Raw image|*.img" , FilterIndex = cType.SelectedIndex + 1 };
            if (d.ShowDialog(this) == DialogResult.OK) tPath.Text = d.FileName;
        });
        Ui.L(this, "Type", 15, 50, 80);
        cType = new ComboBox { Location = new Point(100, 50), Width = 200, DropDownStyle = ComboBoxStyle.DropDownList };
        cType.Items.AddRange(new object[] { "Fixed VHD (.vhd)", "Raw image (.img)" });
        cType.SelectedIndex = 0;
        Controls.Add(cType);
        Ui.L(this, "Size", 15, 85, 80);
        nSize = new NumericUpDown { Location = new Point(100, 85), Width = 100, Minimum = 1, Maximum = 1000000, Value = 40 };
        Controls.Add(nSize);
        cUnit = new ComboBox { Location = new Point(208, 85), Width = 70, DropDownStyle = ComboBoxStyle.DropDownList };
        cUnit.Items.AddRange(new object[] { "MB", "GB", "TB" });
        cUnit.SelectedIndex = 1;
        Controls.Add(cUnit);
        Ui.B(this, "Create", 330, 150, 80, Create);
        Ui.B(this, "Close", 420, 150, 80, (s, e) => Close());
    }

    void Create(object s, EventArgs e)
    {
        try
        {
            string p = tPath.Text.Trim();
            if (p.Length == 0) { Ui.Err(this, "Choose a file name."); return; }
            long mul = cUnit.SelectedIndex switch { 0 => 1L << 20, 1 => 1L << 30, _ => 1L << 40 };
            long size = (long)nSize.Value * mul;
            if (cType.SelectedIndex == 0)
            {
                if (!p.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase)) p += ".vhd";
                VhdDisk.CreateFixed(p, size);
            }
            else
            {
                if (File.Exists(p) && !Ui.Ask(this, "File exists. Overwrite?")) return;
                using var f = new FileStream(p, FileMode.Create, FileAccess.Write);
                f.SetLength(size);
            }
            Ui.Msg(this, "Created " + p + "\n\nAdd it as a LUN, then connect from the client and initialize/format the disk (or install Windows on it).");
        }
        catch (Exception ex) { Ui.Err(this, ex.Message); }
    }
}

/// <summary>Converts any supported image (VHD, VHDX, VMDK, VDI, QCOW2, ISO, physical drive) to a raw .img or fixed .vhd.</summary>
sealed class ConvertDialog : Form
{
    readonly TextBox tSrc, tDst;
    readonly ProgressBar bar;
    readonly Label lbl;
    readonly Button bGo, bPhys;
    volatile bool cancel;
    bool busy;

    public ConvertDialog()
    {
        Ui.Setup(this, "Convert image", 580, 190);
        Ui.L(this, "Source", 15, 15, 80);
        tSrc = Ui.T(this, 100, 15, 360);
        Ui.B(this, "Browse...", 465, 14, 60, (s, e) => { var p = Ui.PickImage(this, tSrc.Text); if (p != null) tSrc.Text = p; });
        bPhys = Ui.B(this, "Disk...", 528, 14, 45, null);
        bPhys.Click += (s, e) => Ui.PhysicalMenu(bPhys, p => tSrc.Text = p);
        Ui.L(this, "Destination", 15, 50, 80);
        tDst = Ui.T(this, 100, 50, 360);
        Ui.B(this, "Browse...", 465, 49, 108, (s, e) =>
        {
            using var d = new SaveFileDialog { Filter = "Raw image|*.img|Fixed VHD|*.vhd" };
            if (d.ShowDialog(this) == DialogResult.OK) tDst.Text = d.FileName;
        });
        bar = new ProgressBar { Location = new Point(15, 90), Size = new Size(550, 20), Maximum = 1000 };
        Controls.Add(bar);
        lbl = new Label { Location = new Point(15, 115), Size = new Size(550, 20), AutoSize = false };
        Controls.Add(lbl);
        bGo = Ui.B(this, "Convert", 395, 150, 80, Go);
        Ui.B(this, "Close", 485, 150, 80, (s, e) => Close());
        FormClosing += (s, e) => { if (busy) { if (!Ui.Ask(this, "Cancel the conversion?")) e.Cancel = true; else cancel = true; } };
    }

    async void Go(object s, EventArgs e)
    {
        string src = tSrc.Text.Trim(), dst = tDst.Text.Trim();
        if (src.Length == 0 || dst.Length == 0) { Ui.Err(this, "Choose source and destination."); return; }
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase)) { Ui.Err(this, "Source and destination must differ."); return; }
        busy = true; cancel = false; bGo.Enabled = false; lbl.Text = "Working...";
        try
        {
            await Task.Run(() => Convert(src, dst));
            lbl.Text = cancel ? "Cancelled." : "Done.";
        }
        catch (Exception ex) { lbl.Text = "Error: " + ex.Message; }
        busy = false; bGo.Enabled = true;
    }

    void Convert(string src, string dst)
    {
        using var d = DiskFactory.OpenBase(src, true);
        long len = d.Length;
        bool vhd = dst.EndsWith(".vhd", StringComparison.OrdinalIgnoreCase);
        FileStream o;
        if (vhd) { VhdDisk.CreateFixed(dst, len); o = new FileStream(dst, FileMode.Open, FileAccess.Write); }
        else { o = new FileStream(dst, FileMode.Create, FileAccess.Write); o.SetLength(len); }
        using (o)
        {
            const int CH = 1 << 20;
            var buf = new byte[CH];
            long off = 0;
            int lastPct = -1;
            while (off < len && !cancel)
            {
                int n = (int)Math.Min(CH, len - off);
                d.Read(off, buf, 0, n);
                if (!Compat.AllZero(buf, n)) { o.Position = off; o.Write(buf, 0, n); }
                off += n;
                int pct = (int)(off * 1000 / len);
                if (pct != lastPct)
                {
                    lastPct = pct;
                    BeginInvoke(new Action(() => { bar.Value = Math.Min(1000, pct); lbl.Text = $"{Ui.Size(off)} / {Ui.Size(len)}"; }));
                }
            }
        }
        if (cancel) { try { File.Delete(dst); } catch { } }
    }
}

sealed class IpxeDialog : Form
{
    readonly TargetConfig t;
    readonly ServerConfig cfg;
    readonly ComboBox cIp;
    readonly TextBox tOut, tClientIqn;

    public IpxeDialog(ServerConfig cfg, TargetConfig t)
    {
        this.t = t; this.cfg = cfg;
        Ui.Setup(this, "iPXE / DHCP boot script - " + t.Name, 680, 440);
        Ui.L(this, "Server IP", 15, 15, 80);
        cIp = new ComboBox { Location = new Point(100, 15), Width = 180 };
        try { foreach (var a in IscsiServer.LocalAddresses().Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries)) cIp.Items.Add(a); } catch { }
        cIp.Text = cIp.Items.Count > 0 ? (string)cIp.Items[0] : "192.168.0.1";
        cIp.TextChanged += (s, e) => Build();
        Controls.Add(cIp);
        Ui.L(this, "Client IQN (optional)", 300, 15, 130);
        tClientIqn = Ui.T(this, 435, 15, 225);
        tClientIqn.TextChanged += (s, e) => Build();
        tOut = new TextBox
        {
            Location = new Point(15, 55), Size = new Size(645, 330), Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9.5f)
        };
        Controls.Add(tOut);
        Ui.B(this, "Copy", 400, 398, 80, (s, e) => { Clipboard.SetText(tOut.Text); });
        Ui.B(this, "Save .ipxe...", 490, 398, 100, (s, e) =>
        {
            using var d = new SaveFileDialog { Filter = "iPXE script|*.ipxe|Text|*.txt", FileName = "boot.ipxe" };
            if (d.ShowDialog(this) == DialogResult.OK) File.WriteAllText(d.FileName, tOut.Text);
        });
        Ui.B(this, "Close", 600, 398, 60, (s, e) => Close());
        Build();
    }

    void Build()
    {
        string ip = cIp.Text.Trim();
        int lun = t.Luns.Count > 0 ? t.Luns.Min(l => l.Id) : 0;
        string port = cfg.Port == 3260 ? "" : cfg.Port.ToString();
        var sb = new StringBuilder();
        sb.AppendLine("#!ipxe");
        sb.AppendLine("dhcp");
        if (tClientIqn.Text.Trim().Length > 0) sb.AppendLine("set initiator-iqn " + tClientIqn.Text.Trim());
        if (t.UseChap)
        {
            sb.AppendLine("set username " + t.ChapUser);
            sb.AppendLine("set password " + t.ChapSecret);
            if (t.UseMutual)
            {
                sb.AppendLine("set reverse-username " + (string.IsNullOrEmpty(t.MutualUser) ? t.Name : t.MutualUser));
                sb.AppendLine("set reverse-password " + t.MutualSecret);
            }
        }
        sb.AppendLine($"sanboot iscsi:{ip}::{port}:{lun}:{t.Name}");
        sb.AppendLine();
        sb.AppendLine("# --- DHCP alternative: set option 17 (root-path) on your DHCP server to:");
        sb.AppendLine($"#   iscsi:{ip}::{port}:{lun}:{t.Name}");
        sb.AppendLine("# and boot the client with iPXE (chainload undionly.kpxe / ipxe.efi from TFTP).");
        sb.AppendLine("#");
        sb.AppendLine("# iPXE format: iscsi:<server>:<protocol>:<port>:<LUN>:<target IQN>");
        sb.AppendLine("# For installing Windows to the iSCSI disk use 'sanhook' instead of 'sanboot', then boot the installer media.");
        tOut.Text = sb.ToString().Replace("\r\n", "\n").Replace("\n", "\r\n");
    }
}

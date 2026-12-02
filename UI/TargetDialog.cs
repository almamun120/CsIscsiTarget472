using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

sealed class TargetDialog : Form
{
    public TargetConfig Result;
    readonly ServerConfig cfg;
    readonly HashSet<string> otherNames;
    readonly List<LunConfig> luns;

    readonly TextBox tName, tComment, tUser, tSecret, tMUser, tMSecret, tIqns, tIps;
    readonly CheckBox cEnabled;
    readonly ListBox lb;

    public TargetDialog(ServerConfig cfg, TargetConfig src, IEnumerable<string> otherTargetNames)
    {
        this.cfg = cfg;
        otherNames = new HashSet<string>(otherTargetNames, StringComparer.OrdinalIgnoreCase);
        luns = src?.Luns.Select(l => new LunConfig { Id = l.Id, Path = l.Path, Mode = l.Mode, OverlayPath = l.OverlayPath, RamMB = l.RamMB, Snapshots = l.Snapshots }).ToList() ?? new List<LunConfig>();
        Ui.Setup(this, src == null ? "Add iSCSI Target" : "Edit iSCSI Target", 620, 470);

        var tabs = new TabControl { Location = new Point(10, 10), Size = new Size(600, 410) };
        var pg = new TabPage("General"); var pl = new TabPage("LUNs / Disks"); var ps = new TabPage("Security");
        tabs.TabPages.AddRange(new[] { pg, pl, ps });
        Controls.Add(tabs);

        // ---- General
        Ui.L(pg, "Target name (IQN)", 15, 20, 130);
        tName = Ui.T(pg, 150, 20, 340, src?.Name ?? "");
        Ui.B(pg, "Generate", 498, 19, 80, (s, e) => tName.Text = MakeIqn());
        cEnabled = Ui.C(pg, "Enabled (visible to initiators)", 150, 60, 300, src?.Enabled ?? true);
        Ui.L(pg, "Comment", 15, 95, 130);
        tComment = Ui.T(pg, 150, 95, 428, src?.Comment ?? "");
        pg.Controls.Add(new Label
        {
            Location = new Point(15, 140), Size = new Size(560, 90), AutoSize = false, ForeColor = Color.DimGray,
            Text = "The IQN must start with 'iqn.' (e.g. iqn.2026-11.local.lab:win10).\r\n" +
                   "Each target can have several LUNs. A client logging in to this target sees all of them."
        });

        // ---- LUNs
        lb = new ListBox { Location = new Point(10, 10), Size = new Size(470, 350), HorizontalScrollbar = true };
        lb.DoubleClick += (s, e) => EditLun();
        pl.Controls.Add(lb);
        Ui.B(pl, "Add...", 490, 10, 90, (s, e) => AddLun());
        Ui.B(pl, "Edit...", 490, 44, 90, (s, e) => EditLun());
        Ui.B(pl, "Remove", 490, 78, 90, (s, e) => RemoveLun());
        RefreshLuns();

        // ---- Security
        Ui.L(ps, "CHAP user", 15, 15, 130); tUser = Ui.T(ps, 150, 15, 200, src?.ChapUser ?? "");
        Ui.L(ps, "CHAP secret", 15, 47, 130); tSecret = Ui.T(ps, 150, 47, 200, src?.ChapSecret ?? "");
        Ui.L(ps, "Mutual CHAP user", 15, 79, 130); tMUser = Ui.T(ps, 150, 79, 200, src?.MutualUser ?? "");
        Ui.L(ps, "Mutual CHAP secret", 15, 111, 130); tMSecret = Ui.T(ps, 150, 111, 200, src?.MutualSecret ?? "");
        ps.Controls.Add(new Label
        {
            Location = new Point(360, 15), Size = new Size(220, 120), AutoSize = false, ForeColor = Color.DimGray,
            Text = "Leave CHAP empty for no authentication. Secrets should be 12-16 characters for the Microsoft initiator."
        });
        Ui.L(ps, "Allowed initiator IQNs", 15, 150, 200);
        tIqns = Ui.T(ps, 15, 175, 270, src?.AllowedInitiators ?? "", true, 130);
        Ui.L(ps, "Allowed client IPs / CIDR", 305, 150, 200);
        tIps = Ui.T(ps, 305, 175, 270, src?.AllowedIps ?? "", true, 130);
        ps.Controls.Add(new Label
        {
            Location = new Point(15, 315), Size = new Size(560, 45), AutoSize = false, ForeColor = Color.DimGray,
            Text = "Empty = allow everyone. One entry per line or comma separated. IQN supports * wildcard (iqn.1991-05.com.microsoft:*). " +
                   "IP example: 192.168.1.0/24"
        });

        Ui.OkCancel(this, 430, OkClick);
        tabs.SelectedIndex = 0;
    }

    string MakeIqn()
    {
        int n = 1;
        string name;
        do { name = $"{cfg.IqnPrefix}:target{n++}"; } while (otherNames.Contains(name));
        return name;
    }

    void RefreshLuns()
    {
        lb.Items.Clear();
        foreach (var l in luns.OrderBy(x => x.Id)) lb.Items.Add(l);
    }

    void AddLun()
    {
        using var d = new LunDialog(null, luns.Select(l => l.Id));
        if (d.ShowDialog(this) == DialogResult.OK) { luns.Add(d.Result); RefreshLuns(); }
    }

    void EditLun()
    {
        if (lb.SelectedItem is not LunConfig cur) return;
        using var d = new LunDialog(cur, luns.Where(l => l != cur).Select(l => l.Id));
        if (d.ShowDialog(this) == DialogResult.OK)
        {
            luns[luns.IndexOf(cur)] = d.Result;
            RefreshLuns();
        }
    }

    void RemoveLun()
    {
        if (lb.SelectedItem is LunConfig cur) { luns.Remove(cur); RefreshLuns(); }
    }

    void OkClick(object s, EventArgs e)
    {
        string name = tName.Text.Trim();
        if (!(name.StartsWith("iqn.") || name.StartsWith("eui.") || name.StartsWith("naa.")))
        { Ui.Err(this, "Target name must start with iqn. (use the Generate button)."); return; }
        if (otherNames.Contains(name)) { Ui.Err(this, "A target with this name already exists."); return; }
        if (luns.Count == 0) { Ui.Err(this, "Add at least one LUN."); return; }
        if (tUser.Text.Trim().Length > 0 && tSecret.Text.Length < 12)
            if (!Ui.Ask(this, "The CHAP secret is shorter than 12 characters. The Microsoft initiator will refuse it.\nContinue anyway?")) return;
        if (tMSecret.Text.Length > 0 && tUser.Text.Trim().Length == 0)
        { Ui.Err(this, "Mutual CHAP needs normal CHAP user/secret as well."); return; }

        Result = new TargetConfig
        {
            Name = name,
            Enabled = cEnabled.Checked,
            Comment = tComment.Text.Trim(),
            Luns = luns.OrderBy(l => l.Id).ToList(),
            ChapUser = tUser.Text.Trim(),
            ChapSecret = tSecret.Text,
            MutualUser = tMUser.Text.Trim(),
            MutualSecret = tMSecret.Text,
            AllowedInitiators = tIqns.Text.Trim(),
            AllowedIps = tIps.Text.Trim()
        };
        DialogResult = DialogResult.OK;
    }
}

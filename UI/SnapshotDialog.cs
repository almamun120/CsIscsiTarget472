using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

sealed class PromptDialog : Form
{
    public string Value = "";
    readonly TextBox t;

    public PromptDialog(string title, string label, string def)
    {
        Ui.Setup(this, title, 380, 120);
        Ui.L(this, label, 15, 15, 350);
        t = Ui.T(this, 15, 40, 350, def);
        Ui.OkCancel(this, 80, (s, e) =>
        {
            if (t.Text.Trim().Length == 0) return;
            Value = t.Text.Trim();
            DialogResult = DialogResult.OK;
        });
    }
}

sealed class SnapshotDialog : Form
{
    readonly ServerConfig cfg;
    readonly TargetConfig target;
    readonly IscsiServer srv;
    readonly Action save;
    readonly ComboBox cLun;
    readonly ListView lv;

    public SnapshotDialog(ServerConfig cfg, TargetConfig target, IscsiServer srv, Action save)
    {
        this.cfg = cfg; this.target = target; this.srv = srv; this.save = save;
        Ui.Setup(this, "Snapshots - " + target.Name, 640, 400);

        Ui.L(this, "LUN", 15, 15, 40);
        cLun = new ComboBox { Location = new Point(60, 12), Width = 560, DropDownStyle = ComboBoxStyle.DropDownList };
        foreach (var l in target.Luns) cLun.Items.Add(l);
        cLun.SelectedIndexChanged += (s, e) => Fill();
        Controls.Add(cLun);

        lv = new ListView { Location = new Point(15, 45), Size = new Size(490, 260), View = View.Details, FullRowSelect = true, MultiSelect = false };
        lv.Columns.Add("Snapshot", 220); lv.Columns.Add("Created", 140); lv.Columns.Add("Size", 100);
        Controls.Add(lv);

        Ui.B(this, "Take snapshot", 515, 45, 105, (s, e) => Take());
        Ui.B(this, "Roll back to...", 515, 80, 105, (s, e) => Roll());
        Ui.B(this, "Delete (merge)", 515, 115, 105, (s, e) => Delete());
        Ui.B(this, "Discard current", 515, 150, 105, (s, e) => Discard());

        Controls.Add(new Label
        {
            Location = new Point(15, 315), Size = new Size(605, 45), AutoSize = false, ForeColor = Color.DimGray,
            Text = "Only for LUNs in 'Persistent overlay' mode. Take snapshot freezes the current changes; roll back returns to the selected " +
                   "snapshot and drops everything newer. Disconnect all clients of this target first."
        });
        Ui.B(this, "Close", 540, 365, 80, (s, e) => Close());
        if (cLun.Items.Count > 0) cLun.SelectedIndex = 0;
    }

    LunConfig Lun { get { return cLun.SelectedItem as LunConfig; } }

    static string Sz(string f)
    {
        try { return File.Exists(f) ? (new FileInfo(f).Length / 1048576.0).ToString("F1") + " MB" : "missing"; } catch { return "?"; }
    }

    void Fill()
    {
        lv.Items.Clear();
        var l = Lun; if (l == null) return;
        lv.Items.Add(new ListViewItem(new[] { "(base image)", "", "" }) { Tag = -1 });
        for (int i = 0; i < l.Snapshots.Count; i++)
        {
            var s = l.Snapshots[i];
            lv.Items.Add(new ListViewItem(new[] { s.Name, s.Created, Sz(s.File) }) { Tag = i });
        }
        string cur = l.Mode == WriteMode.Persistent && !string.IsNullOrEmpty(l.OverlayPath) ? Sz(l.OverlayPath) : "-";
        lv.Items.Add(new ListViewItem(new[] { "(current changes)", "", cur }) { Tag = int.MaxValue });
    }

    int SelIndex { get { return lv.SelectedItems.Count > 0 ? (int)lv.SelectedItems[0].Tag : -2; } }

    bool Guard()
    {
        if (Lun == null) return false;
        if (Lun.Mode != WriteMode.Persistent) { Ui.Err(this, "This LUN is not in 'Persistent overlay' mode."); return false; }
        foreach (var s in srv.Snapshot())
            if (s.Target == target.Name) { Ui.Err(this, "A client is connected to this target. Disconnect it first."); return false; }
        return true;
    }

    void Run(Action a)
    {
        try { a(); save(); }
        catch (Exception ex) { Ui.Err(this, ex.Message); }
        Fill();
    }

    void Take()
    {
        if (!Guard()) return;
        using (var p = new PromptDialog("Take snapshot", "Snapshot name", "Snapshot " + (Lun.Snapshots.Count + 1)))
            if (p.ShowDialog(this) == DialogResult.OK) Run(() => SnapshotManager.Create(Lun, p.Value));
    }

    void Roll()
    {
        int i = SelIndex;
        if (i == -2 || i == int.MaxValue) { Ui.Msg(this, "Select the snapshot (or base image) to return to."); return; }
        if (!Guard()) return;
        if (!Ui.Ask(this, "Return to this state? All newer snapshots and current changes are permanently deleted.")) return;
        Run(() => SnapshotManager.Rollback(Lun, i + 1));
    }

    void Delete()
    {
        int i = SelIndex;
        if (i < 0 || i == int.MaxValue) { Ui.Msg(this, "Select a snapshot to delete."); return; }
        if (!Guard()) return;
        if (!Ui.Ask(this, "Delete this snapshot? Its data is merged into the next layer, nothing is lost (you just can't return to it).")) return;
        Run(() => SnapshotManager.DeleteSnapshot(Lun, i));
    }

    void Discard()
    {
        if (!Guard()) return;
        if (!Ui.Ask(this, "Delete all changes made since the last snapshot?")) return;
        Run(() => SnapshotManager.DiscardCurrent(Lun));
    }
}

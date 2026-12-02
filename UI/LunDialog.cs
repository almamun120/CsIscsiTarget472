using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

sealed class LunDialog : Form
{
    public LunConfig Result;
    readonly NumericUpDown nId;
    readonly TextBox tPath, tOverlay;
    readonly ComboBox cMode;
    readonly Label lblInfo;
    readonly Button bOverlay;
    readonly HashSet<int> usedIds;
    readonly NumericUpDown nRam;
    readonly LunConfig orig;

    public LunDialog(LunConfig src, IEnumerable<int> otherIds)
    {
        Ui.Setup(this, src == null ? "Add LUN" : "Edit LUN", 590, 345);
        orig = src;
        usedIds = new HashSet<int>(otherIds);

        Ui.L(this, "LUN number", 15, 15);
        nId = new NumericUpDown { Location = new Point(135, 15), Width = 70, Minimum = 0, Maximum = 255 };
        Controls.Add(nId);

        Ui.L(this, "Image / drive", 15, 50);
        tPath = Ui.T(this, 135, 50, 310);
        Ui.B(this, "Browse...", 452, 49, 62, (s, e) => { var p = Ui.PickImage(this, tPath.Text); if (p != null) tPath.Text = p; });
        var bPhys = Ui.B(this, "Disk...", 518, 49, 58, null);
        bPhys.Click += (s, e) => Ui.PhysicalMenu(bPhys, p => { tPath.Text = p; if (cMode.SelectedIndex == 0) cMode.SelectedIndex = 2; });

        Ui.L(this, "Write mode", 15, 85);
        cMode = new ComboBox { Location = new Point(135, 85), Width = 310, DropDownStyle = ComboBoxStyle.DropDownList };
        cMode.Items.AddRange(new object[]
        {
            "Read / Write (direct to image or disk)",
            "Read-only (write protected)",
            "Discard writes on disconnect (shared boot)",
            "Persistent overlay file (image stays untouched)"
        });
        cMode.SelectedIndexChanged += (s, e) => bOverlayUpdate();
        Controls.Add(cMode);

        Ui.L(this, "Overlay file", 15, 120);
        tOverlay = Ui.T(this, 135, 120, 310);
        bOverlay = Ui.B(this, "Browse...", 452, 119, 62, (s, e) =>
        {
            using var d = new SaveFileDialog { Filter = "Overlay|*.ovl|All files|*.*", OverwritePrompt = false, FileName = tOverlay.Text };
            if (d.ShowDialog(this) == DialogResult.OK) tOverlay.Text = d.FileName;
        });

        Ui.L(this, "RAM buffer (MB)", 15, 155);
        nRam = new NumericUpDown { Location = new Point(135, 155), Width = 80, Minimum = 0, Maximum = 65536, Increment = 64 };
        Controls.Add(nRam);
        Ui.L(this, "0 = off. Per connection. Discard: RAM first, then disk. Persistent: write-back, flushed every 10 s.", 225, 152, 355, 36);
        Ui.B(this, "Test image", 135, 195, 100, TestImage);
        lblInfo = new Label { Location = new Point(245, 197), Size = new Size(330, 50), AutoSize = false };
        Controls.Add(lblInfo);

        var hint = new Label
        {
            Location = new Point(15, 255), Size = new Size(560, 45), AutoSize = false, ForeColor = Color.DimGray,
            Text = "Supported: VHD, VHDX, VMDK, VDI, QCOW2, IMG/RAW, ISO (as CD-ROM) and physical drives (\\\\.\\PhysicalDriveN). " +
                   "Only raw/img and fixed VHD can be written directly; other formats use 'Discard' or 'Persistent overlay'."
        };
        Controls.Add(hint);

        if (src != null)
        {
            nId.Value = src.Id; tPath.Text = src.Path; cMode.SelectedIndex = (int)src.Mode; tOverlay.Text = src.OverlayPath ?? "";
            nRam.Value = Math.Min(nRam.Maximum, Math.Max(0, src.RamMB));
        }
        else
        {
            int id = 0; while (usedIds.Contains(id)) id++;
            nId.Value = id; cMode.SelectedIndex = 2;
        }
        bOverlayUpdate();
        Ui.OkCancel(this, 307, OkClick);
    }

    void bOverlayUpdate()
    {
        bool p = cMode.SelectedIndex == 3;
        tOverlay.Enabled = p; bOverlay.Enabled = p;
        nRam.Enabled = cMode.SelectedIndex >= 2;
    }

    void TestImage(object s, EventArgs e)
    {
        try
        {
            using var d = DiskFactory.OpenBase(tPath.Text.Trim(), true);
            lblInfo.ForeColor = Color.DarkGreen;
            lblInfo.Text = "OK: " + DiskFactory.Describe(d);
        }
        catch (Exception ex)
        {
            lblInfo.ForeColor = Color.Firebrick;
            lblInfo.Text = ex.Message;
        }
    }

    void OkClick(object s, EventArgs e)
    {
        string path = tPath.Text.Trim();
        int id = (int)nId.Value;
        if (path.Length == 0) { Ui.Err(this, "Choose an image file or physical drive."); return; }
        if (!PhysicalDisk.IsPhysicalPath(path) && !File.Exists(path)) { Ui.Err(this, "File not found:\n" + path); return; }
        if (usedIds.Contains(id)) { Ui.Err(this, "LUN number " + id + " is already used in this target."); return; }
        var mode = (WriteMode)cMode.SelectedIndex;
        if (PhysicalDisk.IsPhysicalPath(path) && mode == WriteMode.ReadWrite &&
            !Ui.Ask(this, "DANGER: Read/Write writes directly to the physical disk.\n" +
                          "Any client that formats or installs to it will destroy the data on " + path + ".\n" +
                          "Never use this on the disk that holds Windows or your data.\n\n" +
                          "'Discard' or 'Persistent overlay' keep the disk untouched.\n\nUse direct Read/Write anyway?"))
            return;
        if (mode == WriteMode.Persistent && tOverlay.Text.Trim().Length == 0) { Ui.Err(this, "Choose an overlay file."); return; }
        if (orig != null && orig.Snapshots != null && orig.Snapshots.Count > 0 &&
            (!string.Equals(orig.Path, path, StringComparison.OrdinalIgnoreCase) || mode == WriteMode.ReadWrite))
        { Ui.Err(this, "This LUN has snapshots that depend on the base image.\nDelete its snapshots first (toolbar: Snapshots) before changing the image or using direct Read/Write."); return; }
        Result = new LunConfig
        {
            Id = id, Path = path, Mode = mode,
            OverlayPath = mode == WriteMode.Persistent ? tOverlay.Text.Trim() : "",
            RamMB = mode >= WriteMode.Discard ? (int)nRam.Value : 0,
            Snapshots = orig != null && orig.Snapshots != null ? orig.Snapshots : new List<SnapshotInfo>()
        };
        DialogResult = DialogResult.OK;
    }
}

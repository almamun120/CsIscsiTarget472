using System.Drawing;
using System.Windows.Forms;

namespace CsIscsi;

/// <summary>Tiny helpers so the dialogs can be built in code without a designer.</summary>
static class Ui
{
    public const string ImageFilter =
        "Disk images|*.vhd;*.vhdx;*.vmdk;*.vdi;*.img;*.raw;*.iso;*.qcow2;*.qcow;*.bin;*.dd|All files|*.*";

    public static void Setup(Form f, string title, int w, int h)
    {
        f.Text = title;
        f.FormBorderStyle = FormBorderStyle.FixedDialog;
        f.StartPosition = FormStartPosition.CenterParent;
        f.MaximizeBox = false;
        f.MinimizeBox = false;
        f.ShowInTaskbar = false;
        f.Font = SystemFonts.MessageBoxFont;
        f.AutoScaleMode = AutoScaleMode.None;
        f.ClientSize = new Size(w, h);
    }

    public static Label L(Control p, string text, int x, int y, int w = 120, int h = 20)
    {
        var l = new Label { Text = text, Location = new Point(x, y + 3), Size = new Size(w, h), AutoSize = false };
        p.Controls.Add(l);
        return l;
    }

    public static TextBox T(Control p, int x, int y, int w, string text = "", bool multiline = false, int h = 0)
    {
        var t = new TextBox { Location = new Point(x, y), Width = w, Text = text ?? "" };
        if (multiline) { t.Multiline = true; t.ScrollBars = ScrollBars.Vertical; t.AcceptsReturn = true; t.Height = h; }
        p.Controls.Add(t);
        return t;
    }

    public static Button B(Control p, string text, int x, int y, int w, EventHandler click)
    {
        var b = new Button { Text = text, Location = new Point(x, y), Size = new Size(w, 26) };
        if (click != null) b.Click += click;
        p.Controls.Add(b);
        return b;
    }

    public static CheckBox C(Control p, string text, int x, int y, int w, bool v)
    {
        var c = new CheckBox { Text = text, Location = new Point(x, y), Width = w, Checked = v };
        p.Controls.Add(c);
        return c;
    }

    public static void OkCancel(Form f, int y, EventHandler ok)
    {
        var o = B(f, "OK", f.ClientSize.Width - 180, y, 80, ok);
        var c = B(f, "Cancel", f.ClientSize.Width - 90, y, 80, (s, e) => f.DialogResult = DialogResult.Cancel);
        f.AcceptButton = o;
        f.CancelButton = c;
    }

    public static void Err(IWin32Window o, string m) => MessageBox.Show(o, m, "CsIscsi Target", MessageBoxButtons.OK, MessageBoxIcon.Error);
    public static void Msg(IWin32Window o, string m) => MessageBox.Show(o, m, "CsIscsi Target", MessageBoxButtons.OK, MessageBoxIcon.Information);
    public static bool Ask(IWin32Window o, string m) =>
        MessageBox.Show(o, m, "CsIscsi Target", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;

    public static string Size(long b)
    {
        if (b >= 1L << 30) return (b / 1073741824.0).ToString("F2") + " GB";
        if (b >= 1L << 20) return (b / 1048576.0).ToString("F1") + " MB";
        return (b / 1024.0).ToString("F0") + " KB";
    }

    public static string PickImage(IWin32Window o, string current)
    {
        using var d = new OpenFileDialog { Filter = ImageFilter, CheckFileExists = true, FileName = current ?? "" };
        return d.ShowDialog(o) == DialogResult.OK ? d.FileName : null;
    }

    /// <summary>Shows a drop-down menu of physical drives under a button and returns the chosen path through a callback.</summary>
    public static void PhysicalMenu(Control anchor, Action<string> picked)
    {
        var menu = new ContextMenuStrip();
        try
        {
            var list = PhysicalDisk.Enumerate();
            if (list.Count == 0) menu.Items.Add("(no physical drives found - run as Administrator)").Enabled = false;
            foreach (var p in list)
            {
                var pi = p;
                menu.Items.Add(pi.ToString(), null, (s, e) => picked(pi.Path));
            }
        }
        catch (Exception ex) { menu.Items.Add("Error: " + ex.Message).Enabled = false; }
        menu.Show(anchor, new Point(0, anchor.Height));
    }
}

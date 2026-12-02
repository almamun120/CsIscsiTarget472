using System.Windows.Forms;

namespace CsIscsi;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "Global\\CsIscsiTarget_SingleInstance", out bool first);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        if (!first)
        {
            MessageBox.Show("CsIscsi Target is already running (check the system tray).", "CsIscsi Target",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.Run(new MainForm());
    }
}

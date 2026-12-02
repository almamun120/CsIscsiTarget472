using System.Net;
using System.Net.Sockets;

namespace CsIscsi;

/// <summary>Starts / stops the DHCP + TFTP services that PXE clients use to reach the iSCSI boot target.</summary>
sealed class PxeService
{
    readonly ServerConfig cfg;
    readonly IscsiServer srv;
    DhcpServer dhcp;
    TftpServer tftp;

    public bool Running { get; private set; }

    public PxeService(ServerConfig cfg, IscsiServer srv) { this.cfg = cfg; this.srv = srv; }

    public static IPAddress PickIp(string configured)
    {
        if (IPAddress.TryParse(configured, out var a)) return a;
        foreach (var x in Dns.GetHostAddresses(Dns.GetHostName()))
            if (x.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(x) && !x.ToString().StartsWith("169.254."))
                return x;
        throw new InvalidOperationException("Cannot determine this PC's IPv4 address. Set 'Server IP' in the PXE settings.");
    }

    public void Start()
    {
        if (Running || !cfg.Pxe.Enabled) return;
        var ip = PickIp(cfg.Pxe.ServerIp);
        try
        {
            if (cfg.Pxe.EnableTftp)
            {
                tftp = new TftpServer(cfg, srv, ip, Script);
                tftp.Start();
            }
            if (cfg.Pxe.EnableDhcp)
            {
                dhcp = new DhcpServer(cfg, srv, ip);
                dhcp.Start();
            }
            Running = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        dhcp?.Stop(); tftp?.Stop();
        dhcp = null; tftp = null;
        if (Running) srv.Info("PXE services stopped");
        Running = false;
    }

    /// <summary>Script for a client MAC (12 hex digits, lowercase): its own binding, else the default target.</summary>
    string Script(string mac)
    {
        var b = cfg.Pxe.Find(mac);
        string iqn = b != null && !string.IsNullOrEmpty(b.Target) ? b.Target : cfg.Pxe.DefaultTarget;
        var t = cfg.Targets.FirstOrDefault(x => x.Enabled && x.Name == iqn);
        if (t == null)
        {
            srv.Info($"PXE: no target configured for {mac} (set a default target or a client binding)");
            return "#!ipxe\necho No iSCSI target is configured for this client (MAC ${net0/mac})\nsleep 10\nshell\n";
        }
        string ip = PickIp(cfg.Pxe.ServerIp).ToString();
        srv.Info($"PXE: {mac} -> {t.Name}");
        return IpxeScript.Build(cfg, t, ip, b?.ClientIqn, false);
    }
}

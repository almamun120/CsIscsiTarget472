using System.Text;

namespace CsIscsi;

/// <summary>Per-client rule: MAC address -> fixed IP (optional) and the iSCSI target it boots from.</summary>
public class PxeBinding
{
    public string Mac { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Target { get; set; } = "";
    public string ClientIqn { get; set; } = "";

    public static string Norm(string mac) =>
        new string((mac ?? "").Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();

    public override string ToString() => $"{Mac}  {Ip}  {Target}";
}

public class PxeConfig
{
    public bool Enabled { get; set; } = false;

    /// <summary>false = TFTP only (use your own DHCP: option 66 = this PC, option 67 = boot file).</summary>
    public bool EnableDhcp { get; set; } = true;

    /// <summary>true = proxyDHCP (keep your router's DHCP, we only add boot info); false = full DHCP server.</summary>
    public bool ProxyMode { get; set; } = true;
    public string ServerIp { get; set; } = "";
    public bool EnableTftp { get; set; } = true;
    public string TftpRoot { get; set; } = System.IO.Path.Combine(ServerConfig.ConfigDir, "tftp");
    public string BiosFile { get; set; } = "undionly.kpxe";
    public string UefiFile { get; set; } = "ipxe.efi";
    public string DefaultTarget { get; set; } = "";

    // Full DHCP mode only
    public string PoolStart { get; set; } = "192.168.0.100";
    public string PoolEnd { get; set; } = "192.168.0.200";
    public string SubnetMask { get; set; } = "255.255.255.0";
    public string Gateway { get; set; } = "";
    public string Dns { get; set; } = "";
    public int LeaseSeconds { get; set; } = 3600;

    public List<PxeBinding> Bindings { get; set; } = new();

    public PxeBinding Find(string mac)
    {
        string n = PxeBinding.Norm(mac);
        return Bindings.FirstOrDefault(b => PxeBinding.Norm(b.Mac) == n);
    }
}

/// <summary>Builds the iPXE script that boots a client from an iSCSI target.</summary>
public static class IpxeScript
{
    public static string Build(ServerConfig cfg, TargetConfig t, string serverIp, string clientIqn, bool includeDhcp)
    {
        int lun = t.Luns.Count > 0 ? t.Luns.Min(l => l.Id) : 0;
        string port = cfg.Port == 3260 ? "" : cfg.Port.ToString();
        var sb = new StringBuilder();
        sb.Append("#!ipxe\n");
        if (includeDhcp) sb.Append("dhcp\n");
        if (!string.IsNullOrWhiteSpace(clientIqn)) sb.Append("set initiator-iqn ").Append(clientIqn.Trim()).Append('\n');
        if (t.UseChap)
        {
            sb.Append("set username ").Append(t.ChapUser).Append('\n');
            sb.Append("set password ").Append(t.ChapSecret).Append('\n');
            if (t.UseMutual)
            {
                sb.Append("set reverse-username ").Append(string.IsNullOrEmpty(t.MutualUser) ? t.Name : t.MutualUser).Append('\n');
                sb.Append("set reverse-password ").Append(t.MutualSecret).Append('\n');
            }
        }
        sb.Append($"sanboot iscsi:{serverIp}::{port}:{lun}:{t.Name} || goto failed\n");
        sb.Append(":failed\n");
        sb.Append("echo iSCSI boot failed - dropping to the iPXE shell\n");
        sb.Append("shell\n");
        return sb.ToString();
    }
}

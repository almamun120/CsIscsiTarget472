using System.Net;
using System.Web.Script.Serialization;
using System.Text.RegularExpressions;

namespace CsIscsi;

public enum WriteMode
{
    /// <summary>Writes go straight to the image / physical disk.</summary>
    ReadWrite,
    /// <summary>Image is exported write-protected.</summary>
    ReadOnly,
    /// <summary>Writes go to a temporary overlay that is deleted on disconnect (best for shared diskless boot).</summary>
    Discard,
    /// <summary>Writes go to an overlay file that survives reconnects (one session at a time).</summary>
    Persistent
}

public class SnapshotInfo
{
    public string Name { get; set; } = "";
    public string File { get; set; } = "";
    public string Created { get; set; } = "";
}

public class LunConfig
{
    public int Id { get; set; }
    public string Path { get; set; } = "";
    public WriteMode Mode { get; set; } = WriteMode.Discard;
    public string OverlayPath { get; set; } = "";

    /// <summary>RAM buffer per session in MB for Discard / Persistent modes (0 = off).</summary>
    public int RamMB { get; set; } = 0;

    /// <summary>Frozen read-only layers on top of the base image, oldest first.</summary>
    public List<SnapshotInfo> Snapshots { get; set; } = new List<SnapshotInfo>();

    public override string ToString()
    {
        return "LUN " + Id + "  [" + Mode + "]  " + Path +
               (Snapshots != null && Snapshots.Count > 0 ? "  (+" + Snapshots.Count + " snapshots)" : "");
    }
}

public class TargetConfig
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Comment { get; set; } = "";
    public List<LunConfig> Luns { get; set; } = new();

    // CHAP (Microsoft initiator needs a 12..16 character secret)
    public string ChapUser { get; set; } = "";
    public string ChapSecret { get; set; } = "";
    public string MutualUser { get; set; } = "";
    public string MutualSecret { get; set; } = "";

    // Access control. Empty = allow everyone.
    public string AllowedInitiators { get; set; } = "";   // IQN patterns, '*' wildcard, separated by , ; or newline
    public string AllowedIps { get; set; } = "";          // IPv4 addresses or CIDR, separated by , ; or newline

    [ScriptIgnore]
    public bool UseChap => !string.IsNullOrEmpty(ChapUser) && !string.IsNullOrEmpty(ChapSecret);
    [ScriptIgnore]
    public bool UseMutual => !string.IsNullOrEmpty(MutualSecret);

    static readonly char[] Sep = { ',', ';', '\n', '\r', ' ', '\t' };

    public bool Allows(string initiatorIqn, IPAddress ip)
    {
        var iqns = AllowedInitiators.Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        if (iqns.Length > 0)
        {
            bool ok = false;
            foreach (var p in iqns)
            {
                var rx = "^" + Regex.Escape(p).Replace("\\*", ".*") + "$";
                if (Regex.IsMatch(initiatorIqn ?? "", rx, RegexOptions.IgnoreCase)) { ok = true; break; }
            }
            if (!ok) return false;
        }
        var ips = AllowedIps.Split(Sep, StringSplitOptions.RemoveEmptyEntries);
        if (ips.Length > 0)
        {
            ip = Compat.Unmap(ip);
            bool ok = false;
            foreach (var p in ips) if (IpMatch(p, ip)) { ok = true; break; }
            if (!ok) return false;
        }
        return true;
    }

    static bool IpMatch(string rule, IPAddress ip)
    {
        string addr = rule; int bits = -1;
        int sl = rule.IndexOf('/');
        if (sl > 0) { addr = rule.Substring(0, sl); int.TryParse(rule.Substring(sl + 1), out bits); }
        if (!IPAddress.TryParse(addr, out var net)) return false;
        var a = net.GetAddressBytes(); var b = ip.GetAddressBytes();
        if (a.Length != b.Length) return false;
        if (bits < 0 || bits > a.Length * 8) bits = a.Length * 8;
        for (int i = 0; i < a.Length && bits > 0; i++, bits -= 8)
        {
            int mask = bits >= 8 ? 0xFF : (0xFF << (8 - bits)) & 0xFF;
            if ((a[i] & mask) != (b[i] & mask)) return false;
        }
        return true;
    }

    public TargetConfig Clone() => Json.Deserialize<TargetConfig>(Json.Serialize(this, false));
    public override string ToString() => (Enabled ? "" : "(disabled) ") + Name;
}

public class ServerConfig
{
    public int Port { get; set; } = 3260;
    public string BindAddress { get; set; } = "0.0.0.0";
    public bool StartServerOnLaunch { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public string IqnPrefix { get; set; } = "iqn.2026-11.local.csiscsi";
    public List<TargetConfig> Targets { get; set; } = new();
    public PxeConfig Pxe { get; set; } = new();

    // optional performance / safety features
    public bool ReadCacheEnabled { get; set; } = false;
    public int ReadCacheMB { get; set; } = 512;
    public bool VhdxReplayLog { get; set; } = true;

    public static string ConfigDir => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "CsIscsi");
    public static string ConfigPath => System.IO.Path.Combine(ConfigDir, "config.json");


    public static ServerConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
                return Json.Deserialize<ServerConfig>(File.ReadAllText(ConfigPath)) ?? new ServerConfig();
        }
        catch { }
        return new ServerConfig();
    }

    public void Save()
    {
        Directory.CreateDirectory(ConfigDir);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, Json.Serialize(this));
        if (File.Exists(ConfigPath)) File.Delete(ConfigPath);
        File.Move(tmp, ConfigPath);
    }
}

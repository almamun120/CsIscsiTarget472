using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace CsIscsi;

/// <summary>
/// Read-only TFTP server (RFC 1350 + blksize/tsize options). Serves files from the TFTP root plus two virtual files:
///   boot.ipxe              - chains to the per-MAC script
///   ipxe/&lt;mac&gt;.ipxe        - generated sanboot script for that client
/// </summary>
sealed class TftpServer
{
    readonly ServerConfig cfg;
    readonly IscsiServer log;
    readonly IPAddress serverIp;
    readonly Func<string, string> script;
    Socket sock;
    volatile bool running;

    public TftpServer(ServerConfig cfg, IscsiServer log, IPAddress serverIp, Func<string, string> script)
    {
        this.cfg = cfg; this.log = log; this.serverIp = serverIp; this.script = script;
    }

    public void Start()
    {
        Directory.CreateDirectory(cfg.Pxe.TftpRoot);
        sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.Bind(new IPEndPoint(IPAddress.Any, 69));
        running = true;
        new Thread(Loop) { IsBackground = true, Name = "tftp" }.Start();
        log.Info($"TFTP started on UDP 69, root: {cfg.Pxe.TftpRoot}");
    }

    public void Stop()
    {
        running = false;
        try { sock?.Close(); } catch { }
    }

    void Loop()
    {
        var buf = new byte[2048];
        while (running)
        {
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = sock.ReceiveFrom(buf, ref ep); }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (!running) break; continue; }
            if (n < 4 || buf[0] != 0 || buf[1] != 1) continue;           // only RRQ
            var req = Compat.Slice(buf, 0, n);
            var client = (IPEndPoint)ep;
            Task.Run(() => Serve(client, req));
        }
    }

    static void AddOpt(List<byte> l, string k, string v)
    {
        l.AddRange(Encoding.ASCII.GetBytes(k)); l.Add(0);
        l.AddRange(Encoding.ASCII.GetBytes(v)); l.Add(0);
    }

    void Serve(IPEndPoint client, byte[] req)
    {
        try
        {
            var parts = Encoding.ASCII.GetString(req, 2, req.Length - 2).Split('\0');
            if (parts.Length < 2) return;
            string name = parts[0];
            var opt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 2; i + 1 < parts.Length; i += 2) opt[parts[i]] = parts[i + 1];

            using var us = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            us.Bind(new IPEndPoint(IPAddress.Any, 0));
            us.ReceiveTimeout = 1000;

            using var st = Open(name);
            if (st == null)
            {
                var err = new byte[] { 0, 5, 0, 1, (byte)'N', (byte)'o', (byte)' ', (byte)'f', (byte)'i', (byte)'l', (byte)'e', 0 };
                us.SendTo(err, client);
                log.Info($"TFTP {client.Address}: {name} - not found");
                return;
            }

            int blk = 512;
            var oack = new List<byte>();
            if (opt.TryGetValue("blksize", out var bs) && int.TryParse(bs, out var bsv))
            {
                blk = Compat.Clamp(bsv, 8, 1468);
                AddOpt(oack, "blksize", blk.ToString());
            }
            if (opt.ContainsKey("tsize")) AddOpt(oack, "tsize", st.Length.ToString());

            log.Info($"TFTP {client.Address}: {name} ({st.Length} bytes)");

            if (oack.Count > 0)
            {
                var pkt = new byte[2 + oack.Count];
                pkt[1] = 6;
                oack.CopyTo(pkt, 2);
                if (!SendWait(us, pkt, pkt.Length, client, 0)) return;
            }

            var buf = new byte[4 + blk];
            buf[1] = 3;
            uint block = 1;
            while (true)
            {
                int n = ReadFull(st, buf, 4, blk);
                buf[2] = (byte)(block >> 8); buf[3] = (byte)block;
                if (!SendWait(us, buf, 4 + n, client, (ushort)block)) return;
                if (n < blk) break;
                block++;
            }
        }
        catch (Exception e) { log.Info("TFTP error: " + e.Message); }
    }

    static int ReadFull(Stream s, byte[] b, int off, int count)
    {
        int got = 0;
        while (got < count)
        {
            int r = s.Read(b, off + got, count - got);
            if (r <= 0) break;
            got += r;
        }
        return got;
    }

    /// <summary>Sends a packet and waits for ACK of the given block (retransmits up to 5 times).</summary>
    static bool SendWait(Socket us, byte[] pkt, int len, IPEndPoint client, ushort block)
    {
        var rb = new byte[1024];
        for (int attempt = 0; attempt < 5; attempt++)
        {
            us.SendTo(pkt, 0, len, SocketFlags.None, client);
            var deadline = DateTime.UtcNow.AddSeconds(1);
            while (DateTime.UtcNow < deadline)
            {
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = us.ReceiveFrom(rb, ref ep); }
                catch (SocketException) { break; }
                var from = (IPEndPoint)ep;
                if (!from.Address.Equals(client.Address) || from.Port != client.Port) continue;
                if (n >= 4 && rb[1] == 5) return false;                                   // client aborted
                if (n >= 4 && rb[1] == 4 && ((rb[2] << 8) | rb[3]) == block) return true;
            }
        }
        return false;
    }

    Stream Open(string name)
    {
        string n = name.Replace('\\', '/').TrimStart('/');
        if (n.Equals("boot.ipxe", StringComparison.OrdinalIgnoreCase))
            return Mem($"#!ipxe\nchain tftp://{serverIp}/ipxe/${{net0/mac:hexraw}}.ipxe\n");

        var m = Regex.Match(n, @"^ipxe/([0-9a-fA-F]{12})\.ipxe$");
        if (m.Success) return Mem(script(m.Groups[1].Value.ToLowerInvariant()));

        string root = Path.GetFullPath(cfg.Pxe.TftpRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string full;
        try { full = Path.GetFullPath(Path.Combine(root, n)); } catch { return null; }
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    static Stream Mem(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));
}

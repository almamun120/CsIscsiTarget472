using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CsIscsi;

/// <summary>
/// Small DHCP server for PXE booting.
///  - ProxyMode: only answers PXE clients with boot file info (your router keeps handing out IPs).
///  - Full mode: hands out IPs from a pool (plus fixed MAC reservations) and boot info.
/// </summary>
sealed class DhcpServer
{
    readonly ServerConfig cfg;
    readonly IscsiServer log;
    readonly IPAddress serverIp;
    readonly List<Socket> socks = new();
    readonly Dictionary<string, (uint ip, DateTime exp)> leases = new();
    readonly object gate = new();
    volatile bool running;
    uint poolStart, poolEnd;

    PxeConfig P => cfg.Pxe;

    public DhcpServer(ServerConfig cfg, IscsiServer log, IPAddress serverIp)
    {
        this.cfg = cfg; this.log = log; this.serverIp = serverIp;
    }

    public void Start()
    {
        if (!P.ProxyMode)
        {
            if (!IPAddress.TryParse(P.PoolStart, out var a) || !IPAddress.TryParse(P.PoolEnd, out var b) ||
                !IPAddress.TryParse(P.SubnetMask, out _))
                throw new InvalidOperationException("DHCP pool / subnet mask is invalid.");
            poolStart = ToU(a); poolEnd = ToU(b);
            if (poolEnd < poolStart) throw new InvalidOperationException("DHCP pool end is below pool start.");
        }
        running = true;
        Listen(67, false);
        if (P.ProxyMode) Listen(4011, true);
        log.Info($"DHCP started ({(P.ProxyMode ? "proxyDHCP, UDP 67 + 4011" : "full DHCP server, UDP 67")}) as {serverIp}");
    }

    public void Stop()
    {
        running = false;
        foreach (var s in socks) { try { s.Close(); } catch { } }
        socks.Clear();
    }

    void Listen(int port, bool via4011)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        s.EnableBroadcast = true;
        s.Bind(new IPEndPoint(IPAddress.Any, port));
        socks.Add(s);
        new Thread(() => Loop(s, via4011)) { IsBackground = true, Name = "dhcp-" + port }.Start();
    }

    void Loop(Socket s, bool via4011)
    {
        var buf = new byte[2048];
        while (running)
        {
            EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = s.ReceiveFrom(buf, ref ep); }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { if (!running) break; continue; }
            try { Handle(s, buf, n, (IPEndPoint)ep, via4011); }
            catch (Exception e) { log.Info("DHCP error: " + e.Message); }
        }
    }

    // ------------------------------------------------------------ request handling
    void Handle(Socket s, byte[] b, int len, IPEndPoint from, bool via4011)
    {
        if (len < 241 || b[0] != 1) return;
        if (b[236] != 0x63 || b[237] != 0x82 || b[238] != 0x53 || b[239] != 0x63) return;
        if (b[2] != 6) return;                                   // Ethernet only
        var o = Options(b, len);
        if (!o.TryGetValue(53, out var t) || t.Length < 1) return;
        int type = t[0];
        string mac = Compat.Hex(b, 28, 6).ToLowerInvariant();

        bool pxe = o.TryGetValue(60, out var vc) && Encoding.ASCII.GetString(vc).StartsWith("PXEClient");
        bool ipxe = o.ContainsKey(175) || (o.TryGetValue(77, out var uc) && Encoding.ASCII.GetString(uc).Contains("iPXE"));
        int arch = o.TryGetValue(93, out var ar) && ar.Length >= 2 ? (ar[0] << 8 | ar[1]) : 0;
        var bind = P.Find(mac);

        if (P.ProxyMode)
        {
            if (!pxe) return;
            if (type == 1) Reply(s, b, o, 2, 0, mac, ipxe, arch, from, true, via4011);
            else if (type == 3) Reply(s, b, o, 5, 0, mac, ipxe, arch, from, true, via4011);
            return;
        }

        switch (type)
        {
            case 1:   // DISCOVER
            {
                uint ip = Allocate(mac, 0, bind);
                if (ip == 0) { log.Info($"DHCP: pool exhausted, no address for {mac}"); return; }
                Reply(s, b, o, 2, ip, mac, ipxe, arch, from, false, false);
                break;
            }
            case 3:   // REQUEST
            {
                if (o.TryGetValue(54, out var sid) && sid.Length == 4 && ToU(new IPAddress(sid)) != ToU(serverIp))
                { lock (gate) leases.Remove(mac); return; }   // client picked another DHCP server
                uint req = o.TryGetValue(50, out var r50) && r50.Length == 4
                    ? ToU(new IPAddress(r50))
                    : ToU(new IPAddress(new[] { b[12], b[13], b[14], b[15] }));
                uint ip = Allocate(mac, req, bind);
                if (ip == 0 || (req != 0 && ip != req)) Reply(s, b, o, 6, 0, mac, ipxe, arch, from, false, false);
                else Reply(s, b, o, 5, ip, mac, ipxe, arch, from, false, false);
                break;
            }
            case 4:   // DECLINE
            case 7:   // RELEASE
                lock (gate) leases.Remove(mac);
                break;
        }
    }

    uint Allocate(string mac, uint want, PxeBinding bind)
    {
        lock (gate)
        {
            uint ip = 0;
            if (bind != null && IPAddress.TryParse(bind.Ip, out var fixedIp)) ip = ToU(fixedIp);
            else if (leases.TryGetValue(mac, out var l) && l.exp > DateTime.UtcNow && InPool(l.ip)) ip = l.ip;
            else if (want != 0 && InPool(want) && IsFree(mac, want)) ip = want;
            else
            {
                for (uint c = poolStart; c <= poolEnd; c++)
                    if (IsFree(mac, c)) { ip = c; break; }
            }
            if (ip != 0) leases[mac] = (ip, DateTime.UtcNow.AddSeconds(Math.Max(60, P.LeaseSeconds)));
            return ip;
        }
    }

    bool InPool(uint ip) => ip >= poolStart && ip <= poolEnd;

    bool IsFree(string mac, uint ip)
    {
        if (ip == ToU(serverIp)) return false;
        foreach (var kv in leases)
            if (kv.Key != mac && kv.Value.ip == ip && kv.Value.exp > DateTime.UtcNow) return false;
        foreach (var bd in P.Bindings)
            if (IPAddress.TryParse(bd.Ip, out var a) && ToU(a) == ip && PxeBinding.Norm(bd.Mac) != mac) return false;
        return true;
    }

    // ------------------------------------------------------------ reply
    void Reply(Socket s, byte[] req, Dictionary<byte, byte[]> o, byte type, uint yi, string mac,
               bool ipxe, int arch, IPEndPoint from, bool proxy, bool via4011)
    {
        bool pxeClient = o.TryGetValue(60, out var vc) && Encoding.ASCII.GetString(vc).StartsWith("PXEClient");
        string file = null;
        if (pxeClient && type != 6)
            file = ipxe ? $"ipxe/{mac}.ipxe" : (arch == 0 ? P.BiosFile : P.UefiFile);

        var opts = new List<byte>();
        void Opt(byte c, byte[] d) { opts.Add(c); opts.Add((byte)d.Length); opts.AddRange(d); }

        Opt(53, new[] { type });
        Opt(54, serverIp.GetAddressBytes());
        if (type != 6)
        {
            if (!proxy)
            {
                var lease = new byte[4];
                IO.PutBE32(lease, 0, (uint)Math.Max(60, P.LeaseSeconds));
                Opt(51, lease);
                if (IPAddress.TryParse(P.SubnetMask, out var m)) Opt(1, m.GetAddressBytes());
                if (IPAddress.TryParse(P.Gateway, out var gw)) Opt(3, gw.GetAddressBytes());
                if (IPAddress.TryParse(P.Dns, out var dns)) Opt(6, dns.GetAddressBytes());
            }
            if (pxeClient)
            {
                Opt(60, Encoding.ASCII.GetBytes("PXEClient"));
                if (proxy) Opt(43, new byte[] { 6, 1, 8, 255 });       // PXE discovery control: use boot file from DHCP
                if (file != null)
                {
                    Opt(66, Encoding.ASCII.GetBytes(serverIp.ToString()));
                    Opt(67, Encoding.ASCII.GetBytes(file + "\0"));
                }
            }
        }
        opts.Add(255);

        var r = new byte[Math.Max(300, 240 + opts.Count)];
        r[0] = 2; r[1] = req[1]; r[2] = req[2];
        Buffer.BlockCopy(req, 4, r, 4, 4);        // xid
        Buffer.BlockCopy(req, 10, r, 10, 2);      // flags
        Buffer.BlockCopy(req, 24, r, 24, 4);      // giaddr
        Buffer.BlockCopy(req, 28, r, 28, 16);     // chaddr
        IO.PutBE32(r, 16, yi);
        if (file != null)
        {
            serverIp.GetAddressBytes().CopyTo(r, 20);
            Encoding.ASCII.GetBytes(file).CopyTo(r, 108);
        }
        r[236] = 0x63; r[237] = 0x82; r[238] = 0x53; r[239] = 0x63;
        opts.CopyTo(r, 240);

        IPEndPoint dest;
        bool hasGi = req[24] != 0 || req[25] != 0 || req[26] != 0 || req[27] != 0;
        bool hasCi = req[12] != 0 || req[13] != 0 || req[14] != 0 || req[15] != 0;
        if (hasGi) dest = new IPEndPoint(new IPAddress(new[] { req[24], req[25], req[26], req[27] }), 67);
        else if (via4011) dest = new IPEndPoint(from.Address, from.Port);
        else if (hasCi) dest = new IPEndPoint(new IPAddress(new[] { req[12], req[13], req[14], req[15] }), 68);
        else dest = new IPEndPoint(IPAddress.Broadcast, 68);
        s.SendTo(r, dest);

        if (type == 2 || type == 6 || (type == 5 && proxy))
        {
            string kind = ipxe ? "iPXE" : !pxeClient ? "-" : arch == 0 ? "BIOS" : "UEFI";
            string what = type == 6 ? "NAK" : type == 2 ? "OFFER" : "ACK";
            log.Info($"DHCP {what}: {mac}  {(yi == 0 ? "(boot info only)" : new IPAddress(U(yi)).ToString())}  [{kind}]  {file}");
        }
    }

    // ------------------------------------------------------------ helpers
    static Dictionary<byte, byte[]> Options(byte[] b, int len)
    {
        var d = new Dictionary<byte, byte[]>();
        int i = 240;
        while (i < len)
        {
            byte c = b[i++];
            if (c == 0) continue;
            if (c == 255 || i >= len) break;
            int l = b[i++];
            if (i + l > len) break;
            d[c] = Compat.Slice(b, i, l);
            i += l;
        }
        return d;
    }

    static uint ToU(IPAddress a) => IO.BE32(a.GetAddressBytes(), 0);

    static byte[] U(uint v)
    {
        var b = new byte[4];
        IO.PutBE32(b, 0, v);
        return b;
    }
}

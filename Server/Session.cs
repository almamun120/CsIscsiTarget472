using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace CsIscsi;

sealed class PendingWrite
{
    public uint Itt, Ttt, R2tsn;
    public IDisk Disk;
    public long Offset;
    public int Total, Received, Requested;
}

/// <summary>One iSCSI connection (single connection per session, ErrorRecoveryLevel 0).</summary>
sealed class Session
{
    readonly IscsiServer srv;
    readonly TcpClient client;
    readonly NetworkStream ns;
    public readonly SessionInfo Info = new();

    readonly IPAddress remoteIp;
    readonly string localIp;

    TargetConfig tgt;
    bool discovery, loggedIn, running = true, aclChecked, tpgtSent;
    string initiator;

    readonly Dictionary<int, IDisk> disks = new();
    readonly List<string> lockedKeys = new();
    readonly Dictionary<uint, PendingWrite> pending = new();

    uint statSN, expCmdSN, maxCmdSN, tttCounter;
    int initMaxRecv = 8192, maxBurst = 262144, firstBurst = 65536;

    // CHAP state
    int chapState;               // 0 none, 1 challenge sent
    byte chapId;
    byte[] chapChallenge;
    bool authDone;

    public Session(IscsiServer server, TcpClient c, int id)
    {
        srv = server; client = c; ns = c.GetStream();
        var rep = (IPEndPoint)c.Client.RemoteEndPoint;
        remoteIp = Compat.Unmap(rep.Address);
        var lep = (IPEndPoint)c.Client.LocalEndPoint;
        localIp = Compat.Unmap(lep.Address).ToString();
        Info.Id = id;
        Info.Remote = rep.ToString();
        Info.Started = DateTime.Now;
        Info.Initiator = "";
        Info.Target = "";
    }

    public void Close() { try { client.Close(); } catch { } }

    static uint U32(byte[] b, int o) => IO.BE32(b, o);
    static void P32(byte[] b, int o, uint v) => IO.PutBE32(b, o, v);

    void ReadExact(byte[] b, int off, int n)
    {
        while (n > 0)
        {
            int r = ns.Read(b, off, n);
            if (r <= 0) throw new EndOfStreamException();
            off += r; n -= r;
        }
    }

    public void Run()
    {
        srv.Info($"[{Info.Remote}] connected");
        try
        {
            while (running)
            {
                var h = new byte[48];
                ReadExact(h, 0, 48);
                int ahs = h[4] * 4;
                int dsl = (h[5] << 16) | (h[6] << 8) | h[7];
                if (dsl > 16 * 1024 * 1024) throw new InvalidDataException("segment too big");
                if (ahs > 0) ReadExact(new byte[ahs], 0, ahs);
                int pad = (4 - (dsl & 3)) & 3;
                var d = new byte[dsl + pad];
                if (d.Length > 0) ReadExact(d, 0, d.Length);
                Handle(h, d, dsl);
            }
        }
        catch (Exception e) when (e is IOException || e is SocketException || e is ObjectDisposedException) { }
        catch (Exception e) { srv.Info($"[{Info.Remote}] error: {e.Message}"); }
        finally
        {
            foreach (var dk in disks.Values) { try { dk.Dispose(); } catch { } }
            disks.Clear();
            ReleaseLocks();
            Close();
            srv.Remove(this);
            srv.Info($"[{Info.Remote}] disconnected" + (Info.Target.Length > 0 ? $" ({Info.Target})" : ""));
        }
    }

    void ReleaseLocks()
    {
        foreach (var k in lockedKeys) srv.Unlock(k);
        lockedKeys.Clear();
    }

    void Handle(byte[] h, byte[] d, int dsl)
    {
        int op = h[0] & 0x3F;
        bool imm = (h[0] & 0x40) != 0;
        if (op != 0x03 && !loggedIn) { running = false; return; }
        if (op != 0x03 && op != 0x05 && !imm) expCmdSN = U32(h, 24) + 1;

        switch (op)
        {
            case 0x03: Login(h, d, dsl); break;
            case 0x04: Text(h, d, dsl); break;
            case 0x01: ScsiCmd(h, d, dsl); break;
            case 0x05: DataOut(h, d, dsl); break;
            case 0x00: NopOut(h, d, dsl); break;
            case 0x02: Tmf(h); break;
            case 0x06: Logout(h); break;
            default: Reject(h); break;
        }
    }

    // ------------------------------------------------------------ PDU sending
    void Seq(byte[] h, bool incStat)
    {
        P32(h, 24, statSN);
        if (incStat) statSN++;
        P32(h, 28, expCmdSN);
        maxCmdSN = expCmdSN + 64;
        P32(h, 32, maxCmdSN);
    }

    void Send(byte[] h, byte[] data, int off, int len)
    {
        h[5] = (byte)(len >> 16); h[6] = (byte)(len >> 8); h[7] = (byte)len;
        int pad = (4 - (len & 3)) & 3;
        var o = new byte[48 + len + pad];
        Buffer.BlockCopy(h, 0, o, 0, 48);
        if (len > 0) Buffer.BlockCopy(data, off, o, 48, len);
        ns.Write(o, 0, o.Length);
    }

    static List<(string k, string v)> Parse(byte[] d, int dsl)
    {
        var res = new List<(string, string)>();
        if (dsl == 0) return res;
        var s = Encoding.UTF8.GetString(d, 0, dsl);
        foreach (var part in s.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int i = part.IndexOf('=');
            if (i > 0) res.Add((part.Substring(0, i), part.Substring(i + 1)));
        }
        return res;
    }

    static byte[] FromHex(string v)
    {
        if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) v = v.Substring(2);
        try { return Compat.FromHex(v); } catch { return null; }
    }

    // ------------------------------------------------------------ Login
    void Login(byte[] h, byte[] d, int dsl)
    {
        var kv = Parse(d, dsl);
        bool T = (h[1] & 0x80) != 0;
        int csg = (h[1] >> 2) & 3, nsg = h[1] & 3;
        expCmdSN = U32(h, 24);
        byte sc = 0, sd = 0;
        var sb = new StringBuilder();

        // pass 1: identity
        foreach (var (k, v) in kv)
        {
            if (k == "InitiatorName") { initiator = v; Info.Initiator = v; }
            else if (k == "SessionType") discovery = v == "Discovery";
            else if (k == "TargetName")
            {
                tgt = srv.Config.Targets.FirstOrDefault(c => c.Enabled && c.Name == v);
                if (tgt == null) { sc = 2; sd = 3; srv.Info($"[{Info.Remote}] unknown/disabled target requested: {v}"); }
            }
        }
        if (sc == 0 && !discovery && tgt == null && csg == 0 && !loggedIn) { sc = 2; sd = 3; }

        if (sc == 0 && !aclChecked && !discovery && tgt != null && initiator != null)
        {
            aclChecked = true;
            if (!tgt.Allows(initiator, remoteIp))
            {
                sc = 2; sd = 2;
                srv.Info($"[{Info.Remote}] access denied by ACL: {initiator} -> {tgt.Name}");
            }
        }
        if (tgt != null && !discovery) Info.Target = tgt.Name;

        bool needChap = tgt != null && !discovery && tgt.UseChap;
        string chapName = null; byte[] chapResp = null, mChallenge = null; int mId = -1;

        // pass 2: negotiation
        if (sc == 0)
        {
            foreach (var (k, v) in kv)
            {
                switch (k)
                {
                    case "InitiatorName": case "InitiatorAlias": case "SessionType": case "TargetName": break;
                    case "AuthMethod":
                    {
                        var list = v.Split(',');
                        if (needChap)
                        {
                            if (list.Contains("CHAP")) sb.Append("AuthMethod=CHAP\0"); else { sc = 2; sd = 1; }
                        }
                        else
                        {
                            if (list.Contains("None")) sb.Append("AuthMethod=None\0"); else { sc = 2; sd = 1; }
                        }
                        break;
                    }
                    case "CHAP_A":
                        if (needChap)
                        {
                            if (!v.Split(',').Contains("5")) { sc = 2; sd = 1; break; }
                            chapId = Compat.Random(1)[0];
                            chapChallenge = Compat.Random(16);
                            chapState = 1;
                            sb.Append($"CHAP_A=5\0CHAP_I={chapId}\0CHAP_C=0x{Compat.Hex(chapChallenge)}\0");
                        }
                        break;
                    case "CHAP_N": chapName = v; break;
                    case "CHAP_R": chapResp = FromHex(v); break;
                    case "CHAP_I": int.TryParse(v, out mId); break;
                    case "CHAP_C": mChallenge = FromHex(v); break;
                    case "HeaderDigest": sb.Append("HeaderDigest=None\0"); break;
                    case "DataDigest": sb.Append("DataDigest=None\0"); break;
                    case "MaxRecvDataSegmentLength":
                        if (int.TryParse(v, out var mr)) initMaxRecv = Math.Max(512, mr);
                        sb.Append("MaxRecvDataSegmentLength=262144\0"); break;
                    case "InitialR2T": sb.Append("InitialR2T=Yes\0"); break;
                    case "ImmediateData": sb.Append(v == "Yes" ? "ImmediateData=Yes\0" : "ImmediateData=No\0"); break;
                    case "MaxBurstLength":
                        if (int.TryParse(v, out var mb)) maxBurst = Math.Min(mb, 262144);
                        sb.Append($"MaxBurstLength={maxBurst}\0"); break;
                    case "FirstBurstLength":
                        if (int.TryParse(v, out var fb)) firstBurst = Math.Min(fb, 65536);
                        sb.Append($"FirstBurstLength={Math.Min(firstBurst, maxBurst)}\0"); break;
                    case "MaxConnections": sb.Append("MaxConnections=1\0"); break;
                    case "DefaultTime2Wait": sb.Append($"DefaultTime2Wait={v}\0"); break;
                    case "DefaultTime2Retain": sb.Append($"DefaultTime2Retain={v}\0"); break;
                    case "MaxOutstandingR2T": sb.Append("MaxOutstandingR2T=1\0"); break;
                    case "DataPDUInOrder": sb.Append("DataPDUInOrder=Yes\0"); break;
                    case "DataSequenceInOrder": sb.Append("DataSequenceInOrder=Yes\0"); break;
                    case "ErrorRecoveryLevel": sb.Append("ErrorRecoveryLevel=0\0"); break;
                    case "IFMarker": case "OFMarker": sb.Append(k + "=No\0"); break;
                    default: sb.Append(k + "=NotUnderstood\0"); break;
                }
            }
            firstBurst = Math.Min(firstBurst, maxBurst);
            if (!tpgtSent) { sb.Append("TargetPortalGroupTag=1\0"); tpgtSent = true; }
        }

        // CHAP verification
        if (sc == 0 && needChap && !authDone && chapState == 1 && chapResp != null)
        {
            bool ok = chapName == tgt.ChapUser;
            if (ok)
            {
                var input = new List<byte> { chapId };
                input.AddRange(Encoding.UTF8.GetBytes(tgt.ChapSecret));
                input.AddRange(chapChallenge);
                ok = Compat.FixedEq(Compat.Md5(input.ToArray()), chapResp);
            }
            if (!ok)
            {
                sc = 2; sd = 1;
                srv.Info($"[{Info.Remote}] CHAP authentication failed for '{chapName}' on {tgt.Name}");
            }
            else
            {
                authDone = true;
                if (tgt.UseMutual)
                {
                    if (mChallenge != null && mId >= 0)
                    {
                        var mi = new List<byte> { (byte)mId };
                        mi.AddRange(Encoding.UTF8.GetBytes(tgt.MutualSecret));
                        mi.AddRange(mChallenge);
                        string who = string.IsNullOrEmpty(tgt.MutualUser) ? tgt.Name : tgt.MutualUser;
                        sb.Append($"CHAP_N={who}\0CHAP_R=0x{Compat.Hex(Compat.Md5(mi.ToArray()))}\0");
                    }
                    else { sc = 2; sd = 1; }
                }
            }
        }

        bool authOk = !needChap || authDone;
        if (sc == 0 && csg >= 1 && !authOk) { sc = 2; sd = 2; }
        bool canTransit = T && authOk && sc == 0;
        bool finalStep = canTransit && nsg == 3;

        if (sc == 0 && finalStep && !discovery) OpenLuns(ref sc, ref sd);

        var r = new byte[48];
        r[0] = 0x23;
        r[1] = (byte)((canTransit ? 0x80 : 0) | (csg << 2) | nsg);
        Buffer.BlockCopy(h, 8, r, 8, 6);                     // ISID
        if (sc == 0 && (finalStep || loggedIn)) { r[14] = 0; r[15] = 1; }   // TSIH
        Buffer.BlockCopy(h, 16, r, 16, 4);                   // ITT
        Seq(r, true);
        r[36] = sc; r[37] = sd;
        var body = sc == 0 ? Encoding.UTF8.GetBytes(sb.ToString()) : Array.Empty<byte>();
        Send(r, body, 0, body.Length);

        if (sc != 0) { running = false; return; }
        if (finalStep)
        {
            loggedIn = true;
            srv.Info($"[{Info.Remote}] login OK: {initiator} -> {(discovery ? "(discovery)" : tgt.Name)}");
            srv.NotifyChanged();
        }
    }

    void OpenLuns(ref byte sc, ref byte sd)
    {
        if (tgt.Luns.Count == 0) { srv.Info($"[{Info.Remote}] target {tgt.Name} has no LUNs"); sc = 3; sd = 0; return; }
        foreach (var lun in tgt.Luns)
        {
            if (disks.ContainsKey(lun.Id)) continue;
            string key = null;
            if (lun.Mode == WriteMode.ReadWrite) key = lun.Path;
            else if (lun.Mode == WriteMode.Persistent) key = lun.OverlayPath;
            if (key != null)
            {
                if (!srv.TryLock(key))
                {
                    srv.Info($"[{Info.Remote}] LUN {lun.Id} is writable and already in use by another session: {key}");
                    sc = 3; sd = 1; break;
                }
                lockedKeys.Add(key);
            }
            try
            {
                var dk = DiskFactory.Open(lun, srv.Config);
                disks[lun.Id] = dk;
                srv.Info($"[{Info.Remote}]   LUN {lun.Id}: {DiskFactory.Describe(dk)}  [{lun.Mode}]");
            }
            catch (Exception e)
            {
                srv.Info($"[{Info.Remote}] cannot open LUN {lun.Id} ({lun.Path}): {e.Message}");
                sc = 3; sd = 0; break;
            }
        }
        if (sc != 0)
        {
            foreach (var dk in disks.Values) { try { dk.Dispose(); } catch { } }
            disks.Clear();
            ReleaseLocks();
        }
    }

    // ------------------------------------------------------------ Text / SendTargets
    void Text(byte[] h, byte[] d, int dsl)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in Parse(d, dsl))
        {
            if (k != "SendTargets") continue;
            foreach (var c in srv.Config.Targets)
            {
                if (!c.Enabled) continue;
                if (!discovery && c != tgt) continue;
                if (v != "All" && v != "" && v != c.Name) continue;
                if (!c.Allows(initiator, remoteIp)) continue;
                sb.Append($"TargetName={c.Name}\0TargetAddress={localIp}:{srv.Config.Port},1\0");
            }
        }
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var r = new byte[48];
        r[0] = 0x24; r[1] = 0x80;
        Buffer.BlockCopy(h, 16, r, 16, 4);
        P32(r, 20, 0xFFFFFFFF);
        Seq(r, true);
        Send(r, body, 0, body.Length);
    }

    void NopOut(byte[] h, byte[] d, int dsl)
    {
        if (U32(h, 16) == 0xFFFFFFFF) return;
        var r = new byte[48];
        r[0] = 0x20; r[1] = 0x80;
        Buffer.BlockCopy(h, 8, r, 8, 8);
        Buffer.BlockCopy(h, 16, r, 16, 4);
        P32(r, 20, 0xFFFFFFFF);
        Seq(r, true);
        Send(r, d, 0, dsl);
    }

    void Tmf(byte[] h)
    {
        pending.Remove(U32(h, 20));
        var r = new byte[48];
        r[0] = 0x22; r[1] = 0x80;
        Buffer.BlockCopy(h, 16, r, 16, 4);
        Seq(r, true);
        Send(r, null, 0, 0);
    }

    void Logout(byte[] h)
    {
        var r = new byte[48];
        r[0] = 0x26; r[1] = 0x80;
        Buffer.BlockCopy(h, 16, r, 16, 4);
        Seq(r, true);
        Send(r, null, 0, 0);
        running = false;
    }

    void Reject(byte[] h)
    {
        var r = new byte[48];
        r[0] = 0x3F; r[1] = 0x80; r[2] = 0x04;
        P32(r, 16, 0xFFFFFFFF);
        Seq(r, true);
        Send(r, h, 0, 48);
    }

    // ------------------------------------------------------------ SCSI responses
    void Status(uint itt, byte status, byte[] sense = null)
    {
        var r = new byte[48];
        r[0] = 0x21; r[1] = 0x80; r[3] = status;
        P32(r, 16, itt);
        Seq(r, true);
        if (sense == null) { Send(r, null, 0, 0); return; }
        var body = new byte[2 + sense.Length];
        body[0] = (byte)(sense.Length >> 8); body[1] = (byte)sense.Length;
        Buffer.BlockCopy(sense, 0, body, 2, sense.Length);
        Send(r, body, 0, body.Length);
    }

    void Check(uint itt, byte key, byte asc, byte ascq)
    {
        var s = new byte[18];
        s[0] = 0x70; s[2] = key; s[7] = 10; s[12] = asc; s[13] = ascq;
        Status(itt, 0x02, s);
    }

    /// <summary>Sends data to the initiator. len = real data length, edtl = length the initiator expects.</summary>
    void DataIn(uint itt, byte[] data, int len, uint edtl)
    {
        int total = (int)Math.Min((uint)len, edtl);
        if (total == 0) { Status(itt, 0); return; }
        int seg = Math.Max(512, Math.Min(initMaxRecv, 262144));
        uint dsn = 0; int off = 0;
        while (off < total)
        {
            int n = Math.Min(seg, total - off);
            bool last = off + n >= total;
            var r = new byte[48];
            r[0] = 0x25;
            if (last)
            {
                byte f = 0x81;                                   // F + S
                if (edtl > (uint)len) f |= 0x02;                 // underflow
                else if ((uint)len > edtl) f |= 0x04;            // overflow
                r[1] = f;
                if (edtl > (uint)len) P32(r, 44, edtl - (uint)len);
                else if ((uint)len > edtl) P32(r, 44, (uint)len - edtl);
            }
            P32(r, 16, itt);
            P32(r, 20, 0xFFFFFFFF);
            Seq(r, last);
            P32(r, 36, dsn);
            P32(r, 40, (uint)off);
            Send(r, data, off, n);
            off += n; dsn++;
        }
    }

    // ------------------------------------------------------------ SCSI command
    static int DecodeLun(byte[] h)
    {
        for (int i = 10; i < 16; i++) if (h[i] != 0) return -1;
        int am = h[8] >> 6;
        if (am == 0) return h[9];
        if (am == 1) return ((h[8] & 0x3F) << 8) | h[9];
        return -1;
    }

    static bool ParseRW(byte op, byte[] c, out ulong lba, out uint len, out bool write)
    {
        lba = 0; len = 0; write = false;
        switch (op)
        {
            case 0x08: case 0x0A:
                write = op == 0x0A;
                lba = (uint)(((c[1] & 0x1F) << 16) | (c[2] << 8) | c[3]); len = c[4] == 0 ? 256u : c[4]; return true;
            case 0x28: case 0x2A:
                write = op == 0x2A; lba = IO.BE32(c, 2); len = IO.BE16(c, 7); return true;
            case 0xA8: case 0xAA:
                write = op == 0xAA; lba = IO.BE32(c, 2); len = IO.BE32(c, 6); return true;
            case 0x88: case 0x8A:
                write = op == 0x8A; lba = IO.BE64(c, 2); len = IO.BE32(c, 10); return true;
        }
        return false;
    }

    void ScsiCmd(byte[] h, byte[] d, int dsl)
    {
        uint itt = U32(h, 16);
        uint edtl = U32(h, 20);
        var cdb = new byte[16];
        Buffer.BlockCopy(h, 32, cdb, 0, 16);
        byte op = cdb[0];

        if (discovery || disks.Count == 0) { Check(itt, 5, 0x20, 0); return; }

        int lunId = DecodeLun(h);
        disks.TryGetValue(lunId, out var disk);

        if (op == 0xA0) { ReportLuns(itt, cdb, edtl); return; }
        if (op == 0x12) { Inquiry(itt, cdb, edtl, disk, lunId); return; }
        if (op == 0x03) { var rs = new byte[18]; rs[0] = 0x70; rs[7] = 10; DataIn(itt, rs, Math.Min(18, (int)cdb[4]), edtl); return; }
        if (disk == null) { Check(itt, 5, 0x25, 0); return; }

        int ss = disk.SectorSize;
        long sectors = disk.Length / ss;

        if (ParseRW(op, cdb, out ulong lba, out uint len, out bool isWrite))
        {
            if (len == 0) { Status(itt, 0); return; }
            if (lba + len > (ulong)sectors) { Check(itt, 5, 0x21, 0); return; }
            if (!isWrite) DoRead(itt, disk, lba, len, edtl);
            else DoWrite(itt, disk, lba, len, d, dsl);
            return;
        }

        switch (op)
        {
            case 0x00: case 0x1B: case 0x1E: case 0x2F: case 0x16: case 0x17:
                Status(itt, 0); break;

            case 0x25:      // READ CAPACITY(10)
            {
                var r = new byte[8];
                long last = sectors - 1;
                P32(r, 0, last > 0xFFFFFFFFL ? 0xFFFFFFFF : (uint)last);
                P32(r, 4, (uint)ss);
                DataIn(itt, r, 8, edtl);
                break;
            }
            case 0x9E:      // SERVICE ACTION IN(16): READ CAPACITY(16)
            {
                if ((cdb[1] & 0x1F) != 0x10) { Check(itt, 5, 0x20, 0); break; }
                var r = new byte[32];
                IO.PutBE64(r, 0, (ulong)(sectors - 1));
                P32(r, 8, (uint)ss);
                DataIn(itt, r, (int)Math.Min(32u, U32(cdb, 10)), edtl);
                break;
            }
            case 0x1A:      // MODE SENSE(6)
            {
                var r = new byte[] { 3, 0, (byte)(disk.ReadOnly ? 0x80 : 0), 0 };
                DataIn(itt, r, Math.Min(4, (int)cdb[4]), edtl);
                break;
            }
            case 0x5A:      // MODE SENSE(10)
            {
                var r = new byte[] { 0, 6, 0, (byte)(disk.ReadOnly ? 0x80 : 0), 0, 0, 0, 0 };
                DataIn(itt, r, Math.Min(8, (int)IO.BE16(cdb, 7)), edtl);
                break;
            }
            case 0x35: case 0x91:   // SYNCHRONIZE CACHE
                try { disk.Flush(); Status(itt, 0); }
                catch { Check(itt, 3, 0x0C, 0); }
                break;

            // ---- CD-ROM helpers
            case 0x43:      // READ TOC (format 0 only)
            {
                if (!disk.IsCdrom) { Check(itt, 5, 0x20, 0); break; }
                bool msf = (cdb[1] & 2) != 0;
                var r = new byte[20];
                r[1] = 18; r[2] = 1; r[3] = 1;
                r[5] = 0x14; r[6] = 1;
                r[13] = 0x14; r[14] = 0xAA;
                if (msf) { r[10] = 2; Msf(r, 17, (uint)sectors + 150); }
                else P32(r, 16, (uint)sectors);
                DataIn(itt, r, Math.Min(20, (int)IO.BE16(cdb, 7)), edtl);
                break;
            }
            case 0x46:      // GET CONFIGURATION
            {
                var r = new byte[] { 0, 0, 0, 4, 0, 0, 0, 8 };
                DataIn(itt, r, Math.Min(8, (int)IO.BE16(cdb, 7)), edtl);
                break;
            }
            case 0x4A:      // GET EVENT STATUS NOTIFICATION
            {
                var r = new byte[] { 0, 2, 0x80, 0 };
                DataIn(itt, r, Math.Min(4, (int)IO.BE16(cdb, 7)), edtl);
                break;
            }
            default:
                Check(itt, 5, 0x20, 0); break;
        }
    }

    static void Msf(byte[] b, int o, uint lba)
    {
        b[o] = (byte)(lba / 75 / 60); b[o + 1] = (byte)(lba / 75 % 60); b[o + 2] = (byte)(lba % 75);
    }

    void DoRead(uint itt, IDisk disk, ulong lba, uint len, uint edtl)
    {
        long bytes = (long)len * disk.SectorSize;
        int want = (int)Math.Min(bytes, (long)edtl);
        var buf = new byte[want];
        try { disk.Read((long)lba * disk.SectorSize, buf, 0, want); }
        catch (Exception e)
        {
            srv.Info($"[{Info.Remote}] read error @LBA {lba}: {e.Message}");
            Check(itt, 3, 0x11, 0); return;
        }
        Info.BytesRead += want;
        DataIn(itt, buf, (int)Math.Min(bytes, int.MaxValue), edtl);
    }

    void DoWrite(uint itt, IDisk disk, ulong lba, uint len, byte[] d, int dsl)
    {
        if (disk.ReadOnly) { Check(itt, 7, 0x27, 0); return; }
        var pw = new PendingWrite { Itt = itt, Disk = disk, Offset = (long)lba * disk.SectorSize, Total = (int)Math.Min((long)len * disk.SectorSize, int.MaxValue) };
        if (dsl > 0)
        {
            int n = Math.Min(dsl, pw.Total);
            if (!SafeWrite(pw, 0, d, n)) return;
            pw.Received = n;
        }
        pw.Requested = pw.Received;
        if (pw.Received >= pw.Total) Status(itt, 0);
        else { pending[itt] = pw; SendR2T(pw); }
    }

    bool SafeWrite(PendingWrite pw, long off, byte[] d, int n)
    {
        try { pw.Disk.Write(pw.Offset + off, d, 0, n); Info.BytesWritten += n; return true; }
        catch (Exception e)
        {
            srv.Info($"[{Info.Remote}] write error: {e.Message}");
            pending.Remove(pw.Itt);
            Check(pw.Itt, 3, 0x0C, 0);
            return false;
        }
    }

    void SendR2T(PendingWrite pw)
    {
        int want = Math.Min(pw.Total - pw.Requested, maxBurst);
        if (++tttCounter == 0xFFFFFFFF) tttCounter = 1;
        pw.Ttt = tttCounter;
        var r = new byte[48];
        r[0] = 0x31; r[1] = 0x80;
        P32(r, 16, pw.Itt);
        P32(r, 20, pw.Ttt);
        Seq(r, false);
        P32(r, 36, pw.R2tsn++);
        P32(r, 40, (uint)pw.Requested);
        P32(r, 44, (uint)want);
        pw.Requested += want;
        Send(r, null, 0, 0);
    }

    void DataOut(byte[] h, byte[] d, int dsl)
    {
        uint itt = U32(h, 16);
        if (!pending.TryGetValue(itt, out var pw)) return;
        uint off = U32(h, 40);
        if (dsl > 0)
        {
            if ((long)off + dsl > pw.Total) { pending.Remove(itt); Check(itt, 5, 0x24, 0); return; }
            if (!SafeWrite(pw, off, d, dsl)) return;
            pw.Received += dsl;
        }
        bool F = (h[1] & 0x80) != 0;
        if (pw.Received >= pw.Total) { pending.Remove(itt); Status(itt, 0); }
        else if (F) SendR2T(pw);
    }

    // ------------------------------------------------------------ REPORT LUNS / INQUIRY
    void ReportLuns(uint itt, byte[] cdb, uint edtl)
    {
        var ids = disks.Keys.OrderBy(x => x).ToList();
        var r = new byte[8 + ids.Count * 8];
        P32(r, 0, (uint)(ids.Count * 8));
        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i], o = 8 + i * 8;
            if (id < 256) r[o + 1] = (byte)id;
            else { r[o] = (byte)(0x40 | (id >> 8)); r[o + 1] = (byte)id; }
        }
        DataIn(itt, r, (int)Math.Min((uint)r.Length, U32(cdb, 6)), edtl);
    }

    void Inquiry(uint itt, byte[] cdb, uint edtl, IDisk disk, int lunId)
    {
        int alloc = IO.BE16(cdb, 3);
        bool evpd = (cdb[1] & 1) != 0;
        bool cd = disk != null && disk.IsCdrom;
        string serial = Compat.Hex(Compat.Sha1(Encoding.UTF8.GetBytes(tgt.Name + "#" + lunId))).Substring(0, 16);
        byte[] r;
        if (!evpd)
        {
            r = new byte[36];
            r[0] = disk == null ? (byte)0x7F : cd ? (byte)0x05 : (byte)0x00;
            r[1] = cd ? (byte)0x80 : (byte)0;
            r[2] = 5; r[3] = 2; r[4] = 31;
            Encoding.ASCII.GetBytes("CsIscsi ").CopyTo(r, 8);
            Encoding.ASCII.GetBytes((cd ? "Virtual CD-ROM" : "Virtual Disk").PadRight(16)).CopyTo(r, 16);
            Encoding.ASCII.GetBytes("0001").CopyTo(r, 32);
        }
        else
        {
            if (disk == null) { Check(itt, 5, 0x25, 0); return; }
            byte dt = cd ? (byte)5 : (byte)0;
            switch (cdb[2])
            {
                case 0x00: r = new byte[] { dt, 0x00, 0, 3, 0x00, 0x80, 0x83 }; break;
                case 0x80:
                {
                    var s = Encoding.ASCII.GetBytes(serial);
                    r = new byte[4 + s.Length];
                    r[0] = dt; r[1] = 0x80; r[3] = (byte)s.Length;
                    s.CopyTo(r, 4);
                    break;
                }
                case 0x83:
                {
                    var id = Encoding.ASCII.GetBytes("CsIscsi " + serial);
                    r = new byte[8 + id.Length];
                    r[0] = dt; r[1] = 0x83; r[3] = (byte)(4 + id.Length);
                    r[4] = 0x02; r[5] = 0x01; r[7] = (byte)id.Length;
                    id.CopyTo(r, 8);
                    break;
                }
                default: Check(itt, 5, 0x24, 0); return;
            }
        }
        DataIn(itt, r, Math.Min(r.Length, alloc), edtl);
    }
}

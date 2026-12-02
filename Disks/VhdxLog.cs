namespace CsIscsi;

/// <summary>CRC-32C (Castagnoli), used by VHDX for headers and log entries.</summary>
static class Crc32c
{
    static readonly uint[] T = Make();

    static uint[] Make()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? (c >> 1) ^ 0x82F63B78u : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public static uint Compute(byte[] b, int off, int n)
    {
        uint c = 0xFFFFFFFFu;
        for (int i = 0; i < n; i++) c = T[(c ^ b[off + i]) & 0xFF] ^ (c >> 8);
        return ~c;
    }
}

/// <summary>
/// VHDX log replay. After a power cut a VHDX may contain metadata changes that are only in its log.
/// Windows replays the log when it opens the file. Here the log is replayed in memory only:
/// the file itself is never modified, and the resulting 4 KB patches are applied whenever
/// VhdxDisk reads metadata (region table, metadata items, BAT, sector bitmaps).
/// </summary>
static class VhdxLog
{
    const int S = 4096;

    sealed class Op
    {
        public bool Zero;
        public long Offset, Length;
        public byte[] Data;
    }

    sealed class Entry
    {
        public int Offset;
        public uint Tail;
        public ulong Seq;
        public readonly List<Op> Ops = new List<Op>();
    }

    /// <summary>Returns null when there is nothing to replay. replayed = number of log entries applied.</summary>
    public static Dictionary<long, byte[]> Replay(FileStream fs, out int replayed)
    {
        replayed = 0;

        // 1. the current header is the valid one with the higher sequence number
        byte[] best = null;
        ulong bestSeq = 0;
        foreach (long off in new long[] { 0x10000, 0x20000 })
        {
            var h = IO.ReadBytes(fs, off, S);
            if (!IO.HasAscii(h, 0, "head")) continue;
            uint stored = IO.LE32(h, 4);
            var c = (byte[])h.Clone();
            c[4] = c[5] = c[6] = c[7] = 0;
            if (Crc32c.Compute(c, 0, S) != stored) continue;
            ulong seq = IO.LE64(h, 8);
            if (best == null || seq > bestSeq) { best = h; bestSeq = seq; }
        }
        if (best == null) throw new IOException("VHDX header is damaged - open the file once in Windows to repair it");

        bool noLog = true;
        for (int i = 48; i < 64; i++) if (best[i] != 0) noLog = false;
        if (noLog) return null;                                   // clean file

        uint logLen = IO.LE32(best, 68);
        long logOff = (long)IO.LE64(best, 72);
        if (logLen == 0 || logLen % S != 0 || logLen > 256u * 1024 * 1024) throw new IOException("Bad VHDX log size");
        var log = IO.ReadBytes(fs, logOff, (int)logLen);

        // 2. collect all valid entries
        var entries = new List<Entry>();
        for (int p = 0; p + S <= log.Length; p += S)
        {
            if (!IO.HasAscii(log, p, "loge")) continue;
            var e = TryParse(log, p, best);
            if (e != null) entries.Add(e);
        }
        if (entries.Count == 0) return null;                      // log was never written / torn - nothing to apply

        // 3. the active sequence ends at the highest sequence number and starts at the entry located at its Tail
        Entry last = entries[0];
        foreach (var e in entries) if (e.Seq > last.Seq) last = e;
        var chain = new List<Entry> { last };
        var cur = last;
        int guard = 0;
        while (cur.Offset != (int)last.Tail)
        {
            Entry prev = null;
            foreach (var e in entries) if (e.Seq == cur.Seq - 1) { prev = e; break; }
            if (prev == null || ++guard > entries.Count + 1)
                throw new IOException("VHDX log is inconsistent - open the file once in Windows to repair it");
            chain.Add(prev);
            cur = prev;
        }
        chain.Reverse();

        // 4. build the patch map (4 KB sectors), oldest entry first
        var patch = new Dictionary<long, byte[]>();
        var zero = new byte[S];
        foreach (var e in chain)
        {
            foreach (var op in e.Ops)
            {
                if (op.Zero)
                {
                    if (op.Length > (4L << 30)) throw new IOException("VHDX log zero range too large");
                    for (long o = op.Offset; o < op.Offset + op.Length; o += S) patch[o / S * S] = zero;
                }
                else patch[op.Offset / S * S] = op.Data;
            }
            replayed++;
        }
        return patch;
    }

    static Entry TryParse(byte[] log, int p, byte[] hdr)
    {
        uint len = IO.LE32(log, p + 8);
        if (len < S || len % S != 0 || (long)p + len > log.Length) return null;

        uint stored = IO.LE32(log, p + 4);
        var tmp = new byte[len];
        Buffer.BlockCopy(log, p, tmp, 0, (int)len);
        tmp[4] = tmp[5] = tmp[6] = tmp[7] = 0;
        if (Crc32c.Compute(tmp, 0, (int)len) != stored) return null;
        for (int i = 0; i < 16; i++) if (log[p + 32 + i] != hdr[48 + i]) return null;   // must belong to the current log

        uint tail = IO.LE32(log, p + 12);
        ulong seq = IO.LE64(log, p + 16);
        uint cnt = IO.LE32(log, p + 24);
        long descBytes = 64 + 32L * cnt;
        long descArea = (descBytes + S - 1) / S * S;
        if (descArea > len) return null;

        var e = new Entry { Offset = p, Tail = tail, Seq = seq };
        int dataPos = p + (int)descArea;                          // one 4 KB data sector per data descriptor
        for (uint i = 0; i < cnt; i++)
        {
            int d = p + 64 + (int)i * 32;
            if (IO.HasAscii(log, d, "zero"))
            {
                if (IO.LE64(log, d + 24) != seq) return null;
                e.Ops.Add(new Op { Zero = true, Length = (long)IO.LE64(log, d + 8), Offset = (long)IO.LE64(log, d + 16) });
            }
            else if (IO.HasAscii(log, d, "desc"))
            {
                if (IO.LE64(log, d + 24) != seq) return null;
                if (dataPos + S > p + (int)len) return null;
                if (!IO.HasAscii(log, dataPos, "data")) return null;
                ulong sh = IO.LE32(log, dataPos + 4), sl = IO.LE32(log, dataPos + 4092);
                if (((sh << 32) | sl) != seq) return null;        // torn write

                var sec = new byte[S];
                BitConverter.GetBytes(IO.LE64(log, d + 8)).CopyTo(sec, 0);            // leading 8 bytes
                Buffer.BlockCopy(log, dataPos + 8, sec, 8, 4084);                     // payload
                BitConverter.GetBytes(IO.LE32(log, d + 4)).CopyTo(sec, 4092);         // trailing 4 bytes
                e.Ops.Add(new Op { Offset = (long)IO.LE64(log, d + 16), Data = sec });
                dataPos += S;
            }
            else return null;
        }
        return e;
    }

    /// <summary>Overlays replayed log data on bytes that were just read from the file at 'off'.</summary>
    public static void Apply(Dictionary<long, byte[]> patch, long off, byte[] buf, int pos, int count)
    {
        if (patch == null || patch.Count == 0) return;
        long end = off + count;
        for (long s = off / S * S; s < end; s += S)
        {
            byte[] sec;
            if (!patch.TryGetValue(s, out sec)) continue;
            long a = Math.Max(s, off), z = Math.Min(s + S, end);
            Buffer.BlockCopy(sec, (int)(a - s), buf, pos + (int)(a - off), (int)(z - a));
        }
    }
}

using System.Text;

namespace CsIscsi;

/// <summary>
/// Microsoft VHDX (fixed, dynamic, differencing) - read-only; use an overlay for writes.
/// The VHDX log is not replayed: if the file was not cleanly closed, mount it once in Windows first.
/// </summary>
public sealed class VhdxDisk : DiskBase
{
    static readonly Guid G_BAT = new("2DC27766-F623-4200-9D64-115E9BFD4A08");
    static readonly Guid G_META = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    static readonly Guid G_FILEPARAM = new("CAA16737-FA36-4D43-B3B6-33F0AA44E76B");
    static readonly Guid G_DISKSIZE = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8");
    static readonly Guid G_LSS = new("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");
    static readonly Guid G_PARENT = new("A8D35F2D-B30B-454D-ABF7-D3D84834AB0C");

    /// <summary>Replay the VHDX log in memory when the file was not closed cleanly (the file itself is never modified).</summary>
    public static bool ReplayLog = true;
    public int ReplayedEntries;
    Dictionary<long, byte[]> patch;

    FileStream fs;
    long size, blockSize, chunkRatio;
    int logSector = 512;
    bool hasParent;
    ulong[] bat;
    IDisk parent;

    public VhdxDisk(string path, bool readOnly, int depth)
    {
        fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        try { Init(path, depth); }
        catch { fs.Dispose(); parent?.Dispose(); throw; }
    }

    static Guid G(byte[] b, int o) => new Guid(Compat.Slice(b, o, 16));

    byte[] RB(long off, int n)
    {
        var b = IO.ReadBytes(fs, off, n);
        VhdxLog.Apply(patch, off, b, 0, n);
        return b;
    }

    void Init(string path, int depth)
    {
        if (!IO.HasAscii(IO.ReadBytes(fs, 0, 8), 0, "vhdxfile")) throw new IOException("Not a VHDX file");
        if (ReplayLog)
        {
            patch = VhdxLog.Replay(fs, out ReplayedEntries);
            if (ReplayedEntries > 0 && DiskFactory.Notice != null)
                DiskFactory.Notice("VHDX log replayed in memory (" + ReplayedEntries + " entries): " + path);
        }

        byte[] rt = null;
        foreach (long rtOff in new long[] { 0x30000, 0x40000 })
        {
            var t = RB(rtOff, 65536);
            if (IO.HasAscii(t, 0, "regi")) { rt = t; break; }
        }
        if (rt == null) throw new IOException("VHDX region table not found");

        uint count = IO.LE32(rt, 8);
        long batOff = 0, batLen = 0, metaOff = 0;
        for (int i = 0; i < count && 16 + i * 32 + 32 <= rt.Length; i++)
        {
            int o = 16 + i * 32;
            var g = G(rt, o);
            long fo = (long)IO.LE64(rt, o + 16);
            uint ln = IO.LE32(rt, o + 24);
            if (g == G_BAT) { batOff = fo; batLen = ln; }
            else if (g == G_META) metaOff = fo;
        }
        if (batOff == 0 || metaOff == 0) throw new IOException("VHDX regions missing");

        var mt = RB(metaOff, 65536);
        if (!IO.HasAscii(mt, 0, "metadata")) throw new IOException("VHDX metadata table invalid");
        int ec = IO.LE16(mt, 10);
        byte[] parentLoc = null;
        for (int i = 0; i < ec && 32 + i * 32 + 32 <= mt.Length; i++)
        {
            int o = 32 + i * 32;
            var g = G(mt, o);
            uint off = IO.LE32(mt, o + 16), len = IO.LE32(mt, o + 20);
            if (len == 0 || len > 16 * 1024 * 1024) continue;
            var item = RB(metaOff + off, (int)len);
            if (g == G_FILEPARAM) { blockSize = IO.LE32(item, 0); hasParent = (IO.LE32(item, 4) & 2) != 0; }
            else if (g == G_DISKSIZE) size = (long)IO.LE64(item, 0);
            else if (g == G_LSS) logSector = (int)IO.LE32(item, 0);
            else if (g == G_PARENT) parentLoc = item;
        }
        if (blockSize == 0 || size == 0) throw new IOException("VHDX metadata incomplete");

        long payload = (size + blockSize - 1) / blockSize;
        chunkRatio = 8388608L * logSector / blockSize;
        long sbBlocks = (payload + chunkRatio - 1) / chunkRatio;
        long total = hasParent ? sbBlocks * (chunkRatio + 1) : payload + (payload - 1) / chunkRatio;
        if (total * 8 > batLen) total = batLen / 8;
        var raw = RB(batOff, (int)(total * 8));
        bat = new ulong[total];
        for (int i = 0; i < bat.Length; i++) bat[i] = IO.LE64(raw, i * 8);

        if (hasParent)
        {
            string pp = FindParent(path, parentLoc);
            if (pp == null) throw new FileNotFoundException("Parent VHDX of differencing disk not found");
            parent = DiskFactory.OpenBase(pp, true, depth + 1);
        }
    }

    static string FindParent(string path, byte[] loc)
    {
        if (loc == null || loc.Length < 20) return null;
        int kc = IO.LE16(loc, 18);
        var map = new Dictionary<string, string>();
        for (int i = 0; i < kc; i++)
        {
            int o = 20 + i * 12;
            if (o + 12 > loc.Length) break;
            int ko = (int)IO.LE32(loc, o), vo = (int)IO.LE32(loc, o + 4);
            int kl = IO.LE16(loc, o + 8), vl = IO.LE16(loc, o + 10);
            if (ko + kl > loc.Length || vo + vl > loc.Length) continue;
            map[Encoding.Unicode.GetString(loc, ko, kl)] = Encoding.Unicode.GetString(loc, vo, vl);
        }
        foreach (var key in new[] { "relative_path", "absolute_path", "volume_path" })
        {
            if (!map.TryGetValue(key, out var v)) continue;
            var full = IO.ResolveSibling(path, v);
            if (full != null && File.Exists(full)) return full;
        }
        return null;
    }

    public override long Length => size / logSector * logSector;
    public override int SectorSize => logSector;
    public override bool ReadOnly => true;

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        if (offset % logSector != 0 || count % logSector != 0) throw new IOException("unaligned read");
        while (count > 0)
        {
            long blk = offset / blockSize;
            int inBlk = (int)(offset % blockSize);
            int n = (int)Math.Min((long)count, blockSize - inBlk);
            long bi = blk + blk / chunkRatio;
            ulong e = bi < bat.Length ? bat[bi] : 0;
            int state = (int)(e & 7);
            long fo = (long)(e >> 20) << 20;

            if (state == 6) IO.ReadFully(fs, fo + inBlk, buf, pos, n);
            else if (state == 7 && hasParent) ReadPartial(blk, inBlk, fo, offset, buf, pos, n);
            else if (state == 0 && hasParent) IO.ReadDisk(parent, offset, buf, pos, n);
            else Array.Clear(buf, pos, n);

            offset += n; pos += n; count -= n;
        }
    }

    void ReadPartial(long blk, int inBlk, long fo, long offset, byte[] buf, int pos, int n)
    {
        long chunk = blk / chunkRatio;
        long sbi = (chunk + 1) * chunkRatio + chunk;
        ulong se = sbi < bat.Length ? bat[sbi] : 0;
        if ((se & 7) != 6) { IO.ReadDisk(parent, offset, buf, pos, n); return; }

        long bmOff = (long)(se >> 20) << 20;
        int secPerBlock = (int)(blockSize / logSector);
        long firstBit = (blk % chunkRatio) * secPerBlock + inBlk / logSector;
        int sectors = n / logSector;
        int skew = (int)(firstBit % 8);
        var bm = RB(bmOff + firstBit / 8, (skew + sectors + 7) / 8);

        int i = 0;
        while (i < sectors)
        {
            bool present = ((bm[(skew + i) >> 3] >> ((skew + i) & 7)) & 1) != 0;
            int j = i + 1;
            while (j < sectors && (((bm[(skew + j) >> 3] >> ((skew + j) & 7)) & 1) != 0) == present) j++;
            int bytes = (j - i) * logSector;
            if (present) IO.ReadFully(fs, fo + inBlk + (long)i * logSector, buf, pos + i * logSector, bytes);
            else IO.ReadDisk(parent, offset + (long)i * logSector, buf, pos + i * logSector, bytes);
            i = j;
        }
    }

    public override void Dispose()
    {
        fs.Dispose();
        parent?.Dispose();
    }
}

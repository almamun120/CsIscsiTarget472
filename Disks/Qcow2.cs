using System.IO.Compression;
using System.Text;

namespace CsIscsi;

/// <summary>QEMU QCOW2 v2/v3 with backing files and deflate-compressed clusters. Read-only; use an overlay for writes.</summary>
public sealed class Qcow2Disk : DiskBase
{
    readonly FileStream fs;
    long size, clusterSize;
    int clusterBits, l2Entries;
    ulong[] l1;
    readonly Dictionary<long, ulong[]> l2Cache = new();
    IDisk backing;
    long lastCluster = -1;
    byte[] lastData;

    public Qcow2Disk(string path, bool readOnly, int depth)
    {
        fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        try { Init(path, depth); }
        catch { fs.Dispose(); backing?.Dispose(); throw; }
    }

    void Init(string path, int depth)
    {
        var h = IO.ReadBytes(fs, 0, 112);
        if (!(h[0] == 'Q' && h[1] == 'F' && h[2] == 'I' && h[3] == 0xFB)) throw new IOException("Not a QCOW2 file");
        uint version = IO.BE32(h, 4);
        if (version != 2 && version != 3) throw new NotSupportedException("Unsupported QCOW version " + version);

        long backOff = (long)IO.BE64(h, 8);
        uint backLen = IO.BE32(h, 16);
        clusterBits = (int)IO.BE32(h, 20);
        size = (long)IO.BE64(h, 24);
        if (IO.BE32(h, 32) != 0) throw new NotSupportedException("Encrypted QCOW2 is not supported");
        int l1Size = (int)IO.BE32(h, 36);
        long l1Off = (long)IO.BE64(h, 40);

        if (version == 3)
        {
            ulong incompat = IO.BE64(h, 72);
            if ((incompat & 0x10) != 0) throw new NotSupportedException("QCOW2 extended L2 entries are not supported");
            uint hdrLen = IO.BE32(h, 100);
            if (hdrLen > 104 && h[104] != 0) throw new NotSupportedException("QCOW2 zstd compression is not supported");
        }

        if (clusterBits < 9 || clusterBits > 21) throw new IOException("Bad QCOW2 cluster size");
        clusterSize = 1L << clusterBits;
        l2Entries = (int)(clusterSize / 8);

        var raw = IO.ReadBytes(fs, l1Off, l1Size * 8);
        l1 = new ulong[l1Size];
        for (int i = 0; i < l1Size; i++) l1[i] = IO.BE64(raw, i * 8);

        if (backOff != 0 && backLen > 0)
        {
            string name = Encoding.UTF8.GetString(IO.ReadBytes(fs, backOff, (int)backLen));
            string bp = name.StartsWith("json:") ? null : IO.ResolveSibling(path, name);
            if (bp == null || !File.Exists(bp)) throw new FileNotFoundException("QCOW2 backing file not found: " + name);
            backing = DiskFactory.OpenBase(bp, true, depth + 1);
        }
    }

    public override long Length => size / 512 * 512;

    ulong[] GetL2(long off)
    {
        if (l2Cache.TryGetValue(off, out var t)) return t;
        var raw = IO.ReadBytes(fs, off, (int)clusterSize);
        t = new ulong[l2Entries];
        for (int i = 0; i < l2Entries; i++) t[i] = IO.BE64(raw, i * 8);
        if (l2Cache.Count > 128) l2Cache.Clear();
        l2Cache[off] = t;
        return t;
    }

    byte[] ReadCompressed(long cl, ulong e)
    {
        if (lastCluster == cl) return lastData;
        int shift = 62 - (clusterBits - 8);
        ulong offMask = (1UL << shift) - 1;
        long coff = (long)(e & offMask);
        int csec = (int)((e >> shift) & ((1UL << (clusterBits - 8)) - 1)) + 1;
        int csize = (int)(csec * 512L - (coff & 511));
        var comp = IO.ReadBytes(fs, coff, csize);
        var outb = new byte[clusterSize];
        using (var z = new DeflateStream(new MemoryStream(comp), CompressionMode.Decompress))
        {
            int got = 0;
            while (got < outb.Length)
            {
                int r = z.Read(outb, got, outb.Length - got);
                if (r <= 0) break;
                got += r;
            }
        }
        lastCluster = cl; lastData = outb;
        return outb;
    }

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        while (count > 0)
        {
            long cl = offset >> clusterBits;
            int io = (int)(offset & (clusterSize - 1));
            int n = (int)Math.Min((long)count, clusterSize - io);

            long l1i = cl / l2Entries;
            ulong l1e = l1i < l1.Length ? l1[l1i] : 0;
            long l2Off = (long)(l1e & 0x00FFFFFFFFFFFE00UL);
            ulong e = 0;
            if (l2Off != 0) e = GetL2(l2Off)[cl % l2Entries];

            if ((e & (1UL << 62)) != 0)
            {
                Buffer.BlockCopy(ReadCompressed(cl, e), io, buf, pos, n);
            }
            else
            {
                long dataOff = (long)(e & 0x00FFFFFFFFFFFE00UL);
                if ((e & 1) != 0) Array.Clear(buf, pos, n);                  // v3 "reads as zero" cluster
                else if (dataOff == 0)
                {
                    if (backing != null) IO.ReadDisk(backing, offset, buf, pos, n);
                    else Array.Clear(buf, pos, n);
                }
                else IO.ReadFully(fs, dataOff + io, buf, pos, n);
            }
            offset += n; pos += n; count -= n;
        }
    }

    public override void Dispose()
    {
        fs.Dispose();
        backing?.Dispose();
    }
}

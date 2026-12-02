using System.Text;

namespace CsIscsi;

/// <summary>Microsoft VHD: fixed (read/write), dynamic and differencing (read-only, use an overlay for writes).</summary>
public sealed class VhdDisk : DiskBase
{
    FileStream fs;
    bool ro;
    long size;
    int diskType;            // 2 fixed, 3 dynamic, 4 differencing
    uint blockSize;
    uint[] bat;
    int bitmapBytes;         // sector bitmap size, padded to 512
    IDisk parent;

    public VhdDisk(string path, bool readOnly, int depth)
    {
        ro = readOnly;
        fs = new FileStream(path, FileMode.Open, readOnly ? FileAccess.Read : FileAccess.ReadWrite,
            FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        try { Init(path, depth); }
        catch { fs.Dispose(); parent?.Dispose(); throw; }
    }

    void Init(string path, int depth)
    {
        var footer = IO.ReadBytes(fs, Math.Max(0, fs.Length - 512), 512);
        if (!IO.HasAscii(footer, 0, "conectix")) footer = IO.ReadBytes(fs, 0, 512);
        if (!IO.HasAscii(footer, 0, "conectix")) throw new IOException("Invalid VHD footer");

        size = (long)IO.BE64(footer, 48);
        diskType = (int)IO.BE32(footer, 60);
        if (diskType == 2) return;
        if (diskType != 3 && diskType != 4) throw new NotSupportedException("Unsupported VHD type " + diskType);

        long dhOff = (long)IO.BE64(footer, 16);
        var dh = IO.ReadBytes(fs, dhOff, 1024);
        if (!IO.HasAscii(dh, 0, "cxsparse")) throw new IOException("Invalid VHD dynamic header");
        long tableOff = (long)IO.BE64(dh, 16);
        uint maxEntries = IO.BE32(dh, 28);
        blockSize = IO.BE32(dh, 32);
        bitmapBytes = (int)((blockSize / 512 / 8 + 511) / 512 * 512);

        var raw = IO.ReadBytes(fs, tableOff, (int)maxEntries * 4);
        bat = new uint[maxEntries];
        for (int i = 0; i < bat.Length; i++) bat[i] = IO.BE32(raw, i * 4);

        if (diskType == 4)
        {
            string pp = null;
            for (int i = 0; i < 8 && pp == null; i++)
            {
                int o = 576 + i * 24;
                string code = Encoding.ASCII.GetString(dh, o, 4);
                if (code != "W2ru" && code != "W2ku") continue;
                uint dlen = IO.BE32(dh, o + 8);
                long doff = (long)IO.BE64(dh, o + 16);
                if (dlen == 0 || dlen > 4096) continue;
                var nameBytes = IO.ReadBytes(fs, doff, (int)dlen);
                string cand = Encoding.Unicode.GetString(nameBytes).TrimEnd('\0');
                string full = IO.ResolveSibling(path, cand);
                if (full != null && File.Exists(full)) pp = full;
            }
            if (pp == null)
            {
                string cand = Encoding.BigEndianUnicode.GetString(dh, 64, 512).TrimEnd('\0');
                string full = IO.ResolveSibling(path, cand);
                if (full != null && File.Exists(full)) pp = full;
            }
            if (pp == null) throw new FileNotFoundException("Parent VHD of differencing disk not found");
            parent = DiskFactory.OpenBase(pp, true, depth + 1);
        }
    }

    public override long Length => size / 512 * 512;
    public override bool ReadOnly => ro || diskType != 2;

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        if (diskType == 2)
        {
            long avail = Math.Max(0, Math.Min((long)count, size - offset));
            if (avail > 0) IO.ReadFully(fs, offset, buf, pos, (int)avail);
            if (avail < count) Array.Clear(buf, pos + (int)avail, count - (int)avail);
            return;
        }
        if ((offset & 511) != 0 || (count & 511) != 0) throw new IOException("unaligned read");

        while (count > 0)
        {
            long blk = offset / blockSize;
            int inBlk = (int)(offset % blockSize);
            int n = (int)Math.Min((long)count, blockSize - inBlk);
            uint e = blk < bat.Length ? bat[blk] : 0xFFFFFFFF;

            if (e == 0xFFFFFFFF)
            {
                FromParentOrZero(offset, buf, pos, n);
            }
            else
            {
                long blockStart = (long)e * 512;
                long dataStart = blockStart + bitmapBytes;
                if (diskType == 3)
                {
                    IO.ReadFully(fs, dataStart + inBlk, buf, pos, n);
                }
                else
                {
                    var bm = IO.ReadBytes(fs, blockStart, bitmapBytes);
                    int sectors = n / 512;
                    int s0 = inBlk / 512;
                    int i = 0;
                    while (i < sectors)
                    {
                        bool present = ((bm[(s0 + i) >> 3] >> (7 - ((s0 + i) & 7))) & 1) != 0;
                        int j = i + 1;
                        while (j < sectors && (((bm[(s0 + j) >> 3] >> (7 - ((s0 + j) & 7))) & 1) != 0) == present) j++;
                        int bytes = (j - i) * 512;
                        if (present) IO.ReadFully(fs, dataStart + inBlk + i * 512L, buf, pos + i * 512, bytes);
                        else FromParentOrZero(offset + i * 512L, buf, pos + i * 512, bytes);
                        i = j;
                    }
                }
            }
            offset += n; pos += n; count -= n;
        }
    }

    void FromParentOrZero(long offset, byte[] buf, int pos, int n)
    {
        if (parent != null) IO.ReadDisk(parent, offset, buf, pos, n);
        else Array.Clear(buf, pos, n);
    }

    public override void Write(long offset, byte[] buf, int pos, int count)
    {
        if (ReadOnly) throw new NotSupportedException("Only fixed VHD can be written directly. Use an overlay for dynamic/differencing VHD.");
        if (offset + count > size) throw new IOException("write beyond end");
        fs.Position = offset;
        fs.Write(buf, pos, count);
    }

    public override void Flush() { if (!ReadOnly) fs.Flush(true); }

    public override void Dispose()
    {
        fs.Dispose();
        parent?.Dispose();
    }

    /// <summary>Creates an empty fixed VHD (data area + 512 byte footer).</summary>
    public static void CreateFixed(string path, long sizeBytes)
    {
        sizeBytes = sizeBytes / 512 * 512;
        using var f = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        f.SetLength(sizeBytes);

        var ft = new byte[512];
        Encoding.ASCII.GetBytes("conectix").CopyTo(ft, 0);
        IO.PutBE32(ft, 8, 2);                       // features
        IO.PutBE32(ft, 12, 0x00010000);             // file format version
        IO.PutBE64(ft, 16, ulong.MaxValue);         // data offset (none for fixed)
        IO.PutBE32(ft, 24, (uint)(DateTime.UtcNow - new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
        Encoding.ASCII.GetBytes("csci").CopyTo(ft, 28);
        IO.PutBE32(ft, 32, 0x00010000);
        Encoding.ASCII.GetBytes("Wi2k").CopyTo(ft, 36);
        IO.PutBE64(ft, 40, (ulong)sizeBytes);
        IO.PutBE64(ft, 48, (ulong)sizeBytes);

        ulong total = (ulong)(sizeBytes / 512);
        if (total > 65535UL * 16 * 255) total = 65535UL * 16 * 255;
        uint spt, heads, cth;
        if (total >= 65535UL * 16 * 63) { spt = 255; heads = 16; cth = (uint)(total / spt); }
        else
        {
            spt = 17; cth = (uint)(total / spt);
            heads = (cth + 1023) / 1024;
            if (heads < 4) heads = 4;
            if (cth >= heads * 1024 || heads > 16) { spt = 31; heads = 16; cth = (uint)(total / spt); }
            if (cth >= heads * 1024) { spt = 63; heads = 16; cth = (uint)(total / spt); }
        }
        uint cyl = cth / heads;
        ft[56] = (byte)(cyl >> 8); ft[57] = (byte)cyl; ft[58] = (byte)heads; ft[59] = (byte)spt;
        IO.PutBE32(ft, 60, 2);                      // type: fixed
        Guid.NewGuid().ToByteArray().CopyTo(ft, 68);

        uint sum = 0;
        for (int i = 0; i < 512; i++) sum += ft[i];
        IO.PutBE32(ft, 64, ~sum);

        f.Position = sizeBytes;
        f.Write(ft, 0, 512);
    }
}

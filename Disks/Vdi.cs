namespace CsIscsi;

/// <summary>VirtualBox VDI (dynamic and fixed), read-only; use an overlay for writes.</summary>
public sealed class VdiDisk : DiskBase
{
    readonly FileStream fs;
    long diskSize, blockSize, dataOff;
    int extra;
    uint[] map;

    public VdiDisk(string path, bool readOnly, int depth)
    {
        fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        try { Init(); }
        catch { fs.Dispose(); throw; }
    }

    void Init()
    {
        var h = IO.ReadBytes(fs, 0, 512);
        if (IO.LE32(h, 64) != 0xBEDA107F) throw new IOException("Not a VDI file");
        uint ver = IO.LE32(h, 68);
        if ((ver >> 16) != 1) throw new NotSupportedException("Unsupported VDI version");
        uint type = IO.LE32(h, 76);
        if (type > 2) throw new NotSupportedException("VDI snapshot/diff images are not supported (only dynamic and fixed)");

        long offBlocks = IO.LE32(h, 340);
        dataOff = IO.LE32(h, 344);
        diskSize = (long)IO.LE64(h, 368);
        blockSize = IO.LE32(h, 376);
        extra = (int)IO.LE32(h, 380);
        int blocks = (int)IO.LE32(h, 384);
        if (blockSize <= 0 || blocks <= 0) throw new IOException("Bad VDI header");

        var raw = IO.ReadBytes(fs, offBlocks, blocks * 4);
        map = new uint[blocks];
        for (int i = 0; i < blocks; i++) map[i] = IO.LE32(raw, i * 4);
    }

    public override long Length => diskSize / 512 * 512;

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        while (count > 0)
        {
            long blk = offset / blockSize;
            int io = (int)(offset % blockSize);
            int n = (int)Math.Min((long)count, blockSize - io);
            uint e = blk < map.Length ? map[blk] : 0xFFFFFFFF;
            if (e >= 0xFFFFFFFE) Array.Clear(buf, pos, n);     // unallocated (-1) or zero (-2)
            else IO.ReadFully(fs, dataOff + (long)e * (blockSize + extra) + extra + io, buf, pos, n);
            offset += n; pos += n; count -= n;
        }
    }

    public override void Dispose() => fs.Dispose();
}

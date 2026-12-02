using System.Text;

namespace CsIscsi;

/// <summary>
/// Copy-on-write layer over a (read-only) base disk. Writes are stored in 4 KB chunks.
///
///   normal    path == null : temporary file, deleted on disconnect (Discard mode, shared boot images)
///   normal    path given   : persistent overlay file, changes survive reconnects (one session at a time)
///   frozen    read-only layer (a snapshot) - its index is loaded once and shared by all sessions
///
/// Optional RAM buffer (ramLimitBytes): new/changed chunks are kept in memory first.
///   Discard    : RAM first, spills to the temp file when the buffer is full.
///   Persistent : RAM is a write-back cache; it is written to the overlay file on flush
///                (SCSI SYNCHRONIZE CACHE, every 10 s while writing, and on disconnect).
///                A power cut can lose the last few seconds of writes.
/// </summary>
public sealed class OverlayDisk : DiskBase
{
    internal const int CH = 4096;
    internal static readonly byte[] Magic = Encoding.ASCII.GetBytes("CSOVL001");

    readonly IDisk b;
    readonly FileStream st;
    readonly bool frozen, persistent;
    readonly long ramLimit;
    readonly Dictionary<long, byte[]> ram = new Dictionary<long, byte[]>();
    Dictionary<long, long> idx;          // chunk number -> position of the chunk data in the file
    long end, ramUsed;
    DateTime lastFlush = DateTime.UtcNow;

    public OverlayDisk(IDisk baseDisk, string path, bool frozen = false, long ramLimitBytes = 0)
    {
        b = baseDisk;
        this.frozen = frozen;
        ramLimit = frozen ? 0 : Math.Max(0L, ramLimitBytes);
        persistent = !frozen && !string.IsNullOrEmpty(path);
        try
        {
            if (frozen)
            {
                st = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess);
                idx = OverlayIndex.Get(path);
            }
            else
            {
                if (string.IsNullOrEmpty(path))
                    st = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                        1 << 16, FileOptions.DeleteOnClose | FileOptions.RandomAccess);
                else
                    st = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                        1 << 16, FileOptions.RandomAccess);
                InitWritable();
            }
        }
        catch
        {
            if (st != null) st.Dispose();
            baseDisk.Dispose();
            throw;
        }
    }

    void InitWritable()
    {
        if (st.Length == 0)
        {
            OverlayFile.WriteHeader(st);
            idx = new Dictionary<long, long>();
            end = 16;
            return;
        }
        idx = OverlayFile.Scan(st, out end);
        if (st.Length != end) st.SetLength(end);          // drop a torn final record
    }

    public override long Length { get { return b.Length; } }
    public override int SectorSize { get { return b.SectorSize; } }
    public override bool IsCdrom { get { return b.IsCdrom; } }
    public override bool ReadOnly { get { return frozen; } }
    public bool Persistent { get { return persistent; } }

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        while (count > 0)
        {
            long ci = offset / CH;
            int io = (int)(offset % CH);
            int n = Math.Min(CH - io, count);
            byte[] rc;
            long p;
            if (ram.TryGetValue(ci, out rc))
            {
                Buffer.BlockCopy(rc, io, buf, pos, n);
            }
            else if (idx.TryGetValue(ci, out p))
            {
                IO.ReadFully(st, p + io, buf, pos, n);
            }
            else
            {
                // merge a run of chunks that are not in the overlay into one base read
                long next = ci + 1;
                int remaining = count - n;
                while (remaining > 0 && !ram.ContainsKey(next) && !idx.ContainsKey(next))
                {
                    int m = Math.Min(CH, remaining);
                    n += m; remaining -= m; next++;
                }
                IO.ReadDisk(b, offset, buf, pos, n);
            }
            offset += n; pos += n; count -= n;
        }
    }

    public override void Write(long offset, byte[] buf, int pos, int count)
    {
        if (frozen) throw new IOException("This layer is a read-only snapshot");
        while (count > 0)
        {
            long ci = offset / CH;
            int io = (int)(offset % CH);
            int n = Math.Min(CH - io, count);
            byte[] rc;
            long p;
            if (ram.TryGetValue(ci, out rc))
            {
                Buffer.BlockCopy(buf, pos, rc, io, n);
            }
            else if (ramLimit > 0 && ramUsed + CH <= ramLimit)
            {
                var c = new byte[CH];
                if (idx.TryGetValue(ci, out p)) IO.ReadFully(st, p, c, 0, CH);
                else if (n < CH) IO.ReadDisk(b, ci * CH, c, 0, CH);
                Buffer.BlockCopy(buf, pos, c, io, n);
                ram[ci] = c;
                ramUsed += CH;
            }
            else if (idx.TryGetValue(ci, out p))
            {
                st.Position = p + io;
                st.Write(buf, pos, n);
            }
            else
            {
                var c = new byte[CH];
                if (n < CH) IO.ReadDisk(b, ci * CH, c, 0, CH);
                Buffer.BlockCopy(buf, pos, c, io, n);
                Append(ci, c);
            }
            offset += n; pos += n; count -= n;
        }
        if (persistent && ram.Count > 0 && (DateTime.UtcNow - lastFlush).TotalSeconds >= 10) Flush();
    }

    void Append(long ci, byte[] data)
    {
        st.Position = end;
        st.Write(BitConverter.GetBytes(ci), 0, 8);
        st.Write(data, 0, CH);
        idx[ci] = end + 8;
        end += 8 + CH;
    }

    void FlushRam()
    {
        foreach (var kv in ram)
        {
            long p;
            if (idx.TryGetValue(kv.Key, out p)) { st.Position = p; st.Write(kv.Value, 0, CH); }
            else Append(kv.Key, kv.Value);
        }
        ram.Clear();
        ramUsed = 0;
    }

    public override void Flush()
    {
        if (!persistent) return;
        FlushRam();
        st.Flush();
        lastFlush = DateTime.UtcNow;
    }

    public override void Dispose()
    {
        try { if (persistent) { FlushRam(); st.Flush(); } }
        catch { }
        finally
        {
            ram.Clear();
            st.Dispose();
            b.Dispose();
        }
    }
}

/// <summary>Overlay file format helpers.</summary>
static class OverlayFile
{
    public static void WriteHeader(Stream s)
    {
        var hdr = new byte[16];
        Buffer.BlockCopy(OverlayDisk.Magic, 0, hdr, 0, 8);
        BitConverter.GetBytes(OverlayDisk.CH).CopyTo(hdr, 8);
        s.Position = 0;
        s.Write(hdr, 0, 16);
    }

    /// <summary>Reads the chunk index of an overlay file (validates the header). end = end of the last complete record.</summary>
    public static Dictionary<long, long> Scan(FileStream st, out long end)
    {
        var h = IO.ReadBytes(st, 0, 16);
        for (int i = 0; i < 8; i++)
            if (h[i] != OverlayDisk.Magic[i]) throw new IOException("Not a CsIscsi overlay/snapshot file: " + st.Name);
        if (BitConverter.ToInt32(h, 8) != OverlayDisk.CH) throw new IOException("Overlay chunk size mismatch");
        var d = new Dictionary<long, long>();
        long pos = 16, len = st.Length;
        var tmp = new byte[8];
        while (pos + 8 + OverlayDisk.CH <= len)
        {
            IO.ReadFully(st, pos, tmp, 0, 8);
            d[BitConverter.ToInt64(tmp, 0)] = pos + 8;
            pos += 8 + OverlayDisk.CH;
        }
        end = pos;
        return d;
    }

    /// <summary>Copies every chunk of the older layer into the newer one unless the newer layer already has it.</summary>
    public static void MergeInto(string olderPath, string newerPath)
    {
        Dictionary<long, long> olderIdx;
        long e1;
        using (var f = new FileStream(olderPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            olderIdx = Scan(f, out e1);

        using (var older = new FileStream(olderPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess))
        using (var newer = new FileStream(newerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.RandomAccess))
        {
            Dictionary<long, long> newerIdx;
            long end;
            if (newer.Length == 0) { WriteHeader(newer); newerIdx = new Dictionary<long, long>(); end = 16; }
            else
            {
                newerIdx = Scan(newer, out end);
                if (newer.Length != end) newer.SetLength(end);
            }
            var buf = new byte[OverlayDisk.CH];
            foreach (var kv in olderIdx)
            {
                if (newerIdx.ContainsKey(kv.Key)) continue;
                IO.ReadFully(older, kv.Value, buf, 0, OverlayDisk.CH);
                newer.Position = end;
                newer.Write(BitConverter.GetBytes(kv.Key), 0, 8);
                newer.Write(buf, 0, OverlayDisk.CH);
                end += 8 + OverlayDisk.CH;
            }
            newer.Flush(true);
        }
        OverlayIndex.Forget(newerPath);
    }
}

/// <summary>
/// Chunk indexes of frozen (snapshot) layers. Parsed once, shared by all sessions, and saved next to the
/// layer as "&lt;file&gt;.idx" so the next server start does not have to scan the whole file again.
/// </summary>
static class OverlayIndex
{
    static readonly Dictionary<string, Dictionary<long, long>> cache = new Dictionary<string, Dictionary<long, long>>();
    static readonly object gate = new object();

    public static Dictionary<long, long> Get(string path)
    {
        var fi = new FileInfo(path);
        string key = path.ToLowerInvariant() + "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
        lock (gate)
        {
            Dictionary<long, long> d;
            if (cache.TryGetValue(key, out d)) return d;
            d = LoadSidecar(path, fi.Length);
            if (d == null)
            {
                long e;
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    d = OverlayFile.Scan(f, out e);
                SaveSidecar(path, fi.Length, d);
            }
            cache[key] = d;
            return d;
        }
    }

    /// <summary>Forgets cached data for a layer (call after it was changed or deleted).</summary>
    public static void Forget(string path)
    {
        string prefix = path.ToLowerInvariant() + "|";
        lock (gate)
        {
            foreach (var k in cache.Keys.Where(x => x.StartsWith(prefix)).ToList()) cache.Remove(k);
        }
        try { File.Delete(path + ".idx"); } catch { }
    }

    static Dictionary<long, long> LoadSidecar(string path, long overlayLen)
    {
        try
        {
            string side = path + ".idx";
            if (!File.Exists(side)) return null;
            using (var f = new FileStream(side, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (var r = new BinaryReader(f))
            {
                if (Encoding.ASCII.GetString(r.ReadBytes(8)) != "CSIDX001") return null;
                if (r.ReadInt64() != overlayLen) return null;
                int n = r.ReadInt32();
                var d = new Dictionary<long, long>(n);
                for (int i = 0; i < n; i++) { long k = r.ReadInt64(); d[k] = r.ReadInt64(); }
                return d;
            }
        }
        catch { return null; }
    }

    static void SaveSidecar(string path, long overlayLen, Dictionary<long, long> d)
    {
        try
        {
            using (var f = new FileStream(path + ".idx", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            using (var w = new BinaryWriter(f))
            {
                w.Write(Encoding.ASCII.GetBytes("CSIDX001"));
                w.Write(overlayLen);
                w.Write(d.Count);
                foreach (var kv in d) { w.Write(kv.Key); w.Write(kv.Value); }
            }
        }
        catch { }
    }
}

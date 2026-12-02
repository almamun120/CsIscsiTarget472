using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace CsIscsi;

/// <summary>
/// VMware VMDK: monolithic sparse, stream-optimized (compressed), split sparse, flat/descriptor files, ZERO extents,
/// and parent (delta) disks. Read-only; use an overlay for writes.
/// </summary>
public sealed class VmdkDisk : DiskBase
{
    abstract class Extent : IDisposable
    {
        public long Start, Length;
        public abstract void Read(long off, byte[] buf, int pos, int n, Action<long, int, int> unalloc);
        public virtual void Dispose() { }
    }

    sealed class ZeroExtent : Extent
    {
        public override void Read(long off, byte[] buf, int pos, int n, Action<long, int, int> un) => Array.Clear(buf, pos, n);
    }

    sealed class FlatExtent : Extent
    {
        readonly FileStream fs; readonly long fileOff;
        public FlatExtent(string path, long fileOff)
        {
            this.fileOff = fileOff;
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        }
        public override void Read(long off, byte[] buf, int pos, int n, Action<long, int, int> un)
            => IO.ReadFully(fs, fileOff + off, buf, pos, n);
        public override void Dispose() => fs.Dispose();
    }

    sealed class SparseExtent : Extent
    {
        readonly FileStream fs;
        readonly long grainBytes;
        readonly int gtes;
        readonly uint[] gd;
        readonly bool compressed;
        readonly Dictionary<int, uint[]> gtCache = new();
        long lastGrain = -1;
        byte[] lastData;
        public long DescOffset, DescSize;

        public SparseExtent(string path)
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
            try
            {
                var h = IO.ReadBytes(fs, 0, 512);
                if (!IO.HasAscii(h, 0, "KDMV")) throw new IOException("Not a sparse VMDK extent: " + path);
                uint version = IO.LE32(h, 4);
                if (version > 3) throw new NotSupportedException("Unsupported VMDK version " + version);
                ulong gdOff = IO.LE64(h, 56);
                if (gdOff == ulong.MaxValue)   // stream-optimized: real header is in the footer
                {
                    h = IO.ReadBytes(fs, fs.Length - 1024, 512);
                    if (!IO.HasAscii(h, 0, "KDMV")) throw new IOException("VMDK footer not found");
                    gdOff = IO.LE64(h, 56);
                }
                DescOffset = (long)IO.LE64(h, 28);
                DescSize = (long)IO.LE64(h, 36);
                long capacity = (long)IO.LE64(h, 12);
                grainBytes = (long)IO.LE64(h, 20) * 512;
                gtes = (int)IO.LE32(h, 44);
                compressed = IO.LE16(h, 77) == 1;
                if (IO.LE16(h, 77) > 1) throw new NotSupportedException("Unsupported VMDK compression");
                if (grainBytes <= 0 || gtes <= 0) throw new IOException("Bad VMDK header");
                Length = capacity * 512;
                long gtCoverage = grainBytes * gtes;
                int gdCount = (int)((Length + gtCoverage - 1) / gtCoverage);
                var raw = IO.ReadBytes(fs, (long)gdOff * 512, gdCount * 4);
                gd = new uint[gdCount];
                for (int i = 0; i < gdCount; i++) gd[i] = IO.LE32(raw, i * 4);
            }
            catch { fs.Dispose(); throw; }
        }

        public string ReadEmbeddedDescriptor()
        {
            if (DescOffset == 0 || DescSize == 0 || DescSize > 1 << 20) return null;
            var b = IO.ReadBytes(fs, DescOffset * 512, (int)(DescSize * 512));
            return Encoding.UTF8.GetString(b).TrimEnd('\0');
        }

        uint[] GetGt(int gi)
        {
            if (gtCache.TryGetValue(gi, out var t)) return t;
            var raw = IO.ReadBytes(fs, (long)gd[gi] * 512, gtes * 4);
            t = new uint[gtes];
            for (int i = 0; i < gtes; i++) t[i] = IO.LE32(raw, i * 4);
            if (gtCache.Count > 256) gtCache.Clear();
            gtCache[gi] = t;
            return t;
        }

        byte[] ReadCompressedGrain(long g, uint sector)
        {
            if (lastGrain == g) return lastData;
            var m = IO.ReadBytes(fs, (long)sector * 512, 12);
            int size = (int)IO.LE32(m, 8);
            if (size <= 0 || size > grainBytes * 2) throw new IOException("Bad compressed grain");
            var comp = IO.ReadBytes(fs, (long)sector * 512 + 12, size);
            var outb = new byte[grainBytes];
            if (comp.Length < 3) throw new IOException("Bad compressed grain");
            using (var z = new DeflateStream(new MemoryStream(comp, 2, comp.Length - 2), CompressionMode.Decompress))
            {
                int got = 0;
                while (got < outb.Length)
                {
                    int r = z.Read(outb, got, outb.Length - got);
                    if (r <= 0) break;
                    got += r;
                }
            }
            lastGrain = g; lastData = outb;
            return outb;
        }

        public override void Read(long off, byte[] buf, int pos, int n, Action<long, int, int> unalloc)
        {
            while (n > 0)
            {
                long g = off / grainBytes;
                int io = (int)(off % grainBytes);
                int m = (int)Math.Min((long)n, grainBytes - io);
                long gi = g / gtes;
                uint gde = gi < gd.Length ? gd[gi] : 0;
                uint gte = 0;
                if (gde > 1) gte = GetGt((int)gi)[g % gtes];

                if (gte == 0) unalloc(off, pos, m);
                else if (gte == 1) Array.Clear(buf, pos, m);
                else if (!compressed) IO.ReadFully(fs, (long)gte * 512 + io, buf, pos, m);
                else Buffer.BlockCopy(ReadCompressedGrain(g, gte), io, buf, pos, m);

                off += m; pos += m; n -= m;
            }
        }

        public override void Dispose() => fs.Dispose();
    }

    readonly List<Extent> ext = new();
    IDisk parent;
    long total;

    public VmdkDisk(string path, bool readOnly, int depth)
    {
        try { Init(path, depth); }
        catch { Dispose(); throw; }
    }

    void Init(string path, int depth)
    {
        string desc;
        byte[] head;
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            head = IO.ReadBytes(f, 0, 4);

        if (IO.HasAscii(head, 0, "KDMV"))
        {
            var se = new SparseExtent(path);
            ext.Add(se);
            desc = se.ReadEmbeddedDescriptor();
        }
        else
        {
            desc = File.ReadAllText(path);
            var rx = new Regex(@"^\s*(RW|RDONLY|NOACCESS)\s+(\d+)\s+(\w+)(?:\s+""([^""]*)"")?(?:\s+(\d+))?", RegexOptions.Multiline);
            foreach (Match m in rx.Matches(desc))
            {
                long bytes = long.Parse(m.Groups[2].Value) * 512;
                string type = m.Groups[3].Value.ToUpperInvariant();
                string file = m.Groups[4].Value;
                long foff = m.Groups[5].Success ? long.Parse(m.Groups[5].Value) * 512 : 0;
                Extent e;
                if (type == "ZERO") e = new ZeroExtent();
                else
                {
                    string full = IO.ResolveSibling(path, file);
                    if (full == null || !File.Exists(full)) throw new FileNotFoundException("VMDK extent not found: " + file);
                    if (type == "FLAT" || type == "VMFS") e = new FlatExtent(full, foff);
                    else if (type == "SPARSE" || type == "VMFSSPARSE") e = new SparseExtent(full);
                    else throw new NotSupportedException("VMDK extent type " + type + " is not supported");
                }
                e.Length = bytes;
                ext.Add(e);
            }
            if (ext.Count == 0) throw new IOException("No extents in VMDK descriptor");
        }

        long pos = 0;
        foreach (var e in ext) { e.Start = pos; pos += e.Length; }
        total = pos;

        if (desc != null)
        {
            var cid = Regex.Match(desc, @"parentCID\s*=\s*(\w+)");
            var hint = Regex.Match(desc, @"parentFileNameHint\s*=\s*""([^""]*)""");
            if (hint.Success && !(cid.Success && cid.Groups[1].Value.Equals("ffffffff", StringComparison.OrdinalIgnoreCase)))
            {
                string pp = IO.ResolveSibling(path, hint.Groups[1].Value);
                if (pp == null || !File.Exists(pp)) throw new FileNotFoundException("Parent VMDK not found: " + hint.Groups[1].Value);
                parent = DiskFactory.OpenBase(pp, true, depth + 1);
            }
        }
    }

    public override long Length => total / 512 * 512;

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        while (count > 0)
        {
            Extent e = null;
            foreach (var x in ext) if (offset >= x.Start && offset < x.Start + x.Length) { e = x; break; }
            if (e == null) { Array.Clear(buf, pos, count); return; }
            int n = (int)Math.Min((long)count, e.Start + e.Length - offset);
            var ee = e;
            e.Read(offset - e.Start, buf, pos, n, (eo, p, k) =>
            {
                if (parent != null) IO.ReadDisk(parent, ee.Start + eo, buf, p, k);
                else Array.Clear(buf, p, k);
            });
            offset += n; pos += n; count -= n;
        }
    }

    public override void Dispose()
    {
        foreach (var e in ext) e.Dispose();
        parent?.Dispose();
    }
}

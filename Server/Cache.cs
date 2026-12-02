using System.Text;

namespace CsIscsi;

/// <summary>
/// Optional RAM read cache shared by all sessions. Many diskless PCs read the same boot blocks,
/// so after the first PC has booted the others are served from memory instead of the disk.
/// Only used for images that cannot change while clients are connected (Read-only / Discard / Persistent modes).
/// </summary>
public sealed class ReadCache
{
    public static readonly ReadCache Instance = new ReadCache();
    public const int Chunk = 64 * 1024;

    sealed class Item
    {
        public byte[] Data;
        public LinkedListNode<long> Node;
    }

    readonly object gate = new object();
    readonly Dictionary<long, Item> map = new Dictionary<long, Item>();
    readonly LinkedList<long> lru = new LinkedList<long>();
    readonly Dictionary<string, int> ids = new Dictionary<string, int>();
    long maxBytes, usedBytes, hits, misses;

    public bool Enabled { get { return maxBytes > 0; } }

    /// <summary>Sets the size limit in MB (0 = off). Shrinking evicts the oldest blocks.</summary>
    public void Configure(long megabytes)
    {
        lock (gate)
        {
            maxBytes = Math.Max(0, megabytes) * 1048576L;
            if (maxBytes == 0) { map.Clear(); lru.Clear(); usedBytes = 0; }
            else Trim();
        }
    }

    public int IdFor(string key)
    {
        lock (gate)
        {
            int id;
            if (!ids.TryGetValue(key, out id)) { id = ids.Count + 1; ids[key] = id; }
            return id;
        }
    }

    static long K(int disk, long chunk) { return ((long)disk << 40) | chunk; }

    public byte[] Get(int disk, long chunk)
    {
        lock (gate)
        {
            Item it;
            if (map.TryGetValue(K(disk, chunk), out it))
            {
                lru.Remove(it.Node);
                lru.AddFirst(it.Node);
                hits++;
                return it.Data;
            }
            misses++;
            return null;
        }
    }

    public void Put(int disk, long chunk, byte[] data)
    {
        lock (gate)
        {
            if (maxBytes == 0) return;
            long k = K(disk, chunk);
            if (map.ContainsKey(k)) return;
            var it = new Item { Data = data, Node = lru.AddFirst(k) };
            map[k] = it;
            usedBytes += data.Length;
            Trim();
        }
    }

    void Trim()
    {
        while (usedBytes > maxBytes && lru.Last != null)
        {
            long k = lru.Last.Value;
            lru.RemoveLast();
            Item it = map[k];
            usedBytes -= it.Data.Length;
            map.Remove(k);
        }
    }

    public string Describe()
    {
        lock (gate)
        {
            if (maxBytes == 0) return "off";
            long total = hits + misses;
            string rate = total == 0 ? "-" : (hits * 100 / total) + "% hits";
            return (usedBytes >> 20) + "/" + (maxBytes >> 20) + " MB, " + rate;
        }
    }
}

/// <summary>Read-only wrapper that serves reads through the shared <see cref="ReadCache"/> in 64 KB blocks.</summary>
sealed class CachedDisk : DiskBase
{
    readonly IDisk inner;
    readonly ReadCache cache;
    readonly int id;

    public CachedDisk(IDisk inner, ReadCache cache, string key)
    {
        this.inner = inner;
        this.cache = cache;
        id = cache.IdFor(key);
    }

    public override long Length { get { return inner.Length; } }
    public override int SectorSize { get { return inner.SectorSize; } }
    public override bool IsCdrom { get { return inner.IsCdrom; } }
    public override bool ReadOnly { get { return true; } }

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        // very large sequential reads would only flush the cache
        if (!cache.Enabled || count > 1048576) { IO.ReadDisk(inner, offset, buf, pos, count); return; }

        while (count > 0)
        {
            long chunk = offset / ReadCache.Chunk;
            int io = (int)(offset % ReadCache.Chunk);
            int n = Math.Min(ReadCache.Chunk - io, count);

            byte[] data = cache.Get(id, chunk);
            if (data == null)
            {
                long start = chunk * ReadCache.Chunk;
                int len = (int)Math.Min((long)ReadCache.Chunk, Math.Max(0L, inner.Length - start));
                data = new byte[ReadCache.Chunk];
                if (len > 0) inner.Read(start, data, 0, len);
                cache.Put(id, chunk, data);
            }
            Buffer.BlockCopy(data, io, buf, pos, n);
            offset += n; pos += n; count -= n;
        }
    }

    public override void Dispose() { inner.Dispose(); }
}

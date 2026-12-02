using System.Text;

namespace CsIscsi;

/// <summary>A block device that the iSCSI server can expose as a LUN.</summary>
public interface IDisk : IDisposable
{
    long Length { get; }          // bytes, multiple of SectorSize
    int SectorSize { get; }       // logical block size
    bool ReadOnly { get; }
    bool IsCdrom { get; }
    /// <summary>Reads count bytes; unallocated areas are returned as zeros.</summary>
    void Read(long offset, byte[] buf, int pos, int count);
    void Write(long offset, byte[] buf, int pos, int count);
    void Flush();
}

public abstract class DiskBase : IDisk
{
    public abstract long Length { get; }
    public virtual int SectorSize => 512;
    public virtual bool ReadOnly => true;
    public virtual bool IsCdrom => false;
    public abstract void Read(long offset, byte[] buf, int pos, int count);
    public virtual void Write(long offset, byte[] buf, int pos, int count)
        => throw new NotSupportedException("This image format is read-only. Use a Discard or Persistent overlay to allow writes.");
    public virtual void Flush() { }
    public virtual void Dispose() { }
}

/// <summary>Small helpers for stream / byte-order handling.</summary>
public static class IO
{
    public static void ReadFully(Stream s, long offset, byte[] buf, int pos, int count)
    {
        s.Position = offset;
        int got = 0;
        while (got < count)
        {
            int r = s.Read(buf, pos + got, count - got);
            if (r <= 0) break;
            got += r;
        }
        if (got < count) Array.Clear(buf, pos + got, count - got);
    }

    public static byte[] ReadBytes(Stream s, long offset, int count)
    {
        var b = new byte[count];
        ReadFully(s, offset, b, 0, count);
        return b;
    }

    /// <summary>Reads from a disk, zero-filling anything beyond its end.</summary>
    public static void ReadDisk(IDisk d, long off, byte[] buf, int pos, int count)
    {
        long avail = Math.Max(0, Math.Min((long)count, d.Length - off));
        if (avail > 0) d.Read(off, buf, pos, (int)avail);
        if (avail < count) Array.Clear(buf, pos + (int)avail, count - (int)avail);
    }

    public static uint BE32(byte[] b, int o) => (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]);
    public static ulong BE64(byte[] b, int o) => ((ulong)BE32(b, o) << 32) | BE32(b, o + 4);
    public static ushort BE16(byte[] b, int o) => (ushort)(b[o] << 8 | b[o + 1]);
    public static void PutBE32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
    public static void PutBE64(byte[] b, int o, ulong v) { PutBE32(b, o, (uint)(v >> 32)); PutBE32(b, o + 4, (uint)v); }
    public static uint LE32(byte[] b, int o) => BitConverter.ToUInt32(b, o);
    public static ulong LE64(byte[] b, int o) => BitConverter.ToUInt64(b, o);
    public static ushort LE16(byte[] b, int o) => BitConverter.ToUInt16(b, o);

    public static bool HasAscii(byte[] b, int o, string s)
    {
        if (o + s.Length > b.Length) return false;
        for (int i = 0; i < s.Length; i++) if (b[o + i] != (byte)s[i]) return false;
        return true;
    }

    /// <summary>Resolves a (possibly relative) parent/backing path against the child image's folder.</summary>
    public static string ResolveSibling(string childPath, string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        name = name.Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(name)) return name;
        var dir = Path.GetDirectoryName(Path.GetFullPath(childPath)) ?? "";
        return Path.Combine(dir, name);
    }
}

using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CsIscsi;

/// <summary>Raw image file (.img/.raw/.bin/.dd) or ISO (exposed as CD-ROM with 2048-byte blocks).</summary>
public sealed class RawDisk : DiskBase
{
    readonly FileStream fs;
    readonly bool ro, cd;

    public RawDisk(string path, bool readOnly, bool cdrom = false)
    {
        cd = cdrom;
        ro = readOnly || cdrom;
        fs = new FileStream(path, FileMode.Open, ro ? FileAccess.Read : FileAccess.ReadWrite,
            FileShare.ReadWrite, 1, FileOptions.RandomAccess);
    }

    public override long Length => fs.Length / SectorSize * SectorSize;
    public override int SectorSize => cd ? 2048 : 512;
    public override bool ReadOnly => ro;
    public override bool IsCdrom => cd;

    public override void Read(long offset, byte[] buf, int pos, int count) => IO.ReadFully(fs, offset, buf, pos, count);

    public override void Write(long offset, byte[] buf, int pos, int count)
    {
        if (ro) throw new IOException("read-only");
        fs.Position = offset;
        fs.Write(buf, pos, count);
    }

    public override void Flush() { if (!ro) fs.Flush(true); }
    public override void Dispose() => fs.Dispose();
}

public sealed class PhysInfo
{
    public int Index { get; private set; }
    public long Size { get; private set; }
    public int SectorSize { get; private set; }
    public string Model { get; private set; }
    public PhysInfo(int index, long size, int sectorSize, string model)
    { Index = index; Size = size; SectorSize = sectorSize; Model = model; }

    public string Path => @"\\.\PhysicalDrive" + Index;
    public override string ToString() => $"PhysicalDrive{Index}  -  {Size / 1073741824.0:F1} GB  -  {Model}";
}

/// <summary>Physical disk (\\.\PhysicalDriveN) or volume (\\.\C:). Needs Administrator rights.</summary>
public sealed class PhysicalDisk : DiskBase
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inB, int inN, IntPtr outB, int outN, out int ret, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFilePointerEx(SafeFileHandle h, long dist, IntPtr newPos, uint method);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool ReadFile(SafeFileHandle h, byte[] b, int n, out int read, IntPtr ov);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteFile(SafeFileHandle h, byte[] b, int n, out int written, IntPtr ov);

    readonly SafeFileHandle h;
    readonly bool ro;
    readonly long length;
    readonly int ss;

    public static bool IsPhysicalPath(string p)
    {
        if (string.IsNullOrWhiteSpace(p)) return false;
        p = p.Trim();
        return p.StartsWith(@"\\.\") || p.StartsWith("PhysicalDrive", StringComparison.OrdinalIgnoreCase);
    }

    static string Normalize(string p)
    {
        p = p.Trim();
        return p.StartsWith(@"\\.\") ? p : @"\\.\" + p;
    }

    public PhysicalDisk(string path, bool readOnly)
    {
        ro = readOnly;
        uint access = 0x80000000u | (readOnly ? 0u : 0x40000000u);
        h = CreateFileW(Normalize(path), access, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (h.IsInvalid)
            throw new IOException("Cannot open " + path + ": " + new Win32Exception(Marshal.GetLastWin32Error()).Message +
                                  " (run as Administrator; for writing the disk must be Offline)");
        length = QueryLength(h);
        ss = QuerySector(h);
        if (length <= 0) { h.Dispose(); throw new IOException("Cannot determine size of " + path); }
        length = length / ss * ss;
    }

    static long QueryLength(SafeFileHandle h)
    {
        IntPtr o = Marshal.AllocHGlobal(8);
        try
        {
            if (!DeviceIoControl(h, 0x7405C, IntPtr.Zero, 0, o, 8, out _, IntPtr.Zero)) return -1;
            return Marshal.ReadInt64(o);
        }
        finally { Marshal.FreeHGlobal(o); }
    }

    static int QuerySector(SafeFileHandle h)
    {
        IntPtr o = Marshal.AllocHGlobal(64);
        try
        {
            if (!DeviceIoControl(h, 0x70000, IntPtr.Zero, 0, o, 64, out _, IntPtr.Zero)) return 512;
            int s = Marshal.ReadInt32(o, 20);
            return s >= 512 ? s : 512;
        }
        finally { Marshal.FreeHGlobal(o); }
    }

    static string QueryModel(SafeFileHandle h)
    {
        IntPtr inb = Marshal.AllocHGlobal(12), outb = Marshal.AllocHGlobal(1024);
        try
        {
            for (int i = 0; i < 12; i++) Marshal.WriteByte(inb, i, 0);
            if (!DeviceIoControl(h, 0x2D1400, inb, 12, outb, 1024, out _, IntPtr.Zero)) return "";
            int vo = Marshal.ReadInt32(outb, 12), po = Marshal.ReadInt32(outb, 16);
            string v = vo > 0 ? (Marshal.PtrToStringAnsi(outb + vo) ?? "").Trim() : "";
            string p = po > 0 ? (Marshal.PtrToStringAnsi(outb + po) ?? "").Trim() : "";
            return (v + " " + p).Trim();
        }
        finally { Marshal.FreeHGlobal(inb); Marshal.FreeHGlobal(outb); }
    }

    public static List<PhysInfo> Enumerate()
    {
        var list = new List<PhysInfo>();
        for (int i = 0; i < 32; i++)
        {
            using var hh = CreateFileW(@"\\.\PhysicalDrive" + i, 0x80000000u, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (hh.IsInvalid) continue;
            long len = QueryLength(hh);
            if (len <= 0) continue;
            list.Add(new PhysInfo(i, len, QuerySector(hh), QueryModel(hh)));
        }
        return list;
    }

    public override long Length => length;
    public override int SectorSize => ss;
    public override bool ReadOnly => ro;

    void Seek(long pos)
    {
        if (!SetFilePointerEx(h, pos, IntPtr.Zero, 0)) throw new IOException("seek failed");
    }

    void ReadRaw(long a0, byte[] tmp, int n)
    {
        Seek(a0);
        if (!ReadFile(h, tmp, n, out int got, IntPtr.Zero) || got != n)
            throw new IOException("read failed at " + a0);
    }

    public override void Read(long offset, byte[] buf, int pos, int count)
    {
        int avail = (int)Math.Max(0, Math.Min((long)count, length - offset));
        if (avail > 0)
        {
            long a0 = offset / ss * ss;
            long a1 = (offset + avail + ss - 1) / ss * ss;
            int n = (int)(a1 - a0);
            bool direct = a0 == offset && n == avail && pos == 0;
            var tmp = direct ? buf : new byte[n];
            ReadRaw(a0, tmp, n);
            if (!direct) Buffer.BlockCopy(tmp, (int)(offset - a0), buf, pos, avail);
        }
        if (avail < count) Array.Clear(buf, pos + avail, count - avail);
    }

    public override void Write(long offset, byte[] buf, int pos, int count)
    {
        if (ro) throw new IOException("read-only");
        if (offset + count > length) throw new IOException("write beyond end of disk");
        long a0 = offset / ss * ss;
        long a1 = (offset + count + ss - 1) / ss * ss;
        int n = (int)(a1 - a0);
        bool aligned = a0 == offset && n == count;
        byte[] tmp;
        if (aligned && pos == 0) tmp = buf;
        else
        {
            tmp = new byte[n];
            if (!aligned) ReadRaw(a0, tmp, n);
            Buffer.BlockCopy(buf, pos, tmp, (int)(offset - a0), count);
        }
        Seek(a0);
        if (!WriteFile(h, tmp, n, out int w, IntPtr.Zero) || w != n)
            throw new IOException("write failed at " + offset + ": " + new Win32Exception(Marshal.GetLastWin32Error()).Message);
    }

    public override void Dispose() => h.Dispose();
}

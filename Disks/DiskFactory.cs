using System.Text;

namespace CsIscsi;

public static class DiskFactory
{
    /// <summary>Opens a disk image / physical drive and detects its format from the content (falls back to the extension).</summary>
    public static IDisk OpenBase(string path, bool readOnly, int depth = 0)
    {
        if (depth > 16) throw new IOException("Parent/backing chain is too deep (loop?)");
        if (PhysicalDisk.IsPhysicalPath(path)) return new PhysicalDisk(path, readOnly);
        if (!File.Exists(path)) throw new FileNotFoundException("Image not found: " + path);

        byte[] head;
        long len;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            len = fs.Length;
            head = IO.ReadBytes(fs, 0, 512);
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();

        if (IO.HasAscii(head, 0, "vhdxfile")) return new VhdxDisk(path, readOnly, depth);
        if (head[0] == 'Q' && head[1] == 'F' && head[2] == 'I' && head[3] == 0xFB) return new Qcow2Disk(path, readOnly, depth);
        if (IO.HasAscii(head, 0, "KDMV") || IO.HasAscii(head, 0, "# Disk DescriptorFile")) return new VmdkDisk(path, readOnly, depth);
        if (IO.LE32(head, 64) == 0xBEDA107F) return new VdiDisk(path, readOnly, depth);
        if (IO.HasAscii(head, 0, "conectix")) return new VhdDisk(path, readOnly, depth);
        if (len >= 512 && ext == ".vhd")
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var foot = IO.ReadBytes(fs, len - 512, 512);
            if (IO.HasAscii(foot, 0, "conectix")) return new VhdDisk(path, readOnly, depth);
        }
        else if (len >= 512)
        {
            // fixed VHD without extension hint
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var foot = IO.ReadBytes(fs, len - 512, 512);
            if (IO.HasAscii(foot, 0, "conectix") && IO.BE32(foot, 60) == 2) return new VhdDisk(path, readOnly, depth);
        }

        if (ext == ".iso") return new RawDisk(path, true, true);
        return new RawDisk(path, readOnly);
    }

    /// <summary>Optional message sink (set by the server) for notices such as "VHDX log replayed".</summary>
    public static Action<string> Notice;

    static string CacheKey(string path)
    {
        if (PhysicalDisk.IsPhysicalPath(path) || !File.Exists(path)) return path.ToLowerInvariant();
        var fi = new FileInfo(path);
        return path.ToLowerInvariant() + "|" + fi.LastWriteTimeUtc.Ticks + "|" + fi.Length;
    }

    /// <summary>
    /// Opens a LUN according to its write mode.
    /// Layers (bottom to top): base image, frozen snapshot layers, optional RAM read cache,
    /// then the writable overlay (Discard = temporary, Persistent = file) with an optional RAM buffer.
    /// </summary>
    public static IDisk Open(LunConfig lun, ServerConfig cfg)
    {
        bool direct = lun.Mode == WriteMode.ReadWrite;
        var d = OpenBase(lun.Path, !direct);
        if (direct)
        {
            if (d.ReadOnly && !d.IsCdrom)
            {
                d.Dispose();
                throw new NotSupportedException("This image format cannot be written directly. Choose 'Discard' or 'Persistent overlay'.");
            }
            return d;
        }

        try
        {
            var key = new StringBuilder(CacheKey(lun.Path));
            if (lun.Snapshots != null)
            {
                foreach (var s in lun.Snapshots)
                {
                    if (!File.Exists(s.File)) throw new FileNotFoundException("Snapshot file is missing: " + s.File);
                    d = new OverlayDisk(d, s.File, true, 0);
                    key.Append('|').Append(CacheKey(s.File));
                }
            }
            if (cfg != null && cfg.ReadCacheEnabled && ReadCache.Instance.Enabled)
                d = new CachedDisk(d, ReadCache.Instance, key.ToString());

            long ram = Math.Max(0, lun.RamMB) * 1048576L;
            switch (lun.Mode)
            {
                case WriteMode.ReadOnly:
                    return d;
                case WriteMode.Discard:
                    return new OverlayDisk(d, null, false, ram);
                case WriteMode.Persistent:
                    if (string.IsNullOrWhiteSpace(lun.OverlayPath))
                        throw new InvalidOperationException("Persistent mode needs an overlay file path.");
                    return new OverlayDisk(d, lun.OverlayPath, false, ram);
                default:
                    return d;
            }
        }
        catch
        {
            d.Dispose();
            throw;
        }
    }

    public static string Describe(IDisk d)
    {
        string kind = d.GetType().Name.Replace("Disk", "");
        return $"{kind}, {d.Length / 1048576.0:F0} MB, {d.SectorSize}-byte sectors{(d.IsCdrom ? ", CD-ROM" : "")}{(d.ReadOnly ? ", read-only" : "")}";
    }
}

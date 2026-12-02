using System.Text;

namespace CsIscsi;

/// <summary>
/// Snapshot / rollback for LUNs in "Persistent overlay" mode.
/// Layers: base image, then frozen snapshot files (oldest first), then the current overlay file.
/// </summary>
public static class SnapshotManager
{
    static string Sidecar(string f) { return f + ".idx"; }

    static void TryDelete(string f)
    {
        try { if (File.Exists(f)) File.Delete(f); } catch { }
    }

    static string Clean(string name)
    {
        var sb = new StringBuilder();
        foreach (char c in name)
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        var s = sb.ToString();
        return s.Length > 40 ? s.Substring(0, 40) : s;
    }

    /// <summary>Freezes the current overlay as a new snapshot; a fresh empty overlay starts afterwards.</summary>
    public static void Create(LunConfig lun, string name)
    {
        if (lun.Mode != WriteMode.Persistent || string.IsNullOrWhiteSpace(lun.OverlayPath))
            throw new InvalidOperationException("Snapshots need 'Persistent overlay' mode.");
        if (!File.Exists(lun.OverlayPath) || new FileInfo(lun.OverlayPath).Length <= 16)
            throw new InvalidOperationException("There are no changes since the last snapshot.");
        if (lun.Snapshots == null) lun.Snapshots = new List<SnapshotInfo>();

        var now = DateTime.Now;
        string file = lun.OverlayPath + "." + now.ToString("yyyyMMdd-HHmmss") + "." + Clean(name) + ".snap";
        if (File.Exists(file)) throw new IOException("Snapshot file already exists: " + file);
        File.Move(lun.OverlayPath, file);
        TryDelete(Sidecar(lun.OverlayPath));
        OverlayIndex.Forget(lun.OverlayPath);
        lun.Snapshots.Add(new SnapshotInfo { Name = name, File = file, Created = now.ToString("yyyy-MM-dd HH:mm:ss") });
    }

    /// <summary>Keeps the first keepCount snapshots; later snapshots and the current changes are deleted.</summary>
    public static void Rollback(LunConfig lun, int keepCount)
    {
        if (lun.Snapshots == null) lun.Snapshots = new List<SnapshotInfo>();
        if (keepCount < 0 || keepCount > lun.Snapshots.Count) throw new ArgumentOutOfRangeException("keepCount");
        if (!string.IsNullOrWhiteSpace(lun.OverlayPath))
        {
            TryDelete(lun.OverlayPath);
            TryDelete(Sidecar(lun.OverlayPath));
            OverlayIndex.Forget(lun.OverlayPath);
        }
        for (int i = lun.Snapshots.Count - 1; i >= keepCount; i--)
        {
            var f = lun.Snapshots[i].File;
            TryDelete(f);
            TryDelete(Sidecar(f));
            OverlayIndex.Forget(f);
            lun.Snapshots.RemoveAt(i);
        }
    }

    /// <summary>Deletes snapshot i by merging its data into the next layer (nothing is lost).</summary>
    public static void DeleteSnapshot(LunConfig lun, int i)
    {
        if (lun.Snapshots == null || i < 0 || i >= lun.Snapshots.Count) throw new ArgumentOutOfRangeException("i");
        var s = lun.Snapshots[i];
        string next = i + 1 < lun.Snapshots.Count ? lun.Snapshots[i + 1].File : lun.OverlayPath;
        if (string.IsNullOrWhiteSpace(next)) throw new InvalidOperationException("No overlay file configured.");
        OverlayFile.MergeInto(s.File, next);
        TryDelete(s.File);
        TryDelete(Sidecar(s.File));
        OverlayIndex.Forget(s.File);
        if (i + 1 < lun.Snapshots.Count) TryDelete(Sidecar(next));
        lun.Snapshots.RemoveAt(i);
    }

    /// <summary>Deletes only the current (unsnapshotted) changes.</summary>
    public static void DiscardCurrent(LunConfig lun)
    {
        Rollback(lun, lun.Snapshots == null ? 0 : lun.Snapshots.Count);
    }
}

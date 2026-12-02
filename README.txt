CsIscsi Target - free iSCSI target server for Windows (C# / .NET Framework 4.7.2 WinForms)
==========================================================================

BUILD (Windows, Visual Studio 2022 or the .NET SDK 6+ / 8; targets .NET Framework 4.7.2)
  Visual Studio: open the folder / csproj and build, or:
  dotnet build -c Release
  Output: bin\Release\net472\CsIscsiTarget472.exe   (asks for Administrator - needed for physical disks)
  Runs on Windows 10 1803+ / Server 2019+ out of the box; Windows 7/8.1/Server 2012 R2 need .NET Framework 4.7.2 installed.
  No NuGet packages are used (JSON via the built-in JavaScriptSerializer), so it builds offline.
  The configuration file is compatible with the .NET 8 edition.

QUICK START
  1. Create Image (or use an existing VHD/VHDX/VMDK/VDI/QCOW2/IMG/ISO)
  2. Add Target -> Generate IQN -> LUNs tab -> Add LUN -> pick image or "Disk..." for a physical drive
  3. Start Server (Settings -> Open firewall port, TCP 3260)
  4. Windows client: iSCSI Initiator -> Discovery -> server IP -> Connect
     Network boot: select the target and press "iPXE Script" - it generates the sanboot script / DHCP root-path.

WRITE MODES (per LUN)
  Read/Write     writes go straight to the image (raw/img, fixed VHD, physical disk only)
  Read-only      write protected
  Discard        writes kept in a temp overlay, thrown away on disconnect (many PCs can boot one image)
  Persistent     writes kept in an .ovl file, image stays untouched (one session at a time)

FORMATS
  RAW/IMG, ISO (as CD-ROM), physical drive, VHD (fixed/dynamic/differencing), VHDX (fixed/dynamic/differencing),
  VMDK (monolithic/split/stream-optimized/flat/delta), VDI (dynamic/fixed), QCOW2 v2/v3 (compressed, backing files).
  Dynamic/compressed formats are read-only; use Discard or Persistent mode to allow writes.

NOT SUPPORTED YET
  VHDX log replay (mount/dismount the VHDX once in Windows if it was not closed cleanly), encrypted QCOW2, zstd QCOW2,
  VMDK SEsparse, VDI snapshots, multiple connections per session (MPIO), CRC32C digests.

PXE NETWORK BOOT (toolbar: "PXE / DHCP")
  Built-in TFTP + DHCP so a PC can boot straight from an iSCSI target with no other server.
  1. PXE / DHCP -> General -> "Download iPXE boot files" (undionly.kpxe for BIOS, ipxe.efi for UEFI) and "Open firewall ports"
  2. Pick the Default target (or add per-PC rules on the Clients tab: MAC -> target, optional fixed IP / client IQN)
  3. Tick "Enable PXE boot services", press OK, then Start Server
  4. Set the PC to boot from network (PXE). It loads iPXE, receives a generated script and boots the iSCSI disk.
  DHCP modes
    ProxyDHCP (default): your router keeps giving IP addresses; we only add the boot file. Easiest and safest.
    Full DHCP: we hand out IPs from a pool. Turn the router's DHCP off first - never run two DHCP servers.
    Own DHCP server: untick "Run DHCP", keep TFTP. Set option 66 = this PC, option 67 = undionly.kpxe / ipxe.efi
    (or boot.ipxe for clients that already run iPXE).
  Limits: DHCP/proxyDHCP answers on the adapter chosen by Windows routing; on a PC with several network cards
  set "Server IP" to the address of the boot network card. Do not run another DHCP/TFTP server on the same PC.

Config file: %ProgramData%\CsIscsi\config.json

OPTIONAL FEATURES (all off or harmless by default)
--------------------------------------------------
1. RAM read cache (Settings): shared LRU cache of 64 KB chunks for Discard / Persistent / Read-only LUNs.
   Many PCs booting the same image read it from RAM. Default OFF. Size in MB.
2. RAM write buffer (LUN dialog, "RAM buffer (MB)", per connection, 0 = off):
   Discard mode: writes stay in RAM first, spill to the temp file when full.
   Persistent mode: write-back; flushed on SYNCHRONIZE CACHE, every 10 s and on disconnect.
   A power cut can lose the last ~10 seconds of writes (never the base image).
3. Snapshots / rollback (toolbar "Snapshots"): for Persistent overlay LUNs.
   Take snapshot freezes the current overlay as a read-only layer; Roll back returns to a
   snapshot and deletes newer ones; Delete merges a snapshot into the next layer.
   Disconnect all clients of the target first. A LUN with snapshots cannot change its image
   path or use direct Read/Write. Take a snapshot before switching Persistent -> Discard.
   First open of a large layer scans the file; a ".idx" sidecar speeds up later opens.
4. VHDX log replay (Settings, default ON): if a VHDX was not closed cleanly, its log is
   replayed IN MEMORY only; the file is never modified. Mount/dismount in Windows once if
   you want the file itself repaired.
NOTE: This code has not been compiled or tested on real hardware; test with non-critical data.

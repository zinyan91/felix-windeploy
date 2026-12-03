using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Felix.Partition.Services;
using Felix.Partition.Services.Native;

internal static class BiosBootEvidence
{
    public static void Write(StorageDisk reviewed, string logDirectory)
    {
        try
        {
            var disk = NativeStorageReader.Read().Disks.Single(d =>
                d.Number == reviewed.Number && d.Size == reviewed.Size && d.Model == reviewed.Model &&
                d.Serial == reviewed.Serial && d.Style == "MBR" && !d.HoldsPeMedia && !d.IsOffline &&
                !d.Partitions.Any(p => p.IsBoot));
            if (disk.Model is not ("Virtual HD" or "Virtual HD ATA Device" or "Msft Virtual Disk" or "Microsoft Virtual Disk"))
                throw new InvalidOperationException("BIOS evidence requires the fixture VHDX.");

            using var handle = File.OpenHandle($@"\\.\PhysicalDrive{disk.Number}",
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] ReadSector(long offset)
            {
                var buffer = new byte[disk.SectorSize];
                if (RandomAccess.Read(handle, buffer, offset) != buffer.Length)
                    throw new IOException($"Short BIOS sector read at offset {offset}.");
                return buffer;
            }

            var mbr = ReadSector(0);
            var entries = ReadEntries(mbr);
            var activeEntries = entries.Where(entry => entry.Status == 0x80).ToArray();
            var active = activeEntries.Length == 1 ? activeEntries[0] : null;
            var activeOffset = active is null ? -1L : (long)active.FirstLba * disk.SectorSize;
            var system = disk.Partitions.SingleOrDefault(p =>
                !p.Unallocated && !p.IsLogical && p.Offset == activeOffset && p.IsActive);
            var vbr = system is null ? null : ReadSector(system.Offset);
            File.WriteAllText(Path.Combine(logDirectory, "bios-boot-sectors.json"), JsonSerializer.Serialize(new
            {
                disk.Number, disk.Id, disk.Size, disk.SectorSize,
                MbrSignaturePresent = HasSignature(mbr),
                MbrBootCodePresent = mbr.AsSpan(0, 440).IndexOfAnyExcept((byte)0) >= 0,
                MbrSha256 = Convert.ToHexString(SHA256.HashData(mbr)),
                Entries = entries,
                ActiveEntryCount = activeEntries.Length,
                SystemPartition = system?.Number,
                SystemOffset = system?.Offset,
                VbrSignaturePresent = vbr is null ? (bool?)null : HasSignature(vbr),
                VbrOemId = vbr is null ? null : Encoding.ASCII.GetString(vbr, 3, 8),
                VbrHiddenSectors = vbr is null ? (uint?)null : BinaryPrimitives.ReadUInt32LittleEndian(vbr.AsSpan(28, 4)),
                VbrSha256 = vbr is null ? null : Convert.ToHexString(SHA256.HashData(vbr))
            }, JsonOptions));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            File.WriteAllText(Path.Combine(logDirectory, "bios-boot-sectors-error.txt"), ex.ToString());
            Console.Error.WriteLine($"BIOS sector capture failed: {ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    internal static MbrEntry[] ReadEntries(byte[] sector)
    {
        if (sector.Length < 512) throw new IOException("The MBR sector is shorter than 512 bytes.");
        var entries = new MbrEntry[4];
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = sector.AsSpan(446 + index * 16, 16);
            entries[index] = new(index + 1, entry[0], entry[4],
                BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]),
                BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]));
        }
        return entries;
    }

    private static bool HasSignature(ReadOnlySpan<byte> sector) =>
        sector.Length >= 512 && sector[510] == 0x55 && sector[511] == 0xAA;

    internal sealed record MbrEntry(int Slot, byte Status, byte Type, uint FirstLba, uint SectorCount);
}

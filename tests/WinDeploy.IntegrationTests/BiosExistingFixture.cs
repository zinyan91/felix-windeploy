using System.Text.Json;
using Felix.Partition.Services;
using Felix.WindowSetup.Core;

internal sealed record BiosExistingFixture(string Signature, long Offset, long Size)
{
    public static BiosExistingFixture Read(string path)
    {
        var fixture = JsonSerializer.Deserialize<BiosExistingFixture>(File.ReadAllText(path));
        if (fixture?.Signature is not { Length: 8 } || !fixture.Signature.All(Uri.IsHexDigit) ||
            fixture.Signature == "00000000" || fixture.Offset <= 0 || fixture.Size <= 0)
            throw new InvalidOperationException("The BIOS fixture manifest is invalid.");
        return fixture;
    }

    public bool Matches(StorageDisk disk) =>
        disk.Style == "MBR" && disk.Id.StartsWith($"MBR:{Signature}|", StringComparison.OrdinalIgnoreCase) &&
        disk.Model is "Virtual HD" or "Virtual HD ATA Device" or "Msft Virtual Disk" or "Microsoft Virtual Disk";

    public PartitionTarget Capture(StorageDisk disk, string logDirectory, bool active)
    {
        var partition = disk.Partitions.Single(p => !p.Unallocated);
        if (partition.Offset != Offset || partition.Size != Size || partition.MbrTypeByte != 0x07 ||
            partition.IsLogical || partition.IsReadOnly || partition.IsBoot || partition.IsPeMedia ||
            partition.IsActive != active || !partition.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) ||
            (!active && partition.Label != "BIOSFixture"))
            throw new InvalidOperationException("The BIOS shared partition does not match the expected fixture.");
        var evidence = new { disk.Id, partition.Number, partition.Offset, partition.Size, partition.IsActive, partition.VolumeSerial };
        var name = active ? "bios-shared-after.json" : "bios-shared-before.json";
        File.WriteAllText(Path.Combine(logDirectory, name), JsonSerializer.Serialize(evidence));
        return new($"{partition.Number}:{partition.Guid}", partition.Label, partition.Letter, partition.Number,
            partition.Offset, partition.Size, partition.Guid, partition.VolumeSerial, partition.FileSystem,
            partition.Encryption.Equals("Encrypted", StringComparison.OrdinalIgnoreCase));
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Felix.Partition.Services;
using Felix.Partition.Services.Native;
using Felix.WindowSetup.Core;

internal sealed record ExistingPartitionFixture(
    Guid DiskGuid, Guid WindowsGuid, Guid SystemGuid, Guid DataGuid, Guid BootEntry, string DataSha256)
{
    public static ExistingPartitionFixture Read(string path)
    {
        var fixture = JsonSerializer.Deserialize<ExistingPartitionFixture>(File.ReadAllText(path))
            ?? throw new InvalidOperationException("The existing partition fixture manifest is empty.");
        if (fixture.DiskGuid == Guid.Empty || fixture.BootEntry == Guid.Empty ||
            new[] { fixture.WindowsGuid, fixture.SystemGuid, fixture.DataGuid }.Distinct().Count() != 3 ||
            fixture.WindowsGuid == Guid.Empty || fixture.SystemGuid == Guid.Empty || fixture.DataGuid == Guid.Empty ||
            fixture.DataSha256 is not { Length: 64 } || !fixture.DataSha256.All(Uri.IsHexDigit))
            throw new InvalidOperationException("The existing partition fixture manifest is invalid.");
        return fixture;
    }

    public bool Matches(StorageDisk disk) =>
        disk.Style.Equals("GPT", StringComparison.OrdinalIgnoreCase) &&
        disk.Id.StartsWith($"GPT:{DiskGuid:D}|", StringComparison.OrdinalIgnoreCase) &&
        (disk.Model.Equals("Msft Virtual Disk", StringComparison.OrdinalIgnoreCase) ||
         disk.Model.Equals("Microsoft Virtual Disk", StringComparison.OrdinalIgnoreCase));

    public PartitionTarget WindowsTarget(StorageDisk disk) => ToTarget(Partition(disk, WindowsGuid, "NTFS"));
    public PartitionTarget SystemTarget(StorageDisk disk) => ToTarget(Partition(disk, SystemGuid, "FAT32"));

    public async Task<ExistingPartitionEvidence> CaptureAsync(StorageDisk disk, bool prepareBootReference = false)
    {
        var data = Partition(disk, DataGuid, "NTFS");
        var system = Partition(disk, SystemGuid, "FAT32");
        var volumes = NativeStorageReader.ProbeVolumes();
        string Root(StoragePartition partition) => volumes.Single(v =>
            v.DiskNumber == disk.Number && v.Offset == partition.Offset && v.Serial == partition.VolumeSerial).Name;

        var dataPath = Path.Combine(Root(data), "sample-data", "keep.bin");
        using var sample = File.OpenRead(dataPath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(sample));
        if (!hash.Equals(DataSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Data sample SHA-256 differs from the fixture manifest.");

        var store = Path.Combine(Root(system), @"EFI\Microsoft\Boot\BCD");
        var bcdEdit = SystemTools.Find(SystemTools.BcdEdit)
            ?? throw new FileNotFoundException("bcdedit.exe is not available.");
        if (data.Letter.Length != 1 || !char.IsAsciiLetter(data.Letter[0]))
            throw new InvalidOperationException("The fixture Data partition needs a drive letter in WinPE.");
        var device = $"partition={data.Letter}:";
        if (prepareBootReference)
        {
            var original = await ReadEntryAsync();
            if (original is null)
                throw new InvalidOperationException("The fixture BCD entry is unavailable.");
            foreach (var setting in new[] { "device", "osdevice" })
            {
                var result = await SystemTools.RunAsync(bcdEdit, ["/store", store, "/set", original.Identifier, setting, device]);
                if (result.ExitCode != 0)
                    throw new InvalidOperationException($"Cannot set fixture BCD {setting}: {result.Output}");
            }
        }

        var entry = await ReadEntryAsync();
        if (entry is null || !entry.Device.Equals(device, StringComparison.OrdinalIgnoreCase) ||
            !entry.OsDevice.Equals(device, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The expected Keep entry does not point to the fixture Data partition.");
        return new(hash, data.Offset, data.Size, data.VolumeSerial, entry);

        async Task<BcdEntry?> ReadEntryAsync()
        {
            var output = await SystemTools.RunAsync(bcdEdit, ["/store", store, "/enum", "all", "/v"]);
            if (output.ExitCode != 0)
                throw new InvalidOperationException($"Cannot read fixture BCD: {output.Output}");
            return BootMenu.Parse(output.Output).SingleOrDefault(e =>
                Guid.TryParse(e.Identifier, out var identifier) && identifier == BootEntry && e.Description == "Keep entry");
        }
    }

    private static StoragePartition Partition(StorageDisk disk, Guid id, string fileSystem) =>
        disk.Partitions.Single(p => Guid.TryParse(p.Guid, out var actual) && actual == id &&
            !p.Unallocated && !p.IsBoot && !p.IsPeMedia && !p.IsReadOnly &&
            p.FileSystem.Equals(fileSystem, StringComparison.OrdinalIgnoreCase));

    private static PartitionTarget ToTarget(StoragePartition p) =>
        new($"{p.Number}:{p.Guid}", p.Label, p.Letter, p.Number, p.Offset, p.Size,
            p.Guid, p.VolumeSerial, p.FileSystem, p.Encryption.Equals("Encrypted", StringComparison.OrdinalIgnoreCase));
}

internal sealed record ExistingPartitionEvidence(string DataSha256, long DataOffset, long DataSize,
    string DataVolumeSerial, BcdEntry BootEntry);

using System.Text.Json;
using Felix.Partition.Services;
using Felix.Partition.Services.Native;
using Felix.WindowSetup;
using Felix.WindowSetup.Core;
using Felix.WindowSetup.Services;

if (args.Length == 2 && args[0].Equals("--iso", StringComparison.OrdinalIgnoreCase))
{
    await RunIsoInspectionAsync(args[1]);
    return 0;
}

if (args.Length == 2 && args[0].Equals("--generate-unattend", StringComparison.OrdinalIgnoreCase))
{
    var xml = UnattendGenerator.Generate(new UnattendSpec(
        Username: "FelixAdmin",
        Password: "",
        ComputerName: "WS-E2E",
        TimeZone: "SE Asia Standard Time",
        Locale: "en-US",
        SkipOobe: true,
        AutoLogonOnce: true,
        ClearPasswordOnFirstLogon: false,
        BypassMicrosoftAccount: true));
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
    await File.WriteAllTextAsync(args[1], xml);
    Console.WriteLine($"Generated unattend at {args[1]}");
    return 0;
}

if (args.Length >= 1 && args[0].Equals("--pe-install", StringComparison.OrdinalIgnoreCase))
{
    return await RunPeInstallAsync(args);
}

if (args.Length > 0 && args[0].Equals("--pe-prepare-existing", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 3)
    {
        Console.Error.WriteLine("Usage: --pe-prepare-existing <fixture> <evidence>");
        return 2;
    }
    var fixture = ExistingPartitionFixture.Read(args[1]);
    var disk = ReadExistingFixtureDisk(fixture);
    fixture.WindowsTarget(disk);
    var evidence = await fixture.CaptureAsync(disk, prepareBootReference: true);
    await File.WriteAllTextAsync(args[2], JsonSerializer.Serialize(evidence));
    return 0;
}

if (args.Length > 0 && args[0].Equals("--pe-verify-existing", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 4)
    {
        Console.Error.WriteLine("Usage: --pe-verify-existing <fixture> <baseline> <evidence>");
        return 2;
    }
    await VerifyExistingAfterBootAsync(args[1], args[2], args[3]);
    return 0;
}

if (args is ["--mbr-recovery-layouts"])
{
    await RunLayoutAsync(FirmwareMode.BiosMbr, verifyRecoveryPaths: true);
    return 0;
}

var modes = args.Length == 0
    ? new[] { FirmwareMode.UefiGpt, FirmwareMode.BiosMbr }
    : new[]
    {
        args[0].Equals("MBR", StringComparison.OrdinalIgnoreCase)
            ? FirmwareMode.BiosMbr
            : FirmwareMode.UefiGpt
    };

foreach (var mode in modes)
{
    await RunLayoutAsync(mode);
}

Console.WriteLine("Window Setup VHDX layout tests passed.");
return 0;

static async Task<int> RunPeInstallAsync(string[] args)
{
    string? isoPath = null;
    string? unattendPath = null;
    string? logDir = null;
    long targetGb = 64;
    FirmwareMode? expectedFirmware = null;
    string? existingFixturePath = null;
    string? biosFixturePath = null;

    for (var i = 1; i < args.Length; i++)
    {
        if (i + 1 == args.Length) throw new ArgumentException($"Missing value for {args[i]}.");
        if (args[i].Equals("--iso", StringComparison.OrdinalIgnoreCase)) isoPath = args[++i];
        else if (args[i].Equals("--unattend", StringComparison.OrdinalIgnoreCase)) unattendPath = args[++i];
        else if (args[i].Equals("--log-dir", StringComparison.OrdinalIgnoreCase)) logDir = args[++i];
        else if (args[i].Equals("--existing-fixture", StringComparison.OrdinalIgnoreCase)) existingFixturePath = args[++i];
        else if (args[i].Equals("--bios-fixture", StringComparison.OrdinalIgnoreCase)) biosFixturePath = args[++i];
        else if (args[i].Equals("--target-gb", StringComparison.OrdinalIgnoreCase)) targetGb = long.Parse(args[++i]);
        else if (args[i].Equals("--firmware", StringComparison.OrdinalIgnoreCase))
        {
            if (!Enum.TryParse<FirmwareMode>(args[++i], out var parsed) || !Enum.IsDefined(parsed))
                throw new ArgumentException("Expected UefiGpt or BiosMbr firmware.");
            expectedFirmware = parsed;
        }
        else throw new ArgumentException($"Unknown PE install argument: {args[i]}.");
    }

    if (string.IsNullOrWhiteSpace(isoPath) || string.IsNullOrWhiteSpace(logDir))
    {
        Console.Error.WriteLine("Usage: --pe-install --iso <path> --unattend <path> --log-dir <dir> [--target-gb 64] [--existing-fixture <path>]");
        return 2;
    }

    if (!PeEnvironment.IsWinPe)
        throw new InvalidOperationException("The PE install runner requires WinPE.");
    var firmware = FirmwareDetector.Current();
    if (expectedFirmware is not null && expectedFirmware != firmware)
        throw new InvalidOperationException($"Expected {expectedFirmware}, found {firmware}.");
    Console.WriteLine($"Firmware: {firmware}");
    var existing = existingFixturePath is null ? null : ExistingPartitionFixture.Read(existingFixturePath);
    if (existing is not null && (firmware != FirmwareMode.UefiGpt || unattendPath is not null))
        throw new InvalidOperationException("The existing GPT fixture requires UEFI and no answer file.");

    var bios = biosFixturePath is null ? null : BiosExistingFixture.Read(biosFixturePath);
    if (bios is not null && (firmware != FirmwareMode.BiosMbr || existing is not null || unattendPath is null))
        throw new InvalidOperationException("The existing BIOS fixture requires BIOS and an answer file.");

    Directory.CreateDirectory(logDir);
    Console.WriteLine($"Inspecting source: {isoPath}");
    var inspection = await new WindowsSourceInspector().InspectAsync(isoPath);
    var edition = WindowsImageEditions.PickDefault(inspection.Editions)
        ?? throw new InvalidOperationException("No Windows edition found.");
    Console.WriteLine($"Selected edition: {edition.DisplayName}");

    var setupLetters = SetupFileLetters.Of(isoPath, AppContext.BaseDirectory, unattendPath);
    var snapshot = NativeStorageReader.Read();
    StorageSnapshotRules.Check(snapshot);

    var minSize = (targetGb - 1) * 1024L * 1024 * 1024;
    var maxSize = (targetGb + 1) * 1024L * 1024 * 1024;
    var targetDisk = snapshot.Disks.SingleOrDefault(d =>
        !d.HoldsPeMedia &&
        !d.IsReadOnly &&
        !d.IsOffline &&
        !d.IsDynamic &&
        !d.Partitions.Any(p => p.IsBoot) &&
        !d.Partitions.Any(p => !string.IsNullOrWhiteSpace(p.Letter) && setupLetters.Contains(char.ToUpperInvariant(p.Letter[0]))) &&
        d.Size >= minSize && d.Size <= maxSize &&
        (bios?.Matches(d) ?? existing?.Matches(d) ?? d.Style.Equals("RAW", StringComparison.OrdinalIgnoreCase)))
        ?? throw new InvalidOperationException($"No eligible ~{targetGb} GB target disk found.");

    Console.WriteLine($"Selected target disk: Disk {targetDisk.Number} ({targetDisk.Model}, {targetDisk.Size / (1024.0 * 1024 * 1024):0.#} GB)");

    var baseline = existing is null ? null : await existing.CaptureAsync(targetDisk, prepareBootReference: true);
    if (baseline is not null)
        await File.WriteAllTextAsync(Path.Combine(logDir, "preservation-before.json"), JsonSerializer.Serialize(baseline));
    var sharedTarget = bios?.Capture(targetDisk, logDir, active: false);
    var installExisting = existing is not null || bios is not null;
    var request = new WindowSetupRequest(
        new WindowsSource(
            isoPath,
            edition.Index,
            edition.DisplayName,
            edition.Architecture ?? "x64",
            edition.Version ?? ""),
        new InstallTarget(
            installExisting ? InstallTargetMode.ExistingPartition : InstallTargetMode.EraseDisk,
            string.Join("|", targetDisk.Number, targetDisk.Id, targetDisk.Serial, targetDisk.Size),
            firmware,
            sharedTarget ?? existing?.WindowsTarget(targetDisk) ?? new("", ""),
            sharedTarget ?? existing?.SystemTarget(targetDisk) ?? new("", ""),
            installExisting ? new("none", "Do not use") : new("", ""),
            targetDisk.Number,
            targetDisk.Id,
            targetDisk.Serial,
            targetDisk.Size,
            targetDisk.Style,
            targetDisk.HoldsPeMedia,
            targetDisk.IsReadOnly,
            targetDisk.IsOffline,
            targetDisk.IsDynamic,
            targetDisk.Model,
            targetDisk.Bus),
        unattendPath,
        WindowSetupInputFiles.Inspect(isoPath, unattendPath),
        new InstallOptions(
            VerifyImage: false,
            CreateRecovery: !installExisting,
            ClearBootMenu: bios is not null,
            RestartWhenComplete: false,
            BypassMicrosoftAccount: existing is null));

    var progress = new Progress<InstallProgressUpdate>(u =>
        Console.WriteLine($"[{u.Percent,3}%] {u.Stage} ({u.State}): {u.Message}"));

    var engine = WindowSetupEngineLocator.Find();
    Console.WriteLine($"Engine: {engine}");
    var runner = new WindowInstallationRunner(new WindowSetupInstallationPlatform(engine));
    var outcome = await runner.RunAsync(request, logDir, progress);

    await File.WriteAllTextAsync(
        Path.Combine(logDir, "outcome.json"),
        JsonSerializer.Serialize(outcome, InstallJournal.JsonOptions));

    if (firmware == FirmwareMode.BiosMbr && outcome.WriteStarted)
        BiosBootEvidence.Write(targetDisk, logDir);

    if (!outcome.Succeeded)
    {
        Console.Error.WriteLine($"PE install FAILED: {outcome.Error}");
        return 1;
    }

    if (existing is not null)
    {
        var updated = NativeStorageReader.Read().Disks.Single(existing.Matches);
        var after = await existing.CaptureAsync(updated);
        await File.WriteAllTextAsync(Path.Combine(logDir, "preservation-after.json"), JsonSerializer.Serialize(after));
        if (after != baseline)
            throw new InvalidOperationException("The Data sample or its BCD entry changed during installation.");
        Console.WriteLine("Data and BCD preservation verified.");
    }
    if (bios is not null)
    {
        var updated = NativeStorageReader.Read().Disks.Single(bios.Matches);
        bios.Capture(updated, logDir, active: true);
        Console.WriteLine("The shared BIOS Windows/System partition is active.");
    }
    Console.WriteLine($"PE install SUCCEEDED. RunDirectory={outcome.RunDirectory}");
    return 0;
}

static async Task VerifyExistingAfterBootAsync(string fixturePath, string baselinePath, string evidencePath)
{
    var fixture = ExistingPartitionFixture.Read(fixturePath);
    var baseline = JsonSerializer.Deserialize<ExistingPartitionEvidence>(await File.ReadAllTextAsync(baselinePath))
        ?? throw new InvalidOperationException("The partition preservation baseline is empty.");
    var afterBoot = await fixture.CaptureAsync(ReadExistingFixtureDisk(fixture));
    await File.WriteAllTextAsync(evidencePath, JsonSerializer.Serialize(afterBoot));

    if (baseline.DataSha256 != afterBoot.DataSha256 || baseline.DataOffset != afterBoot.DataOffset ||
        baseline.DataSize != afterBoot.DataSize || baseline.DataVolumeSerial != afterBoot.DataVolumeSerial ||
        Guid.Parse(baseline.BootEntry.Identifier) != Guid.Parse(afterBoot.BootEntry.Identifier))
        throw new InvalidOperationException("The Data partition or its BCD entry changed after Windows boot.");

    Console.WriteLine("Data and BCD preservation verified.");
}

static StorageDisk ReadExistingFixtureDisk(ExistingPartitionFixture fixture)
{
    if (!PeEnvironment.IsWinPe || FirmwareDetector.Current() != FirmwareMode.UefiGpt)
        throw new InvalidOperationException("The GPT fixture check requires UEFI WinPE.");

    var snapshot = NativeStorageReader.Read();
    StorageSnapshotRules.Check(snapshot);
    return snapshot.Disks.Single(d => fixture.Matches(d) && !d.HoldsPeMedia && !d.IsOffline &&
        !d.IsReadOnly && !d.IsDynamic && !d.Partitions.Any(partition => partition.IsBoot));
}

static async Task RunLayoutAsync(FirmwareMode firmware, bool verifyRecoveryPaths = false)
{
    var root = Path.Combine(Path.GetTempPath(), "FelixPE", "WindowSetupIntegration");
    Directory.CreateDirectory(root);
    var path = Path.Combine(root, $"window-setup-{firmware}-{Guid.NewGuid():N}.vhdx");
    var source = Path.Combine(root, Path.GetFileNameWithoutExtension(path) + ".wim");
    await File.WriteAllBytesAsync(source, []);

    try
    {
        using var disk = DisposableVhdx.Create(path, 40L * 1024 * 1024 * 1024, 512);
        var snapshot = NativeStorageReader.Read();
        var target = snapshot.Disks.Single(candidate =>
            candidate.Number == disk.DiskNumber &&
            candidate.Size == disk.Size);
        var request = new WindowSetupRequest(
            new WindowsSource(source, 1, "Integration image", "x64", "test"),
            new InstallTarget(
                InstallTargetMode.EraseDisk,
                string.Join("|", target.Number, target.Id, target.Serial, target.Size),
                firmware,
                new("", ""),
                new("", ""),
                new("", ""),
                target.Number,
                target.Id,
                target.Serial,
                target.Size,
                target.Style),
            null,
            WindowSetupInputFiles.Inspect(source, null),
            new InstallOptions(CreateRecovery: !verifyRecoveryPaths));

        var coordinator = new InstallStorageCoordinator();
        var prepared = await coordinator.PrepareAsync(
            request,
            root,
            null);
        var after = NativeStorageReader.Read().Disks.Single(candidate =>
            candidate.Number == disk.DiskNumber &&
            candidate.Size == disk.Size);
        var expectedStyle = firmware == FirmwareMode.UefiGpt ? "GPT" : "MBR";
        Assert(after.Style == expectedStyle, $"Expected {expectedStyle}, found {after.Style}.");
        Assert(after.Partitions.Any(partition =>
            partition.Label.Equals("System", StringComparison.OrdinalIgnoreCase)), "System partition missing.");
        Assert(after.Partitions.Any(partition =>
            partition.Label.Equals("Windows", StringComparison.OrdinalIgnoreCase) &&
            partition.FileSystem == "NTFS"), "Windows partition missing.");
        if (verifyRecoveryPaths)
        {
            await VerifyMbrRecoveryPathsAsync(coordinator, prepared);
            return;
        }
        Assert(after.Partitions.Any(partition =>
            partition.Label.Equals("Recovery", StringComparison.OrdinalIgnoreCase) &&
            partition.FileSystem == "NTFS"), "Recovery partition missing.");
        if (firmware == FirmwareMode.UefiGpt)
        {
            Assert(after.Partitions.Any(partition =>
                partition.Label.Equals("System", StringComparison.OrdinalIgnoreCase) &&
                partition.FileSystem == "FAT32"), "UEFI System partition must be FAT32.");
        }
        else
        {
            var system = after.Partitions.Single(partition => partition.IsActive);
            Assert(system.Label == "System", "Only the dedicated BIOS System partition must be active.");
            Assert(prepared.Request.Target.EfiSystemPartition.Offset == system.Offset &&
                prepared.Request.Target.EfiSystemPartition.AccessPath == system.Letter + ":" &&
                prepared.Request.Target.WindowsPartition.Offset != system.Offset,
                "The prepared BIOS erase target must route boot files to the active System partition.");
        }
        await coordinator.CleanupAsync(prepared, true);
        Console.WriteLine($"PASS {firmware}: disposable VHDX layout and filesystems verified.");
    }
    finally
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        try
        {
            File.Delete(source);
        }
        catch (IOException)
        {
        }
    }
}

static async Task VerifyMbrRecoveryPathsAsync(InstallStorageCoordinator coordinator, PreparedInstallation prepared)
{
    var reviewed = prepared.Request.Target;
    StorageDisk ReadFixture() => NativeStorageReader.Read().Disks.Single(disk =>
        disk.Number == reviewed.DiskNumber && disk.Id == reviewed.DiskId && disk.Size == reviewed.DiskSize &&
        disk.Style == "MBR" && !disk.HoldsPeMedia && !disk.Partitions.Any(partition => partition.IsBoot));

    Assert(ReadFixture().Partitions.Count(partition => !partition.Unallocated) == 2,
        "Expected the BIOS System and Windows partitions before shrinking.");
    var letter = await coordinator.ShrinkWindowsForRecoveryAsync(prepared, 1024);
    var shrunk = ReadFixture().Partitions.Single(partition => partition.Letter == letter.ToString());
    Assert(shrunk.MbrTypeByte == 0x27 && shrunk.FileSystem == "NTFS" && shrunk.Size == 1024L * 1024 * 1024,
        "Recovery created by shrinking must be accessible NTFS with MBR type 0x27.");
    Console.WriteLine($"PASS shrink: type 0x{shrunk.MbrTypeByte:X2}, {shrunk.FileSystem}, {shrunk.Size} bytes.");

    await DiskPart.RunAsync(DiskPart.SelectPartition(reviewed.DiskNumber, shrunk.Number) +
        "set id=0c override\nformat quick fs=fat32 label=Recovery\n");
    var disk = ReadFixture();
    var windows = disk.Partitions.Single(partition => partition.Offset == reviewed.WindowsPartition.Offset);
    var fat = disk.Partitions.Single(partition => partition.Offset == shrunk.Offset);
    Assert(fat.FileSystem == "FAT32" && fat.Size == shrunk.Size, "Expected a FAT32 Recovery fixture before reuse.");
    var request = prepared.Request with
    {
        Options = new InstallOptions(CreateRecovery: true),
        Target = reviewed with
        {
            Mode = InstallTargetMode.ExistingPartition,
            WindowsPartition = reviewed.WindowsPartition with { Size = windows.Size },
            RecoveryPartition = new("recovery-fixture", fat.Label, fat.Letter.Length == 0 ? "" : fat.Letter + ":",
                fat.Number, fat.Offset, fat.Size, fat.Guid, fat.VolumeSerial, fat.FileSystem)
        }
    };
    var reused = await coordinator.PrepareAsync(request, prepared.RunDirectory, null);
    var recovery = ReadFixture().Partitions.Single(partition => partition.Offset == shrunk.Offset);
    Assert(recovery.Size == shrunk.Size && recovery.MbrTypeByte == 0x27 &&
        recovery.FileSystem == "NTFS" && recovery.Letter.Length == 1,
        "Reused Recovery must preserve geometry, be accessible NTFS and retain MBR type 0x27.");
    Console.WriteLine($"PASS reuse FAT32: type 0x{recovery.MbrTypeByte:X2}, {recovery.FileSystem}, {recovery.Size} bytes.");
    await coordinator.CleanupAsync(reused with { TemporaryAccessPaths = prepared.TemporaryAccessPaths
        .Concat(reused.TemporaryAccessPaths).ToArray() }, true);
}

static async Task RunIsoInspectionAsync(string isoPath)
{
    var opticalBefore = OpticalDriveCount();
    var inspection = await new WindowsSourceInspector().InspectAsync(isoPath);
    Assert(inspection.ImagePath == isoPath, "Inspection must keep the selected ISO path.");
    Assert(inspection.Editions.Count > 0, "ISO inspection returned no editions.");
    foreach (var edition in inspection.Editions)
    {
        Console.WriteLine($"  {edition.DisplayName} · {edition.Architecture} · {edition.Version}");
    }
    var detachDeadline = DateTime.UtcNow.AddSeconds(10);
    while (OpticalDriveCount() != opticalBefore && DateTime.UtcNow < detachDeadline)
    {
        await Task.Delay(250);
    }
    Assert(OpticalDriveCount() == opticalBefore, "ISO stayed attached after inspection.");
    Console.WriteLine($"PASS ISO inspection: {inspection.Editions.Count} editions.");
}

static int OpticalDriveCount() =>
    DriveInfo.GetDrives().Count(drive => drive.DriveType == DriveType.CDRom);

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

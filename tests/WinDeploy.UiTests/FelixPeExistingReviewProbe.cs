using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Felix.Partition.Services.Native;
using Felix.WindowSetup.Core;
using Felix.WindowSetup.Services;
using Felix.WindowSetup.ViewModels;
using Felix.WindowSetup.Views;

namespace Felix.WindowSetup.UiTests;

internal static class FelixPeExistingReviewProbe
{
    public static void Run(string manifestPath, string imagePath, bool install)
    {
        if (!PeEnvironment.IsWinPe || FirmwareDetector.Current() != FirmwareMode.UefiGpt)
            throw new InvalidOperationException("The GPT review probe requires UEFI FelixPE.");

        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var diskGuid = manifest.RootElement.GetProperty("DiskGuid").GetGuid();
        var windowsGuid = manifest.RootElement.GetProperty("WindowsGuid").GetGuid();
        var systemGuid = manifest.RootElement.GetProperty("SystemGuid").GetGuid();
        var dataGuid = manifest.RootElement.GetProperty("DataGuid").GetGuid();
        var app = WpfTestHost.EnsureApp();
        var frame = new DispatcherFrame();
        Exception? failure = null;

        app.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(async () =>
        {
            try
            {
                await CheckReviewAsync(diskGuid, windowsGuid, systemGuid, dataGuid, imagePath, install);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                if (install)
                {
                    if (failure is not null) Console.Error.WriteLine(failure);
                    Console.Out.Flush();
                    Console.Error.Flush();
                    // The native completion message box owns a nested message loop on the UI thread.
                    Environment.Exit(failure is null ? 0 : 1);
                }
                frame.Continue = false;
            }
        }));
        Dispatcher.PushFrame(frame);
        if (failure is not null)
            throw new InvalidOperationException("The existing GPT review failed.", failure);
    }

    private static async Task CheckReviewAsync(Guid diskGuid, Guid windowsGuid, Guid systemGuid, Guid dataGuid, string imagePath, bool install)
    {
        var vm = new WindowSetupViewModel
        {
            BypassMicrosoftAccount = false,
            CreateNewRecovery = false,
            RestartWhenComplete = false
        };
        await vm.Source.SelectImageAsync(imagePath);
        await vm.Target.RefreshAsync();
        var disk = vm.Target.Disks.Single(row => row.Facts.IsVirtual && row.Facts.Style == "GPT" &&
            row.Facts.Id.StartsWith($"GPT:{diskGuid:D}|", StringComparison.OrdinalIgnoreCase));
        var windows = disk.Cards.Single(card => HasGuid(card.Facts, windowsGuid));
        var sourceLetter = char.ToUpperInvariant(Path.GetPathRoot(imagePath)![0]);
        var payload = vm.Target.Disks.Single(row => row.Facts.Partitions.Any(partition =>
            partition.Letter.Length == 1 && char.ToUpperInvariant(partition.Letter[0]) == sourceLetter));
        Console.WriteLine($"Target disk {disk.Facts.Number}: {disk.Block}; payload disk {payload.Facts.Number}: {payload.Block}");
        if (!disk.IsEnabled || ReferenceEquals(disk, payload) || payload.Block != DiskBlockReason.HoldsSetupFiles)
            throw new InvalidOperationException("The reviewed disk or the source-disk protection is incorrect.");

        vm.Target.SelectPartition(windows);
        vm.Target.SetRecoveryUnused();
        var summary = vm.Target.Summary ?? throw new InvalidOperationException("No install target summary.");
        var request = vm.CreateRequest();
        if (!vm.CanStart || !vm.Validate().CanProceed ||
            !Guid.TryParse(request.Target.WindowsPartition.Guid, out var selectedWindows) || selectedWindows != windowsGuid ||
            !Guid.TryParse(request.Target.EfiSystemPartition.Guid, out var selectedSystem) || selectedSystem != systemGuid ||
            request.Target.RecoveryPartition.Identity != "none" ||
            !summary.Kept.Any(partition => HasGuid(partition, dataGuid)))
            throw new InvalidOperationException("The GPT targets or preserved Data volume do not match the fixture.");

        var output = Path.Combine(Path.GetDirectoryName(imagePath)!, "out");
        if (install)
        {
            await FelixPeExistingInstallProbe.RunAsync(vm, request, output);
            return;
        }

        var model = new ReviewViewModel(request, summary);
        var dialog = new ReviewDialog(model);
        try
        {
            dialog.Show();
            dialog.UpdateLayout();
            var keep = model.Rows.Single(row => row.LabelKey == "WS_Review_Keep").Value;
            var displayed = ((ItemsControl)dialog.FindName("RowsList")).Items.Cast<ReviewDialog.DisplayRow>();
            var confirm = (Button)dialog.FindName("ConfirmButton");
            if (!displayed.Any(row => row.Value == keep) ||
                !keep.Contains("Data", StringComparison.OrdinalIgnoreCase) || !confirm.IsEnabled)
                throw new InvalidOperationException("The confirmation dialog did not show the preserved Data volume.");
            LayoutProbe.CaptureWindow(dialog, Path.Combine(output, "existing-review.png"));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!dialog.Confirmed)
                throw new InvalidOperationException("The confirmation dialog did not accept the GPT target.");
            Console.WriteLine($"Disk {disk.Facts.Number} ({diskGuid:D}): Windows {windowsGuid:D}, EFI {systemGuid:D}");
            Console.WriteLine($"Payload disk {payload.Facts.Number}: {payload.Block}");
            Console.WriteLine($"Keep: {keep} ({dataGuid:D})");
            Console.WriteLine("The GPT review dialog confirmed the selected partitions.");
        }
        finally
        {
            if (dialog.IsVisible) dialog.Close();
        }
    }

    private static bool HasGuid(TargetPartitionFacts partition, Guid expected) =>
        Guid.TryParse(partition.Guid, out var actual) && actual == expected;
}

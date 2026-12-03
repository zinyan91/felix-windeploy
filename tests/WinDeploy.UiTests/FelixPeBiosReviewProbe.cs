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

internal static class FelixPeBiosReviewProbe
{
    public static void Run(string manifestPath, string imagePath, string output, bool install)
    {
        if (!PeEnvironment.IsWinPe || FirmwareDetector.Current() != FirmwareMode.BiosMbr)
            throw new InvalidOperationException("The BIOS review probe requires BIOS FelixPE.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var fixture = manifest.RootElement;
        var signature = fixture.GetProperty("Signature").GetString();
        var offset = fixture.GetProperty("Offset").GetInt64();
        var size = fixture.GetProperty("Size").GetInt64();
        var vm = new WindowSetupViewModel
        {
            CreateNewRecovery = false,
            ClearBootMenu = install,
            AnswerPath = install ? Path.Combine(Path.GetDirectoryName(imagePath)!, "unattend.xml") : null
        };
        vm.Source.SelectImageAsync(imagePath).GetAwaiter().GetResult();
        vm.Target.RefreshAsync().GetAwaiter().GetResult();
        var disk = vm.Target.Disks.Single(row => row.IsEnabled && row.Facts.IsVirtual &&
            row.Facts.Style == "MBR" && row.Facts.Id.StartsWith($"MBR:{signature}|", StringComparison.OrdinalIgnoreCase));
        var card = disk.Cards.Single(row => !row.IsUnallocated);
        if (card.Facts.IsActive || card.Facts.Offset != offset || card.Facts.Size != size ||
            card.Facts.FileSystem != "NTFS" || card.Facts.Label != "BIOSFixture")
            throw new InvalidOperationException("The reviewed partition does not match the inactive BIOS fixture.");

        vm.Target.SelectPartition(card);
        var request = vm.CreateRequest();
        if (!vm.CanStart || request.Target.WindowsPartition != request.Target.EfiSystemPartition ||
            request.Target.WindowsPartition.Offset != offset)
            throw new InvalidOperationException("Windows and System must use the inactive fixture partition.");

        var app = WpfTestHost.EnsureApp();
        if (install)
        {
            _ = app.Dispatcher.BeginInvoke(new Action(async () =>
            {
                var exitCode = 0;
                try
                {
                    await FelixPeExistingInstallProbe.RunAsync(vm, request, output, review =>
                    {
                        if (review.ViewModel.Request.Target != request.Target ||
                            review.ViewModel.Request.Source != request.Source ||
                            review.ViewModel.Request.AutounattendPath != request.AutounattendPath ||
                            review.ViewModel.Request.Options is not { ClearBootMenu: true, CreateRecovery: false })
                            throw new InvalidOperationException("Unexpected BIOS installation request.");
                        CheckSystemRow(review, request, output);
                        ((Button)review.FindName("ConfirmButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        if (!review.Confirmed)
                            throw new InvalidOperationException("BIOS review was not confirmed.");
                    });
                    var target = NativeStorageReader.Read().Disks.Single(candidate => candidate.Id == disk.Facts.Id);
                    var partition = target.Partitions.Single(candidate => !candidate.Unallocated);
                    if (!partition.IsActive || partition.Offset != offset || partition.Size != size)
                        throw new InvalidOperationException("The original BIOS partition must be active after install.");
                    Console.WriteLine("PASS: original NTFS partition active after installation.");
                }
                catch (Exception error)
                {
                    Console.Error.WriteLine(error);
                    exitCode = 1;
                }
                finally
                {
                    Console.Out.Flush();
                    Console.Error.Flush();
                    Environment.Exit(exitCode);
                }
            }));
            Dispatcher.PushFrame(new DispatcherFrame());
            return;
        }

        var dialog = new ReviewDialog(new ReviewViewModel(request, vm.Target.Summary!));
        try
        {
            dialog.Show();
            CheckSystemRow(dialog, request, output);
        }
        finally
        {
            dialog.Close();
        }
    }

    private static void CheckSystemRow(ReviewDialog dialog, WindowSetupRequest request, string output)
    {
        dialog.UpdateLayout();
        var rows = (ItemsControl)dialog.FindName("RowsList");
        var value = request.Target.EfiSystemPartition.DisplayName + " (mark active)";
        if (!rows.Items.Cast<ReviewDialog.DisplayRow>().Any(row => row.Value == value))
            throw new InvalidOperationException("The System row does not display the pending active change.");
        LayoutProbe.CaptureWindow(dialog, Path.Combine(output, "bios-review.png"));
        Console.WriteLine($"PASS BIOS review: Disk {request.Target.DiskNumber}, System row: {value}");
    }
}

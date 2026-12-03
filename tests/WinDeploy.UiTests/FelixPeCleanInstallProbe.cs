using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Felix.Partition.Services.Native;
using Felix.WindowSetup.Core;
using Felix.WindowSetup.Services;
using Felix.WindowSetup.ViewModels;
using Felix.WindowSetup.Views;

namespace Felix.WindowSetup.UiTests;

internal static class FelixPeCleanInstallProbe
{
    public static void Run(string payload)
    {
        if (!PeEnvironment.IsWinPe || FirmwareDetector.Current() != FirmwareMode.UefiGpt)
            throw new InvalidOperationException("The clean GPT probe requires UEFI FelixPE.");
        var app = WpfTestHost.EnsureApp();
        _ = app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var exitCode = 0;
            try
            {
                await InstallAsync(Path.GetFullPath(payload));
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
    }

    private static async Task InstallAsync(string payload)
    {
        var vm = new WindowSetupViewModel { AnswerPath = Path.Combine(payload, "unattend.xml") };
        var window = new MainWindow(vm);
        window.Show();
        var output = Path.Combine(payload, "out");
        var expected = new[] { "win11.iso", "install.wim", "install.swm" }
            .Select(name => Path.Combine(payload, name)).ToArray();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            var dialog = window.OwnedWindows.OfType<FindSourceDialog>().SingleOrDefault();
            if (dialog is null || !dialog.IsLoaded || dialog.ViewModel.IsScanning) return;
            timer.Stop();
            try
            {
                FelixPeFindSourceProbe.SelectIso(dialog, expected);
                completion.SetResult();
            }
            catch (Exception error)
            {
                dialog.Close();
                completion.SetException(error);
            }
        };
        timer.Start();
        try
        {
            var find = (Button)window.FindName("FindSourceButton");
            _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                new Action(() => find.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            await completion.Task.WaitAsync(TimeSpan.FromMinutes(4));
        }
        finally
        {
            timer.Stop();
        }

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while ((!vm.Source.IsValid || vm.Source.ImagePath != expected[0]) && DateTime.UtcNow < deadline)
            await Task.Delay(250);
        if (!vm.Source.IsValid || vm.Source.ImagePath != expected[0])
            throw new InvalidOperationException("The main window did not accept the ISO selected in Find Source.");

        vm.Target.Mode = InstallTargetMode.EraseDisk;
        var target = vm.Target.Disks.Single(disk => disk.IsEnabled && disk.Facts.IsVirtual &&
            disk.Facts.Style == "RAW" && disk.Facts.Size == 64L * 1024 * 1024 * 1024);
        var letter = expected[0][0].ToString();
        var source = vm.Target.Disks.Single(disk => disk.Facts.Partitions.Any(p => p.Letter == letter));
        if (source.Block != DiskBlockReason.HoldsSetupFiles)
            throw new InvalidOperationException("The source disk must remain blocked.");
        vm.Target.SelectDiskForErase(target);
        var request = vm.CreateRequest();
        await FelixPeExistingInstallProbe.InstallAsync(window, request, output, review =>
        {
            if (review.ViewModel.Request.Target != request.Target ||
                review.ViewModel.Request.Source != request.Source ||
                request.Target.Mode != InstallTargetMode.EraseDisk ||
                request.Target.Firmware != FirmwareMode.UefiGpt ||
                request.Target.DiskId != target.Facts.Id ||
                review.ViewModel.Request.AutounattendPath != vm.AnswerPath)
                throw new InvalidOperationException("Unexpected clean GPT target or source.");

            var confirm = (Button)review.FindName("ConfirmButton");
            if (confirm.IsEnabled) throw new InvalidOperationException("Erase confirmation was already unlocked.");
            var input = (TextBox)review.FindName("DiskNumberBox");
            input.Text = target.Facts.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            review.UpdateLayout();
            if (!confirm.IsEnabled) throw new InvalidOperationException("Erase confirmation did not accept the selected disk number.");
            LayoutProbe.CaptureWindow(review, Path.Combine(output, "ui-install-review.png"));
            confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!review.Confirmed) throw new InvalidOperationException("Clean GPT review was not confirmed.");
            Console.WriteLine($"Selected ISO through the main window: {vm.Source.ImagePath}");
        });
    }
}

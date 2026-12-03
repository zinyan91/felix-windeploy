using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Felix.WindowSetup.Core;
using Felix.WindowSetup.ViewModels;
using Felix.WindowSetup.Views;

namespace Felix.WindowSetup.UiTests;

internal static class FelixPeExistingInstallProbe
{
    public static async Task RunAsync(WindowSetupViewModel vm, WindowSetupRequest expected, string output, Action<ReviewDialog>? confirm = null)
    {
        var window = new MainWindow(vm);
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        System.Collections.Specialized.NotifyCollectionChangedEventHandler? onRefresh = null;
        onRefresh = (_, args) =>
        {
            if (args.Action != System.Collections.Specialized.NotifyCollectionChangedAction.Add ||
                !vm.Target.Disks.Any(row => row.Facts.Id == expected.Target.DiskId))
                return;
            vm.Target.Disks.CollectionChanged -= onRefresh;
            initialized.TrySetResult();
        };
        vm.Target.Disks.CollectionChanged += onRefresh;
        try
        {
            window.Show();
            await initialized.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            vm.Target.Disks.CollectionChanged -= onRefresh;
        }
        window.UpdateLayout();
        var row = vm.Target.Disks.Single(disk => disk.Facts.Id == expected.Target.DiskId);
        var card = row.Cards.Single(partition => partition.Facts.Offset == expected.Target.WindowsPartition.Offset);
        var targetButton = FindTargetButton(window, card);
        if (targetButton is null || !targetButton.IsEnabled)
            throw new InvalidOperationException("The Windows partition button was not selectable.");
        targetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var recovery = (ComboBox)window.FindName("RecoveryRoleCombo");
        recovery.SelectedItem = vm.Target.RecoveryRoleOptions.Single(option => option.Partition is null);
        await InstallAsync(window, expected, output, confirm ?? (review => Confirm(review, expected, output)));
    }

    internal static async Task InstallAsync(MainWindow window, WindowSetupRequest expected, string output, Action<ReviewDialog> confirm)
    {
        var vm = window.ViewModel;
        var reviewCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            var review = window.OwnedWindows.OfType<ReviewDialog>().SingleOrDefault();
            if (review is null) return;

            timer.Stop();
            try
            {
                confirm(review);
                reviewCompletion.SetResult();
            }
            catch (Exception ex)
            {
                review.Close();
                reviewCompletion.SetException(ex);
            }
        };
        timer.Start();
        try
        {
            var start = (Button)window.FindName("StartButton");
            if (!start.IsEnabled)
                throw new InvalidOperationException("The main window Install button is disabled.");
            _ = window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
                new Action(() => start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent))));
            await reviewCompletion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            timer.Stop();
        }

        var deadline = DateTime.UtcNow.AddMinutes(9);
        while (vm.IsBusy || string.IsNullOrWhiteSpace(vm.InstallLogPath))
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException($"WinDeploy did not finish: {vm.CurrentStage} {vm.ProgressText}");
            await Task.Delay(250);
        }

        var journal = Path.Combine(vm.InstallLogPath, "journal.json");
        var savedJournal = Path.Combine(output, "ui-install-journal.json");
        File.Copy(journal, savedJournal);
        using var evidence = JsonDocument.Parse(await File.ReadAllTextAsync(savedJournal));
        var root = evidence.RootElement;
        if (root.GetProperty("Stage").GetString() != nameof(InstallRunStage.Completed) ||
            root.GetProperty("State").GetString() != nameof(InstallStageState.Completed) ||
            !root.GetProperty("WriteStarted").GetBoolean() ||
            !MatchesWrittenTarget(root.GetProperty("Target"), expected.Target))
            throw new InvalidOperationException("The UI installation journal did not confirm completion on the fixture disk.");

        Console.WriteLine("The main window confirmed and installed Windows on the reviewed target.");
    }

    private static bool MatchesWrittenTarget(JsonElement target, InstallTarget expected)
    {
        var diskId = target.GetProperty("DiskId").GetString();
        return target.GetProperty("DiskNumber").GetInt32() == expected.DiskNumber &&
            target.GetProperty("DiskSize").GetInt64() == expected.DiskSize &&
            (expected.Mode == InstallTargetMode.EraseDisk
                ? diskId?.StartsWith("GPT:", StringComparison.OrdinalIgnoreCase) == true
                : diskId == expected.DiskId);
    }

    private static Button? FindTargetButton(DependencyObject root, PartitionCardViewModel card)
    {
        if (root is Button button && ReferenceEquals(button.CommandParameter, card))
            return button;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (FindTargetButton(VisualTreeHelper.GetChild(root, i), card) is { } match)
                return match;
        }
        return null;
    }

    private static void Confirm(ReviewDialog dialog, WindowSetupRequest expected, string output)
    {
        var request = dialog.ViewModel.Request;
        var keep = dialog.ViewModel.Rows.Single(row => row.LabelKey == "WS_Review_Keep").Value;
        var button = (Button)dialog.FindName("ConfirmButton");
        if (request.Target != expected.Target || request.Source != expected.Source ||
            request.Target.Mode != InstallTargetMode.ExistingPartition ||
            request.AutounattendPath is not null ||
            request.Options is not { ClearBootMenu: false, CreateRecovery: false, BypassMicrosoftAccount: false, RestartWhenComplete: false } ||
            !button.IsEnabled ||
            !keep.Contains("Data", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Unexpected review: disk {request.Target.DiskId}, Windows {request.Target.WindowsPartition.Guid}, " +
                $"EFI {request.Target.EfiSystemPartition.Guid}, Recovery {request.Target.RecoveryPartition.Identity}, Keep {keep}.");

        dialog.UpdateLayout();
        LayoutProbe.CaptureWindow(dialog, Path.Combine(output, "ui-install-review.png"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (!dialog.Confirmed)
            throw new InvalidOperationException("The main window review did not accept the GPT target.");
        Console.WriteLine($"Confirmed the reviewed GPT target. Keep: {keep}");
    }
}

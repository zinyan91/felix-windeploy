using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Felix.Partition.Services.Native;
using Felix.WindowSetup.Views;

namespace Felix.WindowSetup.UiTests;

internal static class FelixPeFindSourceProbe
{
    public static void Run(string payload)
    {
        if (!PeEnvironment.IsWinPe)
            throw new InvalidOperationException("The Find Source probe requires FelixPE.");
        WpfTestHost.EnsureApp();
        var expected = new[] { "win11.iso", "install.wim", "install.swm" }
            .Select(name => Path.GetFullPath(Path.Combine(payload, name))).ToArray();
        var dialog = new FindSourceDialog();
        Exception? failure = null;
        var deadline = DateTime.UtcNow.AddMinutes(4);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            try
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException("Find Source did not finish.");
                if (!dialog.IsLoaded || dialog.ViewModel.IsScanning)
                    return;
                timer.Stop();
                SelectIso(dialog, expected);
            }
            catch (Exception ex)
            {
                failure = ex;
                timer.Stop();
                dialog.Close();
            }
        };

        try
        {
            timer.Start();
            dialog.ShowDialog();
        }
        finally
        {
            timer.Stop();
        }
        if (failure is not null)
            throw new InvalidOperationException("Find Source failed in FelixPE.", failure);
        if (!string.Equals(dialog.SelectedPath, expected[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Find Source button did not return the selected ISO.");
        Console.WriteLine("FelixPE Find Source dialog passed.");
    }

    internal static void SelectIso(FindSourceDialog dialog, string[] expected)
    {
        var list = (ListBox)dialog.FindName("ResultsList");
        var rows = list.Items.Cast<ViewModels.SourceCandidateRow>().ToArray();
        foreach (var row in rows)
            Console.WriteLine($"{row.Candidate.Kind}: {row.Candidate.Path} ({row.EditionCount} editions)");
        if (dialog.ViewModel.HasError ||
            expected.Any(path => !rows.Any(row => row.Candidate.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) ||
            rows.Any(row => row.FileName.Equals("boot.wim", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Find Source returned unexpected results. {dialog.ViewModel.ErrorMessage}");
        list.SelectedItem = rows.Single(row => row.Candidate.Path.Equals(expected[0], StringComparison.OrdinalIgnoreCase));
        var use = (Button)dialog.FindName("UseButton");
        if (!use.IsEnabled) throw new InvalidOperationException("The Find Source button is disabled.");
        use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }
}

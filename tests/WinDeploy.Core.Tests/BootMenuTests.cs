using Felix.WindowSetup.Core;

namespace Felix.WindowSetup.Core.Tests;

public static class BootMenuTests
{
    public static void Run()
    {
        var before = BootMenu.Parse("""
            identifier              {bootmgr}
            description             Windows Boot Manager
            device                  partition=S:

            identifier              {keep}
            description             Keep entry
            device                  partition=D:
            osdevice                partition=D:

            identifier              {default}
            description             Windows
            device                  partition=W:
            osdevice                partition=W:
            """);
        Assert(before.Count == 3, "bcd parse");
        Assert(before[0].Device == "partition=S:", "BCD device must retain the drive letter and colon");
        Assert(before[1].Device == "partition=D:" && before[1].OsDevice == "partition=D:", "Keep entry device and osdevice");
        var replaced = BootMenu.Missing(before, before.Take(2).ToArray(), "partition=W:");
        Assert(replaced.Count == 0, "missing entry for the formatted Windows partition is allowed");
        var missing = BootMenu.Missing(before, before.Where(entry => entry.Identifier != "{keep}").ToArray(), "partition=W:");
        Assert(missing.Count == 1 && missing[0].Identifier == "{keep}", "missing bcd entry");

        BcdEntry[] after = [before[0], before[1] with { OsDevice = "partition=W:" },
            before[2] with { Device = "partition=S:" }];
        Assert(BootMenu.Missing(before, after, "partition=W:").Count == 0, "entries still have their original ids");
        var redirected = BootMenu.Redirected(before, after, "partition=W:");
        Assert(redirected.Count == 1 && redirected[0].Identifier == "{keep}", "only preserved loader redirects block");
        Assert(!new InstallationVerificationResult(true, true, true, [], RedirectedBootEntries: ["{keep}"]).Succeeded,
            "a redirected loader must fail installation verification");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

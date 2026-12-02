using RandomEverywhereInstaller.App.Services;

namespace RandomEverywhereInstaller.App.Tests;

internal static partial class Program
{
    private static void InteractiveUserOwnershipIsEnforced()
    {
        const string user = "S-1-5-21-1-2-3-1001";
        const string admin = "S-1-5-21-1-2-3-1002";
        var ordinary = new InteractiveUserContext(user, user, false, true);
        Check(ordinary.CanUseProfile(), "Normal same-session user was rejected");
        Check(ordinary.CanUseProfile(allowElevation: true), "Verified ordinary helper was rejected");
        var elevatedOwner = ordinary with { Elevated = true };
        Check(!elevatedOwner.CanUseProfile(), "Elevated UI can still read/write user configuration");
        Check(elevatedOwner.CanUseProfile(allowElevation: true), "Same-user uninstall helper cannot pass explicit ownership gate");
        foreach (var rejected in new[]
        {
            ordinary with { EffectiveSid = admin }, ordinary with { ShellSid = null },
            ordinary with { SameSession = false }, ordinary with { Elevated = null },
            ordinary with { Error = "access denied" }, ordinary with { EffectiveSid = "", ShellSid = "" },
            ordinary with { EffectiveSid = "S-1-5-18", ShellSid = "S-1-5-18" },
            elevatedOwner with { EffectiveSid = admin }
        })
            Check(!rejected.CanUseProfile() && !rejected.CanUseProfile(allowElevation: true), "An unknown, service or alternate-account identity was authorized");
        // Actual capture is read-only and may legitimately be unavailable on a CI desktop.
        var captured = InteractiveUserContext.Capture();
        if (captured.CanUseProfile(allowElevation: true))
            Check(captured.SameSession && captured.EffectiveSid == captured.ShellSid, "Native probe did not establish same-session SID ownership");
        else Check(!captured.CanUseProfile(), "Failed native probe fell back to an unverified profile");
    }
}

namespace RandomEverywhereInstaller.Core.Updates;

/// <summary>The three levels a user can follow for program updates. Alpha is the widest, stable the narrowest.</summary>
public static class ReleaseRings
{
    public const string Stable = "stable";
    public const string Candidate = "candidate";
    public const string Alpha = "alpha";
    /// <summary>An alpha left without a successor for this long counts as a candidate.</summary>
    public static readonly TimeSpan AlphaLifetime = TimeSpan.FromDays(28);
    public static IReadOnlyList<string> All { get; } = [Stable, Candidate, Alpha];

    public static string Normalize(string? ring) => ring is Candidate or Alpha ? ring : Stable;

    /// <summary>True when a user following <paramref name="followed"/> is offered the builds of <paramref name="ring"/>.</summary>
    public static bool Includes(string followed, string ring) => Rank(ring) <= Rank(Normalize(followed));

    private static int Rank(string ring) => ring switch { Stable => 0, Candidate => 1, _ => 2 };
}

public enum ReleaseRingState { Empty, Available, Installed, Older }

/// <summary>What one level currently holds, and whether this installation may move to it.</summary>
public sealed record ReleaseRingBuild(string Ring, ApplicationUpdateInfo? Update, ReleaseRingState State)
{
    public bool IsNewer { get; init; }
}

namespace RandomEverywhereInstaller.Core.Installer;

/// <summary>A package boundary failure, not an audio-storage configuration error.</summary>
public sealed class PackagePathException(string packagePath, string reason, Exception? inner = null, string? previous = null, string? current = null)
    : IOException($"Package path blocked: {packagePath}. {reason}", inner)
{
    public string PackagePath { get; } = packagePath;
    public string? PreviousTarget { get; } = previous;
    public string? CurrentTarget { get; } = current;

    public static void RequireSameTarget(string logical, string previous, string current)
    {
        if (!current.Equals(previous, StringComparison.OrdinalIgnoreCase))
            throw new PackagePathException(logical, $"Link destination changed. Previous: {previous}; current: {current}",
                previous: previous, current: current);
    }

    public static PackagePathException? FindTargetChange(Exception? error)
    {
        if (error is PackagePathException { PreviousTarget: not null, CurrentTarget: not null } changed) return changed;
        if (error is AggregateException aggregate)
            return aggregate.InnerExceptions.Select(FindTargetChange).FirstOrDefault(change => change is not null);
        return error?.InnerException is { } inner ? FindTargetChange(inner) : null;
    }
}

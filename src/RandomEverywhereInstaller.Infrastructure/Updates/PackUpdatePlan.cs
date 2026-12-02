namespace RandomEverywhereInstaller.Infrastructure.Updates;

/// <summary>A voice text pack offered by the update page: its name, the English base version it was made for, its own version and whether its file could be read.</summary>
public sealed record PackPlanItem(string Name, int BaseVersion, int Published, bool Available);

/// <summary>
/// A translated pack is made for a version of the English base pack (issue 103). When the installed English pack is older, the adequate English
/// update joins the set and is installed first; a translation whose English prerequisite is not available is left out instead of being refused by the runtime.
/// </summary>
public static class PackUpdatePlan
{
    public static (IReadOnlyList<string> Install, IReadOnlyList<string> Skipped) WithEnglish(IReadOnlyList<PackPlanItem> selected, PackPlanItem? english, int installedEnglish)
    {
        bool IsEnglish(string name) => name.Equals("EN", StringComparison.OrdinalIgnoreCase);
        var chosen = selected.ToList();
        var skipped = new List<string>();
        foreach (var item in selected.Where(candidate => !IsEnglish(candidate.Name) && candidate.BaseVersion > 0))
        {
            if (installedEnglish >= item.BaseVersion || chosen.Any(other => IsEnglish(other.Name) && other.Available && other.Published >= item.BaseVersion)) continue;
            if (english is { Available: true } && english.Published >= item.BaseVersion && !chosen.Any(other => IsEnglish(other.Name))) chosen.Add(english);
            else { chosen.Remove(item); skipped.Add(item.Name + " (EN " + item.BaseVersion + ")"); }
        }
        return ([.. chosen.OrderBy(item => IsEnglish(item.Name) ? 0 : 1).Select(item => item.Name)], skipped);
    }
}

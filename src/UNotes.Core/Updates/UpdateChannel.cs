namespace UNotes.Core.Updates;

/// <summary>Release channels, ordered from most to least stable.</summary>
public enum UpdateChannel : byte
{
    Stable = 0,
    Beta = 1,
    Nightly = 2
}

/// <summary>
/// Channel rules shared by the updater and Settings. Every channel also receives builds from the
/// more stable ones, so a beta tester moves on to the stable release that supersedes their beta.
/// </summary>
public static class UpdateChannels
{
    /// <summary>
    /// Velopack channel name, which selects the releases.{name}.json feed.
    /// Stable must stay "win": every copy installed before channels existed reads that feed.
    /// </summary>
    public static string FeedName(this UpdateChannel channel) => channel switch
    {
        UpdateChannel.Beta => "beta",
        UpdateChannel.Nightly => "nightly",
        _ => "win"
    };

    public static IEnumerable<UpdateChannel> Sources(this UpdateChannel channel) =>
        Enum.GetValues<UpdateChannel>().Where(c => c <= channel);

    /// <summary>Channel a build belongs to, from its SemVer pre-release label.</summary>
    public static UpdateChannel FromVersion(string? version)
    {
        string core = (version ?? "").Split('+')[0];
        int dash = core.IndexOf('-');
        if (dash < 0) return UpdateChannel.Stable;
        return core[(dash + 1)..].StartsWith("nightly", StringComparison.OrdinalIgnoreCase)
            ? UpdateChannel.Nightly
            : UpdateChannel.Beta;
    }

    /// <summary>
    /// Picks the build to offer from the newest build of each source feed, or null when up to date.
    /// An older build is only offered when the installed one does not belong on the selected channel.
    /// </summary>
    public static T? SelectTarget<T>(
        UpdateChannel selected,
        string installedVersion,
        IEnumerable<T> candidates,
        Func<T, int> compareToInstalled,
        Comparison<T> compare) where T : class
    {
        T? newest = null;
        foreach (T candidate in candidates)
        {
            if (newest == null || compare(candidate, newest) > 0) newest = candidate;
        }
        if (newest == null) return null;

        int order = compareToInstalled(newest);
        if (order > 0) return newest;
        return order < 0 && FromVersion(installedVersion) > selected ? newest : null;
    }
}

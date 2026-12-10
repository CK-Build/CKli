namespace CKli.ArtifactHandler.Plugin;

/// <summary>
/// Outcome of <see cref="NuGetFeedClient.TryDeleteAsync"/>.
/// </summary>
public enum NuGetDeleteResult
{
    /// <summary>
    /// The package version has been deleted (or unlisted: this depends on the feed).
    /// </summary>
    Deleted,

    /// <summary>
    /// The package version is not on the feed: there is nothing to delete. This is a success.
    /// </summary>
    Absent,

    /// <summary>
    /// The feed refuses more deletions for now (too many requests): retry later.
    /// </summary>
    Throttled,

    /// <summary>
    /// The deletion failed. An error has been logged.
    /// </summary>
    Failed
}

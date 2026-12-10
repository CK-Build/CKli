using CK.Core;

namespace CKli.Core;

/// <summary>
/// Raised by the "ckli repo remove" command before anything is changed: a handler checks that the repository can
/// leave the World and calls <see cref="SetFailed"/> (after having logged the error) when it can't.
/// <para>
/// The <see cref="Repo"/> is loaded: the World's layout can't change while a Repo is loaded, the command removes the
/// repository from a new World once this event has been handled.
/// </para>
/// </summary>
public sealed class RepoRemovingEventArgs : WorldEventArgs
{
    readonly Repo _repo;
    readonly bool _allowAliveVersions;
    bool _success;

    internal RepoRemovingEventArgs( IActivityMonitor monitor,
                                    CKliEnv context,
                                    World world,
                                    Repo repo,
                                    bool allowAliveVersions )
        : base( monitor, context, world )
    {
        _repo = repo;
        _allowAliveVersions = allowAliveVersions;
        _success = true;
    }

    /// <summary>
    /// Gets the repository to remove.
    /// </summary>
    public Repo Repo => _repo;

    /// <summary>
    /// Gets whether "--allow-alive-versions" is specified: the repository is removed even when some of its published
    /// versions are still alive (they can no longer be fixed from this World). A handler should only warn.
    /// </summary>
    public bool AllowAliveVersions => _allowAliveVersions;

    /// <summary>
    /// Gets whether no handler has called <see cref="SetFailed"/>.
    /// </summary>
    public bool Success => _success;

    /// <summary>
    /// Signals that the repository must not be removed (the error must be logged): nothing is changed.
    /// </summary>
    public void SetFailed() => _success = false;
}

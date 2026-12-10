using CK.Core;
using LibGit2Sharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using LogLevel = CK.Core.LogLevel;

namespace CKli.Core;

/// <summary>
/// Encapsulates LibGit2Sharp <see cref="Repository"/>.
/// </summary>
public sealed partial class GitRepository : IDisposable
{
    static readonly StatusOptions _checkDirtyOptions = new StatusOptions() { IncludeIgnored = false };
    readonly GitRepositoryKey _repositoryKey;
    readonly Repository _git;
    readonly NormalizedPath _displayPath;
    readonly NormalizedPath _workingFolder;
    readonly HashSet<string> _deferredPushRefSpecs;
    Signature _committer;
    Signature? _author;

    GitRepository( GitRepositoryKey repositoryKey,
                   Signature committer,
                   Repository libRepository,
                   in NormalizedPath fullPath,
                   in NormalizedPath displayPath )
    {
        Throw.CheckNotNullArgument( committer );
        Throw.CheckNotNullArgument( repositoryKey );
        Throw.CheckNotNullArgument( libRepository );

        _repositoryKey = repositoryKey;
        _committer = committer;
        _git = libRepository;
        _workingFolder = fullPath;
        _displayPath = displayPath;
        _deferredPushRefSpecs = new HashSet<string>();

        // Bare repository has a null libRepository.Info.WorkingDirectory.
        Throw.CheckArgument( repositoryKey.IsBareRepository
                             || _workingFolder.Path.Equals( new NormalizedPath( libRepository.Info.WorkingDirectory ), StringComparison.OrdinalIgnoreCase ) );
        Throw.CheckArgument( _workingFolder.Path.EndsWith( _displayPath, StringComparison.OrdinalIgnoreCase ) );
        if( OperatingSystem.IsWindows() && !repositoryKey.IsBareRepository ) EnsureLongPaths( libRepository );
    }

    // On Windows, libgit2 fails on a path longer than 260 characters unless "core.longpaths" is true: the status
    // walk then fails on any untracked file deep enough (a Yarn install left by a branch switch). This sets it in
    // the repository's configuration when it doesn't define it, so that a fresh machine doesn't need the global
    // setting. An explicit value of the repository (even false) is kept.
    static void EnsureLongPaths( Repository r )
    {
        try
        {
            if( r.Config.Get<bool>( "core.longpaths", ConfigurationLevel.Local ) == null )
            {
                r.Config.Set( "core.longpaths", true, ConfigurationLevel.Local );
            }
        }
        catch( LibGit2SharpException )
        {
            // A configuration that cannot be written (read-only folder) is not an error: the status reports it.
        }
    }

    /// <summary>
    /// Disposes the LibGit repository.
    /// </summary>
    public void Dispose()
    {
        _git.Dispose();
    }

    /// <summary>
    /// Gets the <see cref="GitRepositoryKey"/>.
    /// </summary>
    public GitRepositoryKey RepositoryKey => _repositoryKey;

    /// <summary>
    /// The short path to display.
    /// </summary>
    public NormalizedPath DisplayPath => _displayPath;

    /// <summary>
    /// Gets the full physical path of the working folder.
    /// Same as LibGit's <see cref="RepositoryInformation.WorkingDirectory"/>.
    /// </summary>
    public NormalizedPath WorkingFolder => _workingFolder;

    /// <summary>
    /// Gets the current branch name (name of the repository's HEAD).
    /// </summary>
    public string CurrentBranchName => _git.Head.FriendlyName;

    /// <summary>
    /// Gets or sets the signature to use when modifying this repository.
    /// </summary>
    public Signature Committer
    {
        get => _committer;
        set
        {
            Throw.CheckNotNullArgument( value );
            _committer = value;
        }
    }

    /// <summary>
    /// Gets the author signature to use when modifying this repository: this is the configured signature
    /// with the current <see cref="Committer"/>'s date. If no author is configured at the git level, the Committer is used.
    /// </summary>
    public Signature Author => _author ??= _git.Config.BuildSignature( _committer.When ) ?? _committer;

    /// <summary>
    /// Gets a mutable set of ref specs (see <see href="https://git-scm.com/book/en/v2/Git-Internals-The-Refspec"/>)
    /// that will be implicitly pushed with the next push (can be <see cref="PushBranch(IActivityMonitor, Branch, bool)"/>,
    /// or <see cref="PushTags(IActivityMonitor, IEnumerable{string}, string)"/>, etc.). Once pushed, this list is cleared.
    /// <para>
    /// This has been designed to handle the update of the "ckli-repo" tag: instead of requiring each Repo initialization to
    /// systematically blindly push the "ckli-repo" tag (that costs and is 99.9% useless) or fetch the remote tags (that is a
    /// costly <c>git ls-remote</c> operation) to "cleverly" push the the "ckli-repo" only when needed, this deferring systematically
    /// pushes the local "ckli-repo" tag among the first other references to push.
    /// </para>
    /// <para>
    /// This enables purely local scenario without overhead and guaranties that the "ckli-repo" tag is properly initialized on
    /// any "ckli aware repository".
    /// </para>
    /// <para>
    /// This set lives in memory only: it is lost when the process ends without a push. This is deliberate: a failing process
    /// must not impact the remotes. Use <see cref="PersistentDeferredPushRefSpecs"/> for references that must be pushed
    /// even by a subsequent process.
    /// </para>
    /// </summary>
    public HashSet<string> DeferredPushRefSpecs => _deferredPushRefSpecs;

    /// <summary>
    /// Gets the LibGit2Sharp <see cref="Repository"/>.
    /// This should be used when the simplified API that this wrapper offers is not enough.
    /// <para>
    /// This object MUST NOT be disposed.
    /// </para>
    /// </summary>
    public Repository Repository => _git;

    /// <summary>
    /// Captures minimal status information.
    /// </summary>
    /// <param name="CurrentBranchName">
    /// The currently checked out branch.
    /// This is "(no branch)" when the repository is in a detached head state.
    /// </param>
    /// <param name="IsDirty">Whether the working folder is dirty.</param>
    /// <param name="CommitAhead">
    /// The number of commit that are ahead of the origin.
    /// 0 mean that there a no commit ahead of origin (there's nothing to push).
    /// Null if there is no origin (the branch is not tracked).
    /// </param>
    /// <param name="CommitBehind">
    /// Gets the number of commits that exist in origin but don't exist in this local one.
    /// 0 mean that there's no missing commit (there's nothing to pull).
    /// Null if there is no origin (the branch is not tracked).
    /// </param>
    public readonly record struct SimpleStatusInfo( string CurrentBranchName, bool IsDirty, int? CommitAhead, int? CommitBehind )
    {
        /// <summary>
        /// Gets whether this status is the <c>default</c>, uninitialized value.
        /// </summary>
        public bool IsDefault => CurrentBranchName == null;

        /// <summary>
        /// Gets whether the repository is in the detached head state.
        /// </summary>
        public bool IsDetachedHead => CurrentBranchName == "(no branch)";

        /// <summary>
        /// Gets whether the <see cref="CurrentBranchName"/> is tracked.
        /// </summary>
        [MemberNotNullWhen( true, nameof( CommitAhead ), nameof( CommitBehind ) )]
        public bool IsTracked => CommitAhead.HasValue;

        /// <summary>
        /// Gets the operation in progress in the working folder: a merge that waits for its commit, a rebase,
        /// a cherry-pick, etc. <see cref="CurrentOperation.None"/> most of the time.
        /// </summary>
        public CurrentOperation Operation { get; init; }

        /// <summary>
        /// Gets the number of files that are still conflicted (an <see cref="Operation"/> is in progress).
        /// </summary>
        public int ConflictCount { get; init; }

        /// <summary>
        /// Gets the error that prevented the status of the working folder from being read (typically a path too
        /// long in an untracked folder). When not null, <see cref="IsDirty"/> is true: a repository whose state is
        /// unknown is never considered clean.
        /// </summary>
        public string? StatusError { get; init; }
    }

    /// <summary>
    /// Gets a <see cref="SimpleStatusInfo"/> for this repository.
    /// This never throws because of the working folder: a status that cannot be read is
    /// the <see cref="SimpleStatusInfo.StatusError"/>.
    /// </summary>
    /// <returns>The simplified status info</returns>
    public SimpleStatusInfo GetSimpleStatusInfo()
    {
        var branchDetails = _git.Head.TrackingDetails;
        var operation = _git.Info.CurrentOperation;
        var status = TryRetrieveStatus( out var error );
        return new SimpleStatusInfo()
        {
            CurrentBranchName = _git.Head.FriendlyName,
            CommitAhead = branchDetails.AheadBy,
            CommitBehind = branchDetails.BehindBy,
            IsDirty = status?.IsDirty ?? true,
            Operation = operation,
            ConflictCount = operation == CurrentOperation.None || status == null ? 0 : status.Count( e => (e.State & FileStatus.Conflicted) != 0 ),
            StatusError = error
        };
    }

    // The status walk of libgit2 fails on the working folder's content (a path too long, an unreadable file):
    // this is an error of this repository, not of the command that reads it.
    RepositoryStatus? TryRetrieveStatus( out string? error )
    {
        try
        {
            error = null;
            return _git.RetrieveStatus( _checkDirtyOptions );
        }
        catch( LibGit2SharpException ex )
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>
    /// Checks that the current head is a clean commit (working directory is clean and no staging files exists)
    /// and that no operation (a merge, a rebase, etc.) is in progress: the error tells which one and how many
    /// conflicts remain.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True if the current head is clean, false otherwise.</returns>
    public bool CheckCleanCommit( IActivityMonitor monitor )
    {
        var status = TryRetrieveStatus( out var error );
        if( status == null )
        {
            monitor.Error( $"The status of repository '{DisplayPath}' cannot be read ({CurrentBranchName}): {error}" );
            return false;
        }
        var operation = _git.Info.CurrentOperation;
        if( operation != CurrentOperation.None )
        {
            int conflicts = status.Count( e => (e.State & FileStatus.Conflicted) != 0 );
            var todo = conflicts == 0
                        ? "its conflicts are resolved: commit it (or abort it)"
                        : $"{conflicts} conflict(s) remain: resolve them and commit it (or abort it)";
            monitor.Error( $"Repository '{DisplayPath}' has a {operation.ToString().ToLowerInvariant()} in progress ({CurrentBranchName}): {todo}." );
            return false;
        }
        if( status.IsDirty )
        {
            monitor.Error( $"Repository '{DisplayPath}' has uncommitted changes ({CurrentBranchName})." );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Gets the LibGitRepository's <see cref="Branch"/> of the given branch or null if the branch
    /// doesn't exist locally and in the "origin" remote.
    /// <para>
    /// If the remote "origin" exists, it is created locally and tracks the origin remote branch.
    /// This supports the "Automatic Remote Origin Branch Association Strategy": any existing local branch (refs/heads/XXX) that is
    /// currently not tracking and for which a "origin" branch ("refs/remotes/origin/XXX") exists is automatically configured to
    /// track it.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="branchName">The branch name. Must not be null or white space.</param>
    /// <param name="missingLocalAndRemote">
    /// By default a warning is emitted if the branch doesn't exist locally nor on the origin.
    /// Use <see cref="LogLevel.None"/> to not warn.
    /// </param>
    /// <returns>The branch or null.</returns>
    public Branch? GetBranch( IActivityMonitor monitor, string branchName, LogLevel missingLocalAndRemote = LogLevel.Warn )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( branchName );
        return DoGetBranch( monitor, _git, branchName, missingLocalAndRemote, _displayPath );
    }

    static Branch? DoGetBranch( IActivityMonitor monitor,
                                Repository r,
                                string branchName,
                                LogLevel missingLocalAndRemote,
                                string repoDisplayName )
    {
        var b = r.Branches[branchName];
        if( b == null )
        {
            string remoteName = "origin/" + branchName;
            var remote = r.Branches[remoteName];
            if( remote == null )
            {
                if( missingLocalAndRemote != LogLevel.None )
                {
                    monitor.Log( missingLocalAndRemote, $"Repository '{repoDisplayName}': Both local '{branchName}' and remote '{remoteName}' not found." );
                }
                return null;
            }
            monitor.Info( $"Creating local branch on remote '{remoteName}' in repository '{repoDisplayName}'." );
            b = r.Branches.Add( branchName, remote.Tip );
            b = r.Branches.Update( b, u => u.TrackedBranch = remote.CanonicalName );
        }
        return b;
    }

    static Branch DoEnsureBranch( IActivityMonitor monitor,
                                  Repository r,
                                  string branchName,
                                  LogLevel createLocalLogLevel,
                                  string repoDisplayName,
                                  Commit? initialTip )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( branchName );
        var b = DoGetBranch( monitor, r, branchName, LogLevel.Warn, repoDisplayName );
        if( b == null )
        {
            monitor.Log( createLocalLogLevel, $"Branch '{branchName}' in '{repoDisplayName}' does not exist. Creating purely local branch." ); ;
            b = initialTip != null
                    ? r.CreateBranch( branchName, initialTip )
                    : r.CreateBranch( branchName );
        }
        return b;
    }

    /// <summary>
    /// Ensures that a local branch exists. If a remote branch from the 'origin' remote is known locally
    /// it will be associated as the tracked branch.
    /// <para>
    /// If the branch is created without a remote, it will point at the <paramref name="initialTip"/> or the current head's commit.
    /// The branch is guaranteed to exist but the <see cref="CurrentBranchName"/> stays where it is.
    /// Use <see cref="Checkout(IActivityMonitor, Branch, bool, bool, bool)"/> to switch the head onto the branch.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="branchName">The branch name.</param>
    /// <param name="createLocalLogLevel">Log level to log branch creation.</param>
    /// <param name="initialTip">Optional initial commit that supersedes the current head's commit when specified.</param>
    /// <returns>The branch.</returns>
    public Branch EnsureBranch( IActivityMonitor monitor, string branchName, LogLevel createLocalLogLevel = LogLevel.Info, Commit? initialTip = null )
    {
        return DoEnsureBranch( monitor, _git, branchName, createLocalLogLevel, DisplayPath, initialTip );
    }

    /// <summary>
    /// First calls <see cref="EnsureBranch(IActivityMonitor, string, LogLevel, LibGit2Sharp.Commit?)"/> and then attempts
    /// to <see cref="MergeTrackedBranch(IActivityMonitor, ref Branch, bool)"/> and calls
    /// <see cref="MergeBranchContent(IActivityMonitor, ref Branch, LibGit2Sharp.Commit)"/> with the <paramref name="baseCommit"/> if
    /// it is specified.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="branchName">The branch name to ensure.</param>
    /// <param name="createLocalLogLevel">Log level to log branch creation.</param>
    /// <param name="baseCommit">Optional commit that must be integrated.</param>
    /// <returns>The branch on success, null on error.</returns>
    public Branch? EnsureIntegratedBranch( IActivityMonitor monitor,
                                           string branchName,
                                           Commit? baseCommit,
                                           LogLevel createLocalLogLevel = LogLevel.Info )
    {
        var b = DoEnsureBranch( monitor, _git, branchName, createLocalLogLevel, DisplayPath, baseCommit );
        if( b.TrackedBranch != null )
        {
            if( !MergeTrackedBranch( monitor, ref b ) )
            {
                return null;
            }
        }
        if( baseCommit != null )
        {
            if( !MergeBranchContent( monitor, ref b, baseCommit ) )
            {
                return null;
            }
        }
        return b;
    }

    /// <summary>
    /// Gets whether the head can be amended: the current branch
    /// is not tracked or the current commit is ahead of the remote branch.
    /// </summary>
    public bool CanAmendCommit => (_git.Head.TrackingDetails.AheadBy ?? 1) > 0;

    /// <summary>
    /// Fetches 'origin' (or all remotes) branches and optionally tags into this repository.
    /// <para>
    /// This uses the configured "fetch" ref specs (in the '.git/configuration' file) that defaults
    /// (for the default 'origin' remote) to the single "+refs/heads/*:refs/remotes/origin/*".
    /// See <see href="https://git-scm.com/book/en/v2/Git-Internals-The-Refspec"/>.
    /// <list type="bullet">
    ///     <item>When <paramref name="branchSpec"/> is null or empty. The ref specs are used as-is.</item>
    ///     <item>
    ///     When <paramref name="branchSpec"/> is specified. The '*' in all the ref specs are replaced with the branchSpec string,
    ///     whatever it is: it may end with a '*' (partial globs) to cover more than one branch.
    ///     </item>
    /// </list>
    /// This is a simple mechanism but powerful enough for our needs.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="withTags">
    /// Specify whether tags that point to fetched objects must be fetched from remote (uses <see cref="TagFetchMode.Auto"/>).
    /// When true, locally modified tags are lost.
    /// </param>
    /// <param name="branchSpec">Optional branch specification. Example: "fix/v3.*".</param>
    /// <param name="prune">
    /// By default, remote tracking branches are deleted when they disappeared from the remote. This doesn't delete the
    /// local branch that may track it: "refs/remotes/origin/XXX" is deleted, but if the local "refs/heads/XXX" has been
    /// created, it still exists (but is no more tracking the remote branch).
    /// <para>
    /// There's little to no reason to not use this default: the Automatic Remote Origin Branch Association Strategy (AROBAS)
    /// relies on this behavior.
    /// </para>
    /// </param>
    /// <param name="cancellation">Optional cancellation token.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FetchRemoteBranches( IActivityMonitor monitor,
                                     bool withTags,
                                     string? branchSpec = null,
                                     bool prune = true,
                                     CancellationToken cancellation = default )
    {
        if( string.IsNullOrEmpty( branchSpec ) )
        {
            branchSpec = null;
        }
        using( monitor.OpenInfo( $"Fetching {(branchSpec == null ? "all ": "")
                                   }branches {(branchSpec != null ? $"like '{branchSpec}' " : "")
                                   }from '{DisplayPath
                                   }' origin with{(withTags ? "" : "out")} tags." ) )
        {
            try
            {
                var remote = _git.Network.Remotes["origin"];
                if( remote == null )
                {
                    monitor.Error( $"No remote 'origin' for repository '{_displayPath}'." );
                    return false;
                }
                if( cancellation.IsCancellationRequested
                    || !_repositoryKey.AccessKey.GetReadCredentials( monitor, out var creds ) )
                {
                    return false;
                }
                IEnumerable<string> refSpecs = remote.FetchRefSpecs.Select( x => x.Specification );
                if( branchSpec != null )
                {
                    refSpecs = refSpecs.Select( r => r.Replace( "*", branchSpec ) );
                }
                Commands.Fetch( _git, remote.Name, refSpecs, new FetchOptions()
                {
                    CredentialsProvider = ( url, user, types ) => creds,
                    Prune = prune,
                    TagFetchMode = withTags ? TagFetchMode.Auto : TagFetchMode.None,
                    OnProgress = _ => !cancellation.IsCancellationRequested,
                    OnTransferProgress = _ => !cancellation.IsCancellationRequested,
                    OnUpdateTips = ( _, _, _ ) => !cancellation.IsCancellationRequested,
                }, null );
                if( prune )
                {
                    // AROBAS here, the .git/config file still declares the association:
                    // [branch "test"]
	                //    remote = origin
	                //    merge = refs/heads/test
                    foreach( var b in _git.Branches )
                    {
                        var tracked = b.TrackedBranch;
                        if( tracked != null && tracked.Reference.TargetIdentifier == null )
                        {
                            // Doomed association: suppress it.
                            _git.Branches.Update( b, u => u.TrackedBranch = null );
                        }
                    }
                }
                return true;
            }
            catch( Exception ex )
            {
                // Avoid error dump if cancelled. We may miss "real exception" but we don't care.
                // This skips LibGit2Sharp's UserCancelledException.
                if( !cancellation.IsCancellationRequested )
                {
                    monitor.Error( $"Error while fetching '{_displayPath}'. This requires a manual fix.", ex );
                }
                return false;
            }
        }
    }

    /// <summary>
    /// Fetches a branch from its remote if possible.
    /// <list type="bullet">
    ///     <item>
    ///     If the branch doesn't exist yet, a local branch bound to its 'origin' remote is created.
    ///     If the remote branch doesn't exist, the output <paramref name="branch"/> is null and this is not an error:
    ///     if you want the local branch to exist, call <see cref="EnsureBranch(IActivityMonitor, string, LogLevel, LibGit2Sharp.Commit?)"/>
    ///     before.
    ///     </item>
    ///     <item>
    ///     If the local branch exists but is not tracked, the 'origin' remote is looked up for this branch and if it
    ///     exists on the remote, the output <paramref name="branch"/> is updated with the tracked branch.
    ///     </item>
    ///     <item>
    ///     If the branch exists and is already tracked (whatever the remote is), the output <paramref name="branch"/>
    ///     is updated with the tracked branch.
    ///     </item>
    /// </list>
    /// This doesn't create a local branch if the branch doesn't already exist locally or in the 'origin' remote.
    /// The output <paramref name="branch"/> is up-to-date: it can be null when the branch doesn't exist, and its <see cref="Branch.TrackedBranch"/>
    /// can be null and even can become null if the tracked branch disappeared from the remote.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branchName">The human friendly branch name.</param>
    /// <param name="withTags">True to fetch the tags that point to any fetched object. False to not retrieve any remote tag.</param>
    /// <param name="branch">On success, contains an up-to-date branch instance.</param>
    /// <param name="cancellation">Optional cancellation token.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FetchRemoteBranch( IActivityMonitor monitor, string branchName, bool withTags, out Branch? branch, CancellationToken cancellation = default )
    {
        branch = GetBranch( monitor, branchName, LogLevel.None );
        if( branch == null )
        {
            // The branch doesn't exist locally (as a local branch or as a known "origin/" branch).
            // We try to fetch the remote branch from 'origin' and then use GetBranch to create it
            // if it has been found on the 'origin' remote.
            if( !FetchFromOrigin( monitor, branchName, withTags, cancellation ) )
            {
                branch = null;
                return false;
            }
            branch = GetBranch( monitor, branchName, LogLevel.None );
            return true;
        }
        else
        {
            var tracked = branch.TrackedBranch;
            if( tracked == null )
            {
                // The branch exists locally but is not bound to a tracked branch.
                // Same as above, we try to fetch the 'origin' one.
                if( !FetchFromOrigin( monitor, branchName, withTags, cancellation ) )
                {
                    // On error, we let the local branch instance be returned.
                    return false;
                }
                // We bind the branch if the remote 'origin' has been found. 
                tracked = _git.Branches[$"refs/remotes/origin/{branchName}"];
                if( tracked != null )
                {
                    branch = _git.Branches.Update( branch, u => u.TrackedBranch = tracked.CanonicalName );
                }
                return true;
            }
            else if( tracked.Reference.IsRemoteTrackingBranch )
            {
                // The branch is a "refs/remotes/" branch.
                if( !DoFetch( monitor, this, tracked.RemoteName, branch.CanonicalName, tracked.CanonicalName, withTags, cancellation ) )
                {
                    return false;
                }
                // We rebind the tracked branch: if it doesn't exist anymore on the the remote,
                // this clears the association.
                tracked = _git.Branches[tracked.CanonicalName];
                branch = _git.Branches.Update( branch, u => u.TrackedBranch = tracked?.CanonicalName );
                return true;
            }
            else
            {
                // The branch tracks a non remote branch: we cannot "fetch" anything.
                return true;
            }
        }

        bool FetchFromOrigin( IActivityMonitor monitor, string branchName, bool withTags, CancellationToken cancellation )
        {
            return DoFetch( monitor,
                            this,
                            "origin",
                            src: $"refs/heads/{branchName}",
                            dst: $"refs/remotes/origin/{branchName}",
                            withTags,
                            cancellation );
        }

        static bool DoFetch( IActivityMonitor monitor,
                             GitRepository r,
                             string remoteName,
                             string src,
                             string dst,
                             bool withTags,
                             CancellationToken cancellation )
        {
            var refSpec = $"+{src}:{dst}";
            try
            {
                if( cancellation.IsCancellationRequested
                    || !r._repositoryKey.AccessKey.GetReadCredentials( monitor, out var creds ) )
                {
                    return false;
                }
                Commands.Fetch( r._git, remoteName, [refSpec], new FetchOptions()
                {
                    CredentialsProvider = ( url, user, types ) => creds,
                    TagFetchMode = withTags ? TagFetchMode.Auto : TagFetchMode.None,
                    OnProgress = _ => !cancellation.IsCancellationRequested,
                    OnTransferProgress = _ => !cancellation.IsCancellationRequested,
                    OnUpdateTips = ( _, _, _ ) => !cancellation.IsCancellationRequested,
                }, null );
            }
            catch( Exception ex )
            {
                // Avoid error dump if cancelled. We may miss "real exception" but we don't care.
                // This skips LibGit2Sharp's UserCancelledException.
                if( !cancellation.IsCancellationRequested )
                {
                    monitor.Error( $"Error while fetching '{refSpec}'.", ex );
                }
                return false;
            }
            return true;
        }

    }

    /// <summary>
    /// Checks out the specified local branch.
    /// If the current head has the same <see cref="Reference.CanonicalName"/>, nothing is done.
    /// <para>
    /// If the <paramref name="localBranch"/> is a remote branch this throws an <see cref="ArgumentException"/>:
    /// we should never check out a remote branch, only a local branch (that may track a remote one).
    /// </para>
    /// <para>
    /// By default (<paramref name="force"/> is false), the working folder must be clean:
    /// <see cref="CheckCleanCommit(IActivityMonitor)"/> is called.
    /// </para>
    /// <para>
    /// By default (<paramref name="deleteUntracked"/> is true), untracked files are deleted from the working folder
    /// but ignored files are kept (<paramref name="deleteIgnored"/> is false).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="localBranch">The local branch to check out.</param>
    /// <param name="force">True to allow the working folder to initially be dirty (local modifications will be lost).</param>
    /// <param name="deleteUntracked">False to keep the untracked files.</param>
    /// <param name="deleteIgnored">
    /// True to delete the ignored files. This defaults to false for 2 reasons:
    /// <list type="number">
    ///     <item>Enumerating the ignored entries can be costly (think to an ignored node_modules).</item>
    ///     <item>This is useful to obtain a pristine working folder. Usually, ignored files don't harm.</item>
    /// </list>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool Checkout( IActivityMonitor monitor,
                          Branch localBranch,
                          bool force = false,
                          bool deleteUntracked = true,
                          bool deleteIgnored = false )
    {
        Throw.CheckArgument( !localBranch.Reference.IsRemoteTrackingBranch );

        if( _git.Head.CanonicalName == localBranch.CanonicalName )
        {
            return true;
        }
        return DoCheckout( monitor, force, deleteUntracked, deleteIgnored, localBranch.FriendlyName, ( r, o ) => Commands.Checkout( r, localBranch, o ) );
    }

    /// <summary>
    /// Checks out the specified commit: the repository is in a "detached head" state.
    /// If the current head is already detached on the <paramref name="commit"/> (and not on a branch), nothing is done.
    /// <para>
    /// By default (<paramref name="force"/> is false), the working folder must be clean:
    /// <see cref="CheckCleanCommit(IActivityMonitor)"/> is called.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="commit">The commit to check out.</param>
    /// <param name="force">True to allow the working folder to initially be dirty (local modifications will be lost).</param>
    /// <param name="deleteUntracked">False to keep the untracked files.</param>
    /// <param name="deleteIgnored">
    /// True to delete the ignored files. This defaults to false for 2 reasons:
    /// <list type="number">
    ///     <item>Enumerating the ignored entries can be costly (think to an ignored node_modules).</item>
    ///     <item>This is useful to obtain a pristine working folder. Usually, ignored files don't harm.</item>
    /// </list>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool Checkout( IActivityMonitor monitor,
                          Commit commit,
                          bool force = false,
                          bool deleteUntracked = true,
                          bool deleteIgnored = false )
    {
        var head = _git.Head;
        if( head.Reference.CanonicalName == "HEAD" && head.Tip.Sha == commit.Sha  )
        {
            return true;
        }
        return DoCheckout( monitor, force, deleteUntracked, deleteIgnored, commit.Sha, ( r, o ) => Commands.Checkout( r, commit, o ) );
    }

    bool DoCheckout( IActivityMonitor monitor,
                     bool force,
                     bool deleteUntracked,
                     bool deleteIgnored,
                     string name,
                     Action<Repository, CheckoutOptions> checkout )
    {
        if( !force && !CheckCleanCommit( monitor ) )
        {
            return false;
        }
        try
        {
            checkout( _git, new CheckoutOptions { CheckoutModifiers = force ? CheckoutModifiers.Force : CheckoutModifiers.None } );
            // The checkout is done: a failed clean up doesn't fail it, but it must be visible. The files that the
            // previous branch ignored are untracked on this one (a Yarn install, bin/, obj/, nested test repositories):
            // when they are not deleted, the repository is dirty and the commands that need a clean one refuse.
            if( (deleteUntracked || deleteIgnored)
                && (!ResetHard( monitor, out var failedDelete, deleteUntracked, deleteIgnored ) || failedDelete != null) )
            {
                monitor.Warn( $"""
                    Checked out '{DisplayPath}/{name}' but the files left by the previous branch could not all be deleted: the repository is dirty.
                    Delete them with 'git clean -fd' ('git clean -ffd' when there are nested git repositories) in '{_workingFolder}'.
                    """ );
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"Checking out '{DisplayPath}/{name}' failed.", ex );
            return false;
        }
    }

    /// <summary>
    /// Gets the LibGit <see cref="Remote"/> and <see cref="UsernamePasswordCredentials"/> to use for a
    /// network operation.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="remoteName">The remote name.</param>
    /// <param name="forWrite">True to obtain the write credentials, false for reading.</param>
    /// <param name="remote">The remote on success.</param>
    /// <param name="creds">The credentials to use: can be null if no credentials are required.</param>
    /// <returns>True on success, false on error.</returns>
    public bool GetRemote( IActivityMonitor monitor,
                           string remoteName,
                           bool forWrite,
                           [NotNullWhen( true )] out Remote? remote,
                           out UsernamePasswordCredentials? creds )
    {
        if( forWrite )
        {
            if( !_repositoryKey.AccessKey.GetWriteCredentials( monitor, out creds ) )
            {
                remote = null;
                return false;
            }
        }
        else
        {
            if( !_repositoryKey.AccessKey.GetReadCredentials( monitor, out creds ) )
            {
                remote = null;
                return false;
            }
        }
        remote = _git.Network.Remotes[remoteName];
        if( remote == null )
        {
            monitor.Error( $"""
                    Unknown remote '{remoteName}'.
                    Defined remotes are: '{_git.Network.Remotes.Select( r => r.Name ).Concatenate("', '")}'.
                    """ );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Calls <see cref="MergeTrackedBranch(IActivityMonitor, ref Branch)"/> for each branch of
    /// <see cref="GetTrackedBranches(IActivityMonitor, bool, string?)"/>.
    /// <para>
    /// This (the MergeTrackedBranch method actually) handles the currently checked out branch transparently.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="continueOnError">True to continue on error.</param>
    /// <param name="fromAllRemotes">True to consider all remotes, not only 'origin'.</param>
    /// <param name="branchSpec">
    /// Optional branch name filter that applies to the local branch name. Example: "fix/v3.*".
    /// See <see cref="FetchRemoteBranches(IActivityMonitor, bool, string?, bool, CancellationToken)"/>.
    /// </param>
    /// <returns>True on success, false otherwise.</returns>
    public bool MergeRemoteBranches( IActivityMonitor monitor, bool continueOnError = false, bool fromAllRemotes = false, string? branchSpec = null )
    {
        bool success = true;
        foreach( var b in GetTrackedBranches( monitor, fromAllRemotes, branchSpec ) )
        {
            var refB = b;
            success &= MergeTrackedBranch( monitor, ref refB );
            if( !success && !continueOnError ) return false;
        }
        return success;
    }

    /// <summary>
    /// Gets the local branches that track a remote branch on 'origin' (or on any remote if <paramref name="fromAllRemotes"/>
    /// is true): these are the branches that a pull merges.
    /// <para>
    /// This supports the "Automatic Remote Origin Branch Association Strategy" (AROBAS): any existing local branch (refs/heads/XXX) that
    /// is currently not tracking and for which a "origin" branch ("refs/remotes/origin/XXX") exists is automatically configured to track it.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="fromAllRemotes">True to consider all remotes, not only 'origin'.</param>
    /// <param name="branchSpec">
    /// Optional branch name filter that applies to the local branch name. Example: "fix/v3.*".
    /// See <see cref="FetchRemoteBranches(IActivityMonitor, bool, string?, bool, CancellationToken)"/>.
    /// </param>
    /// <returns>The tracking branches.</returns>
    public List<Branch> GetTrackedBranches( IActivityMonitor monitor, bool fromAllRemotes = false, string? branchSpec = null )
    {
        if( string.IsNullOrEmpty( branchSpec ) )
        {
            branchSpec = null;
        }
        var result = new List<Branch>();
        var snapshot = _git.Branches.ToDictionary( b => b.CanonicalName );
        // First pass on all the branches that have an associated tracked branch:
        // - The ones that are tracking a "refs/remote/" branch (that satisfies the optional branchSpec) are selected.
        // - The local and tracked branches are removed from the dictionary (they have been handled).
        foreach( var b in snapshot.Values.ToArray() )
        {
            var tracked = b.TrackedBranch;
            if( tracked != null )
            {
                snapshot.Remove( b.CanonicalName );
                snapshot.Remove( tracked.CanonicalName );
                if( tracked.CanonicalName.StartsWith( "refs/remotes/", StringComparison.Ordinal )
                    && (fromAllRemotes || tracked.CanonicalName.StartsWith( "refs/remotes/origin/", StringComparison.Ordinal ))
                    && (branchSpec == null || FilterBranchSpec( branchSpec, b.CanonicalName )) )
                {
                    result.Add( b );
                }
            }
        }
        // Handles "Automatic Remote Origin Branch Association Strategy" in unhandled branches.
        foreach( var (name, branch) in snapshot )
        {
            var n = name.AsSpan();
            if( n.StartsWith( "refs/remotes/origin/", StringComparison.Ordinal ) )
            {
                Throw.DebugAssert( "refs/remotes/origin/".Length == 20 );
                var localName = $"refs/heads/{n.Slice( 20 )}";
                if( snapshot.TryGetValue( localName, out var b ) )
                {
                    Throw.DebugAssert( b.TrackedBranch == null );
                    if( branchSpec == null || FilterBranchSpec( branchSpec, b.CanonicalName ) )
                    {
                        b = _git.Branches.Update( b, u => u.TrackedBranch = name );
                        monitor.Info( $"Creating local branch on remote 'origin/{n.Slice( 20 )}' in repository '{_displayPath}'." );
                        result.Add( b );
                    }
                }
            }
        }
        return result;

        static bool FilterBranchSpec( ReadOnlySpan<char> branchSpec, ReadOnlySpan<char> n )
        {
            Throw.DebugAssert( n.StartsWith( "refs/heads/" ) );
            n = n.Slice( 11 );
            if( branchSpec[^1] == '*' )
            {
                return n.StartsWith( branchSpec[0..^2] );
            }
            return n.Equals( branchSpec, StringComparison.Ordinal );
        }
    }

    /// <summary>
    /// Merges the <see cref="Branch.TrackedBranch"/> into its tracking <paramref name="branch"/>
    /// with <see cref="MergeBranch(IActivityMonitor, ref Branch, Branch)"/>: on success, the tracked branch's
    /// tip is reachable from the <paramref name="branch"/>, even when the two tips have the same content.
    /// The branch's <see cref="Branch.IsTracking"/> must be true otherwise an <see cref="ArgumentException"/> is thrown.
    /// <para>
    /// This method can handle local tracked branch even if it is mainly used with remote branches.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branch">The local branch. This is updated to the new Branch instance on success.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeTrackedBranch( IActivityMonitor monitor, ref Branch branch )
    {
        Throw.CheckArgument( branch.TrackedBranch != null );
        return MergeBranch( monitor, ref branch, branch.TrackedBranch );
    }

    /// <summary>
    /// Tries to merge <paramref name="other"/> into <paramref name="branch"/>. There must be no conflict.
    /// <para>
    /// On success, the <paramref name="other"/>'s tip is reachable from <paramref name="branch"/>: the branch is
    /// fast-forwarded when it is behind, and a merge commit is created when the two have diverged, even if the
    /// two tips have the same content (the merge commit is then "empty"). To not integrate commits that bring no
    /// change, use <see cref="MergeBranchContent(IActivityMonitor, ref Branch, Branch)"/>.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branch">The target branch (that will be moved on success).</param>
    /// <param name="other">The branch to merge.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeBranch( IActivityMonitor monitor, ref Branch branch, Branch other )
    {
        return DoMergeBranch( monitor, ref branch, other, skipSameContent: false );
    }

    /// <summary>
    /// Tries to merge <paramref name="commit"/> into <paramref name="branch"/>. There must be no conflict.
    /// <para>
    /// On success, the <paramref name="commit"/> is reachable from <paramref name="branch"/>: the branch is
    /// fast-forwarded when it is behind, and a merge commit is created when the two have diverged, even if the
    /// branch's tip and the commit have the same content (the merge commit is then "empty"). To not integrate
    /// commits that bring no change, use <see cref="MergeBranchContent(IActivityMonitor, ref Branch, Commit)"/>.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branch">The target branch (that will be moved on success).</param>
    /// <param name="commit">The commit to integrate.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeBranch( IActivityMonitor monitor, ref Branch branch, Commit commit )
    {
        return DoMergeBranch( monitor, ref branch, commit, skipSameContent: false );
    }

    /// <summary>
    /// Tries to merge the content of <paramref name="other"/> into <paramref name="branch"/>. There must be no conflict.
    /// <para>
    /// Unlike <see cref="MergeBranch(IActivityMonitor, ref Branch, Branch)"/>, when the two tips have diverged and have
    /// the same content, no empty merge commit is created: the <paramref name="branch"/> is left as-is and
    /// <paramref name="other"/> doesn't become part of its history - unless <paramref name="other"/> brings a tagged
    /// commit: the empty merge commit is then created so that the tag is in the branch's history.
    /// A fast-forward creates no commit and is always done, whatever the content.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branch">The target branch (that will be moved on success).</param>
    /// <param name="other">The branch to merge.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeBranchContent( IActivityMonitor monitor, ref Branch branch, Branch other )
    {
        return DoMergeBranch( monitor, ref branch, other, skipSameContent: true );
    }

    /// <summary>
    /// Tries to merge the content of <paramref name="commit"/> into <paramref name="branch"/>. There must be no conflict.
    /// <para>
    /// Unlike <see cref="MergeBranch(IActivityMonitor, ref Branch, Commit)"/>, when the branch's tip and the commit have
    /// diverged and have the same content, no empty merge commit is created: the <paramref name="branch"/> is left as-is
    /// and <paramref name="commit"/> doesn't become part of its history - unless <paramref name="commit"/> brings a tagged
    /// commit: the empty merge commit is then created so that the tag is in the branch's history.
    /// A fast-forward creates no commit and is always done, whatever the content.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="branch">The target branch (that will be moved on success).</param>
    /// <param name="commit">The commit to integrate.</param>
    /// <returns>True on success, false on error.</returns>
    public bool MergeBranchContent( IActivityMonitor monitor, ref Branch branch, Commit commit )
    {
        return DoMergeBranch( monitor, ref branch, commit, skipSameContent: true );
    }

    // The single decision of every merge of "other" into "target" (MergeBranch, MergeBranchContent, PredictMerge):
    // - UpToDate when "other" is already reachable from "target" or, with skipSameContent, when the two have
    //   diverged with the same content and "other" brings no tagged commit (no empty merge commit is created).
    // - FastForward when "target" is behind "other". The history comes first: a fast-forward creates no commit, so it
    //   is never skipped, even when the two tips have the same content. Skipping it would leave the commits of "other"
    //   out of the branch: a "dev/" branch holding only a "Producing 'vX' from unchanged head." commit would be
    //   integrated without it and then deleted, orphaning the version tag it carries.
    // - Merge otherwise: a merge commit is needed (it is empty when the two have the same content).
    MergeOutcome GetMergeKind( Commit target, Commit other, bool skipSameContent )
    {
        var d = _git.ObjectDatabase.CalculateHistoryDivergence( other, target );
        if( d?.AheadBy is 0 ) return MergeOutcome.UpToDate;
        if( d?.BehindBy is 0 ) return MergeOutcome.FastForward;
        // Unless "other" brings a tagged commit: like a fast-forward, skipping it would leave the version tag out of
        // the target's history.
        if( skipSameContent && target.Tree.Sha == other.Tree.Sha && !BringsTaggedCommit( target, other ) )
        {
            return MergeOutcome.UpToDate;
        }
        return MergeOutcome.Merge;
    }

    // True when a commit reachable from "other" but not from "target" carries a tag: merging "other" is then
    // required even when the content is the same, otherwise the tag is not in the target's history.
    internal bool BringsTaggedCommit( Commit target, Commit other )
    {
        var tagged = new HashSet<string>();
        foreach( var t in _git.Tags )
        {
            if( t.PeeledTarget is Commit c ) tagged.Add( c.Sha );
        }
        if( tagged.Count == 0 ) return false;
        var brought = _git.Commits.QueryBy( new CommitFilter { IncludeReachableFrom = other, ExcludeReachableFrom = target } );
        return brought.Any( c => tagged.Contains( c.Sha ) );
    }

    bool DoMergeBranch( IActivityMonitor monitor, ref Branch branch, Branch other, bool skipSameContent )
    {
        Throw.CheckNotNullArgument( other );
        if( other.IsCurrentRepositoryHead && !CheckCleanCommit( monitor ) )
        {
            return false;
        }
        return DoMergeBranch( monitor, ref branch, other.Tip, $"branch '{other.FriendlyName}'", skipSameContent );
    }

    bool DoMergeBranch( IActivityMonitor monitor, ref Branch branch, Commit commit, bool skipSameContent )
    {
        Throw.CheckNotNullArgument( commit );
        return DoMergeBranch( monitor, ref branch, commit, $"commit '{commit.Id.Sha.AsSpan( 0, 7 )} {commit.MessageShort}'", skipSameContent );
    }

    bool DoMergeBranch( IActivityMonitor monitor, ref Branch branch, Commit otherTip, string otherName, bool skipSameContent )
    {
        if( branch.Tip.Sha == otherTip.Sha )
        {
            return true;
        }
        bool isHead = branch.IsCurrentRepositoryHead;
        if( isHead && !CheckCleanCommit( monitor ) )
        {
            return false;
        }
        var localName = branch.FriendlyName;
        Exception? exception = null;
        try
        {
            var c = CreateMergeCommit( this, branch, otherTip, otherName, skipSameContent );
            if( c != null )
            {
                // No-op: the branch doesn't move.
                if( c.Sha == branch.Tip.Sha )
                {
                    return true;
                }
                if( isHead )
                {
                    // Before updating the branch, we need to detach the head.
                    // We do this as a no-op for the file system: the Tree is the same.
                    Commands.Checkout( _git, branch.Tip );
                }
                branch = _git.Branches.Add( localName, c, allowOverwrite: true );
                monitor.Trace( c.Sha == otherTip.Sha
                                ? $"Branch '{localName}' has been fast-forwarded to {otherName} in '{DisplayPath}'."
                                : $"The {otherName} has been merged into '{localName}' in '{DisplayPath}'." );
                if( isHead )
                {
                    branch = Commands.Checkout( _git, branch );
                }
                return true;
            }
        }
        catch( Exception ex )
        {
            exception = ex;
        }
        monitor.Error( $"""
            Failed merging {otherName} into '{localName}' in '{DisplayPath}'.
            This must be fixed manually.
            """, exception );
        return false;

        static Commit? CreateMergeCommit( GitRepository git,
                                          Branch branch,
                                          Commit otherTip,
                                          string trackedName,
                                          bool skipSameContent )
        {
            switch( git.GetMergeKind( branch.Tip, otherTip, skipSameContent ) )
            {
                // No-op: otherTip is already reachable from branch, or there is no content to merge.
                case MergeOutcome.UpToDate: return branch.Tip;
                // Fast-forward "branch" to "otherTip".
                case MergeOutcome.FastForward: return otherTip;
            }
            // This creates a merge commit, even if the two tips have the same content (the merge commit
            // is then empty) when skipSameContent is false.
            var result = git.Repository.ObjectDatabase.MergeCommits( branch.Tip, otherTip, new MergeTreeOptions() { SkipReuc = true, FailOnConflict = true } );
            return result.Tree == null
                    ? null
                    : git.Repository.ObjectDatabase.CreateCommit( git.Author,
                                                                    git.Committer,
                                                                    $"Merged {trackedName}.",
                                                                    result.Tree,
                                                                    [branch.Tip, otherTip],
                                                                    prettifyMessage: true );
        }
    }

    /// <summary>
    /// Deletes a branch, including its <see cref="Branch.TrackedBranch"/> and/or its remote counterpart (see <see cref="DeleteGitBranchMode"/>).
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="local">The branch to delete.</param>
    /// <param name="mode">Delete the <see cref="Branch.TrackedBranch"/> and/or the remote branch on the tracked's <see cref="Branch.RemoteName"/>.</param>
    /// <returns>True on success, false on error.</returns>
    public bool DeleteBranch( IActivityMonitor monitor, Branch local, DeleteGitBranchMode mode )
    {
        try
        {
            bool success = true;
            if( mode != DeleteGitBranchMode.LocalOnly )
            {
                var t = local.TrackedBranch;
                if( t != null )
                {
                    bool remoteRemoved = false;
                    if( mode == DeleteGitBranchMode.WithTrackedAndRemoteBranch )
                    {
                        var remoteName = t.RemoteName;
                        if( remoteName != null )
                        {
                            if( !GetRemote( monitor, remoteName, forWrite: true, out var remote, out var creds )
                                || !Push( monitor, remote, creds, [$":{t.UpstreamBranchCanonicalName}"] ) )
                            {
                                return false;
                            }
                            remoteRemoved = true;
                        }
                    }
                    // The remote branch may be gone (deleted and pruned by a fetch) while the local branch still tracks
                    // it: deleting is idempotent, there's nothing to remove then.
                    if( !remoteRemoved && _git.Refs[t.CanonicalName] != null )
                    {
                        _git.Branches.Remove( t );
                    }
                }
            }
            _git.Branches.Remove( local );
            return success;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While deleting branch '{local.FriendlyName}' in '{DisplayPath}'.", ex );
            return false;
        }
    }

    /// <summary>
    /// Pushes the local's <see cref="Branch.TrackedBranch"/> to its remote.
    /// <para>
    /// if the <see cref="Branch.TrackedBranch"/> exists, its <see cref="Branch.RemoteName"/> must not be null
    /// otherwise it is an error.
    /// </para>
    /// <para>
    /// If the <paramref name="localBranch"/> is a remote branch this throws a <see cref="ArgumentException"/>.
    /// </para>
    /// <para>
    /// Whenever possible, a branch should always been fetched and merged before being pushed.
    /// </para>
    /// <para>
    /// If <paramref name="autoCreateRemoteBranch"/> is true and the association has been created, the <paramref name="localBranch"/>
    /// is not updated (it is not a by-ref parameter): the Branch instance is dirty and should be refreshed.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="localBranch">The local branch to push.</param>
    /// <param name="autoCreateRemoteBranch">
    /// True create the 'origin' remote branch if the branch has no tracked branch.
    /// <para>
    /// Caution: Before using this, the branch (or branches) should have been fetched to avoid merge conflicts.
    /// </para>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool PushBranch( IActivityMonitor monitor, Branch localBranch, bool autoCreateRemoteBranch )
    {
        Throw.CheckArgument( !localBranch.Reference.IsRemoteTrackingBranch );

        var branchName = localBranch.FriendlyName;
        if( IsLocalOnlyRefName( branchName ) )
        {
            // This is an explicit push request: it is an error. Doing it here also avoids creating the remote
            // tracking association that autoCreateRemoteBranch sets up below.
            monitor.Error( $"Branch '{DisplayPath}/{branchName}' cannot be pushed: 'local/' and 'building/' references must never appear on a remote." );
            return false;
        }
        using( monitor.OpenInfo( $"Pushing branch '{DisplayPath}/{branchName}'." ) )
        {
            string? remoteName = null;
            var tracked = localBranch.TrackedBranch;
            if( tracked == null )
            {
                if( !autoCreateRemoteBranch )
                {
                    monitor.Error( $"Branch '{branchName}' has no tracked branch." );
                    return false;
                }
                monitor.Warn( $"Branch '{branchName}' has no tracked branch. Creating branch 'origin/{branchName}'." );
                remoteName = "origin";
                localBranch = _git.Branches.Update( localBranch, u => { u.Remote = remoteName; u.UpstreamBranch = localBranch.CanonicalName; } );
            }
            else if( (remoteName = tracked.RemoteName) == null )
            {
                monitor.Error( $"Branch '{branchName}' tracks branch '{tracked.CanonicalName}' that is not a remote branch." );
                return false;
            }
            // Skip push? Not a brilliant idea when using short-lived branches: the remote may have lost it
            // and it should be resurected.
            //
            // When the branch has been "autoCreateRemoteBranch", then this is null: the branch will be pushed.
            //   int? aheadBy = localBranch.TrackingDetails.AheadBy;
            //   if( aheadBy.HasValue && aheadBy.Value == 0 )
            //   {
            //       monitor.CloseGroup( "Tracked branch is on the same commit. Push skipped." );
            //       return true;
            //   }
            return GetRemote( monitor, remoteName, forWrite: true, out var remote, out var creds )
                   && Push( monitor, remote, creds, [$"{localBranch.CanonicalName}:{localBranch.CanonicalName}"] );
        }
    }

    /// <summary>
    /// Gets whether a reference name is in the "local/" or "building/" namespace: such references are purely
    /// local build artifacts that must never be pushed to a remote.
    /// <para>
    /// The name can be canonic (like "refs/tags/local/v1.0.0" or "refs/heads/building/xxx") or a friendly name
    /// (like "local/v1.0.0"): a "refs/{category}/" prefix is skipped.
    /// </para>
    /// </summary>
    /// <param name="refName">The reference name to test.</param>
    /// <returns>True if this reference must never appear on a remote.</returns>
    public static bool IsLocalOnlyRefName( ReadOnlySpan<char> refName )
    {
        if( refName.StartsWith( "refs/", StringComparison.Ordinal ) )
        {
            refName = refName.Slice( 5 );
            int idxCategory = refName.IndexOf( '/' );
            if( idxCategory >= 0 ) refName = refName.Slice( idxCategory + 1 );
        }
        return refName.StartsWith( "local/", StringComparison.Ordinal )
               || refName.StartsWith( "building/", StringComparison.Ordinal );
    }

    /// <summary>
    /// Gets whether a push ref spec must be refused because its destination is a <see cref="IsLocalOnlyRefName(ReadOnlySpan{char})"/>
    /// reference or contains a wildcard (a wildcard cannot be proved to exclude such references).
    /// <para>
    /// Deletions (ref specs with an empty source like ":refs/tags/local/v1.0.0") are never refused: removing a
    /// reference from a remote is always allowed.
    /// </para>
    /// </summary>
    /// <param name="refSpec">The push ref spec to test.</param>
    /// <returns>True if this ref spec must not be pushed.</returns>
    public static bool IsRefusedPushRefSpec( ReadOnlySpan<char> refSpec )
    {
        // Skips the "force" marker and considers the destination: the right part of the ':' separator when it
        // exists, the whole spec otherwise (Git then pushes to the same reference name).
        if( refSpec.Length > 0 && refSpec[0] == '+' ) refSpec = refSpec.Slice( 1 );
        int idxSeparator = refSpec.LastIndexOf( ':' );
        if( idxSeparator >= 0 )
        {
            // An empty source is a deletion.
            if( idxSeparator == 0 ) return false;
            refSpec = refSpec.Slice( idxSeparator + 1 );
        }
        return refSpec.Contains( '*' ) || IsLocalOnlyRefName( refSpec );
    }

    /// <summary>
    /// Low level push method that must be used whenever possible as this handles the <see cref="DeferredPushRefSpecs"/>
    /// and the <see cref="PersistentDeferredPushRefSpecs"/>.
    /// <para>
    /// Ref specs for which <see cref="IsRefusedPushRefSpec(ReadOnlySpan{char})"/> is true are skipped (with a warning):
    /// this is the single place that guaranties that no "local/" or "building/" reference can ever reach a remote.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="remote">The target remote.</param>
    /// <param name="creds">The credentials to use. See <see cref="GetRemote(IActivityMonitor, string, bool, out Remote?, out UsernamePasswordCredentials?)"/>.</param>
    /// <param name="pushRefSpecs">The ref specs to push.</param>
    /// <returns>True on success, false on error.</returns>
    public bool Push( IActivityMonitor monitor, Remote remote, UsernamePasswordCredentials? creds, IEnumerable<string> pushRefSpecs )
    {
        _deferredPushRefSpecs.AddRange( pushRefSpecs );
        // This is the single low level push: filtering here guaranties that no "local/" or "building/" reference
        // can ever reach a remote. Such references are purely local build artifacts that the other side recomputes:
        // pushing them is useless at best and harmful at worst (a pushed "local/" version tag breaks the fix branch
        // adoption of 'ckli fix start').
        // They are skipped instead of failing the push and are removed from the DeferredPushRefSpecs: a deferred
        // spec that must not be pushed must neither break nor be retried by every subsequent push. Commands that
        // explicitly name the reference to push (ckli tag push, ckli branch push) reject it before reaching this.
        _deferredPushRefSpecs.RemoveWhere( SkipRefused );
        // The persistent ones are checked when added: this is defensive (the file may have been edited).
        var persistent = GetPersistentDeferredPushRefSpecs();
        if( persistent.RemoveWhere( SkipRefused ) > 0 && !SavePersistentDeferredPushRefSpecs( monitor ) )
        {
            return false;
        }
        var refSpecs = persistent.Count == 0 ? _deferredPushRefSpecs : _deferredPushRefSpecs.Union( persistent ).ToHashSet();
        if( refSpecs.Count == 0 )
        {
            monitor.Trace( $"Nothing to push in '{DisplayPath}'." );
            return true;
        }
        var commonLogMsg = $"'{DisplayPath}' references '{refSpecs.Concatenate( "', '" )}'";
        using( monitor.OpenTrace( $"Pushing {commonLogMsg}." ) )
        {
            try
            {
                // Take no risk: consider that the error callback can be called concurrently
                // and that there may be more than one error.
                ConcurrentBag<string> errors = new ConcurrentBag<string>();
                var options = new PushOptions()
                {
                    CredentialsProvider = ( url, user, types ) => creds,
                    OnPushStatusError = ( e ) =>
                    {
                        errors.Add( $"""
                            Error while pushing ref '{e.Reference}':
                            {e.Message}
                            """ );
                    }
                };
                _git.Network.Push( remote, refSpecs, options );
                if( !errors.IsEmpty )
                {
                    monitor.Error( $"""
                While pushing {commonLogMsg}':
                {errors.Concatenate( Environment.NewLine )}
                """ );
                    monitor.CloseGroup( $"{errors.Count} errors." );
                    return false;
                }
                _deferredPushRefSpecs.Clear();
                if( persistent.Count > 0 )
                {
                    persistent.Clear();
                    return SavePersistentDeferredPushRefSpecs( monitor );
                }
                return true;
            }
            catch( Exception ex )
            {
                monitor.Error( $"While pushing {commonLogMsg}.", ex );
                return false;
            }
        }

        bool SkipRefused( string spec )
        {
            if( !IsRefusedPushRefSpec( spec ) ) return false;
            monitor.Warn( $"Skipping push of '{spec}' in '{DisplayPath}': 'local/' and 'building/' references must never be pushed (nor wildcards that may match them)." );
            return true;
        }
    }

    /// <summary>
    /// Commits any pending changes. By default, no commit is created if there's nothing to commit.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="commitMessage">
    /// Required commit message.
    /// This is ignored when the <see cref="CommitBehavior.AmendIfPossibleAndKeepPreviousMessage"/> value is used and <see cref="CanAmendCommit"/> is true.
    /// </param>
    /// <param name="commitBehavior">
    /// Whether <see cref="AmendCommit"/> must be called or a empty commit must be created when there's nothing to commit.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public CommitResult Commit( IActivityMonitor monitor, string commitMessage, CommitBehavior commitBehavior = CommitBehavior.CreateNewCommit )
    {
        if( commitBehavior != CommitBehavior.CreateNewCommit
            && commitBehavior != CommitBehavior.CreateEmptyCommit
            && CanAmendCommit )
        {
            Func<string, string>? modified = null;
            switch( commitBehavior )
            {
                case CommitBehavior.AmendIfPossibleAndKeepPreviousMessage:
                    modified = p => p;
                    break;
                case CommitBehavior.AmendIfPossibleAndAppendPreviousMessage:
                    Throw.CheckNotNullOrWhiteSpaceArgument( commitMessage );
                    modified = p => $"{commitMessage}{Environment.NewLine}(...){Environment.NewLine}{p}";
                    break;
                case CommitBehavior.AmendIfPossibleAndPrependPreviousMessage:
                    Throw.CheckNotNullOrWhiteSpaceArgument( commitMessage );
                    modified = p => $"{p}{Environment.NewLine}(...){Environment.NewLine}{commitMessage}";
                    break;
                case CommitBehavior.AmendIfPossibleAndOverwritePreviousMessage:
                    Throw.CheckNotNullOrWhiteSpaceArgument( commitMessage );
                    modified = p => commitMessage;
                    break;
                default:
                    Throw.NotSupportedException();
                    break;
            }
            return AmendCommit( monitor, modified );
        }
        Throw.CheckNotNullOrWhiteSpaceArgument( commitMessage );
        using( monitor.OpenInfo( $"Committing changes in '{DisplayPath}' (branch '{CurrentBranchName}')." ) )
        {
            Commands.Stage( _git, "*" );
            var s = _git.RetrieveStatus( _checkDirtyOptions );
            if( !s.IsDirty )
            {
                if( commitBehavior == CommitBehavior.CreateNewCommit )
                {
                    monitor.CloseGroup( "Working folder is up-to-date." );
                    return CommitResult.NoChanges;
                }
                Throw.DebugAssert( commitBehavior == CommitBehavior.CreateEmptyCommit );
                _git.Commit( commitMessage, Author, _committer, new CommitOptions { AllowEmptyCommit = true } );
                monitor.CloseGroup( "Empty commit created." );
                return CommitResult.Committed;
            }
            _git.Commit( commitMessage, Author, _committer );
            return CommitResult.Committed;
        }
    }

    /// <summary>
    /// Amends the current commit, optionally changing its message and/or its date.
    /// <see cref="CanAmendCommit"/> must be true otherwise an <see cref="InvalidOperationException"/> is thrown.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="editMessage">
    /// Optional message transformer. By returning null, the operation is canceled and false is returned.
    /// </param>
    /// <param name="allowEmptyCommit">
    /// By default, nothing is done if working folder is up to date.
    /// True will force an amended commit with the changed message even if the working folder is clean.
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public CommitResult AmendCommit( IActivityMonitor monitor,
                                     Func<string, string>? editMessage = null,
                                     bool allowEmptyCommit = false )
    {
        if( !CanAmendCommit ) throw new InvalidOperationException( nameof( CanAmendCommit ) );
        using( monitor.OpenInfo( $"Amending Commit in '{DisplayPath}' (branch '{CurrentBranchName}')." ) )
        {
            var message = _git.Head.Tip.Message;
            if( editMessage != null ) message = editMessage( message );
            if( String.IsNullOrWhiteSpace( message ) )
            {
                monitor.CloseGroup( "Canceled by empty message." );
                return CommitResult.Error;
            }
            Commands.Stage( _git, "*" );
            var s = _git.RetrieveStatus( _checkDirtyOptions );
            bool hasChange = s.IsDirty;
            if( !s.IsDirty )
            {
                if( allowEmptyCommit )
                {
                    bool messageUpdate = message != _git.Head.Tip.Message;
                    if( messageUpdate )
                    {
                        monitor.Info( "Only updating message." );
                    }
                    else allowEmptyCommit = false;
                }
                if( !allowEmptyCommit )
                {
                    monitor.CloseGroup( "Working folder is up-to-date." );
                    return CommitResult.NoChanges;
                }
            }
            var options = new CommitOptions { AmendPreviousCommit = true, AllowEmptyCommit = true };
            _git.Commit( message, Author, _committer, options );
            return CommitResult.Amended;
        }
    }

    /// <summary>
    /// Resets the index to the tree recorded by the commit, updates the working directory to
    /// match the content of the index and by default tries to removes untracked (but not ignored) files and folders.
    /// <para>
    /// When removing of an untracked or ignored file fails, this returns true, warnings are emitted and
    /// <paramref name="failedDelete"/> is not null and contains the paths relative to
    /// the <see cref="WorkingFolder"/> that failed to be deleted.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="failedDelete">Outputs the untracked files or folders that remains on the file system.</param>
    /// <param name="deleteUntracked">False to keep the untracked files.</param>
    /// <param name="deleteIgnored">
    /// True to delete the ignored files. This defaults to false for 2 reasons:
    /// <list type="number">
    ///     <item>Enumerating the ignored entries can be costly (think to an ignored node_modules).</item>
    ///     <item>This is useful to obtain a pristine working folder. Usually, ignored files don't harm.</item>
    /// </list>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool ResetHard( IActivityMonitor monitor,
                           out List<string>? failedDelete,
                           bool deleteUntracked = true,
                           bool deleteIgnored = false )
    {
        using var _ = monitor.OpenInfo( $"Hard reset of '{DisplayPath}'." );
        failedDelete = null;
        try
        {
            _git.Reset( ResetMode.Hard );
            if( deleteUntracked || deleteIgnored )
            {
                var status = _git.RetrieveStatus( new StatusOptions
                {
                    IncludeUntracked = deleteUntracked,
                    DetectRenamesInIndex = false,
                    IncludeIgnored = deleteIgnored
                } );
                foreach( var e in status.Ignored.Concat( status.Untracked ) )
                {
                    var eName = e.FilePath;
                    var fullPath = Path.Combine( _workingFolder, eName );
                    if( !(eName[^1] == '/'
                            ? FileHelper.DeleteFolder( monitor, fullPath )
                            : FileHelper.DeleteFile( monitor, fullPath )) )
                    {
                        failedDelete ??= new List<string>();
                        failedDelete.Add( eName );
                    }
                }
                if( failedDelete != null )
                {
                    monitor.Warn( $"""
                        Failed to delete untracked or ignored files or folders:
                        {failedDelete.Concatenate( Environment.NewLine )}
                        """ );
                }
                FileHelper.DeleteEmptyFoldersBelow( monitor, _workingFolder, LogLevel.Warn );
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( ex );
            return false;
        }
    }

    /// <summary>
    /// Helper that computes the greatest number of commits between 2 commits: the <paramref name="baseCommit"/> must be
    /// reachable from <paramref name="target"/> otherwise -1 is returned.
    /// <para>
    /// This uses the <see cref="Commit.Committer"/>'s <see cref="Signature.When"/> to avoid useless traversal
    /// of the commit's graph. We use a 30 minutes margin (as if <paramref name="baseCommit"/> has been committed
    /// half an hour earlier).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="baseCommit">The base commit (oldest one).</param>
    /// <param name="target">The newest commit.</param>
    /// <returns>Greatest number of commits or -1 if <paramref name="baseCommit"/> is not reachable from <paramref name="target"/>.</returns>
    public int ComputeCommitDepth( IActivityMonitor monitor, Commit baseCommit, Commit target )
    {
        Throw.CheckArgument( ((IBelongToARepository)baseCommit).Repository == Repository
                              && ((IBelongToARepository)target).Repository == Repository );
        // We take a 1/2 hour margin on the cut: this may handle clock drift and/or minor manual changes or adjustments.
        var timeLimit = baseCommit.Committer.When.UtcDateTime.AddMinutes( -30 );
        if( target.Committer.When.UtcDateTime < timeLimit )
        {
            monitor.Warn( $"Unable to compute commit depth in '{DisplayPath}': the target commit '{target}' is older than the base commit '{baseCommit}'." );
            return -1;
        }

        var baseCommitSha = baseCommit.Sha;
        var cache = new Dictionary<string, int> { { baseCommitSha, 0 } };
        return ComputeCommitDepth( baseCommitSha, baseCommit.Committer.When.UtcDateTime.AddMinutes( -30 ), target, cache );

        static int ComputeCommitDepth( string baseCommitSha, DateTime baseCommitWhen, Commit target, Dictionary<string, int> cache )
        {
            var targetSha = target.Sha;
            if( !cache.TryGetValue( targetSha, out int d ) )
            {
                d = -1;
                if( target.Committer.When.UtcDateTime >= baseCommitWhen )
                {
                    // The depth is the longest path to the base: a parent that doesn't reach it (-1) is ignored.
                    // (Comparing dP to d, the depth already incremented, ignored a parent one commit deeper than the
                    // first one: a merge commit got the depth of its child.)
                    foreach( var p in target.Parents )
                    {
                        int dP = ComputeCommitDepth( baseCommitSha, baseCommitWhen, p, cache );
                        if( dP >= 0 && dP + 1 > d )
                        {
                            d = dP + 1;
                        }
                    }
                }
                cache.Add( targetSha, d );
            }
            return d;
        }
    }

    /// <summary>
    /// Checks out the specified branch, creating it if it doesn't exist and by default fetch-merge from the remote if
    /// it's a tracking branch.
    /// <para>
    /// This doesn't pull the remote tags: local tags are preserved.
    /// </para>
    /// <list type="number">
    ///     <item>
    ///     If the current branch name is <paramref name="branchName"/>, it is fetch-merged from the remote (unless <paramref name="skipFetchMerge"/>
    ///     is true or it is not a tracking branch).
    ///     </item>
    ///     <item>Otherwise, the working folder must be clean (<see cref="CheckCleanCommit(IActivityMonitor)"/>).</item>
    ///     <item>
    ///     If the local branch already exists, it is checked out and fetch-merged from the remote (unless <paramref name="skipFetchMerge"/>
    ///     is true or it is not a tracking branch).
    ///     </item>
    ///     <item>
    ///     Else (the local branch doesn't exist), all branches from 'origin' are fetched, a local branch is created
    ///     (an tracks its remote branch if it exists) and it is checked out.
    ///     </item>
    /// </list>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="branchName">The branch name.</param>
    /// <param name="skipFetchMerge">True to NOT fetch-merge the head once checked out.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FullCheckout( IActivityMonitor monitor, string branchName, bool skipFetchMerge = false )
    {
        try
        {
            if( CurrentBranchName != branchName )
            {
                if( !CheckCleanCommit( monitor ) ) return false;
                var b = DoGetBranch( monitor, _git, branchName, LogLevel.None, _displayPath );
                if( b == null )
                {
                    if( !FetchRemoteBranches( monitor, withTags: false ) )
                    {
                        return false;
                    }
                    b = DoEnsureBranch( monitor, _git, branchName, LogLevel.Warn, _displayPath, null );
                    // Either the branch has been created from its remote fetched branch, or it has been created
                    // as a local branch (as there's no remote branch): in both cases, we can skip the pull.
                    skipFetchMerge = true;
                }
                monitor.Info( $"Checking out {branchName} (leaving {CurrentBranchName})." );
                Commands.Checkout( _git, b );
            }
            if( skipFetchMerge || _git.Head.TrackedBranch == null )
            {
                return true;
            }
            return skipFetchMerge || FetchMergeHead( monitor );
        }
        catch( Exception ex )
        {
            monitor.Fatal( "Unexpected error. Manual fix should be required.", ex );
            return false;
        }
    }

    /// <summary>
    /// Fetch-Merges (pulls) the current head from its tracked remote branch.
    /// Any merge conflict is an error with <see cref="MergeFileFavor.Normal"/> and this is the safest mode.
    /// Choosing one of other flavors will not trigger a conflict error.
    /// <para>
    /// Tags that point to the remote branch will be retrieved and will replace locally defined tags if they point
    /// to the same object. If a local tag points to a different object, this will be an error.
    /// To prevent this, <see cref="GetDiffTags(IActivityMonitor, out GitTagInfo.Diff?, string)"/> can be used
    /// to handle conflicting tags before calling this method.
    /// </para>
    /// <para>
    /// If the current head has no associated tracking branch, nothing is done. 
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="mergeFileFavor">How merge must be done.</param>
    /// <param name="fastForwardStrategy">The fast forward strategy to apply.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FetchMergeHead( IActivityMonitor monitor,
                                MergeFileFavor mergeFileFavor = MergeFileFavor.Normal,
                                FastForwardStrategy fastForwardStrategy = FastForwardStrategy.Default )
    {
        return FetchMergeHead( monitor, out _, mergeFileFavor, fastForwardStrategy );
    }

    /// <summary>
    /// Same as <see cref="FetchMergeHead(IActivityMonitor, MergeFileFavor, FastForwardStrategy)"/> but also
    /// returns the paths that a merge commit changed in the working folder.
    /// <para>
    /// <paramref name="mergedPaths"/> is empty unless a merge commit has been created: when the head was up to
    /// date or has been fast-forwarded, every file is exactly what one side committed. Otherwise, these are the
    /// files that differ between the previous head and the merge commit, relative to the <see cref="WorkingFolder"/>
    /// (a renamed file appears with both its old and its new path).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="mergedPaths">The paths changed by the merge commit.</param>
    /// <param name="mergeFileFavor">How merge must be done.</param>
    /// <param name="fastForwardStrategy">The fast forward strategy to apply.</param>
    /// <returns>True on success, false on error.</returns>
    public bool FetchMergeHead( IActivityMonitor monitor,
                                out ImmutableArray<NormalizedPath> mergedPaths,
                                MergeFileFavor mergeFileFavor = MergeFileFavor.Normal,
                                FastForwardStrategy fastForwardStrategy = FastForwardStrategy.Default )
    {
        mergedPaths = ImmutableArray<NormalizedPath>.Empty;
        if( _git.Head.TrackedBranch == null )
        {
            monitor.Warn( $"There is no tracking branch for the '{DisplayPath}/{CurrentBranchName}' branch. Skip pulling from the remote." );
            return true;
        }

        if( !_repositoryKey.AccessKey.GetReadCredentials( monitor, out var creds ) )
        {
            return false;
        }

        try
        {
            var before = _git.Head.Tip;
            var result = Commands.Pull( _git, _committer, new PullOptions
            {
                FetchOptions = new FetchOptions
                {
                    // We don't want ALL the tags (GIT_REMOTE_DOWNLOAD_TAGS_ALL), only the
                    // tags that point to objects retrieved during this fetch (GIT_REMOTE_DOWNLOAD_TAGS_AUTO).
                    TagFetchMode = TagFetchMode.Auto,
                    CredentialsProvider = ( url, user, types ) => creds
                },
                MergeOptions = new MergeOptions
                {
                    MergeFileFavor = mergeFileFavor,
                    CommitOnSuccess = true,
                    FailOnConflict = true,
                    FastForwardStrategy = fastForwardStrategy,
                    SkipReuc = true
                }
            } );
            if( result.Status == MergeStatus.Conflicts )
            {
                monitor.Error( $"Unable to pull '{DisplayPath}/{CurrentBranchName}'. Merge conflicts must be manually fixed." );
                return false;
            }
            if( result.Status == MergeStatus.NonFastForward && before != null )
            {
                var changes = _git.Diff.Compare<TreeChanges>( before.Tree, result.Commit.Tree );
                mergedPaths = changes.SelectMany( c => c.Status == ChangeKind.Renamed
                                                        ? new[] { c.OldPath, c.Path }
                                                        : new[] { c.Path } )
                                     .Select( p => new NormalizedPath( p ) )
                                     .ToImmutableArray();
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While pulling from '{DisplayPath}/{CurrentBranchName}'.", ex );
            return false;
        }
    }
}


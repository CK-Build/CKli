using CK.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace CKli.Core;

/// <summary>
/// Encapsulate the <see cref="GitRepository"/> with its <see cref="LocalWorldName"/> (the default one and the LTS ones)
/// but at most one <see cref="World"/> (if it has been opened on a World).
/// <para>
/// There are only 2 ways to obtain a StackRepository:
/// <list type="bullet">
///     <item>
///         Calling <see cref="TryOpenFromPath"/>, <see cref="OpenFromPath"/>, <see cref="TryOpenWorldFromPath"/>, <see cref="OpenWorldFromPath"/>
///         from any local path.
///     </item>
///     <item>
///         Calling <see cref="CloneAsync(IActivityMonitor, CKli.Core.CKliEnv, Uri, bool, bool, bool, string, int, string, CancellationToken)"/>
///         from the remote Uri of the stack.
///     </item>
/// </list>
/// </para>
/// </summary>
public sealed partial class StackRepository : IDisposable
{
    /// <summary>
    /// Public stack folder name.
    /// </summary>
    public const string PublicStackName = CK.Packaging.Abstractions.StackLayout.PublicStackFolderName;

    /// <summary>
    /// Private stack folder name.
    /// </summary>
    public const string PrivateStackName = CK.Packaging.Abstractions.StackLayout.PrivateStackFolderName;

    /// <summary>
    /// Prefix for duplicated stack.
    /// </summary>
    public const string DuplicatePrefix = "DuplicateOf-";

    /// <summary>
    /// The one and only branch of a Stack repository.
    /// <para>
    /// This is an invariant, not a default: a Stack repository that has no such branch is refused by
    /// <see cref="CloneAsync(IActivityMonitor, CKliEnv, Uri, bool, bool, bool, string, int, string?, CancellationToken)"/>
    /// and by the <c>TryOpenFromPath</c> family. It is also the branch that anything reading a Stack
    /// repository from its remote must name explicitly rather than relying on the remote's default branch.
    /// </para>
    /// </summary>
    public const string BranchName = "main";

    /// <summary>
    /// The last part of any <see cref="GetLockPrefix(IActivityMonitor, out string)"/>: every lock reference of
    /// a Stack carries it, whatever the prefix that the Stack uses.
    /// <para>
    /// This is what makes a client that locks under another prefix detectable: a single reference name segment
    /// to look for in the remote's advertised references, instead of a list of candidate prefixes to maintain.
    /// </para>
    /// </summary>
    public const string LockSegmentName = "ckli-locks";

    /// <summary>
    /// The lock prefix that is used when the default World has no LockPrefix attribute.
    /// <para>
    /// It is out of the default fetch ref spec, so the lock references (and the commits they carry) are never
    /// replicated to every clone. A Stack whose host refuses a push outside "refs/heads/" and "refs/tags/"
    /// must state another prefix. See <see cref="WorldDefinitionFile.LockPrefix"/>.
    /// </para>
    /// </summary>
    public const string DefaultLockPrefix = "refs/" + LockSegmentName;

    /// <summary>
    /// Describes <see cref="IsValidLockPrefix(string?)"/> for the user.
    /// </summary>
    public const string InvalidLockPrefixMessage = """
        A lock prefix must be a valid Git reference name prefix that starts with "refs/" and whose last part
        is "ckli-locks": "refs/ckli-locks" (the default), "refs/notes/ckli-locks" or "refs/heads/ckli-locks".
        """;

    readonly GitRepository _git;
    readonly NormalizedPath _stackRoot;
    readonly CKliEnv _context;
    readonly NormalizedPath _localProxyRepositoriesPath;
    // No DuplicatePrefix here.
    readonly string _stackName;
    LocalWorldName? _defaultWorldName;
    ImmutableArray<LocalWorldName> _worldNames;
    World? _world;
    NormalizedPath _localFolderPath;
    readonly ImmutableArray<NormalizedPath> _mergedPaths;

    /// <summary>
    /// Internal access to the CKliEnv: this is only used to obtain the <see cref="CKliEnv.Committer"/> when
    /// initializing new repositories. CKliEnv must be parameter injected everywhere it is needed for better
    /// maintainability.
    /// </summary>
    internal CKliEnv Context => _context;

    /// <summary>
    /// Gets the root path of the stack (the parent folder of the ".PrivateStack" or ".PublicStack" folder).
    /// </summary>
    public NormalizedPath StackRoot => _stackRoot;

    /// <summary>
    /// Gets the GitRepository.
    /// <para>
    /// This should be used with care and mainly from unit tests: nominal use of a StackDirectory
    /// doesn't require a direct access to the repository. 
    /// </para>
    /// </summary>
    public GitRepository GitRepository => _git;

    /// <summary>
    /// Gets the paths, relative to the <see cref="StackWorkingFolder"/>, that the pull done when this Stack was
    /// opened changed through a merge commit.
    /// <para>
    /// This is empty when the Stack has not been pulled, was up to date or has been fast-forwarded: every file
    /// is then exactly what one side committed. A merge commit only exists when the remote and the local Stack
    /// have both moved and no file conflicted, except the ones whose merge is declared in the Stack's
    /// ".gitattributes" (like <c>merge=union</c>): a file that is derived from others is merged that way and
    /// is expected to be rebuilt by its owner from these paths.
    /// </para>
    /// </summary>
    public ImmutableArray<NormalizedPath> MergedPaths => _mergedPaths;

    /// <summary>
    /// Gets the path of the ".PrivateStack" or ".PublicStack".
    /// </summary>
    public NormalizedPath StackWorkingFolder => _git.WorkingFolder;

    /// <summary>
    /// Gets the git ignored ".PrivateStack/$Local" or ".PublicStack/$Local" folder. 
    /// </summary>
    public NormalizedPath LocalFolderPath => _localFolderPath.IsEmptyPath
                                                ? (_localFolderPath = _git.WorkingFolder.AppendPart( CK.Packaging.Abstractions.StackLayout.LocalFolderName ))
                                                : _localFolderPath;

    /// <summary>
    /// Gets the <see cref="StackName"/>/<see cref="PublicStackName"/> (or <see cref="PrivateStackName"/>) path.
    /// </summary>
    public NormalizedPath GitDisplayPath => _git.DisplayPath;

    /// <summary>
    /// Gets the name of this stack that is necessarily the last part of the <see cref="StackRoot"/>
    /// unless <see cref="IsDuplicate"/> is true.
    /// </summary>
    public string StackName => _stackName;

    /// <summary>
    /// Gets whether this Stack is a duplicate clone: it is in a "<see cref="DuplicatePrefix"/><see cref="StackName"/>/" folder.
    /// </summary>
    public bool IsDuplicate => !ReferenceEquals( _stackName, _stackRoot.LastPart );

    /// <summary>
    /// Gets whether this stack is public.
    /// </summary>
    public bool IsPublic => _git.RepositoryKey.IsPublic;

    /// <summary>
    /// Gets the stack's repository url.
    /// </summary>
    public Uri OriginUrl => _git.RepositoryKey.OriginUrl;

    /// <summary>
    /// Gets a non empty path if this stack's <see cref="OriginUrl"/> is a file.
    /// <para>
    /// When not empty, this is the folder that contains the stack's remote repository.
    /// It can contain other local repositories: these "remotes" can be true "remote proxies" (if they
    /// have an 'origin') or purely local remotes (this is used for tests).
    /// </para>
    /// <para>
    /// When <see cref="WorldDefinitionFile"/> detects &lt;Repository Url="file:///..." /&gt; that are
    /// actually located in this local proxy repositories folder, the Url is normalized to the
    /// repository name ("file:///C:/Dev/CKli/Tests/CKli.Core.Tests/Remotes/CKt/CKt-Core" is replaced by "CKt-Core").
    /// </para>
    /// </summary>
    public NormalizedPath LocalProxyRepositoriesPath => _localProxyRepositoriesPath;

    /// <summary>
    /// Gets the secrets store.
    /// </summary>
    public ISecretsStore SecretsStore => _context.SecretsStore;

    /// <summary>
    /// Gets the default world name (no <see cref="WorldName.LTSName"/>).
    /// </summary>
    public LocalWorldName DefaultWorldName
    {
        get
        {
            _defaultWorldName ??= new LocalWorldName( this, null, _stackRoot, StackWorkingFolder.AppendPart( $"{StackName}.xml" ) );
            return _defaultWorldName;
        }
    }

    /// <summary>
    /// Gets the recorded prefix of the Git references that lock this Stack, or null when it has not been
    /// determined yet. Use <see cref="EnsureLockPrefix"/> to obtain a usable one.
    /// <para>
    /// A lock lives in the Stack repository, so whether its reference name is accepted is a property of that
    /// repository alone - not of its hosting provider, and not of the World that takes the lock. That is why
    /// this is read from the <see cref="DefaultWorldName"/>'s definition file whatever the current World is,
    /// and why <see cref="WorldDefinitionFile.Create"/> refuses the attribute on a LTS World: two clients that
    /// disagree on the prefix would both take "the" lock and neither would see the other.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="lockPrefix">The recorded prefix. Null when it has not been determined yet.</param>
    /// <returns>True on success, false on error.</returns>
    public bool GetLockPrefix( IActivityMonitor monitor, out string? lockPrefix )
    {
        // Deliberately not cached here: LoadDefinitionFile already caches the file, and a cache of the
        // resolved value would go stale the moment the prefix is determined or pulled.
        lockPrefix = null;
        var def = DefaultWorldName.LoadDefinitionFile( monitor );
        if( def == null )
        {
            monitor.Error( $"Unable to read the lock prefix of Stack '{StackName}': its default World definition file cannot be loaded." );
            return false;
        }
        lockPrefix = def.LockPrefix;
        return true;
    }

    /// <summary>
    /// The lock prefixes that <see cref="EnsureLockPrefix"/> tries, in order of preference.
    /// <para>
    /// <see cref="DefaultLockPrefix"/> comes first because it is out of the default fetch ref spec: neither
    /// the lock references nor the commits they carry reach every clone. "refs/notes/" is the same in that
    /// respect and is tried next in case a host allows that one namespace and no other. "refs/heads/" is the
    /// universal fallback and the worst: every clone fetches the lock and its chain on every fetch, and the
    /// branch protection rules of the repository apply to the lock itself - a rule that forbids a non
    /// fast-forward update or a deletion would break it.
    /// </para>
    /// </summary>
    public static readonly ImmutableArray<string> LockPrefixCandidates =
    [
        DefaultLockPrefix,
        "refs/notes/" + LockSegmentName,
        "refs/heads/" + LockSegmentName
    ];

    /// <summary>
    /// Gets the prefix of the Git references that lock this Stack, determining it first when the default
    /// World does not record one yet. This is what taking a lock calls: the determination is transparent and
    /// happens at most once in the life of a Stack.
    /// <para>
    /// Whether a reference name is accepted is a property of THIS repository - its host, its version, its
    /// push rules and the permissions of whoever runs this - not of a hosting provider in general. So the
    /// answer is obtained by asking the repository, trying the <see cref="LockPrefixCandidates"/> in order
    /// for real (a reference is created and deleted), and is then RECORDED in the default World - including
    /// when the first candidate wins. The attribute is the discriminator: present means settled, absent
    /// means that nobody has asked yet.
    /// </para>
    /// <para>
    /// Recording it is what makes the lock work at all: a client that picked its own prefix would take a
    /// second lock that no colleague can see. So a value already recorded is never re-probed and never
    /// second-guessed - it wins over anything this client would have chosen.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="lockPrefix">The prefix to use.</param>
    /// <returns>True on success, false when no candidate works or on error.</returns>
    public bool EnsureLockPrefix( IActivityMonitor monitor, [NotNullWhen( true )] out string? lockPrefix )
    {
        if( !GetLockPrefix( monitor, out lockPrefix ) ) return false;
        if( lockPrefix != null ) return true;
        using( monitor.OpenInfo( $"The lock prefix of Stack '{StackName}' is not determined yet." ) )
        {
            // A colleague may have settled it since this clone was last pulled. The recorded value always
            // wins, so look on the remote before probing anything.
            if( !TryReadRemoteLockPrefix( monitor, out lockPrefix ) ) return false;
            if( lockPrefix != null )
            {
                monitor.CloseGroup( $"'{lockPrefix}' has already been determined by another client." );
                return true;
            }
            foreach( var candidate in LockPrefixCandidates )
            {
                if( GitRepository.DistributedLock.ProbeNamespace( monitor, _git, candidate ) )
                {
                    lockPrefix = candidate;
                    break;
                }
            }
            if( lockPrefix == null )
            {
                monitor.Error( $"""
                    The remote of '{GitDisplayPath}' accepted none of the lock reference namespaces:
                    '{LockPrefixCandidates.Concatenate( "', '" )}'
                    No lock can be taken on this Stack. The messages above give each refusal as the remote
                    worded it: a repository that forbids a non fast-forward update or a deletion on every
                    reference cannot host a lock at all.
                    """ );
                return false;
            }
            var def = DefaultWorldName.LoadDefinitionFile( monitor );
            if( def == null || !def.SetLockPrefix( monitor, lockPrefix ) )
            {
                lockPrefix = null;
                return false;
            }
            if( !PushChanges( monitor ) )
            {
                monitor.Error( $"""
                    Unable to record the lock prefix of Stack '{StackName}' on its remote.
                    Another client has very likely recorded its own at the same time: pull the Stack and try
                    again - the recorded value is the one that wins, and this one must not be used before it
                    has reached the other developers.
                    """ );
                lockPrefix = null;
                return false;
            }
            monitor.CloseGroup( $"Lock prefix of Stack '{StackName}' is '{lockPrefix}'." );
            return true;
        }
    }

    /// <summary>
    /// Fetches and reads the lock prefix from the default World definition file as the REMOTE has it.
    /// <para>
    /// This deliberately fetches and reads a blob instead of pulling: the value is only being consulted, and
    /// a pull would merge into the working folder - where an untracked file that the incoming commit also
    /// carries is enough to make the checkout fail. Taking a lock must not depend on the state of a working
    /// folder it does not touch.
    /// </para>
    /// </summary>
    bool TryReadRemoteLockPrefix( IActivityMonitor monitor, out string? lockPrefix )
    {
        lockPrefix = null;
        if( !_git.FetchRemoteBranches( monitor, withTags: false ) ) return false;
        var tracked = _git.Repository.Head.TrackedBranch;
        if( tracked?.Tip == null )
        {
            monitor.Warn( $"No remote tracking branch for '{GitDisplayPath}': the lock prefix can only be read locally." );
            return true;
        }
        var fileName = $"{StackName}.xml";
        if( tracked.Tip[fileName]?.Target is not LibGit2Sharp.Blob blob )
        {
            monitor.Warn( $"'{fileName}' not found in '{tracked.CanonicalName}'." );
            return true;
        }
        try
        {
            lockPrefix = XDocument.Parse( blob.GetContentText() ).Root?.Attribute( XNames.LockPrefix )?.Value;
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While reading '{fileName}' from '{tracked.CanonicalName}'.", ex );
            return false;
        }
    }

    /// <summary>
    /// Gets whether a lock prefix is valid: a Git reference name prefix that starts with "refs/" and whose
    /// last part is <see cref="LockSegmentName"/>. See <see cref="InvalidLockPrefixMessage"/>.
    /// </summary>
    /// <param name="prefix">The prefix to test.</param>
    /// <returns>Prefix validity.</returns>
    public static bool IsValidLockPrefix( string? prefix )
    {
        // "refs/ckli-locks" ends with "/ckli-locks", so this single test also accepts the default prefix.
        return prefix != null
               && prefix.StartsWith( "refs/", StringComparison.Ordinal )
               && prefix.EndsWith( '/' + LockSegmentName, StringComparison.Ordinal )
               // Let LibGit2Sharp answer for the reference name rules themselves (empty parts, "..",
               // control and special characters, ".lock" suffix, etc.) on a lock name that this validates.
               && LibGit2Sharp.Reference.IsValidName( prefix + "/probe" );
    }

    /// <summary>
    /// Creates a <see cref="GitRepository.DistributedLock"/> on this Stack repository: a mutex that is
    /// shared by every developer of this Stack.
    /// <para>
    /// The lock lives in the Stack repository whatever it protects, so a lock that must not serialize the
    /// Worlds of the Stack with each other has to carry the World in its <paramref name="lockName"/>
    /// (<c>$"{world.Name.FullName}-publish"</c>).
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="lockName">
    /// The lock name. It must not contain a '/': a lock named "a" and a lock named "a/b" are a permanent
    /// directory/file conflict on the remote, and nothing could then push either of them.
    /// </param>
    /// <param name="distributedLock">The lock.</param>
    /// <returns>True on success, false on error.</returns>
    public bool GetLock( IActivityMonitor monitor,
                         string lockName,
                         [NotNullWhen( true )] out GitRepository.DistributedLock? distributedLock )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( lockName );
        distributedLock = null;
        if( lockName.Contains( '/' ) )
        {
            monitor.Error( $"Invalid lock name '{lockName}': it must not contain a '/'." );
            return false;
        }
        // Taking a lock is what determines the prefix the first time: nothing else has to be run for a new
        // Stack, and nothing can take a lock under a prefix the remote has not been seen to accept.
        if( !EnsureLockPrefix( monitor, out var prefix ) )
        {
            return false;
        }
        if( !LibGit2Sharp.Reference.IsValidName( $"{prefix}/{lockName}" ) )
        {
            monitor.Error( $"Invalid lock name '{lockName}': '{prefix}/{lockName}' is not a valid Git reference name." );
            return false;
        }
        // The owner identity is both what a lease displays and what it is compared on, so it says who, on
        // which machine, in which clone. The clone is part of it because "the same holder" has to mean the
        // same thing across two runs of ckli - that is what lets "world unlock" release what "world lock"
        // took in an earlier process - and because two clones of one Stack, even one developer's, publish
        // independently and are therefore two holders. Comparison ignores case (see DistributedLock.IsOurs).
        var author = _git.Author;
        distributedLock = new GitRepository.DistributedLock( _git,
                                                             prefix,
                                                             lockName,
                                                             $"{author.Name} <{author.Email}> on {Environment.MachineName} ({_stackRoot})" );
        return true;
    }

    /// <summary>
    /// Gets all the worlds that this stack contains starting with the <see cref="DefaultWorldName"/>
    /// and lexicographically sorted.
    /// <para>
    /// The default World is defined by the "StackName.xml" file at the root of this stack repository <see cref="StackWorkingFolder"/>.
    /// A Long Term Support World is defined by the "@LTSName/StackName@LTSName.xml" file (see <see cref="GetLTSDefinitionFilePath(string)"/>):
    /// the "@LTSName/" folder of the stack repository is the LTS World's <see cref="LocalWorldName.SharedDataFolder"/>, so
    /// everything a LTS World owns in the stack repository is in this folder.
    /// </para>
    /// </summary>
    public ImmutableArray<LocalWorldName> WorldNames
    {
        get
        {
            if( _worldNames.IsDefault )
            {
                _worldNames = Directory.GetDirectories( StackWorkingFolder, "@*" )
                                .Select( p => TryGetLTSWorldName( this, Path.GetFileName( p ) ) )
                                .Where( w => w != null )
                                .OrderBy( n => n!.FullName )
                                .Prepend( DefaultWorldName )
                                .ToImmutableArray()!;
            }
            return _worldNames;

            static LocalWorldName? TryGetLTSWorldName( StackRepository stack, string ltsName )
            {
                if( !WorldName.IsValidLTSName( ltsName ) ) return null;
                var path = stack.GetLTSDefinitionFilePath( ltsName );
                return File.Exists( path )
                        ? new LocalWorldName( stack, ltsName, stack.StackRoot.AppendPart( ltsName ), path )
                        : null;
            }
        }
    }

    /// <summary>
    /// Gets the definition file path of a Long Term Support World: "<see cref="StackWorkingFolder"/>/@LTSName/StackName@LTSName.xml".
    /// The file keeps its full world name so that it can be identified when it is opened out of its folder.
    /// </summary>
    /// <param name="ltsName">The Long Term Support name (with its leading '@').</param>
    /// <returns>The definition file path.</returns>
    internal NormalizedPath GetLTSDefinitionFilePath( string ltsName )
    {
        Throw.DebugAssert( WorldName.IsValidLTSName( ltsName ) );
        return StackWorkingFolder.AppendPart( ltsName ).AppendPart( $"{StackName}{ltsName}.xml" );
    }

    /// <summary>
    /// Gets the world from a <paramref name="path"/> that must start with <see cref="StackRoot"/>.
    /// <para>
    /// This tries to find a LTS world if the path is below StackRoot and its first folder starts with '@' and is
    /// a valid LTS name. When the path is everywhere else, <see cref="DefaultWorldName"/> is used.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="path">The path that must be or start with <see cref="StackRoot"/> or an <see cref="ArgumentException"/> is thrown.</param>
    /// <returns>The world name for the path or null on error.</returns>
    public LocalWorldName? GetWorldNameFromPath( IActivityMonitor monitor, NormalizedPath path )
    {
        Throw.CheckArgument( path.Path.StartsWith( StackRoot, StringComparison.OrdinalIgnoreCase ) );

        if( path.Parts.Count > _stackRoot.Parts.Count
            && WorldName.IsValidLTSName( path.Parts[_stackRoot.Parts.Count] ) )
        {
            var ltsName = path.Parts[_stackRoot.Parts.Count];
            var worldName = WorldNames.FirstOrDefault( n => n.LTSName == ltsName );
            if( worldName == null )
            {
                monitor.Error( $"Stack '{StackName}' doesn't contain a LTS world '{ltsName}'." );
            }
            return worldName;
        }
        return DefaultWorldName.CheckDefinitionFileExists( monitor ) ? _defaultWorldName : null;
    }

    /// <summary>
    /// Same as <see cref="FindWorldName(IActivityMonitor, string?)"/> but returns the <see cref="DefaultWorldName"/>
    /// (and logs an info) when this stack has no <paramref name="ltsName"/> world.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="ltsName">The Long Term Support name (with its leading '@') or null for the default world.</param>
    /// <returns>The world name.</returns>
    public LocalWorldName FindWorldNameOrDefault( IActivityMonitor monitor, string? ltsName )
    {
        if( ltsName == null ) return DefaultWorldName;
        var world = WorldNames.FirstOrDefault( n => n.LTSName == ltsName );
        if( world == null )
        {
            monitor.Info( $"Stack '{StackName}' has no '{ltsName}' Long Term Support world: using its default world." );
            return DefaultWorldName;
        }
        return world;
    }

    /// <summary>
    /// Gets the world of this stack from an optional LTS name: the <see cref="DefaultWorldName"/> when
    /// <paramref name="ltsName"/> is null, the matching <see cref="WorldNames"/> otherwise.
    /// <para>
    /// When no world has this LTS name, an error is logged and null is returned.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="ltsName">The Long Term Support name (with its leading '@') or null for the default world.</param>
    /// <returns>The world name or null if not found.</returns>
    public LocalWorldName? FindWorldName( IActivityMonitor monitor, string? ltsName )
    {
        if( ltsName == null ) return DefaultWorldName;
        var world = WorldNames.FirstOrDefault( n => n.LTSName == ltsName );
        if( world == null )
        {
            monitor.Error( $"""
                Stack '{StackName}' has no '{ltsName}' Long Term Support world.
                Its worlds are: {WorldNames.Select( n => n.FullName ).Concatenate()}
                """ );
        }
        return world;
    }

    /// <summary>
    /// Opens one of this stack's <see cref="WorldNames"/>. This is the explicit counterpart of
    /// <see cref="TryOpenWorldFromPath"/>: the world is named instead of being resolved from a path.
    /// <para>
    /// The world's <see cref="LocalWorldName.WorldRoot"/> doesn't need to exist: a world is defined by its
    /// xml definition file in the stack repository. This is what enables a world that has never been cloned
    /// to be opened and its repositories to be obtained by <see cref="World.FixLayout"/>.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="worldName">The world to open. Must belong to this stack.</param>
    /// <param name="withPlugins">False to totally skip plugin loading. This should only be used in very special scenarii.</param>
    /// <returns>The world or null on error.</returns>
    public World? OpenWorld( IActivityMonitor monitor, LocalWorldName worldName, bool withPlugins = true )
    {
        Throw.CheckArgument( worldName != null && worldName.Stack == this );
        Throw.CheckState( "A stack has a single opened world.", _world == null );
        var w = World.Create( monitor, _context.Screen.ScreenType, this, worldName.WorldRoot, withPlugins );
        if( w != null ) _world = w;
        return w;
    }

    /// <summary>
    /// Creates a commit if needed.
    /// A stack never tries to amend commits: commits are always <see cref="CommitBehavior.CreateNewCommit"/>
    /// and no empty commits are done.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="commitMessage">The commit message.</param>
    /// <returns>True on success, false on error.</returns>
    public bool Commit( IActivityMonitor monitor, string commitMessage )
    {
        return _git.Commit( monitor, commitMessage, CommitBehavior.CreateNewCommit ) != CommitResult.Error;
    }

    /// <summary>
    /// Resets the working folder to its committed state. Also deletes any untracked files.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True on success, false on error.</returns>
    public bool ResetHard( IActivityMonitor monitor )
    {
        return _git.ResetHard( monitor, out _ );
    }

    /// <summary>
    /// Checks that the Stack repository has the <paramref name="stackBranchName"/> branch (locally or on its
    /// "origin" remote) or emits an error.
    /// <para>
    /// <see cref="BranchName"/> is an invariant of a Stack repository, so this refuses rather than adapting.
    /// Working on whatever branch such a repository happens to be on cannot be made to hold: the Stack would
    /// be read from one branch and every reader that names <see cref="BranchName"/> - or relies on the remote's
    /// default branch - would look at another. Creating the missing branch locally instead is no better: that is
    /// what <see cref="GitRepository.FullCheckout(IActivityMonitor, string, bool)"/> and
    /// <see cref="GitRepository.EnsureBranch(IActivityMonitor, string, LogLevel, LibGit2Sharp.Commit?)"/> do when
    /// the branch is nowhere to be found, and it gives a branch that tracks nothing, so <see cref="PushChanges"/>
    /// (which pushes the head, and the head must track a remote branch) can never push it back.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="git">The stack repository.</param>
    /// <param name="stackBranchName">The required branch name.</param>
    /// <returns>True when the repository has the branch, false otherwise.</returns>
    static bool CheckStackBranchName( IActivityMonitor monitor, GitRepository git, string stackBranchName )
    {
        // GetBranch creates the local branch that tracks the "origin/{stackBranchName}" one when it exists:
        // this is what the callers below need anyway.
        if( git.GetBranch( monitor, stackBranchName, LogLevel.None ) != null )
        {
            return true;
        }
        monitor.Error( $"""
            Stack repository '{git.DisplayPath}' has no '{stackBranchName}' branch (it is on '{git.CurrentBranchName}').
            A Stack repository has a single branch and it must be '{stackBranchName}'.
            Rename it on the remote (and make it the default branch) before using this Stack.
            """ );
        return false;
    }

    /// <summary>
    /// Commits and push changes to the remote.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="force">
    /// True to force the push. This is required when the head is not a descendant of the remote branch: this is
    /// the case right after a <see cref="SetRemoteUrl(IActivityMonitor, Uri, bool)"/> to a brand new repository
    /// since some hosting providers create it with an initial commit of their own (an unrelated history).
    /// <para>
    /// Caution: this discards whatever the remote branch holds.
    /// </para>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool PushChanges( IActivityMonitor monitor, bool force = false )
    {
        CommitResult result = _git.Commit( monitor, "Automatic pre-push commit." );
        if( result == CommitResult.Error ) return false;
        var head = _git.Repository.Head;
        if( !force )
        {
            return _git.PushBranch( monitor, head, autoCreateRemoteBranch: false );
        }
        return _git.GetRemote( monitor, "origin", forWrite: true, out var remote, out var creds )
               && _git.Push( monitor, remote, creds, [$"+{head.CanonicalName}:{head.CanonicalName}"] );
    }

    /// <summary>
    /// The local git configuration key that holds the <see cref="MigrationSourceUrl"/>.
    /// </summary>
    public const string MigrationSourceConfigKey = "ckli.migratedFrom";

    /// <summary>
    /// Gets the url of the remote repository that this Stack has been migrated from and that has not reached its
    /// final state (archived) yet. Null when no migration is pending.
    /// <para>
    /// <see cref="SetRemoteUrl(IActivityMonitor, Uri, bool)"/> sets it before changing the url so that the
    /// "ckli remote stack migrate" command can finish its job even when it is interrupted, and that command
    /// clears it once the previous repository is archived (or cannot be).
    /// </para>
    /// </summary>
    public Uri? MigrationSourceUrl
    {
        get
        {
            var v = _git.Repository.Config.Get<string>( MigrationSourceConfigKey )?.Value;
            return v != null && Uri.TryCreate( v, UriKind.Absolute, out var url ) ? url : null;
        }
    }

    /// <summary>
    /// Sets or clears (null <paramref name="url"/>) the <see cref="MigrationSourceUrl"/>.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="url">The url to remember or null to forget it.</param>
    /// <returns>True on success, false on error.</returns>
    public bool SetMigrationSourceUrl( IActivityMonitor monitor, Uri? url )
    {
        try
        {
            if( url == null )
            {
                if( _git.Repository.Config.Get<string>( MigrationSourceConfigKey ) != null )
                {
                    _git.Repository.Config.Unset( MigrationSourceConfigKey );
                }
            }
            else
            {
                _git.Repository.Config.Set( MigrationSourceConfigKey, url.ToString() );
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While updating the '{MigrationSourceConfigKey}' configuration of '{_git.DisplayPath}'.", ex );
            return false;
        }
    }

    /// <summary>
    /// Changes the stack's "origin" remote.
    /// <see cref="GitRepositoryKey.ThrowArgumentExceptionOnInvalidUrl"/> is called.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="newUrl">The new remote URL. Must be a valid, normalized URL.</param>
    /// <param name="push">
    /// True to <see cref="PushChanges(IActivityMonitor, bool)"/> once the url has been changed.
    /// <para>
    /// Caution: the credentials are the ones of the <see cref="GitRepository.RepositoryKey"/>, that has been
    /// resolved from the url this repository has been OPENED with. A migration that changes the host or the
    /// repository owner must use false here and push from a Stack reopened on the new url (this is what the
    /// "ckli remote stack migrate" command does).
    /// </para>
    /// </param>
    /// <returns>True on success, false on error.</returns>
    public bool SetRemoteUrl( IActivityMonitor monitor, Uri newUrl, bool push = true )
    {
        GitRepositoryKey.ThrowArgumentExceptionOnInvalidUrl( newUrl, nameof( newUrl ) );

        var oldUrl = _git.RepositoryKey.OriginUrl;
        if( GitRepositoryKey.OrdinalIgnoreCaseUrlEqualityComparer.Equals( oldUrl, newUrl ) )
        {
            monitor.Info( $"Remote URL is already '{newUrl}'." );
            return !push || PushChanges( monitor );
        }

        using( monitor.OpenInfo( $"Changing 'origin' remote url from '{oldUrl}' to '{newUrl}'." ) )
        {
            // Remembers where we come from BEFORE changing anything: this is what enables the migration to
            // archive the previous repository even if it is interrupted below (see MigrationSourceUrl).
            if( !SetMigrationSourceUrl( monitor, oldUrl ) )
            {
                return false;
            }
            // Update the git remote
            try
            {
                _git.Repository.Network.Remotes.Update( "origin", r => r.Url = newUrl.AbsoluteUri );
                monitor.Trace( "Git remote 'origin' updated." );
            }
            catch( Exception ex )
            {
                monitor.Error( $"Failed to update git remote 'origin'.", ex );
                SetMigrationSourceUrl( monitor, null );
                return false;
            }

            // Update the registry
            try
            {
                Registry.RegisterNewStack( monitor, StackWorkingFolder, newUrl );
            }
            catch( Exception ex )
            {
                monitor.Error( $"Failed to update registry.", ex );
                // Try to revert the git remote change
                try
                {
                    _git.Repository.Network.Remotes.Update( "origin", r => r.Url = oldUrl.AbsoluteUri );
                    monitor.Warn( "Reverted git remote to original url due to registry update failure." );
                    // Reverted: there is no migration in progress anymore.
                    SetMigrationSourceUrl( monitor, null );
                }
                catch
                {
                    // The remote is still the new url: the MigrationSourceUrl is kept so that a migration
                    // can still archive the previous repository.
                    monitor.Error( "Failed to revert git remote after registry update failure. Manual fix required." );
                }
                return false;
            }
        }
        return !push || PushChanges( monitor );
    }

    StackRepository( GitRepository git,
                     in NormalizedPath stackRoot,
                     CKliEnv context,
                     string stackName,
                     ImmutableArray<NormalizedPath> mergedPaths = default )
    {
        _git = git;
        _mergedPaths = mergedPaths.IsDefault ? ImmutableArray<NormalizedPath>.Empty : mergedPaths;
        _stackRoot = stackRoot;
        _context = context;
        _stackName = stackName;
        var originUrl = git.RepositoryKey.OriginUrl;
        if( originUrl.IsFile )
        {
            var p = new NormalizedPath( originUrl.LocalPath );
            if( p.Parts.Count > 1 )
            {
                _localProxyRepositoriesPath = p.RemoveLastPart();
            }
        }
    }

    /// <summary>
    /// Tries to open a stack directory from a path.
    /// This lookups the ".PrivateStack" or ".PublicStack" in and above <see cref="CKliEnv.CurrentDirectory"/>: if none
    /// are found, there is no <paramref name="error"/> and null is returned.
    /// <para>
    /// On success, the stack repository is on the <paramref name="stackBranchName"/> and, by default,
    /// the stack and its world definitions has been updated (but not the repositories of any of the worlds):
    /// use <paramref name="skipPullStack"/> to leave the local stack untouched.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The basic command context.</param>
    /// <param name="error">True on error, false on success.</param>
    /// <param name="skipPullStack">True to leave the stack repository as-is. By default, a pull is done from the remote stack repository.</param>
    /// <param name="stackBranchName">Specifies a branch name. There should be no reason to use multiple branches in a stack repository.</param>
    /// <returns>The resulting stack repository if found and opened successfully. May be null if not found.</returns>
    public static StackRepository? TryOpenFromPath( IActivityMonitor monitor,
                                                    CKliEnv context,
                                                    out bool error,
                                                    bool skipPullStack = false,
                                                    string stackBranchName = BranchName )
    {
        Throw.CheckNotNullOrWhiteSpaceArgument( stackBranchName );
        error = false;
        var gitPath = context.CurrentStackPath;
        if( gitPath.IsEmptyPath ) return null;

        var isPublic = gitPath.LastPart == PublicStackName;
        var git = GitRepository.Open( monitor,
                                      context.SecretsStore,
                                      context.Committer,
                                      gitPath,
                                      gitPath.RemoveFirstPart( gitPath.Parts.Count - 2 ),
                                      isPublic );
        if( git != null )
        {
            var stackRoot = gitPath.RemoveLastPart();
            if( git.RepositoryKey.CheckOriginUrlStackSuffix( monitor, out var stackNameFromUrl ) )
            {
                if( stackRoot.LastPart.Equals( stackNameFromUrl, StringComparison.OrdinalIgnoreCase ) )
                {
                    // Use the same reference for non duplicate: ReferenceEquals is used
                    // and the actual name of the Stack is the folder name with the right case
                    // that has been fixed by the Clone.
                    stackNameFromUrl = stackRoot.LastPart;
                }
                else if( !stackRoot.LastPart.Equals( DuplicatePrefix + stackNameFromUrl, StringComparison.OrdinalIgnoreCase ) )
                {
                    monitor.Error( $"Stack folder '{stackRoot.LastPart}' must be '{stackNameFromUrl}' or '{DuplicatePrefix}{stackNameFromUrl}' (case insensitive) since repository Url is '{git.RepositoryKey.OriginUrl}'." );
                    error = true;
                }
                if( !error )
                {
                    // CheckStackBranchName has created the local branch that tracks the remote one: EnsureBranch
                    // finds it rather than creating a purely local one.
                    if( !CheckStackBranchName( monitor, git, stackBranchName ) )
                    {
                        error = true;
                    }
                    else
                    {
                        var b = git.EnsureBranch( monitor, stackBranchName );
                        var mergedPaths = ImmutableArray<NormalizedPath>.Empty;
                        // A conflicting merge is an error: no side of a Stack file is silently dropped. A file that
                        // can be merged by its owner (a derived file) declares it in the Stack's .gitattributes.
                        if( git.Checkout( monitor, b )
                            && (skipPullStack || git.FetchMergeHead( monitor, out mergedPaths )) )
                        {
                            return new StackRepository( git, stackRoot, context, stackNameFromUrl, mergedPaths );
                        }
                        error = true;
                    }
                }
            }
            git.Dispose();
        }
        else
        {
            error = true;
        }
        return null;
    }

    /// <summary>
    /// Open a stack from a path.
    /// This lookups the ".PrivateStack" or ".PublicStack" in and above <see cref="CKliEnv.CurrentDirectory"/>: a stack
    /// must be found otherwise it is an error.
    /// <para>
    /// On success, the stack repository is on the <paramref name="stackBranchName"/> and, by default,
    /// the stack and its world definitions has been updated (but not the repositories of any of the worlds):
    /// use <paramref name="skipPullStack"/> to leave the local stack untouched.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The basic command context.</param>
    /// <param name="stack">The non null stack on success.</param>
    /// <param name="skipPullStack">True to leave the stack repository as-is. By default, a pull is done from the remote stack repository.</param>
    /// <param name="stackBranchName">Specifies a branch name. There should be no reason to use multiple branches in a stack repository.</param>
    /// <returns>The resulting stack repository if found and opened successfully. May be null if not found.</returns>
    public static bool OpenFromPath( IActivityMonitor monitor,
                                     CKliEnv context,
                                     [NotNullWhen( true )] out StackRepository? stack,
                                     bool skipPullStack = false,
                                     string stackBranchName = BranchName )
    {
        stack = TryOpenFromPath( monitor, context, out bool error, skipPullStack, stackBranchName );
        if( error )
        {
            Throw.DebugAssert( stack == null );
            return false;
        }
        if( stack == null )
        {
            monitor.Error( $"Unable to find a stack repository from path '{context.CurrentDirectory}'." );
            return false;
        }
        return true;
    }

    /// <summary>
    /// Tries to open a stack and a world from a <see cref="CKliEnv.CurrentDirectory"/>. If no stack is found on or above the path,
    /// this is not an error but <c>(null,null)</c> is returned.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The basic command context.</param>
    /// <param name="error">True on error, false on success.</param>
    /// <param name="skipPullStack">True to leave the stack repository as-is. By default, a pull is done from the remote stack repository.</param>
    /// <param name="withPlugins">False to totally skip plugin loading. This should only be used in very special scenarii.</param>
    /// <returns>The resulting stack repository and world on success. Both are null on error of if no stack is found.</returns>
    public static (StackRepository? Stack, World? World) TryOpenWorldFromPath( IActivityMonitor monitor,
                                                                               CKliEnv context,
                                                                               out bool error,
                                                                               bool skipPullStack = false,
                                                                               bool withPlugins = true )
    {
        var stack = TryOpenFromPath( monitor, context, out error, skipPullStack );
        if( stack != null )
        {
            var w = World.Create( monitor,
                                  context.Screen.ScreenType,
                                  stack,
                                  context.CurrentDirectory,
                                  withPlugins );
            if( w == null )
            {
                error = true;
                stack.Dispose();
            }
            else
            {
                stack._world = w;
                return (stack, w);
            }
        }
        return (null, null);
    }

    /// <summary>
    /// Opens a stack and a world from a <see cref="CKliEnv.CurrentDirectory"/>.
    /// A stack must be found on or above the path otherwise it is an error.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The basic command context.</param>
    /// <param name="stack">The non null stack on success.</param>
    /// <param name="world">The non null world on success.</param>
    /// <param name="skipPullStack">True to leave the stack repository as-is. By default, a pull is done from the remote stack repository.</param>
    /// <param name="withPlugins">False to totally skip plugin loading. This should only be used in very special scenarii.</param>
    /// <returns>True on success, false on error.</returns>
    public static bool OpenWorldFromPath( IActivityMonitor monitor,
                                          CKliEnv context,
                                          [NotNullWhen( true )] out StackRepository? stack,
                                          [NotNullWhen( true )] out World? world,
                                          bool skipPullStack = false,
                                          bool withPlugins = true )
    {
        world = null;
        stack = TryOpenFromPath( monitor, context, out bool error, skipPullStack );
        if( error )
        {
            return false;
        }
        if( stack == null )
        {
            monitor.Error( $"No stack found for path '{context.CurrentDirectory}'." );
            return false;
        }
        world = World.Create( monitor,
                              context.Screen.ScreenType,
                              stack,
                              context.CurrentDirectory,
                              withPlugins );
        if( world == null )
        {
            stack.Dispose();
            stack = null;
            return false;
        }
        stack._world = world;
        return true;
    }

    /// <summary>
    /// Clones a Stack and all the repositories of one of its worlds to the local file system in a new folder
    /// from a stack repository. The world is the default one unless <paramref name="ltsName"/> is specified.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">
    /// The context. <see cref="CKliEnv.CurrentStackPath"/> must be empty (since the <see cref="StackRoot"/> will be created
    /// in <see cref="CKliEnv.CurrentDirectory"/>). This context is immutable. To open the newly cloned stack, a new CKLiEnv must be
    /// obtained (for instance by calling <see cref="CKliEnv.ChangeDirectory(NormalizedPath)"/>).
    /// </param>
    /// <param name="url">The url of the remote. <see cref="GitRepositoryKey.ThrowArgumentExceptionOnInvalidUrl(Uri?, string)"/> is called.</param>
    /// <param name="isPublic">Whether this repository is public.</param>
    /// <param name="allowDuplicateStack">
    /// True to create a "DuplicateOf-XX" stack folder if the stack is already available on this machine.
    /// </param>
    /// <param name="ignoreParentStack">
    /// True to allow a stack to be cloned in an existing one.
    /// This should be avoided (but is required in the tests of Stack plugins).
    /// </param>
    /// <param name="stackBranchName">
    /// Specifies a branch name.
    /// There should be no reason to use multiple branches in a stack repository.
    /// </param>
    /// <param name="maxDop">
    /// Maximal parallel repository clone.
    /// </param>
    /// <param name="ltsName">
    /// The Long Term Support name (with its leading '@') of the world whose repositories must be cloned.
    /// When null, the repositories of the <see cref="DefaultWorldName"/> are cloned. When the Stack has no such
    /// world, this is an error (see <see cref="FindWorldName(IActivityMonitor, string?)"/>) unless
    /// <paramref name="fallbackToDefaultWorld"/> is true.
    /// </param>
    /// <param name="cancellation">Cancellation token.</param>
    /// <param name="fallbackToDefaultWorld">
    /// True to clone the <see cref="DefaultWorldName"/> when the Stack has no <paramref name="ltsName"/> world.
    /// This is used for a &lt;Reference /&gt; without LTSName of a LTS world: the referenced Stack's world with
    /// the same LTS name is used if it exists.
    /// </param>
    /// <returns>The repository or null on error.</returns>
    public static async Task<StackRepository?> CloneAsync( IActivityMonitor monitor,
                                                           CKliEnv context,
                                                           Uri url,
                                                           bool isPublic,
                                                           bool allowDuplicateStack = false,
                                                           bool ignoreParentStack = false,
                                                           string stackBranchName = BranchName,
                                                           int maxDop = 0,
                                                           string? ltsName = null,
                                                           CancellationToken cancellation = default,
                                                           bool fallbackToDefaultWorld = false )
    {
        bool isTestRun = CKliRootEnv.IsTestRun;
        Throw.CheckArgument( ltsName == null || WorldName.IsValidLTSName( ltsName ) );
        Throw.CheckNotNullArgument( monitor );
        Throw.CheckNotNullArgument( context );
        // The nominal case is that we cannot clone a stack inside another stack. But when ignoreParentStack
        // is specified or we are running under a test harness, we allow this.
        if( !ignoreParentStack && !isTestRun && !context.CurrentStackPath.IsEmptyPath)
        {
            monitor.Error( $"""
                A stack exists above at '{context.CurrentStackPath}'.
                The option flag --ignore-parent-stack must be specified if this is intended.
                """ );
            return null;
        }
        Throw.CheckNotNullArgument( stackBranchName );
        var parentPath = context.CurrentDirectory;
        if( !parentPath.IsRooted
            || parentPath.Parts.Count < 2
            || parentPath.LastPart.Equals( PublicStackName, StringComparison.OrdinalIgnoreCase )
            || parentPath.LastPart.Equals( PrivateStackName, StringComparison.OrdinalIgnoreCase ) )
        {
            monitor.Error( $"Invalid path '{parentPath}': it must be rooted and not end with {PublicStackName} or {PrivateStackName}." );
            return null;
        }

        var stackGitKey = GitRepositoryKey.Create( monitor, context.SecretsStore, url, isPublic );
        if( stackGitKey == null
            || !stackGitKey.CheckOriginUrlStackSuffix( monitor, out var stackNameFromUrl ) )
        {
            return null;
        }
        // Default folder name is the stackNameFromUrl.
        var stackFolderName = stackNameFromUrl;
        var already = Registry.CheckExistingStack( monitor, url );
        if( already.Count > 0 )
        {
            var common = $"""
                         The stack '{stackNameFromUrl}' at '{url}' is already available here:
                         {already.Select( p => p.Path ).Concatenate( Environment.NewLine )}
                         """;
            if( !allowDuplicateStack )
            {
                monitor.Error( common + """

                    The option flag --allow-duplicate must be specified if this is intended.
                    """ );
                return null;
            }
            monitor.Warn( common );
            stackFolderName = DuplicatePrefix + stackNameFromUrl;
        }
        var stackRoot = parentPath.AppendPart( stackFolderName );

        // Secure Stack inside Stack scenario.
        if( !ignoreParentStack )
        {
            // Under a test harness, the cloned folder regularly lives inside the stack being tested:
            // never relocate then. (This used to be restricted to a hard-coded "/CKli/.PublicStack" parent,
            // which only ever matched CKli's own stack.)
            var parentStack = FindGitStackPath( parentPath );
            if( !parentStack.IsEmptyPath && !isTestRun )
            {
                var stackAbove = parentStack.RemoveLastPart();
                var safeRoot = stackAbove.RemoveLastPart().AppendPart( stackFolderName );
                monitor.Warn( $"Resolved stack path '{stackRoot}' is inside stack '{stackAbove}': moving it to {safeRoot}." );
                stackRoot = safeRoot;
            }
        }

        // Don't clone if the resolved path exists.
        if( Path.Exists( stackRoot ) )
        {
            monitor.Error( $"The resolved path to clone '{stackRoot}' already exists." );
            return null;
        }

        // The NormalizedPath keeps (MUST keep!) the LastPart reference.
        // This invariant is... strange but it forces the code above and below to be rigorous.
        Throw.DebugAssert( "IsDuplicate uses ReferenceEquals.",
            (ReferenceEquals( stackRoot.LastPart, stackFolderName ) && stackFolderName != stackNameFromUrl)
            || (ReferenceEquals( stackRoot.LastPart, stackNameFromUrl ) && stackFolderName == stackNameFromUrl) );

        NormalizedPath gitPath = stackRoot.AppendPart( isPublic ? PublicStackName : PrivateStackName );

        var git = GitRepository.Clone( monitor,
                                       stackGitKey,
                                       context.Committer,
                                       gitPath,
                                       gitPath.RemoveFirstPart( gitPath.Parts.Count - 2 ),
                                       cancellation );
        if( git != null )
        {
            // The clone checked out the remote's default branch: a Stack repository must have the
            // stack branch and it is refused when it hasn't (rather than working on another one).
            // Before doing anything else, we read the definition file and extract the actual
            // world name with the right casing. If case differ, the git handle is disposed,
            // the folder name is fixed and a new git handle is acquired on the new path.
            if( CheckStackBranchName( monitor, git, stackBranchName )
                && git.FullCheckout( monitor, stackBranchName, skipFetchMerge: true )
                && GetActualStackName( monitor, git, stackNameFromUrl, out var actualStackName ) )
            {
                if( actualStackName != stackNameFromUrl )
                {
                    using( monitor.OpenWarn( $"""
                        Stack name is actually '{actualStackName}' (not '{stackNameFromUrl}').
                        Renaming the Stack folder name to be '{actualStackName}'.
                        """ ) )
                    {
                        git.Dispose();
                        var isDuplicate = stackFolderName != stackNameFromUrl;
                        var newStackFolderName = isDuplicate ? DuplicatePrefix + actualStackName : actualStackName;
                        var newStackRoot = stackRoot.RemoveLastPart().AppendPart( newStackFolderName );
                        if( !FileHelper.MoveFolder( monitor, stackRoot, newStackRoot ) )
                        {
                            return null;
                        }
                        stackFolderName = newStackFolderName;
                        stackRoot = newStackRoot;
                        gitPath = stackRoot.AppendPart( isPublic ? PublicStackName : PrivateStackName );
                        stackNameFromUrl = actualStackName;

                        Throw.DebugAssert( "We kept the 'IsDuplicate uses ReferenceEquals' invariant.",
                            (ReferenceEquals( stackRoot.LastPart, stackFolderName ) && stackFolderName != stackNameFromUrl)
                            || (ReferenceEquals( stackRoot.LastPart, stackNameFromUrl ) && stackFolderName == stackNameFromUrl) );

                        // The handle above has been disposed to be able to move the folder: everything below
                        // (and the returned StackRepository) needs a valid one, bound to the new path and to
                        // the new display path.
                        var moved = GitRepository.Open( monitor,
                                                        context.SecretsStore,
                                                        context.Committer,
                                                        gitPath,
                                                        gitPath.RemoveFirstPart( gitPath.Parts.Count - 2 ),
                                                        isPublic );
                        if( moved == null ) return null;
                        git = moved;
                    }
                }
                SetupNewLocalDirectory( gitPath );
                Registry.RegisterNewStack( monitor, gitPath, url );
                var result = new StackRepository( git, stackRoot, context, stackNameFromUrl );
                // Now we can clone the world's repositories: ltsName selects the world of this Stack
                // to clone instead of the default one (it comes from a <Reference LTSName="..." />).
                var world = fallbackToDefaultWorld ? result.FindWorldNameOrDefault( monitor, ltsName ) : result.FindWorldName( monitor, ltsName );
                if( world != null
                    && await CloneWorldAsync( monitor, result, world, maxDop, cancellation ) )
                {
                    return result;
                }
                result.Dispose();
            }
            git.Dispose();
            return null;
        }
        return null;

        static async Task<bool> CloneWorldAsync( IActivityMonitor monitor,
                                                 StackRepository stack,
                                                 LocalWorldName world,
                                                 int maxDop,
                                                 CancellationToken cancellation )
        {
            var definitionFile = world.LoadDefinitionFile( monitor );
            if( definitionFile == null ) return false;
            var layout = definitionFile.ReadLayout( monitor );
            if( layout == null ) return false;

            bool success;
            using( monitor.OpenInfo( $"Cloning {layout.Count} repositories in {stack.StackRoot} ({(maxDop <= 0 ? "parallel" : $"--max-dop {maxDop}")})." ) )
            {
                var pool = new ActivityMonitorAsyncPool( maxDop <= 0 ? int.MaxValue : maxDop );
                success = await pool.ParallelAsync( layout,
                                                 ( monitor, l, cancellation ) => GitRepository.TryCloneWorkingFolder( monitor,
                                                                                                                      new GitRepositoryKey( stack.SecretsStore, l.Url, stack.IsPublic ),
                                                                                                                      world.WorldRoot.Combine( l.Path ),
                                                                                                                      cancellation ),
                                                 ParallelErrorBehavior.SoftStop,
                                                 cancellation )
                                 .ConfigureAwait( false );
            }
            // Same as CKliLTSClone.AddWorld: a Long Term Support world's pinned CKli is its local tool.
            var pin = definitionFile.PinnedCKliVersion;
            if( success && pin != null && !world.IsDefaultWorld && LocalCKliTool.Ensure( monitor, world.WorldRoot, pin ) )
            {
                monitor.Info( ScreenType.ScreenTag,
                              $"CKli '{pin}' is installed in '{world.WorldRoot}': use '{LocalCKliTool.LocalCommand}' instead of 'ckli' there." );
            }
            return success;
        }
    }

    /// <summary>
    /// Creates a new empty Stack in the current directory with its new remote repository.
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <param name="context">The context. <see cref="CKliEnv.CurrentStackPath"/> must be empty.</param>
    /// <param name="url">Remote url. Must end with "-Stack" and be handled by one of the <see cref="GitHostingProvider"/>.</param>
    /// <param name="isPublic">Whether the new Stack must be public.</param>
    /// <param name="ignoreParentStack">
    /// True to allow a stack to be created in an existing one.
    /// This should be avoided (but is required in the tests of Stack plugins).
    /// </param>
    /// <param name="cancellation">Cancellation token.</param>
    /// <returns>The repository or null on error.</returns>
    public static async Task<StackRepository?> CreateAsync( IActivityMonitor monitor,
                                                            CKliEnv context,
                                                            Uri url,
                                                            bool isPublic,
                                                            bool ignoreParentStack,
                                                            CancellationToken cancellation )
    {
        Throw.CheckNotNullArgument( monitor );
        Throw.CheckNotNullArgument( context );

        // First, handles the url.
        var gitKey = GitRepositoryKey.Create( monitor, context.SecretsStore, url, isPublic );
        if( gitKey == null
            || !gitKey.CheckOriginUrlStackSuffix( monitor, out var stackName ) )
        {
            return null;
        }
        var already = Registry.CheckExistingStack( monitor, url );
        if( already.Count > 0 )
        {
            monitor.Error(  $"""
                        The stack '{stackName}' at '{url}' is already available here:
                        {already.Select( p => p.Path ).Concatenate( Environment.NewLine )}
                        """ );
            return null;
        }
        if( !gitKey.TryGetHostingInfo( monitor, out var hostingProvider, out var remoteRepoPath ) )
        {
            return null;
        }

        // Second, handles the local path.

        var p = context.CurrentDirectory;
        if( !p.IsRooted
            || p.Parts.Count < 2
            || p.LastPart.Equals( PublicStackName, StringComparison.OrdinalIgnoreCase )
            || p.LastPart.Equals( PrivateStackName, StringComparison.OrdinalIgnoreCase ) )
        {
            monitor.Error( $"Invalid path '{p}': it must be rooted and not end with {PublicStackName} or {PrivateStackName}." );
            return null;
        }
        var stackRoot = p.AppendPart( stackName );
        if( Path.Exists( stackRoot ) )
        {
            monitor.Error( $"The path '{stackRoot}' already exists." );
            return null;
        }
        // Check we're not inside an existing stack. Don't trust the context.CurrentStackPath here (tests skips it).
        if( !ignoreParentStack )
        {
            var parentStack = FindGitStackPath( stackRoot );
            if( !parentStack.IsEmptyPath )
            {
                monitor.Error( $"Cannot create stack inside existing stack '{parentStack.RemoveLastPart()}'." );
                return null;
            }
        }
        // Everything seems okay. It's time to create the remote before cloning it.
        var remoteInfo = await hostingProvider.CreateRepositoryAsync( monitor, remoteRepoPath, !isPublic, BranchName, cancellation ).ConfigureAwait( false );
        if( remoteInfo == null )
        {
            return null;
        }
        // Remote (empty) repository has been created: we can clone, initialize (default world definition file and $Local folder), commit and push it.
        // Centralized compensation by encapsulating the initialization.

        GitRepository? gitRepository = null;
        StackRepository? newStack = null;
        try
        {
            newStack = Initialize( monitor,
                                   context,
                                   stackRoot,
                                   gitKey,
                                   isPublic,
                                   stackName,
                                   out gitRepository,
                                   cancellation );
            // BranchName must be the remote's default branch, not only the branch that has been pushed:
            // anything that reads this Stack from its remote without cloning it resolves the default branch
            // when it names no ref. CreateRepositoryAsync is given the name but a provider may ignore it
            // (GitHub uses the account's default), so this is set explicitly once the branch exists.
            // SetDefaultBranchAsync is idempotent and the branch is required to exist: hence after the push.
            if( newStack != null && hostingProvider.HasDefaultBranch )
            {
                if( !await hostingProvider.SetDefaultBranchAsync( monitor, remoteRepoPath, BranchName, cancellation: cancellation )
                                          .ConfigureAwait( false ) )
                {
                    newStack.Dispose();
                    newStack = null;
                    gitRepository = null;
                }
            }
        }
        catch( Exception ex )
        {
            monitor.Error( "While initializing new stack.", ex );
        }
        if( newStack == null )
        {
            try
            {
                gitRepository?.Dispose();
            }
            catch( Exception ex )
            {
                monitor.Warn( "While disposing git repository.", ex );
            }
            FileHelper.DeleteFolder( monitor, stackRoot );
            try
            {
                // If we have been canceled, we want the compensation to run: no CancelationToken.
                await hostingProvider.DeleteRepositoryAsync( monitor, remoteRepoPath, cancellation: default ).ConfigureAwait( false );
            }
            catch( Exception ex )
            {
                monitor.Warn( "While deleting newly crated repository.", ex );
            }
        }
        return newStack;

        static StackRepository? Initialize( IActivityMonitor monitor,
                                            CKliEnv context,
                                            NormalizedPath stackRoot,
                                            GitRepositoryKey gitKey,
                                            bool isPublic,
                                            string stackName,
                                            out GitRepository? gitRepository,
                                            CancellationToken cancellation )
        {
            NormalizedPath gitPath = stackRoot.AppendPart( isPublic ? PublicStackName : PrivateStackName );
            gitRepository = GitRepository.Clone( monitor,
                                                 gitKey,
                                                 context.Committer,
                                                 gitPath,
                                                 gitPath.RemoveFirstPart( gitPath.Parts.Count - 2 ),
                                                 cancellation );
            if( gitRepository == null
                || !gitRepository.FullCheckout( monitor, BranchName, skipFetchMerge: true ) )
            {
                return null;
            }

            // Create the initial stack definition XML file
            File.WriteAllText( gitPath.AppendPart( $"{stackName}.xml" ), $"""
                <{stackName}>
                </{stackName}>
                """ );

            // Setup $Local directory and .gitignore
            SetupNewLocalDirectory( gitPath );

            // Create initial commit (Commit method already stages all files)
            if( gitRepository.Commit( monitor, "Initial stack creation.", CommitBehavior.CreateNewCommit ) == CommitResult.Error )
            {
                monitor.Error( "Failed to create initial commit." );
                return null;
            }
            if( !gitRepository.PushBranch( monitor, gitRepository.Repository.Head, autoCreateRemoteBranch: true ) )
            {
                return null;
            }

            // Register in the stack registry.
            Registry.RegisterNewStack( monitor, gitPath, gitKey.OriginUrl );

            return new StackRepository( gitRepository, stackRoot, context, stackName );
        }
    }
    /// <summary>
    /// The .gitignore pattern for the generated <c>CKli.CompiledPlugins.cs</c> of every world of a Stack.
    /// <para>
    /// It is deliberately unanchored: the file lives in <c>{StackName}-Plugins{LTSName}/CKli.Plugins/</c>, so
    /// a pattern anchored on a folder name would be wrong for every Stack not named "CKli" and for every LTS
    /// world (whose plugin solution is in the world's own sub folder of the Stack).
    /// </para>
    /// </summary>
    internal const string CompiledPluginsIgnorePattern = "CKli.CompiledPlugins.cs";

    /// <summary>
    /// Every generated file of a world's plugin solution that the Stack repository must ignore.
    /// <para>
    /// <see cref="PluginMachinery.CKliVersionPropsFileName"/> carries the $(CKliVersion) property: it is
    /// per developer (it is the CKli version each of them runs), so tracking it is exactly what used to
    /// leave the Stack dirty and break the next "ckli pull".
    /// </para>
    /// </summary>
    internal static readonly ImmutableArray<string> GeneratedFileIgnorePatterns =
        [CompiledPluginsIgnorePattern, PluginMachinery.CKliVersionPropsFileName];

    /// <summary>
    /// Ensures that the Stack repository's .gitignore ignores every <see cref="GeneratedFileIgnorePatterns"/>.
    /// <para>
    /// This repairs the Stacks created before a pattern was added (or, for <c>CKli.CompiledPlugins.cs</c>,
    /// before it was fixed). It is called when a world is added to a Stack - which is when the previous
    /// pattern (anchored on "/CKli-Plugins/") starts to be harmful - and whenever the plugin machinery
    /// writes the generated props file.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to use.</param>
    /// <returns>True on success, false on error.</returns>
    internal bool EnsureGeneratedFilesIgnored( IActivityMonitor monitor )
    {
        var ignore = StackWorkingFolder.AppendPart( ".gitignore" );
        try
        {
            var lines = File.Exists( ignore ) ? new List<string>( File.ReadAllLines( ignore ) ) : new List<string>();
            bool changed = false;
            foreach( var pattern in GeneratedFileIgnorePatterns )
            {
                if( lines.Any( l => l.AsSpan().Trim().SequenceEqual( pattern ) ) )
                {
                    continue;
                }
                monitor.Info( $"Adding '{pattern}' to '{ignore}'." );
                // Inserts before a trailing "!.gitignore" negation if there is one: order matters for git.
                var negation = lines.FindLastIndex( l => l.AsSpan().Trim().SequenceEqual( "!.gitignore" ) );
                lines.Insert( negation < 0 ? lines.Count : negation, pattern );
                changed = true;
            }
            if( changed )
            {
                File.WriteAllLines( ignore, lines );
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"While updating '{ignore}'.", ex );
            return false;
        }
    }

    static void SetupNewLocalDirectory( NormalizedPath gitPath )
    {
        var localDir = gitPath.AppendPart( CK.Packaging.Abstractions.StackLayout.LocalFolderName );
        if( !Directory.Exists( localDir ) )
        {
            Directory.CreateDirectory( localDir );
            // The .gitignore ignores it. It is created only once.
            var ignore = gitPath.AppendPart( ".gitignore" );
            if( !File.Exists( ignore ) ) File.WriteAllText( ignore, $"""
                $Local/
                Logs/
                .vs/
                .idea/
                {string.Join( Environment.NewLine, GeneratedFileIgnorePatterns )}
                !.gitignore

                """ );
        }
    }

    static bool GetActualStackName( IActivityMonitor monitor, GitRepository gitStack, string stackNameFromUrl, [NotNullWhen( true )] out string? actualStackName )
    {
        actualStackName = null;
        // The url can have any casing ("/ck-stack" for a "CK" Stack): the file is looked up case insensitively,
        // a case sensitive file system would otherwise miss "CK.xml" when looking for "ck.xml".
        string? definitionFilePath = null;
        try
        {
            definitionFilePath = Directory.EnumerateFiles( gitStack.WorkingFolder, "*.xml" )
                                          .FirstOrDefault( f => Path.GetFileNameWithoutExtension( f ).Equals( stackNameFromUrl, StringComparison.OrdinalIgnoreCase ) );
        }
        catch( Exception ex )
        {
            monitor.Error( $"While looking for the default World definition file '{stackNameFromUrl}.xml'.", ex );
            return false;
        }
        if( definitionFilePath == null )
        {
            monitor.Error( $"The expected default World definition file '{stackNameFromUrl}.xml' is missing at the root of the Stack repository." );
            return false;
        }
        var fileStackName = Path.GetFileNameWithoutExtension( definitionFilePath );
        try
        {
            using var r = XmlReader.Create( definitionFilePath );
            while( !r.IsStartElement() && r.Read() ) ;
            if( !r.IsStartElement() || r.Name.Length < 2 || r.Name.Contains( ':' ) )
            {
                monitor.Error( $"Unable to find a named root element in default World definition file '{stackNameFromUrl}.xml'." );
                return false;
            }
            actualStackName = r.Name;
            if( stackNameFromUrl != actualStackName
                && !stackNameFromUrl.Equals( actualStackName, StringComparison.OrdinalIgnoreCase ) )
            {
                monitor.Error( $"""
                    The url '{gitStack.RepositoryKey.OriginUrl}' contains a Stack named '{actualStackName}'.
                    Names can differ in casing but no more than that: this Stack repository is not valid.
                    """ );
                return false;

            }
            // The World is later loaded from "{StackName}.xml": on a case sensitive file system, a file
            // whose name differs in casing from its root element would not be found.
            if( fileStackName != actualStackName )
            {
                monitor.Error( $"""
                    The default World definition file '{fileStackName}.xml' has a root element named '{actualStackName}'.
                    The file must be named '{actualStackName}.xml': this Stack repository is not valid.
                    """ );
                return false;
            }
            return true;
        }
        catch( Exception ex )
        {
            monitor.Error( $"Error while reading default World definition file '{stackNameFromUrl}.xml'.", ex );
            return false;
        }
    }

    /// <summary>
    /// Finds a git stack here or above by looking for ".PrivateStack" or ".PublicStack" folder. 
    /// </summary>
    /// <param name="path">Starting path.</param>
    /// <returns>A git stack or the empty path.</returns>
    public static NormalizedPath FindGitStackPath( NormalizedPath path )
    {
        foreach( var tryPath in path.PathsToFirstPart( null, [PublicStackName, PrivateStackName] ) )
        {
            if( Directory.Exists( tryPath ) ) return tryPath;
        }
        return default;
    }

    /// <summary>
    /// Closes this stack. This releases the world (if a world has been opened) and if the <see cref="WorldDefinitionFile"/>
    /// has been modified but not yet saved, it is saved and a commit is created.
    /// <para>
    /// Once called, it is useless to call <see cref="Dispose()"/> (but it doesn't harm).
    /// </para>
    /// </summary>
    /// <param name="monitor">The required monitor.</param>
    /// <returns>True on success, false if an error occurred when saving the definition file.</returns>
    public bool Close( IActivityMonitor monitor )
    {
        bool success = true;
        if( _world != null )
        {
            if( _world.DefinitionFile.IsDirty )
            {
                success = _world.DefinitionFile.SaveFile( monitor ) && Commit( monitor, "Updated Definition file." );
            }
            _world.DisposeRepositoriesAndReleasePlugins();
            _world = null;
        }
        _git.Dispose();
        return success;
    }

    /// <summary>
    /// Close this world. This doesn't handle the save of the <see cref="WorldDefinitionFile"/>: use <see cref="Close(IActivityMonitor)"/>
    /// if the definition file must be saved and committed.
    /// </summary>
    public void Dispose()
    {
        if( _world != null )
        {
            if( _world.DefinitionFile.IsDirty )
            {
                ActivityMonitor.StaticLogger.Warn( "World's DefinitionFile has been modified but not saved." );
            }
            _world.DisposeRepositoriesAndReleasePlugins();
            _world = null;
        }
        _git.Dispose();
    }

}

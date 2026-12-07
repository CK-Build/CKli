using CK.Core;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Xml.Linq;

namespace CKli.Core;

/// <summary>
/// A world's repository. Encapsulates a <see cref="GitRepository"/>.
/// </summary>
public sealed class Repo
{
    readonly World _world;
    // World.Dispose() disposes the Git repository.
    internal readonly GitRepository _git;
    // For PrimaryPluginContext.GetConfigurationFor( Repo ).
    internal readonly XElement _configuration;
    readonly int _index;
    readonly RandomId _repoId;
    internal readonly Repo? _nextRepo;
    GitRepository.SimpleStatusInfo _status;

    internal Repo( World world, GitRepository git, XElement configuration, int index, RandomId repoId, Repo? nextRepo )
    {
        _world = world;
        _git = git;
        _configuration = configuration;
        _index = index;
        _repoId = repoId;
        _nextRepo = nextRepo;
    }

    /// <summary>
    /// Gets the World that contains this repository.
    /// </summary>
    public World World => _world;

    /// <summary>
    /// Gets the 'origin' remote repository url.
    /// </summary>
    public Uri OriginUrl => _git.RepositoryKey.OriginUrl;

    /// <summary>
    /// Gets this repo's working folder.
    /// </summary>
    public NormalizedPath WorkingFolder => _git.WorkingFolder;

    /// <summary>
    /// Gets this short path to display for this repository.
    /// </summary>
    public NormalizedPath DisplayPath => _git.DisplayPath;

    /// <summary>
    /// Gets the git status.
    /// This status is computed on demand and cached.
    /// </summary>
    public GitRepository.SimpleStatusInfo GitStatus
    {
        get
        {
            if( _status.IsDefault )
            {
                _status = _git.GetSimpleStatusInfo();
            }
            return _status;
        }
    }

    /// <summary>
    /// Gets the wrapped <see cref="GitRepository"/>. This should be used when the simplified API that
    /// this wrapper offers is not enough.
    /// <para>
    /// This object MUST NOT be disposed.
    /// </para>
    /// </summary>
    public GitRepository GitRepository => _git;

    /// <summary>
    /// Gets the index of this Repo in the World according to <see cref="WorldDefinitionFile.RepoOrder"/>.
    /// </summary>
    public int Index => _index;

    /// <summary>
    /// Gets a unique identifier (randomly generated) for this Repo.
    /// <para>
    /// This is stored in the git repository in the "ckli-repo" annotated tag: this identifier is independent
    /// of any names (origin url, name of the stack, etc.): it should be used as a the identifier of a Repo
    /// when data must be externally associated to it.
    /// </para>
    /// <para>
    /// The "ckli-repo" tag also contains the <see cref="StackRepository.OriginUrl"/> of the stack that contains
    /// this Repo. The tag is updated if the Stack url changes (this is currently only for information). 
    /// </para>
    /// </summary>
    public RandomId CKliRepoId => _repoId;

    /// <summary>
    /// Mirror of <see cref="RepoPluginBase{T}.Get(IActivityMonitor, Repo)"/>.
    /// </summary>
    /// <typeparam name="T">The <see cref="RepoInfo"/> precise type.</typeparam>
    /// <param name="monitor">The monitor.</param>
    /// <returns>The information.</returns>
    public T GetInfo<T>( IActivityMonitor monitor ) where T : RepoInfo
    {
        return ((RepoPluginBase<T>)_world.FindRepoInfoPlugin( typeof( T ) )).Get( monitor, this );
    }

    /// <summary>
    /// Mirror of <see cref="RepoPluginBase{T}.GetWithoutIssue(IActivityMonitor, Repo, string?)"/>.
    /// </summary>
    /// <param name="monitor">The monitor.</param>
    /// <param name="repo">The repository.</param>
    /// <param name="before">Expected following operation description. When null, no error is emitted (it must be emitted by the caller).</param>
    /// <returns>The non null info or null if there are issues.</returns>
    public T? GetInfoWithoutIssue<T>( IActivityMonitor monitor, Repo repo, string? before = "continuing" ) where T : RepoInfo
    {
        return ((RepoPluginBase<T>)_world.FindRepoInfoPlugin( typeof( T ) )).GetWithoutIssue( monitor, this );
    }

    /// <summary>
    /// Returns the <see cref="DisplayPath"/> (with its link to <see cref="WorkingFolder"/>) preceded by the "✱"
    /// marker when this repository <see cref="GitRepository.SimpleStatusInfo.IsDirty">is dirty</see> - and by the 2 columns wide
    /// blank that stands for it when it is not, so that a column of repository names aligns either way.
    /// <para>
    /// This is the single rendering of a repository name. <see cref="ToRenderable(ScreenType, string?, bool, bool)"/>
    /// builds on it, and so do the "ckli build" roadmap and "ckli deps update" through the
    /// <see cref="ToNameRenderable(ScreenType, bool)"/> overload below: they cannot drift apart.
    /// </para>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="style">The style of the name and of the dirty marker.</param>
    /// <returns>The renderable.</returns>
    public IRenderable ToNameRenderable( ScreenType screenType, TextStyle style )
    {
        // The style is carried by the outer box, so it covers the dirty marker and the 2 columns that stand
        // for it when the repository is clean - not only the name.
        IRenderable r = ToInlineNameRenderable( screenType, TextStyle.None );
        r = GitStatus.IsDirty
                ? r.Box( paddingRight: 1 )
                : r.Box( paddingLeft: 2, paddingRight: 1 );
        return r.Box( style: style );
    }

    /// <summary>
    /// Returns the <see cref="ToLinkedNameRenderable(ScreenType, TextStyle)"/> preceded by the "✱" marker when this
    /// repository <see cref="GitRepository.SimpleStatusInfo.IsDirty">is dirty</see>, without the alignment gutter
    /// that stands for it when it is not: a display that lists repositories inline uses this one so that a dirty
    /// repository is visible there too.
    /// <para>
    /// This is the inner half of <see cref="ToNameRenderable(ScreenType, TextStyle)"/>.
    /// </para>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="style">The style of the name and of the dirty marker.</param>
    /// <returns>The renderable.</returns>
    public IRenderable ToInlineNameRenderable( ScreenType screenType, TextStyle style )
    {
        IRenderable r = ToLinkedNameRenderable( screenType, TextStyle.None );
        if( GitStatus.IsDirty )
        {
            r = r.AddLeft( screenType.Text( "✱" ).Box( paddingRight: 1 ) );
        }
        return r.Box( style: style );
    }

    /// <summary>
    /// Returns the bare <see cref="DisplayPath"/> with its link to <see cref="WorkingFolder"/>: no dirty marker
    /// and no alignment gutter, so that it can appear inside a sentence or in a comma separated list.
    /// <para>
    /// This is the innermost part of <see cref="ToInlineNameRenderable(ScreenType, TextStyle)"/> and
    /// <see cref="ToNameRenderable(ScreenType, TextStyle)"/>: a display that must not show the dirty marker uses
    /// this one rather than another rendering of a repository name.
    /// </para>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="style">The style of the name.</param>
    /// <returns>The renderable.</returns>
    public IRenderable ToLinkedNameRenderable( ScreenType screenType, TextStyle style )
    {
        return screenType.Text( DisplayPath, style ).HyperLink( new Uri( WorkingFolder ) );
    }

    /// <summary>
    /// Gets the style that the commands writing to a set of repositories share: green is "this one is going to
    /// be written". This convention lives here rather than in each of them.
    /// </summary>
    /// <param name="willBeWritten">
    /// True when the command about to run will write to this repository - the "ckli build" roadmap reads it as
    /// "this will be built" and "ckli deps update" as "this will be updated". The name is then green, or red
    /// when this repository is dirty. False gives gray (dark red when dirty).
    /// </param>
    /// <returns>The style.</returns>
    public TextStyle GetNameStyle( bool willBeWritten )
    {
        bool dirty = GitStatus.IsDirty;
        return new TextStyle( willBeWritten
                                ? (dirty ? ConsoleColor.Red : ConsoleColor.Green)
                                : (dirty ? ConsoleColor.DarkRed : ConsoleColor.DarkGray),
                              ConsoleColor.Black );
    }

    /// <summary>
    /// Returns the <see cref="ToNameRenderable(ScreenType, TextStyle)"/> in the <see cref="GetNameStyle(bool)"/>.
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="willBeWritten">See <see cref="GetNameStyle(bool)"/>.</param>
    /// <returns>The renderable.</returns>
    public IRenderable ToNameRenderable( ScreenType screenType, bool willBeWritten )
    {
        return ToNameRenderable( screenType, GetNameStyle( willBeWritten ) );
    }

    /// <summary>
    /// Returns the JSON description of this repository for the <see cref="JsonScreen"/>: this is the JSON
    /// counterpart of <see cref="ToRenderable(ScreenType, bool, bool, bool)"/> with all its columns.
    /// <code>
    /// {
    ///   "name": "CK-Core",                  // The DisplayPath: the identifier of the repository in every JSON.
    ///   "path": "C:/Dev/CK/CK-Core",        // The WorkingFolder.
    ///   "index": 0,                         // The index in the World.
    ///   "branch": "dev/stable",             // The current branch name ("(no branch)" for a detached head).
    ///   "dirty": false,
    ///   "operation": null,                  // The pending operation ("Merge", "Rebase", etc.) or null.
    ///   "conflicts": 0,
    ///   "ahead": 0,                         // Null when the branch doesn't track a remote branch.
    ///   "behind": 0,                        // Null when the branch doesn't track a remote branch.
    ///   "originUrl": "https://...",
    ///   "statusError": null                 // The error when the status cannot be read.
    /// }
    /// </code>
    /// </summary>
    /// <param name="refreshStatus">
    /// True to read the <see cref="GitStatus"/> again: the status is cached and a command that changed the
    /// repository (a pull, a push, a fetch) must refresh it.
    /// </param>
    /// <returns>A new JSON object.</returns>
    public JsonObject ToJson( bool refreshStatus = false )
    {
        if( refreshStatus ) _status = _git.GetSimpleStatusInfo();
        var status = GitStatus;
        return new JsonObject
        {
            ["name"] = DisplayPath.Path,
            ["path"] = WorkingFolder.Path,
            ["index"] = _index,
            ["branch"] = status.CurrentBranchName,
            ["dirty"] = status.IsDirty,
            ["operation"] = status.Operation == CurrentOperation.None ? null : status.Operation.ToString(),
            ["conflicts"] = status.ConflictCount,
            ["ahead"] = status.CommitAhead,
            ["behind"] = status.CommitBehind,
            ["originUrl"] = OriginUrl.ToString(),
            ["statusError"] = status.StatusError
        };
    }

    /// <summary>
    /// Returns a JSON array of <see cref="ToJson(bool)"/>.
    /// </summary>
    /// <param name="repos">The repositories.</param>
    /// <param name="refreshStatus">True to read the <see cref="GitStatus"/> again.</param>
    /// <returns>A new JSON array.</returns>
    public static JsonArray ToJson( IEnumerable<Repo> repos, bool refreshStatus = false )
    {
        var result = new JsonArray();
        foreach( var r in repos ) result.Add( r.ToJson( refreshStatus ) );
        return result;
    }

    /// <summary>
    /// Returns the <see cref="DisplayPath"/> (with its link to <see cref="WorkingFolder"/>) as a <see cref="ContentBox"/>
    /// or a <see cref="HorizontalContent"/> with it and:
    /// <list type="number">
    ///     <item>A box with its current branch name.</item>
    ///     <item>A Box with the commit remotes ↑0↓0 differences indicator.</item>
    ///     <item>A Box with the <see cref="Repo.OriginUrl"/>.</item>
    /// </list>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="withBranchName">True to add a box with the current branch name.</param>
    /// <param name="withRemoteDiffCount">True to add a box with the commit remotes ↑0↓0 differences indicator.</param>
    /// <param name="withOriginUrl">True to add a box with the <see cref="OriginUrl"/>.</param>
    /// <returns>The renderable.</returns>
    /// <remarks>
    /// A <see cref="GitRepository.SimpleStatusInfo.StatusError"/> is always added last, in red.
    /// </remarks>
    public IRenderable ToRenderable( ScreenType screenType, bool withBranchName = false, bool withRemoteDiffCount = false, bool withOriginUrl = false )
    {
        return ToRenderable( screenType, withBranchName ? GitStatus.CurrentBranchName : null, withRemoteDiffCount, withOriginUrl );
    }

    /// <summary>
    /// Returns the <see cref="DisplayPath"/> (with its link to <see cref="WorkingFolder"/>) as a <see cref="ContentBox"/>
    /// or a <see cref="HorizontalContent"/> with it and:
    /// <list type="number">
    ///     <item>A box with its current branch name.</item>
    ///     <item>A Box with the commit remotes ↑0↓0 differences indicator.</item>
    ///     <item>A Box with the <see cref="Repo.OriginUrl"/>.</item>
    /// </list>
    /// </summary>
    /// <param name="screenType">The screen type.</param>
    /// <param name="branchName">Non null to add a box with the branch name.</param>
    /// <param name="withRemoteDiffCount">True to add a box with the commit remotes ↑0↓0 divergence indicator.</param>
    /// <param name="withOriginUrl">True to add a box with the <see cref="OriginUrl"/>.</param>
    /// <returns>The renderable.</returns>
    public IRenderable ToRenderable( ScreenType screenType, string? branchName = null, bool withRemoteDiffCount = false, bool withOriginUrl = false )
    {
        var status = GitStatus;

        // First Box.
        IRenderable folder = ToNameRenderable( screenType,
                                               new TextStyle( status.IsDirty ? ConsoleColor.DarkRed : ConsoleColor.DarkGreen,
                                                              ConsoleColor.Black ) );
        if( branchName != null )
        {
            folder = folder.AddRight( screenType.Text( $"⎇ {branchName}" ).Box( marginRight: 1 ) );
            // An operation that waits in the working folder (typically a merge whose conflicts must be resolved
            // before it is committed) is the reason why this repository is dirty: it must be visible.
            if( status.Operation != CurrentOperation.None )
            {
                folder = folder.AddRight( screenType.Text( GetOperationText( status ), ConsoleColor.Yellow ).Box( marginRight: 1 ) );
            }
        }
        if( withRemoteDiffCount )
        {
            if( status.IsTracked )
            {
                var diff = CommitDiff( screenType, '↑', status.CommitAhead.Value )
                           .AddRight( CommitDiff( screenType, '↓', status.CommitBehind.Value ) );
                folder = folder.AddRight( diff.Box( marginRight: 1 ) );
            }
            else
            {
                folder = folder.AddRight( screenType.Text( "(untracked)", foreColor: ConsoleColor.DarkGray ).Box( marginRight: 1 ) );
            }
        }
        if( withOriginUrl )
        {
            folder = folder.AddRight( screenType.Text( OriginUrl.ToString(), foreColor: ConsoleColor.DarkBlue ).HyperLink( OriginUrl ).Box( marginRight: 1 ) );
        }
        // A status that cannot be read is an error of this repository: it is shown on its row, whatever the columns.
        if( status.StatusError != null )
        {
            folder = folder.AddRight( screenType.Text( $"Status error: {status.StatusError}", ConsoleColor.Red ).Box( marginRight: 1 ) );
        }
        return folder;

        static IRenderable CommitDiff( ScreenType screenType, char aheadOrBehind, int count )
        {
            return screenType.Text( $"{aheadOrBehind}{count}",
                                    count != 0
                                        ? new TextStyle( new Color( System.ConsoleColor.Red, System.ConsoleColor.Black ), TextEffect.Bold )
                                        : TextStyle.None );
        }

        // "(merging, 1 conflict)" while conflicts remain, "(merging, resolved)" when only the commit is missing.
        static string GetOperationText( GitRepository.SimpleStatusInfo status )
        {
            var operation = status.Operation switch
            {
                CurrentOperation.Merge => "merging",
                CurrentOperation.Revert or CurrentOperation.RevertSequence => "reverting",
                CurrentOperation.CherryPick or CurrentOperation.CherryPickSequence => "cherry-picking",
                CurrentOperation.Bisect => "bisecting",
                CurrentOperation.ApplyMailbox => "applying patches",
                _ => "rebasing"
            };
            var conflicts = status.ConflictCount switch
            {
                0 => "resolved",
                1 => "1 conflict",
                int n => $"{n} conflicts"
            };
            return $"({operation}, {conflicts})";
        }
    }

    /// <summary>
    /// Helper to use with non sensitive commands: arguments and standard output and error is logged.
    /// <para>
    /// Use <see cref="ProcessRunner.RunProcess"/> directly if sensitive information may appear.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor: its <see cref="IActivityMonitor.ParallelLogger"/> will be used.</param>
    /// <param name="args">The arguments.</param>
    /// <param name="stdOut">Optional capture of the standard output.</param>
    /// <param name="stdErr">Optional capture of the standard error.</param>
    /// <param name="noLog">True to log the standard output and error.</param>
    /// <param name="cancellation">Cancellation token.</param>
    /// <returns>True if the exist code is 0, false otherwise.</returns>
    public bool RunDotnet( IActivityMonitor monitor,
                           string args,
                           StringBuilder? stdOut = null,
                           StringBuilder? stdErr = null,
                           bool noLog = false,
                           CancellationToken cancellation = default )
    {
        using( monitor.OpenInfo( $"Executing 'dotnet {args}' in '{_git.DisplayPath}'." ) )
        {
            var e = ProcessRunner.RunProcess( monitor.ParallelLogger,
                                              "dotnet",
                                              args,
                                              _git.WorkingFolder,
                                              stdOut: stdOut,
                                              stdErr: stdErr,
                                              noLog: noLog,
                                              cancellation: cancellation );
            if( e != 0 )
            {
                monitor.CloseGroup( $"Failed with code '{e}'." );
                return false;
            }
        }
        return true;
    }


    /// <summary>
    /// Overridden to return the <see cref="DisplayPath"/>.
    /// </summary>
    /// <returns>This display path.</returns>
    public override string ToString() => _git.DisplayPath;
}

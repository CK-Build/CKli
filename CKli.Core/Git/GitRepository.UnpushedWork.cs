using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CKli.Core;

public sealed partial class GitRepository
{
    /// <summary>
    /// Describes the work of a clone that no remote has: uncommitted changes, stashes and, for every local branch,
    /// the commits that no remote-tracking branch contains (a branch ahead of its remote one as well as a branch that
    /// has never been pushed). The remote-tracking branches are the ones of the last fetch.
    /// </summary>
    /// <param name="git">The repository to analyze.</param>
    /// <returns>The descriptions of the unpushed work. Empty when everything is on a remote.</returns>
    internal static List<string> GetUnpushedWork( Repository git )
    {
        var result = new List<string>();
        try
        {
            if( git.RetrieveStatus( _checkDirtyOptions ).IsDirty )
            {
                result.Add( "the working folder has uncommitted changes" );
            }
        }
        catch( LibGit2SharpException ex )
        {
            result.Add( $"the status of the working folder cannot be read ({ex.Message})" );
        }
        int stashCount = git.Stashes.Count();
        if( stashCount > 0 )
        {
            result.Add( $"{stashCount} stash(es)" );
        }
        var remoteTips = git.Branches.Where( b => b.IsRemote && b.Tip != null ).Select( b => (object)b.Tip ).ToList();
        foreach( var b in git.Branches.Where( b => !b.IsRemote && b.Tip != null ).OrderBy( b => b.FriendlyName, StringComparer.Ordinal ) )
        {
            var filter = new CommitFilter { IncludeReachableFrom = b.Tip };
            if( remoteTips.Count > 0 ) filter.ExcludeReachableFrom = remoteTips;
            int count = git.Commits.QueryBy( filter ).Count();
            if( count > 0 )
            {
                result.Add( $"branch '{b.FriendlyName}' has {count} commit(s) that no remote branch contains" );
            }
        }
        return result;
    }
}

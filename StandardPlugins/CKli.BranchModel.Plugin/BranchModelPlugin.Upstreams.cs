using CK.Core;
using CKli.Core;
using CKli.ShallowSolution.Plugin;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CKli.BranchModel.Plugin;

public sealed partial class BranchModelPlugin
{
    /// <summary>
    /// Finds the upstreams that a branch command must handle with a repository ("ckli branch close" and
    /// "ckli branch merge"): the ones that produce, in the same branch, a version that the repository consumes.
    /// <para>
    /// The solutions are read from the "dev/" branch when it exists. The "branches" are ordered from the closest
    /// one: a repository is considered in the first one that exists.
    /// </para>
    /// </summary>
    sealed class BranchUpstreams
    {
        readonly SolutionReader _reader;
        readonly IReadOnlyList<BranchName> _branches;
        readonly HotBranch?[] _heads;
        readonly GitSolution?[] _solutions;
        readonly Dictionary<string, int> _producers;

        public BranchUpstreams( IActivityMonitor monitor,
                                ShallowSolutionPlugin shallowSolution,
                                BranchModelInfo[] infos,
                                IReadOnlyList<BranchName> branches )
        {
            _reader = new SolutionReader( shallowSolution );
            _branches = branches;
            _heads = new HotBranch?[infos.Length];
            _solutions = new GitSolution?[infos.Length];
            // The producers of the World where the branch exists, read from the branch: only these can be upstreams.
            _producers = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );
            for( int i = 0; i < infos.Length; i++ )
            {
                var hb = branches.Select( b => infos[i].Branches[b.Index] ).FirstOrDefault( b => b.Exists );
                if( hb == null ) continue;
                _heads[i] = hb;
                var sol = _reader.Read( monitor, infos[i].Repo, hb.GitDevBranch ?? hb.GitBranch! );
                if( sol != null )
                {
                    _solutions[i] = sol;
                    RegisterProducer( _producers, i, sol );
                }
            }
        }

        /// <summary>
        /// Gets whether all the solutions have been successfully read.
        /// </summary>
        public bool Success => _reader.Success;

        /// <summary>
        /// Gets the closest existing branch of a repository. Null when none exists.
        /// </summary>
        public HotBranch? GetHead( int index ) => _heads[index];

        /// <summary>
        /// Gets the indexes of the direct upstreams of a repository.
        /// </summary>
        public IEnumerable<int> GetUpstreams( int index )
        {
            var sol = _solutions[index];
            return sol == null
                    ? []
                    : sol.Consumed.Where( c => _branches.Any( b => b.Match( c.Version ) ) )
                                  .Select( c => _producers.TryGetValue( c.PackageId, out var u ) ? u : -1 )
                                  .Where( u => u >= 0 && u != index )
                                  .Distinct();
        }
    }

    /// <summary>
    /// Collects the repositories of the <paramref name="scope"/> and, transitively, their upstreams. The result is
    /// ordered: an upstream appears before the repositories that consume it.
    /// </summary>
    /// <param name="count">The number of repositories.</param>
    /// <param name="scope">The indexes of the initial repositories.</param>
    /// <param name="getUpstreams">Gets the direct upstreams of a repository.</param>
    /// <param name="onAdded">Called when a repository that is not in the scope is added, with the one that consumes it.</param>
    /// <returns>The indexes of the repositories.</returns>
    static List<int> CollectWithUpstreams( int count, IReadOnlyList<int> scope, Func<int, IEnumerable<int>> getUpstreams, Action<int, int> onAdded )
    {
        var result = new List<int>();
        var seen = new bool[count];
        foreach( var i in scope ) Visit( i );
        return result;

        void Visit( int i )
        {
            if( seen[i] ) return;
            seen[i] = true;
            foreach( var u in getUpstreams( i ) )
            {
                if( !seen[u] && !scope.Contains( u ) ) onAdded( u, i );
                Visit( u );
            }
            result.Add( i );
        }
    }
}

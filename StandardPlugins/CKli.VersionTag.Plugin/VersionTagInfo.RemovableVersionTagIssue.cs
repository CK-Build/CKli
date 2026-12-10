using CK.Core;
using CKli.Core;
using LibGit2Sharp;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagInfo
{
    sealed class RemovableVersionTagIssue : World.Issue
    {
        readonly IReadOnlyList<Tag> _tagsToDelete;

        public RemovableVersionTagIssue( string title,
                                         IRenderable body,
                                         Repo repo,
                                         IReadOnlyList<Tag> tagsToDelete,
                                         bool implicitIssue )
            : base( title, body, repo, implicitIssue )
        {
            _tagsToDelete = tagsToDelete;
        }

        protected override ValueTask<bool> ExecuteAsync( IActivityMonitor monitor, CKliEnv context, World world, CancellationToken cancellation )
        {
            Throw.DebugAssert( Repo != null );
            using var gLog = monitor.OpenInfo( $"Deleting {_tagsToDelete.Count} version tags." );
            // Idempotent: a tag that is already gone (or listed twice) is ignored.
            return ValueTask.FromResult( Repo.GitRepository.DeleteLocalTags( monitor, _tagsToDelete.Select( t => t.CanonicalName ) ) );
        }
    }

}


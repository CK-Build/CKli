using CK.Core;
using LibGit2Sharp;
using NUnit.Framework;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;

namespace CKli.Core.Tests;

[TestFixture]
public partial class TagTests
{
    // At least one test here pushes, so the write PAT for the "FILESYSTEM" is required.
    [OneTimeSetUp]
    public void OneTimeSetup() => TestEnv.SetFileSystemWritePAT();

    [OneTimeTearDown]
    public void OneTimeTearDown() => TestEnv.RemoveFileSystemWritePAT();

    [Test]
    public async Task TagFetchMode_All_must_not_be_the_default_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" ).ToString();

        var repo1 = context.CurrentDirectory.AppendPart( "Dev1" );
        using var dev1 = new Repository( Repository.Clone( remoteUrl, repo1 ) );
        var origin1 = dev1.Network.Remotes["origin"];

        // Dev1 creates a tag and pushes it.
        // She can modify it locally but pushing it fails: the remote tag must first be deleted.
        {
            var t = dev1.Tags.Add( "test", dev1.Head.Tip, context.Committer, "Annotated message.", allowOverwrite: true );
            dev1.Network.Push( origin1, t.CanonicalName );

            var t2 = dev1.Tags.Add( "test", dev1.Head.Tip, context.Committer, "Annotated message 2.", allowOverwrite: true );
            t2.CanonicalName.ShouldBe( t.CanonicalName );
            Should.Throw<LibGit2SharpException>( () => dev1.Network.Push( origin1, t2.CanonicalName ) )
                  .Message.ShouldBe( "object is no commit object" );

            dev1.Network.Push( origin1, ":" + t.CanonicalName );
            // A deletion is fortunately idempotent.
            Should.NotThrow( () => dev1.Network.Push( origin1, ":" + t.CanonicalName ) );

            // This updates the remote tag.
            Should.NotThrow( () => dev1.Network.Push( origin1, t2.CanonicalName ) );
        }
        // Dev2 clones the repository.
        // He has the updated message and decides to update it.
        var repo2 = context.CurrentDirectory.AppendPart( "Dev2" );
        using var dev2 = new Repository( Repository.Clone( remoteUrl, repo2 ) );
        var origin2 = dev2.Network.Remotes["origin"];
        // Messages are normalized to end with a newline.
        dev2.Tags["test"].Annotation.Message.ReplaceLineEndings().ShouldBe( """
            Annotated message 2.

            """ );
        // To push a tag, one can use the '+' prefix that avoids to first delete it.
        {
            var t = dev2.Tags.Add( "test", dev2.Head.Tip, context.Committer, "Annotated message 3 (from Dev2).", allowOverwrite: true );
            Should.Throw<LibGit2SharpException>( () => dev2.Network.Push( origin1, t.CanonicalName ) )
                  .Message.ShouldBe( "object is no commit object" );
            // dev2.Network.Push( origin2, ":" + t.CanonicalName );
            Should.NotThrow( () => dev2.Network.Push( origin2, "+" + t.CanonicalName ) );
        }

        // Dev1 now fetches all the branches...
        // With all the tags?... Not that easy :-( but this seems to work.
        // https://stackoverflow.com/questions/1204190/does-git-fetch-tags-include-git-fetch
        {
            IEnumerable<string> refSpecs = origin1.FetchRefSpecs.Select( x => x.Specification );
            Commands.Fetch( dev1, origin1.Name, refSpecs, new FetchOptions()
            {
                TagFetchMode = TagFetchMode.All
            }, "Dev1 fetch." );
        }
        // The dev1 tag now exists!
        dev1.Tags["test"].Annotation.Message.ReplaceLineEndings().ShouldBe( """
            Annotated message 3 (from Dev2).

            """ );

        // Dev1 changes the tag locally.
        dev1.Tags.Add( "test", dev1.Head.Tip, context.Committer, "Annotated message (changed by Dev1 but not pushed).", allowOverwrite: true );
        // And fetches again.
        {
            IEnumerable<string> refSpecs = origin1.FetchRefSpecs.Select( x => x.Specification );
            Commands.Fetch( dev1, origin1.Name, refSpecs, new FetchOptions()
            {
                TagFetchMode = TagFetchMode.All
            }, "Dev1 fetch." );
        }
        // The dev1 tag is updated: the local modifications are lost.
        //
        // => TagFetchMode.All MUST NOT be the default!
        //
        dev1.Tags["test"].Annotation.Message.ReplaceLineEndings().ShouldBe( """
            Annotated message 3 (from Dev2).

            """ );
    }

    [Test]
    public async Task with_TagFetchMode_None_tags_can_managed_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" ).ToString();

        var timPath = context.CurrentDirectory.AppendPart( "Tim" );
        using var tim = new Repository( Repository.Clone( remoteUrl, timPath ) );
        var timOrigin = tim.Network.Remotes["origin"];

        var bobPath = context.CurrentDirectory.AppendPart( "Bob" );
        using var bob = new Repository( Repository.Clone( remoteUrl, bobPath ) );
        var bobOrigin = bob.Network.Remotes["origin"];
        // Bob creates "branch1" and "branch2" with 3 commits (first and second tagged) and pushes the branches.
        {
            var (branch1, t11, t12) = CreateBranch( context, bobPath, bob, "Bob", "branch1", "t1", true );
            var (branch2, t21, t22) = CreateBranch( context, bobPath, bob, "Bob", "branch2", "t2", true );
        }
        // One can list the tags (name) but not the content of an Annotated tag
        // when the commits have not been fetched.
        var refBefore = tim.Network.ListReferences( timOrigin );
        foreach( var r in refBefore )
        {
            if( r.IsTag )
            {
                var dr = r.ResolveToDirectReference();
                if( dr.Target == null )
                {
                    dr.TargetIdentifier.ShouldNotBeNull( "But we have the sha of the annotated tag or the commit." );
                }
            }
        }
        // Tim fetch branches with TagFetchMode.None.
        {
            IEnumerable<string> refSpecs = timOrigin.FetchRefSpecs.Select( x => x.Specification );
            Commands.Fetch( tim, "origin", refSpecs, new FetchOptions()
            {
                TagFetchMode = TagFetchMode.None
            }, logMessage: "Tim" );
            // No tags.
            tim.Tags.ShouldBeEmpty();
        }
        var references = tim.Network.ListReferences( timOrigin );
        foreach( var r in references )
        {
            if( r.IsTag )
            {
                var dr = r.ResolveToDirectReference();
                var target = dr.Target.ShouldNotBeNull();
                if( target is TagAnnotation a )
                {
                    a.Message.ReplaceLineEndings().ShouldBe( """
                        Bob message.

                        """ );
                    a.Target.ShouldBeAssignableTo<Commit>();
                }
                else
                {
                    dr.Target.ShouldBeAssignableTo<Commit>();
                }
            }
        }
    }

    // Creates a branch with 3 commits (first annotated tag and second with a lightweight tag).
    static (Branch B, Tag T1, Tag T2) CreateBranch( CKliEnv context,
                                                    NormalizedPath path,
                                                    Repository r,
                                                    string devName,
                                                    string branchName,
                                                    string tagPrefix,
                                                    bool push )
    {
        GitRepository.IsCKliValidTagName( tagPrefix ).ShouldBeTrue();

        var branch = r.CreateBranch( branchName );
        Commands.Checkout( r, branch );

        var someFilePath = path.AppendPart( $"Created-By-{devName}.txt" );

        File.WriteAllText( someFilePath, $"{devName} 1" );
        Commands.Stage( r, someFilePath.LastPart );
        r.Commit( $"{devName} commit 1.", context.Committer, context.Committer );
        var t1 = r.Tags.Add( $"{tagPrefix}-annotated", r.Head.Tip, context.Committer, $"{devName} message.", allowOverwrite: false );

        File.WriteAllText( someFilePath, $"{devName} 2" );
        Commands.Stage( r, someFilePath.LastPart );
        r.Commit( $"{devName} commit 2.", context.Committer, context.Committer );
        var t2 = r.Tags.Add( $"{tagPrefix}-lightweight", r.Head.Tip );

        File.WriteAllText( someFilePath, $"{devName} 3" );
        Commands.Stage( r, someFilePath.LastPart );
        r.Commit( $"{devName} commit 3.", context.Committer, context.Committer );
        if( push )
        {
            // Associates the remote branch and pushes it.
            r.Branches.Update( branch, u => { u.Remote = "origin"; u.UpstreamBranch = branch.CanonicalName; } );
            r.Network.Push( branch );
            // Pushes the tags.
            r.Network.Push( r.Network.Remotes["origin"], [t1.CanonicalName, t2.CanonicalName] );
        }
        return (branch, t1, t2);
    }

    [Test]
    public async Task GitTagInfo_Diff_test_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" );

        var timPath = context.CurrentDirectory.AppendPart( "Tim" );
        using var tim = GitRepository.Clone( TestHelper.Monitor,
                                             new GitRepositoryKey( context.SecretsStore, remoteUrl, true ),
                                             context.Committer,
                                             timPath,
                                             timPath.LastPart ).ShouldNotBeNull();

        var bobPath = context.CurrentDirectory.AppendPart( "Bob" );
        using var bob = GitRepository.Clone( TestHelper.Monitor,
                                             new GitRepositoryKey( context.SecretsStore, remoteUrl, true ),
                                             context.Committer,
                                             bobPath,
                                             bobPath.LastPart ).ShouldNotBeNull();

        // Bob creates "branch1" and "branch2" with 3 commits (first and second tagged).
        // "branch1" is pushed, "branch2" remains local.
        {
            var (branch1, t11, t12) = CreateBranch( context, bobPath, bob.Repository, "Bob", "branch1", "t1", true );
            var (branch2, t21, t22) = CreateBranch( context, bobPath, bob.Repository, "Bob", "branch2", "t2", false );
        }

        // Tim sees the 2 remote-only tags.
        tim.GetDiffTags( TestHelper.Monitor, out var diff ).ShouldBeTrue();
        diff.Entries.Length.ShouldBe( 2 );
        {
            var display = DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) );
            display.ShouldBe( """
                [BLUE]2 remote only:[GRAY]⮐
                t1-annotated, t1-lightweight⮐
                
                """ );
        }
        // Bob sees 2 regular tags (t1) and 2 local only tags (t2).
        bob.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
        diff.Entries.Length.ShouldBe( 4 );
        {
            // One cannot rely on the sort here: the date is the same (git precision is second) and
            // commit sha is... a sha (with the commit date).
            // So map to their single local/remote tag and sort them by name.
            GitTagInfo.LocalRemoteTag[] sorted = diff.Entries.SelectMany( e => e.Tags ).OrderBy( e => e.CanonicalName ).ToArray();

            sorted[0].CanonicalName.ShouldBe( "refs/tags/t1-annotated" );
            sorted[0].Diff.ShouldBe( GitTagInfo.TagDiff.None );
            sorted[0].Commit.Message.ShouldBe( "Bob commit 1.\n" );
            sorted[0].Local?.Annotation?.Message.ShouldBe( "Bob message.\n" );
            sorted[0].Local?.Commit?.Sha.ShouldBe( sorted[0].Commit.Sha );
            sorted[0].Remote?.Commit?.Sha.ShouldBe( sorted[0].Commit.Sha );

            sorted[1].CanonicalName.ShouldBe( "refs/tags/t1-lightweight" );
            sorted[1].Diff.ShouldBe( GitTagInfo.TagDiff.None );
            sorted[1].Commit.Message.ShouldBe( "Bob commit 2.\n" );
            sorted[1].Local?.Commit?.Sha.ShouldBe( sorted[1].Commit.Sha );
            sorted[1].Remote?.Commit?.Sha.ShouldBe( sorted[1].Commit.Sha );

            sorted[2].CanonicalName.ShouldBe( "refs/tags/t2-annotated" );
            sorted[2].Diff.ShouldBe( GitTagInfo.TagDiff.LocalOnly );
            sorted[2].Commit.Message.ShouldBe( "Bob commit 1.\n" );
            sorted[2].Local?.Commit?.Sha.ShouldBe( sorted[2].Commit.Sha );
            sorted[2].Remote.ShouldBeNull();

            sorted[3].CanonicalName.ShouldBe( "refs/tags/t2-lightweight" );
            sorted[3].Diff.ShouldBe( GitTagInfo.TagDiff.LocalOnly );
            sorted[3].Commit.Message.ShouldBe( "Bob commit 2.\n" );
            sorted[3].Local?.Commit?.Sha.ShouldBe( sorted[3].Commit.Sha );
            sorted[3].Remote.ShouldBeNull();

            var display = DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) );
            display.ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [BLUE]2 local only:[GRAY]⮐
                t2-annotated, t2-lightweight⮐

                """ );
        }

        // Tim "ckli fetch". It now sees the 2 tags pushed by Bob.
        tim.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
        diff.Entries.Length.ShouldBe( 2 );
        {
            var display = DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) );
            display.ShouldBe( """
                t1-annotated, t1-lightweight⮐

                """ );
        }
        // Tim & Bob create the same "v4" tag but on 2 different commits.
        tim.FullCheckout( TestHelper.Monitor, "branch1" ).ShouldBeTrue();
        bob.FullCheckout( TestHelper.Monitor, "branch2" ).ShouldBeTrue();
        tim.Repository.ApplyTag( "v4" );
        bob.Repository.ApplyTag( "v4" );
        // As long as these tags remain local, everything is fine.
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [BLUE]1 local only:[GRAY]⮐
                v4⮐

                """ );
            bob.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [BLUE]3 local only:[GRAY]⮐
                t2-annotated, t2-lightweight, v4⮐

                """ );
        }
        // Tim pushes the v4 tag.
        tim.PushTags( TestHelper.Monitor, ["v4"] ).ShouldBeTrue();
        // Now Bob can see a conflict.
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight, v4⮐

                """ );
            bob.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            RedactCommitId( DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ) ).ShouldBe( """
                [RED]⚠ 1 conflicts:[GRAY]⮐
                [DARKRED]- Tag 'v4' is locally on '[Redacted]' but targets '[Redacted]' on the remote.[GRAY]⮐
                t1-annotated, t1-lightweight⮐
                [BLUE]2 local only:[GRAY]⮐
                t2-annotated, t2-lightweight⮐

                """ );
        }
        // And Bob decides that he is right: he pushes it.
        bob.PushTags( TestHelper.Monitor, ["v4"] ).ShouldBeTrue();
        // Now it is Tim that sees a conflict.
        {
            bob.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight, v4⮐
                [BLUE]2 local only:[GRAY]⮐
                t2-annotated, t2-lightweight⮐

                """ );
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            RedactCommitId( DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ) ).ShouldBe( """
                [RED]⚠ 1 conflicts:[GRAY]⮐
                [DARKRED]- Tag 'v4' is locally on '[Redacted]' but targets '[Redacted]' on the remote.[GRAY]⮐
                t1-annotated, t1-lightweight⮐

                """ );
        }
        //
        // Tim gives up by pulling: 'ckli tag pull v4'
        // => Its "v4" is lost, Bob's V4 on branch1 is the winner.
        tim.PullTags( TestHelper.Monitor, ["v4"] ).ShouldBeTrue();
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            RedactCommitId( DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ) ).ShouldBe( """
                t1-annotated, t1-lightweight, v4⮐

                """ );
        }
        // And rewrite it to be an annotated tag (v4 is on Bob's still local branch2's Tip).
        {
            var t4 = tim.Repository.Tags["v4"];
            tim.Repository.Tags.Add( "v4",
                                     t4.Target,
                                     new Signature( "Tim", "tim@mail.com", new DateTimeOffset( 2000, 1, 1, 0, 0, 0, TimeSpan.Zero ) ),
                                     "I'm annotated.",
                                     allowOverwrite: true );
        }
        // There's no "conflict", only a difference with Bob's lightweight tag:
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [MAGENTA]1 differences:[GRAY]⮐
                - 'v4' is locally an annotated tag but remotely a lightweight one.⮐

                """ );
        }
        // Bob rewrite its v4 to also be an annotated tag and pushes it.
        {
            var t4 = bob.Repository.Tags["v4"];
            bob.Repository.Tags.Add( "v4",
                                     t4.Target,
                                     new Signature( "Bob", "bob@mail.com", new DateTimeOffset( 2025, 12, 11, 0, 0, 0, TimeSpan.Zero ) ),
                                     "I'm annotated too.",
                                     allowOverwrite: true );
            bob.PushTags( TestHelper.Monitor, ["v4"] ).ShouldBeTrue();
        }
        // Tim sees a v4 tag that differs.
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            RedactCommitId( DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [MAGENTA]1 differences:[GRAY]⮐
                - 'v4' has:⮐
                │ <local message>⮐
                │  I'm annotated.⮐
                │ <remote message>⮐
                │  I'm annotated too.⮐
                │ <Local tagger>⮐
                │  Tim (tim@mail.com)⮐
                │  on 2000-01-01 00:00:00Z⮐
                │ <remote signature>⮐
                │  Bob (bob@mail.com)⮐
                │  on 2025-12-11 00:00:00Z⮐

                """ );
        }
        // Tim's v4 becomes a lightweight tag: Bob's annotated one is now the only annotated.
        {
            var t4 = tim.Repository.Tags["v4"];
            tim.Repository.Tags.Add( "v4", t4.PeeledTarget, allowOverwrite: true );
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [MAGENTA]1 differences:[GRAY]⮐
                - 'v4' is locally a lightweight tag but remotely an annotated one.⮐

                """ );
        }
        // Tim pulls the v4 tag...
        tim.PullTags( TestHelper.Monitor, ["v4"] ).ShouldBeTrue();
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight, v4⮐

                """ );
        }
        // Tim's only changes the message...
        {
            var t4 = tim.Repository.Tags["v4"];
            tim.Repository.Tags.Add( "v4",
                                     t4.Target,
                                     new Signature( "Bob", "bob@mail.com", new DateTimeOffset( 2025, 12, 11, 0, 0, 0, TimeSpan.Zero ) ),
                                     "I'm annotated.",
                                     allowOverwrite: true );
        }
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight⮐
                [MAGENTA]1 differences:[GRAY]⮐
                - 'v4' has:⮐
                │ <local message>⮐
                │  I'm annotated.⮐
                │ <remote message>⮐
                │  I'm annotated too.⮐

                """ );
        }
        // Fixing the message: no more diffs.
        {
            var t4 = tim.Repository.Tags["v4"];
            tim.Repository.Tags.Add( "v4",
                                     t4.Target,
                                     t4.Annotation!.Tagger,
                                     "I'm annotated too.",
                                     allowOverwrite: true );
        }
        {
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            DebugRenderer.Render( diff.ToRenderable( ScreenType.Default, orderByTagName: true ) ).ShouldBe( """
                t1-annotated, t1-lightweight, v4⮐

                """ );
        }
        // Tests the PullTags( monitor, ["*"] ) that implements:
        //
        // git pull --tags --force.
        //
        {
            var t4 = tim.Repository.Tags["v4"];
            tim.Repository.Tags.Add( "v4",
                         t4.Target,
                         t4.Annotation!.Tagger,
                         "Changed again.",
                         allowOverwrite: true );
            tim.Repository.Tags.Remove( "t1-lightweight" );
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            diff.ToRenderable( ScreenType.Default, orderByTagName: true ).RenderAsString().ShouldBe( """
                t1-annotated
                1 remote only:
                t1-lightweight
                1 differences:
                - 'v4' has:
                │ <local message>
                │  Changed again.
                │ <remote message>
                │  I'm annotated too.

                """ );

            tim.PullTags( TestHelper.Monitor, ["*"] ).ShouldBeTrue();

            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            diff.ToRenderable( ScreenType.Default, orderByTagName: true ).RenderAsString().ShouldBe( """
                t1-annotated, t1-lightweight, v4
                
                """ );

            // Creating a conflict by moving v4 to another commit.
            tim.Repository.Tags.Add( "v4", "master", allowOverwrite: true );
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            RedactCommitId( diff.ToRenderable( ScreenType.Default, orderByTagName: true ).RenderAsString() ).ShouldBe( """
                ⚠ 1 conflicts:
                - Tag 'v4' is locally on '[Redacted]' but targets '[Redacted]' on the remote.
                t1-annotated, t1-lightweight
                
                """ );

            // Pulling resets the conflict.
            tim.PullTags( TestHelper.Monitor, ["*"] ).ShouldBeTrue();
            tim.GetDiffTags( TestHelper.Monitor, out diff ).ShouldBeTrue();
            diff.ToRenderable( ScreenType.Default, orderByTagName: true ).RenderAsString().ShouldBe( """
                t1-annotated, t1-lightweight, v4
                
                """ );
        }

    }

    [Test]
    public async Task tag_delete_is_idempotent_and_fails_when_a_deletion_fails_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", remotes.StackUri )).ShouldBeTrue();
        var inCore = context.ChangeDirectory( "CKt/CK-Core-Projects/CKt-Core" );
        using( var r = new Repository( inCore.CurrentDirectory ) )
        {
            r.ApplyTag( "to-delete" );
        }
        // A tag that doesn't exist is ignored.
        using( TestHelper.Monitor.CollectEntries( out var entries, LogLevelFilter.Warn ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inCore, "tag", "delete", "to-delete", "no-such-tag" )).ShouldBeTrue();
            entries.ShouldBeEmpty();
        }
        using( var r = new Repository( inCore.CurrentDirectory ) )
        {
            r.Tags["to-delete"].ShouldBeNull();
        }
        // A deletion that fails fails the command: it is not only logged.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inCore, "tag", "delete", "invalid..name" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "Error while deleting local tags." ) );
        }
    }

    /// <summary>
    /// Deleting a remote tag that is not there succeeds: DeleteRemoteTags is idempotent (a deletion that the remote
    /// rejects fails, but a local file remote never rejects one: this is not tested here).
    /// </summary>
    [Test]
    public void DeleteRemoteTags_is_idempotent()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" );
        var timPath = context.CurrentDirectory.AppendPart( "Tim" );
        using var tim = GitRepository.Clone( TestHelper.Monitor,
                                             new GitRepositoryKey( context.SecretsStore, remoteUrl, true ),
                                             context.Committer,
                                             timPath,
                                             timPath.LastPart ).ShouldNotBeNull();
        tim.Repository.ApplyTag( "t1" );
        tim.Repository.Network.Push( tim.Repository.Network.Remotes["origin"], "refs/tags/t1" );

        using( TestHelper.Monitor.CollectEntries( out var entries, LogLevelFilter.Warn ) )
        {
            tim.DeleteRemoteTags( TestHelper.Monitor, ["t1", "no-such-tag"] ).ShouldBeTrue();
            tim.DeleteRemoteTags( TestHelper.Monitor, ["t1"] ).ShouldBeTrue();
            entries.ShouldBeEmpty();
        }
        using var remote = new Repository( new Uri( remoteUrl.ToString() ).LocalPath );
        remote.Tags["t1"].ShouldBeNull();
    }

    static string RedactCommitId( string text )
    {
        return _rCommitId().Replace( text, "'[Redacted]'" ); 
    }

    [GeneratedRegex( "'[0-9a-f]{5,}'" )]
    private static partial Regex _rCommitId();
}



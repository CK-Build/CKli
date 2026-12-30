using CK.Core;
using LibGit2Sharp;
using NUnit.Framework;
using Shouldly;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using static CK.Testing.MonitorTestHelper;

namespace CKli.Core.Tests;

[TestFixture]
public partial class GitRepositoryTests
{
    // At least one test here pushes, so the write PAT for the "FILESYSTEM" is required. That is useless
    // (credentials are not used on local file system) but it's good to not make an exception for this case.
    // Once per fixture: registering it is a "dotnet user-secrets" process writing a shared file, doing it
    // around every test is churn on a file that has no transaction.
    [OneTimeSetUp]
    public void OneTimeSetup() => TestEnv.SetFileSystemWritePAT();

    // OneTimeTearDown is the finally: it runs even when a test fails. The secret must never be left in the
    // store, a fixture that pushes is the one responsible for registering it.
    [OneTimeTearDown]
    public void OneTimeTearDown() => TestEnv.RemoveFileSystemWritePAT();

    [Test]
    public void GitStatus_detached_head_state()
    {
        var context = TestEnv.EnsureCleanFolder();
        using var r = GitRepository.InitOrphanRepository( TestHelper.Monitor,
                                                          context.SecretsStore,
                                                          context.CurrentDirectory,
                                                          context.CurrentDirectory.LastPart,
                                                          isPublic: true );
        r.ShouldNotBeNull();
        r.GetSimpleStatusInfo().CurrentBranchName.ShouldBe( "main" );
        r.GetSimpleStatusInfo().IsDetachedHead.ShouldBeFalse();
        File.WriteAllText( context.CurrentDirectory.AppendPart( "SomeFile.txt" ), "Some content." );
        r.Commit( TestHelper.Monitor, "First commit." );
        Commands.Checkout( r.Repository, r.Repository.Head.Tip );
        var status = r.GetSimpleStatusInfo();
        status.IsDetachedHead.ShouldBeTrue();
        status.CurrentBranchName.ShouldBe( "(no branch)" );
    }

    /// <summary>
    /// A merge that conflicts waits in the working folder: the status says so, with the number of files that are
    /// still conflicted. Once they are resolved (staged), only the commit is missing: the operation is still a merge.
    /// </summary>
    [Test]
    public void GitStatus_tells_a_merge_in_progress_and_its_conflicts()
    {
        var context = TestEnv.EnsureCleanFolder();
        using var r = GitRepository.InitOrphanRepository( TestHelper.Monitor,
                                                          context.SecretsStore,
                                                          context.CurrentDirectory,
                                                          context.CurrentDirectory.LastPart,
                                                          isPublic: true );
        r.ShouldNotBeNull();
        var file = context.CurrentDirectory.AppendPart( "SomeFile.txt" );
        File.WriteAllText( file, "Base." );
        r.Commit( TestHelper.Monitor, "Base." );
        var other = r.Repository.CreateBranch( "other" );
        File.WriteAllText( file, "Main." );
        r.Commit( TestHelper.Monitor, "Main." );
        Commands.Checkout( r.Repository, other );
        File.WriteAllText( file, "Other." );
        r.Commit( TestHelper.Monitor, "Other." );
        Commands.Checkout( r.Repository, r.Repository.Branches["main"] );
        r.GetSimpleStatusInfo().Operation.ShouldBe( CurrentOperation.None );

        r.Repository.Merge( r.Repository.Branches["other"], r.Committer, new MergeOptions { CommitOnSuccess = false } )
                    .Status.ShouldBe( MergeStatus.Conflicts );
        var status = r.GetSimpleStatusInfo();
        status.Operation.ShouldBe( CurrentOperation.Merge );
        status.ConflictCount.ShouldBe( 1 );
        status.IsDirty.ShouldBeTrue();
        // The head is not clean: the merge in progress is named, not reported as mere uncommitted changes.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            r.CheckCleanCommit( TestHelper.Monitor ).ShouldBeFalse();
            logs.ShouldContain( t => t.Contains( "has a merge in progress (main): 1 conflict(s) remain: resolve them and commit it (or abort it)." ) );
        }

        File.WriteAllText( file, "Resolved." );
        Commands.Stage( r.Repository, "SomeFile.txt" );
        status = r.GetSimpleStatusInfo();
        status.Operation.ShouldBe( CurrentOperation.Merge );
        status.ConflictCount.ShouldBe( 0 );
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            r.CheckCleanCommit( TestHelper.Monitor ).ShouldBeFalse();
            logs.ShouldContain( t => t.Contains( "has a merge in progress (main): its conflicts are resolved: commit it (or abort it)." ) );
        }
    }


    [Test]
    public void fetch_works_when_the_objects_pack_folder_is_missing()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" );

        // An orphan repository has only loose objects: its '.git/objects/pack' folder is empty. Deleting it
        // reproduces a repository that has been zipped or copied by a tool that skips empty folders: the
        // repository is perfectly valid but libgit2 has nowhere to write the pack file that a fetch receives.
        var repoPath = context.CurrentDirectory.AppendPart( "NoPackFolder" );
        using( var init = GitRepository.InitOrphanRepository( TestHelper.Monitor,
                                                              context.SecretsStore,
                                                              repoPath,
                                                              repoPath.LastPart,
                                                              isPublic: true ) )
        {
            init.ShouldNotBeNull();
        }
        var packFolder = repoPath.Combine( ".git/objects/pack" );
        Directory.EnumerateFileSystemEntries( packFolder ).ShouldBeEmpty( "Only loose objects here." );
        Directory.Delete( packFolder );

        using var git = GitRepository.Open( TestHelper.Monitor,
                                            context.SecretsStore,
                                            context.Committer,
                                            repoPath,
                                            repoPath.LastPart,
                                            isPublic: true,
                                            expectedOriginUrl: remoteUrl ).ShouldNotBeNull();
        Directory.Exists( packFolder ).ShouldBeTrue( "Opening the working folder restored the folder that libgit2 requires." );

        // Without the folder, this fetch fails: libgit2 reports the error it happens to have at hand
        // (a missing OID for a reference, a closed socket...) instead of the missing folder.
        git.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        git.Repository.Branches["origin/master"].ShouldNotBeNull();
    }


    [Test]
    public void fetch_merge_push_and_pull()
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

        tim.CurrentBranchName.ShouldBe( "master" );
        bob.CurrentBranchName.ShouldBe( "master" );

        // Bob fetches a branch (unknown to him) that doesn't exist: it is not an error but the resulting Branch is null.
        {
            bob.FetchRemoteBranch( TestHelper.Monitor, "kexistepas", withTags: false, out var noWay ).ShouldBeTrue();
            noWay.ShouldBeNull();
        }

        // We use use Tim to test the DeferredPushRefSpecs (for the "ckli-repo" tag) as he pushes its branches. 
        tim.DeferredPushRefSpecs.Add( "+refs/tags/ckli-repo" );
        var localRepoIdTag = tim.Repository.Tags.Add( "ckli-repo", tim.Repository.Head.Tip, tim.Committer, "I'm the repoId content.", allowOverwrite: false );
        tim.GetRemoteTags( TestHelper.Monitor, out var timTags ).ShouldBeTrue();
        timTags.IndexedTags.ContainsKey( "refs/tags/ckli-repo" ).ShouldBeFalse( "ckli-repo tag is still local only." );

        // Tim creates branch "test-1" with a commit and pushes it.
        // This pushed the "ckli-repo" tag.
        CreateBranchAndPush( tim, 1 );
        tim.DeferredPushRefSpecs.ShouldBeEmpty();
        tim.GetRemoteTags( TestHelper.Monitor, out timTags ).ShouldBeTrue();
        timTags.IndexedTags.ContainsKey( "refs/tags/ckli-repo" ).ShouldBeTrue( "The ckli-repo tag has been pushed." );

        // Bob fetches the "test-1" branch (unknown to him).
        {
            bob.FetchRemoteBranch( TestHelper.Monitor, "test-1", withTags: false, out var bobBranchTest1 ).ShouldBeTrue();
            bobBranchTest1.ShouldNotBeNull( "The local branch is created..." )
                .TrackedBranch.ShouldNotBeNull( "...and it is a tracking branch." );
            // The branch's tip is the same as its tracked one.
            bobBranchTest1.Tip.Sha.ShouldBe( bobBranchTest1.TrackedBranch.Tip.Sha );
            bobBranchTest1.Tip.Tree["Some1.txt"].ShouldNotBeNull();
        }

        // Tim creates branch "test-2" with a commit and pushes it.
        CreateBranchAndPush( tim, 2 );

        // Fetch-Merge a branch that is not checked out.
        //
        // Bob also creates a local "test-2" branch with a commit, checks out "master" and
        // fetch and merges "test-2".
        {
            var bobMaster = bob.Repository.Head;
            bobMaster.FriendlyName.ShouldBe( "master" );

            Branch initial = bob.Repository.Branches.Add( "test-2", bobMaster.Tip );
            bob.Checkout( TestHelper.Monitor, initial ).ShouldBeTrue();
            File.WriteAllText( bob.WorkingFolder.AppendPart( "SomeOther.txt" ), "Hop!" );
            bob.Commit( TestHelper.Monitor, "Bob's commit on 'test-2'." ).ShouldBe( CommitResult.Committed );

            // Caution with the references!
            initial.Tip.Tree["SomeOther.txt"].ShouldBeNull();
            // The initial branch is the Head... but after the commit!
            initial = bob.Repository.Head;
            initial.Tip.Tree["SomeOther.txt"].ShouldNotBeNull();
            initial.FriendlyName.ShouldBe( "test-2" );
            initial.TrackedBranch.ShouldBeNull( "Currently purely local." );

            // Back to "master".
            bob.Checkout( TestHelper.Monitor, bobMaster ).ShouldBeTrue();

            // The remote branch is fetched: "test-2" is now tracking the 'origin' remote.
            // The "test-2" local branch has not moved, it doesn't contain the "Some2.txt" file.
            bob.FetchRemoteBranch( TestHelper.Monitor, "test-2", withTags: false, out var afterFetch ).ShouldBeTrue();
            afterFetch.ShouldNotBeNull();
            afterFetch.Tip.Sha.ShouldBe( initial.Tip.Sha );
            afterFetch.TrackedBranch.FriendlyName.ShouldBe( "origin/test-2" );
            afterFetch.Tip.Tree["Some2.txt"].ShouldBeNull();
            afterFetch.TrackedBranch.Tip.Tree["Some2.txt"].ShouldNotBeNull( "The remote branch has the 'Some2.txt' file." );

            // Now merging the remote into the local.
            var afterMerge = afterFetch;
            bob.MergeTrackedBranch( TestHelper.Monitor, ref afterMerge ).ShouldBeTrue();
            // The new afterFetch has a new Tip: the merge commit.
            afterMerge.Tip.Sha.ShouldNotBe( initial.Tip.Sha );
            afterMerge.Tip.Tree["SomeOther.txt"].ShouldNotBeNull();
            afterMerge.Tip.Tree["Some2.txt"].ShouldNotBeNull( "Merge done: the 'Some2.txt' file is now here." );
            // This merge of branches has nothing to do with the working folder as the "test-2" is not
            // checked out.
            File.Exists( bob.WorkingFolder.AppendPart( "Some2.txt" ) ).ShouldBeFalse();
        }

        // Tim creates branch "test-3" with a commit and pushes it.
        CreateBranchAndPush( tim, 3 );

        // Fetch-merge a branch that happens to be the checked out one.
        {
            Branch initial = bob.Repository.Branches.Add( "test-3", bob.Repository.Head.Tip );
            bob.Checkout( TestHelper.Monitor, initial ).ShouldBeTrue();
            File.WriteAllText( bob.WorkingFolder.AppendPart( "SomeOther.txt" ), "Hop!" );
            bob.Commit( TestHelper.Monitor, "Bob's commit on 'test-3'." ).ShouldBe( CommitResult.Committed );
            initial = bob.Repository.Head;

            // Same as above block but we stay on the "test-3" branch.
            // And we make the working folder dirty: FetchBranch CAN work with a dirty folder.
            File.WriteAllText( bob.WorkingFolder.AppendPart( "Dirty.txt" ), "Dirty!!!" );
            bob.Repository.RetrieveStatus().IsDirty.ShouldBeTrue();

            // The remote branch is fetched: "test-3" is now tracking the 'origin' remote.
            // The "test-3" local branch has not moved, it doesn't contain the "Some3.txt" file.
            bob.FetchRemoteBranch( TestHelper.Monitor, "test-3", withTags: false, out var afterFetch ).ShouldBeTrue();
            afterFetch.ShouldNotBeNull();
            afterFetch.Tip.Sha.ShouldBe( initial.Tip.Sha );
            afterFetch.TrackedBranch.FriendlyName.ShouldBe( "origin/test-3" );
            afterFetch.Tip.Tree["Some3.txt"].ShouldBeNull();
            afterFetch.TrackedBranch.Tip.Tree["Some3.txt"].ShouldNotBeNull( "The remote branch has the 'Some3.txt' file." );

            // Now merging the remote into the local.
            // But "test-3" is currently checked out and the working folder is dirty: this fails.
            var afterMerge = afterFetch;
            bob.MergeTrackedBranch( TestHelper.Monitor, ref afterMerge ).ShouldBeFalse();
            afterMerge.ShouldBeSameAs( afterFetch );

            // Make the working folder clean.
            File.Delete( bob.WorkingFolder.AppendPart( "Dirty.txt" ) );
            bob.Repository.RetrieveStatus().IsDirty.ShouldBeFalse();

            // Now it works.
            bob.MergeTrackedBranch( TestHelper.Monitor, ref afterMerge ).ShouldBeTrue();

            // The new afterMerge has a new Tip: the merge commit.
            afterMerge.Tip.Sha.ShouldNotBe( initial.Tip.Sha );
            afterMerge.Tip.Tree["SomeOther.txt"].ShouldNotBeNull();
            afterMerge.Tip.Tree["Some3.txt"].ShouldNotBeNull( "Merge done: the 'Some3.txt' file is now here." );
            // Because the "test-3" was checked out, the Head has been updated: the working folder
            // contains the "Some3.txt" file.
            File.Exists( bob.WorkingFolder.AppendPart( "Some3.txt" ) ).ShouldBeTrue();
            bob.Repository.Head.Tip.Sha.ShouldBe( afterMerge.Tip.Sha );
        }
    }


    // AROBAS: "Automatic Remote Origin Branch Association Strategy".
    [TestCase( "fetch first, prune" )]
    [TestCase( "fetch first, no-prune" )]
    [TestCase( "fetch after, prune" )]
    [TestCase( "fetch after, no-prune" )]
    public void delete_branch_and_AROBAS( string mode )
    {
        // Same Cloned/ folder for the 4 modes.
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var remoteUrl = remotes.GetUriFor( "OneRepo" );

        bool fetchFirst = mode.Contains( "first" );
        bool noFetchPrune = mode.Contains( "no-prune" );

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

        // Tim creates branch "test-1" with a commit and pushes it.
        CreateBranchAndPush( tim, 1 );

        // Bob hasn't fetched the remote. For him, the "test-1" branch doesn't exist.
        bob.GetBranch( TestHelper.Monitor, "test-1" ).ShouldBeNull();
        // Fetching the remotes: now bob has the "refs/remotes/origin/test-1" branch.
        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        // ...and GetBranch applies the AROBAS: wherever the head is, the new local branch is on the remote.
        var bobBranch = bob.GetBranch( TestHelper.Monitor, "test-1" ).ShouldNotBeNull();
        // Now bob deletes it and pushes this deletion to the remote.
        bob.DeleteBranch( TestHelper.Monitor, bobBranch, DeleteGitBranchMode.WithTrackedAndRemoteBranch ).ShouldBeTrue();

        if( fetchFirst )
        {
            // Tim fetches the remotes.
            tim.FetchRemoteBranches( TestHelper.Monitor, withTags: false, prune: !noFetchPrune ).ShouldBeTrue();

            // If no pruning has been done, the "refs/remotes/origin/test-1" is still here.
            if( noFetchPrune )
                tim.Repository.Branches["refs/remotes/origin/test-1"].ShouldNotBeNull();
            else tim.Repository.Branches["refs/remotes/origin/test-1"].ShouldBeNull();

            // Whether the branch is tracking or not doesn't change anything here (when it has not been pruned,
            // it hasn't changed).
            tim.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        }
        // On Tim side, the branch is here (and tracked or not but Tim's doesn't care).
        var timBranch = tim.GetBranch( TestHelper.Monitor, "test-1" ).ShouldNotBeNull();
        timBranch.IsTracking.ShouldBe( !fetchFirst || noFetchPrune, "prune => no more tracking (and of course we should have fetched above)." );
        tim.Checkout( TestHelper.Monitor, timBranch ).ShouldBeTrue();
        File.WriteAllText( tim.WorkingFolder.AppendPart( "SomeWork.txt" ), "Hop!" );
        tim.Commit( TestHelper.Monitor, "For me, test-1 exists." ).ShouldBe( CommitResult.Committed );

        if( !fetchFirst )
        {
            // Tim fetches the remotes.
            tim.FetchRemoteBranches( TestHelper.Monitor, withTags: false, prune: !noFetchPrune ).ShouldBeTrue();
            // If no pruning has been done, the "refs/remotes/origin/test-1" is still here.
            if( noFetchPrune )
                tim.Repository.Branches["refs/remotes/origin/test-1"].ShouldNotBeNull();
            else tim.Repository.Branches["refs/remotes/origin/test-1"].ShouldBeNull();

            // The Branch is no more synchronized :-(. Refreshes it.
            timBranch = tim.Repository.Branches["test-1"];

            // Whether the branch is tracking or not doesn't change anything here (when it has not been pruned,
            // it hasn't changed).
            tim.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        }

        // Tim pushes the branch. The autoCreateRemoteBranch enforces the AROBAS approach:
        // whether timBranch is tracking or not, it will be tracked and pushed.
        // Note that the pushed Branch is no more synchronized.
        tim.PushBranch( TestHelper.Monitor, timBranch, autoCreateRemoteBranch : true ).ShouldBeTrue();

        // Bob decides to resurect the "test-1" branch and work on it (this branch is not a tracking branch: it has deleted here initially).
        bobBranch = bob.EnsureBranch( TestHelper.Monitor, "test-1" ).ShouldNotBeNull();
        bobBranch.IsTracking.ShouldBeFalse();
        bob.Checkout( TestHelper.Monitor, bobBranch ).ShouldBeTrue();
        File.WriteAllText( bob.WorkingFolder.AppendPart( "BobWork.txt" ), "Hop!" );
        bob.Commit( TestHelper.Monitor, "Bob's working." ).ShouldBe( CommitResult.Committed );
        bobBranch.IsTracking.ShouldBeFalse();

        // Bob "ckli pull": there's no conflict here but a merged commit is created.
        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        // The merged content is predicted without merging anything.
        bob.PredictMerge( TestHelper.Monitor,
                          bob.Repository.Branches["test-1"].Tip,
                          bob.Repository.Branches["origin/test-1"].Tip,
                          null,
                          out _,
                          out var predicted ).ShouldBe( MergeOutcome.Merge );
        bob.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        // ==> AROBAS here:
        bobBranch = bob.Repository.Branches["test-1"];
        bobBranch.IsTracking.ShouldBeTrue();
        bobBranch.Tip.Sha.ShouldNotBe( bob.Repository.Branches["origin/test-1"].Tip.Sha );
        predicted.ShouldNotBeNull().Sha.ShouldBe( bobBranch.Tip.Tree.Sha );

        // Bob pushes test-1 (autoCreateRemoteBranch can be true or false because the branch is tracking).
        bob.PushBranch( TestHelper.Monitor, bobBranch, autoCreateRemoteBranch: false ).ShouldBeTrue();

        // Tim "ckli pull": there's no conflict and the "test-1" local branch is simply moved to the "origin/test-1".
        tim.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        tim.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        tim.Repository.Branches["test-1"].Tip.Sha.ShouldBe( tim.Repository.Branches["origin/test-1"].Tip.Sha );

    }

    // A "ckli pull" used to leave a branch behind its remote when the remote commits brought no change
    // (empty commits, like the ones the branch model creates): the merge was skipped because the two trees
    // were the same, and "ckli status" still displayed "↑0↓3" after the pull.
    [Test]
    public void pull_integrates_remote_commits_that_bring_no_change()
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

        // Tim pushes 3 empty commits on "master".
        AddEmptyCommit( tim, "Tim's empty commit (1)." );
        AddEmptyCommit( tim, "Tim's empty commit (2)." );
        AddEmptyCommit( tim, "Tim's empty commit (3)." );
        tim.PushBranch( TestHelper.Monitor, tim.Repository.Head, autoCreateRemoteBranch: false ).ShouldBeTrue();

        // Bob fetches: its "master" (checked out) is behind by 3 commits that have the same content.
        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        var bobMaster = bob.Repository.Head;
        bobMaster.TrackingDetails.BehindBy.ShouldBe( 3 );
        bobMaster.TrackingDetails.AheadBy.ShouldBe( 0 );
        bobMaster.Tip.Tree.Sha.ShouldBe( bobMaster.TrackedBranch.Tip.Tree.Sha );

        // MergeBranchContent fast-forwards too: a fast-forward creates no commit, so it is never skipped because
        // the content is the same (a "dev/" branch holding only a version carrying empty commit would otherwise
        // be integrated without it). This is checked on another branch: "master" is left to the pull.
        {
            var content = bob.Repository.Branches.Add( "content-check", bobMaster.Tip );
            bob.PredictMerge( TestHelper.Monitor, content.Tip, bobMaster.TrackedBranch.Tip, null, out _, out var predicted ).ShouldBe( MergeOutcome.FastForward );
            bob.MergeBranchContent( TestHelper.Monitor, ref content, bobMaster.TrackedBranch ).ShouldBeTrue();
            content.Tip.Sha.ShouldBe( bobMaster.TrackedBranch.Tip.Sha, "Fast-forwarded." );
            predicted.ShouldNotBeNull().Sha.ShouldBe( content.Tip.Tree.Sha );
            bob.Repository.Branches.Remove( content );
            bob.Repository.Head.Tip.Sha.ShouldBe( bobMaster.Tip.Sha );
        }

        // The pull fast-forwards it.
        bob.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        bobMaster = bob.Repository.Head;
        bobMaster.FriendlyName.ShouldBe( "master", "Still checked out." );
        bobMaster.Tip.Sha.ShouldBe( bobMaster.TrackedBranch.Tip.Sha );
        bobMaster.TrackingDetails.BehindBy.ShouldBe( 0 );

        // Diverged branches with the same content: Tim and Bob both have an empty commit on "master".
        var timLast = AddEmptyCommit( tim, "Tim's empty commit (4)." );
        tim.PushBranch( TestHelper.Monitor, tim.Repository.Head, autoCreateRemoteBranch: false ).ShouldBeTrue();
        var bobLast = AddEmptyCommit( bob, "Bob's empty commit." );

        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        bobMaster = bob.Repository.Head;
        bobMaster.TrackingDetails.BehindBy.ShouldBe( 1 );
        bobMaster.TrackingDetails.AheadBy.ShouldBe( 1 );

        // MergeBranchContent doesn't create an empty merge commit when the two have diverged with the same content.
        {
            var content = bob.Repository.Branches.Add( "content-check", bobMaster.Tip );
            var before = content;
            bob.MergeBranchContent( TestHelper.Monitor, ref content, bobMaster.TrackedBranch ).ShouldBeTrue();
            content.ShouldBeSameAs( before, "Nothing done: the branch has not been rewritten." );
            bob.PredictMerge( TestHelper.Monitor, content.Tip, bobMaster.TrackedBranch.Tip, null, out _, out var predicted ).ShouldBe( MergeOutcome.UpToDate );
            predicted.ShouldNotBeNull().Sha.ShouldBe( content.Tip.Tree.Sha );
            bob.Repository.Branches.Remove( content );
        }

        // ...unless the merged side brings a tagged commit (a release of the parent whose content the branch already
        // has): the empty merge commit is then created, otherwise the version tag would not be in the branch's history.
        {
            var tag = bob.Repository.Tags.Add( "v1.0.0", timLast );
            var content = bob.Repository.Branches.Add( "content-check", bobMaster.Tip );
            bob.PredictMerge( TestHelper.Monitor, content.Tip, bobMaster.TrackedBranch.Tip, null, out _, out var predicted ).ShouldBe( MergeOutcome.Merge );
            bob.MergeBranchContent( TestHelper.Monitor, ref content, bobMaster.TrackedBranch ).ShouldBeTrue();
            content.Tip.Parents.Select( p => p.Sha ).ShouldBe( [bobLast.Sha, timLast.Sha] );
            content.Tip.Tree.Sha.ShouldBe( bobLast.Tree.Sha );
            predicted.ShouldNotBeNull().Sha.ShouldBe( content.Tip.Tree.Sha );
            bob.Repository.Branches.Remove( content );
            bob.Repository.Tags.Remove( tag );
        }

        // The pull creates an (empty) merge commit...
        bob.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeTrue();
        bobMaster = bob.Repository.Head;
        bobMaster.FriendlyName.ShouldBe( "master" );
        bobMaster.Tip.Parents.Select( p => p.Sha ).ShouldBe( [bobLast.Sha, timLast.Sha] );
        bobMaster.Tip.Tree.Sha.ShouldBe( bobLast.Tree.Sha );
        bobMaster.TrackingDetails.BehindBy.ShouldBe( 0 );
        bobMaster.TrackingDetails.AheadBy.ShouldBe( 2 );

        // ...so that Bob can push.
        bob.PushBranch( TestHelper.Monitor, bobMaster, autoCreateRemoteBranch: false ).ShouldBeTrue();
    }

    /// <summary>
    /// With alwaysAlign, the aligner is called without any conflict: what would be a fast-forward is a merge of the rewritten
    /// sides, that has the two original commits as parents. The same content is still a fast-forward, without aligner.
    /// </summary>
    [Test]
    public void always_align_calls_the_aligner_even_for_a_fast_forward()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "One" );
        var path = context.CurrentDirectory.AppendPart( "Tim" );
        using var tim = GitRepository.Clone( TestHelper.Monitor,
                                             new GitRepositoryKey( context.SecretsStore, remotes.GetUriFor( "OneRepo" ), true ),
                                             context.Committer,
                                             path,
                                             path.LastPart ).ShouldNotBeNull();
        var target = tim.Repository.Head.Tip;
        var empty = AddEmptyCommit( tim, "Same content." );
        File.WriteAllText( tim.WorkingFolder.AppendPart( "Work.txt" ), "work" );
        tim.Commit( TestHelper.Monitor, "Some work." ).ShouldBe( CommitResult.Committed );
        var source = tim.Repository.Head.Tip;

        int callCount = 0;
        tim.PredictMerge( TestHelper.Monitor, target, source, Align, out _ ).ShouldBe( MergeOutcome.FastForward );
        tim.PredictMerge( TestHelper.Monitor, target, empty, Align, out _, alwaysAlign: true ).ShouldBe( MergeOutcome.FastForward );
        callCount.ShouldBe( 0 );

        tim.PredictMerge( TestHelper.Monitor, target, source, Align, out _, out var predicted, alwaysAlign: true ).ShouldBe( MergeOutcome.Merge );
        callCount.ShouldBe( 1 );
        var c = tim.CreateMergeCommit( TestHelper.Monitor, target, source, "branch 'source'", Align, out _, alwaysAlign: true ).ShouldNotBeNull();
        callCount.ShouldBe( 2 );
        c.Parents.Select( p => p.Sha ).ShouldBe( [target.Sha, source.Sha] );
        c.Tree.Sha.ShouldBe( predicted.ShouldNotBeNull().Sha );
        c["Work.txt"].ShouldBeNull( "The aligner removed it from the merged side." );

        bool Align( IActivityMonitor monitor,
                    Commit ours,
                    Commit theirs,
                    IReadOnlyList<string> conflicts,
                    bool mustResolveAll,
                    out Commit oursAligned,
                    out Commit theirsAligned )
        {
            ++callCount;
            conflicts.ShouldBeEmpty();
            oursAligned = ours;
            var db = tim.Repository.ObjectDatabase;
            var tree = db.CreateTree( TreeDefinition.From( theirs ).Remove( "Work.txt" ) );
            theirsAligned = db.CreateCommit( theirs.Author, theirs.Committer, theirs.Message, tree, theirs.Parents, prettifyMessage: false );
            return true;
        }
    }

    static Commit AddEmptyCommit( GitRepository r, string message )
    {
        var head = r.Repository.Head;
        var c = r.Repository.ObjectDatabase.CreateCommit( r.Committer, r.Committer, message, head.Tip.Tree, [head.Tip], prettifyMessage: false );
        // The tree doesn't change: the working folder and the index are still in sync with the head.
        r.Repository.Refs.UpdateTarget( r.Repository.Refs[head.CanonicalName], c.Id );
        return c;
    }

    /// <summary>
    /// Deleting is idempotent: when the remote tracking branch is gone while a local branch still tracks it,
    /// deleting the local branch "with its tracked branch" must succeed (it used to throw a NotFoundException on
    /// the gone tracked branch and the local branch was kept).
    /// <para>
    /// FetchRemoteBranches( prune: true ) removes such doomed associations, but a prune outside of CKli
    /// ("git fetch --prune" run by hand) leaves them.
    /// </para>
    /// </summary>
    [Test]
    public void deleting_a_branch_whose_tracked_branch_is_gone_succeeds()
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

        CreateBranchAndPush( tim, 1 );
        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        bob.GetBranch( TestHelper.Monitor, "test-1" ).ShouldNotBeNull().IsTracking.ShouldBeTrue();

        // The remote tracking branch is pruned outside of CKli: Bob's local branch still tracks it.
        bob.Repository.Refs.Remove( "refs/remotes/origin/test-1" );
        bob.Repository.Branches["refs/remotes/origin/test-1"].ShouldBeNull();
        var bobBranch = bob.Repository.Branches["test-1"].ShouldNotBeNull();
        bobBranch.TrackedBranch.ShouldNotBeNull( "The local branch still tracks the gone remote branch." );

        using( TestHelper.Monitor.CollectEntries( out var entries ) )
        {
            bob.DeleteBranch( TestHelper.Monitor, bobBranch, DeleteGitBranchMode.WithTrackedBranch ).ShouldBeTrue();
            entries.ShouldBeEmpty();
        }
        bob.Repository.Branches["test-1"].ShouldBeNull();
    }

    static void CreateBranchAndPush( GitRepository r, int i )
    {
        var bName = $"test-{i}";
        var b = r.EnsureBranch( TestHelper.Monitor, bName ).ShouldNotBeNull();
        r.Checkout( TestHelper.Monitor, b ).ShouldBeTrue();
        r.CurrentBranchName.ShouldBe( bName );
        File.WriteAllText( r.WorkingFolder.AppendPart( $"Some{i}.txt" ), "Hello World!" );
        r.Commit( TestHelper.Monitor, $"Commit n°{i}." ).ShouldBe( CommitResult.Committed );
        r.PushBranch( TestHelper.Monitor, b, autoCreateRemoteBranch: true ).ShouldBeTrue();
    }

    // MergeRemoteBranches removes each tracked branch (and its remote) from its snapshot as its first pass
    // visits it: leaving that pass early left the not yet visited ones behind, and the AROBAS second pass
    // then considered them as untracked branches - the very thing it must not do. It re-associated an
    // already tracking branch and merged it, after the operation was supposed to have stopped.
    [Test]
    public void MergeRemoteBranches_first_error_stops_the_AROBAS_pass()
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

        // References are enumerated in name order: "zz-test" is deliberately after "master" so that the
        // dirty "master" (the checked out branch) is the one that fails, while "zz-test" is still unvisited.
        var timZZ = tim.EnsureBranch( TestHelper.Monitor, "zz-test" ).ShouldNotBeNull();
        tim.Checkout( TestHelper.Monitor, timZZ ).ShouldBeTrue();
        File.WriteAllText( tim.WorkingFolder.AppendPart( "OnZZ.txt" ), "Hop!" );
        tim.Commit( TestHelper.Monitor, "Tim's commit on 'zz-test'." ).ShouldBe( CommitResult.Committed );
        tim.PushBranch( TestHelper.Monitor, tim.Repository.Branches["zz-test"], autoCreateRemoteBranch: true ).ShouldBeTrue();

        // Bob gets a local, tracking "zz-test" branch.
        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        var bobZZ = bob.GetBranch( TestHelper.Monitor, "zz-test" ).ShouldNotBeNull();
        bobZZ.IsTracking.ShouldBeTrue();
        var bobZZTip = bobZZ.Tip.Sha;
        bob.CurrentBranchName.ShouldBe( "master" );

        // Both "master" and "zz-test" now have something to merge on Bob's side.
        File.WriteAllText( tim.WorkingFolder.AppendPart( "OnZZAgain.txt" ), "Hop!" );
        tim.Commit( TestHelper.Monitor, "Tim's second commit on 'zz-test'." ).ShouldBe( CommitResult.Committed );
        tim.PushBranch( TestHelper.Monitor, tim.Repository.Branches["zz-test"], autoCreateRemoteBranch: false ).ShouldBeTrue();
        tim.Checkout( TestHelper.Monitor, tim.Repository.Branches["master"] ).ShouldBeTrue();
        File.WriteAllText( tim.WorkingFolder.AppendPart( "OnMaster.txt" ), "Hop!" );
        tim.Commit( TestHelper.Monitor, "Tim's commit on 'master'." ).ShouldBe( CommitResult.Committed );
        tim.PushBranch( TestHelper.Monitor, tim.Repository.Branches["master"], autoCreateRemoteBranch: false ).ShouldBeTrue();

        bob.FetchRemoteBranches( TestHelper.Monitor, withTags: false ).ShouldBeTrue();
        // Bob's checked out "master" is now dirty: merging it is an error.
        File.WriteAllText( bob.WorkingFolder.AppendPart( "BobIsWorking.txt" ), "Hop!" );

        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            bob.MergeRemoteBranches( TestHelper.Monitor ).ShouldBeFalse();
            logs.ShouldContain( t => t.Contains( "has uncommitted changes" ) );
            logs.ShouldNotContain( t => t.Contains( "Creating local branch on remote" ),
                                   "The AROBAS pass must not run: 'zz-test' is a tracking branch." );
        }
        bob.Repository.Branches["zz-test"].Tip.Sha.ShouldBe( bobZZTip, "'zz-test' has not been merged." );
    }

    [Test]
    public void testing_bare_repository()
    {
        var context = TestEnv.EnsureCleanFolder();

        using var remote = CreateBareRepository( context.CurrentDirectory, "Remote", out var remoteUrl );
        using var local = CloneGitRepository( context.CurrentDirectory, "Local", remoteUrl );

        remote.RepositoryKey.IsBareRepository.ShouldBeTrue();
        local.RepositoryKey.IsBareRepository.ShouldBeFalse();

        remote.RepositoryKey.AccessKey.ReadPATKeyName.ShouldBe( GitRepositoryKey.FileSystemPrefixPAT );
        remote.RepositoryKey.AccessKey.WritePATKeyName.ShouldBe( GitRepositoryKey.FileSystemPrefixPAT );
        local.RepositoryKey.AccessKey.ReadPATKeyName.ShouldBe( GitRepositoryKey.FileSystemPrefixPAT );
        local.RepositoryKey.AccessKey.WritePATKeyName.ShouldBe( GitRepositoryKey.FileSystemPrefixPAT );

        var initialRemoteTip = remote.Repository.Head.Tip.ShouldNotBeNull();

        local.CurrentBranchName.ShouldBe( "main" );
        local.Repository.Head.Tip.Sha.ShouldBe( initialRemoteTip.Sha );
        local.Commit( TestHelper.Monitor, "Just for fun.", CommitBehavior.CreateEmptyCommit ).ShouldBe( CommitResult.Committed );
        local.PushBranch( TestHelper.Monitor, local.Repository.Head, autoCreateRemoteBranch: false );

        remote.Repository.Head.Tip.Sha.ShouldNotBe( initialRemoteTip.Sha );


        static GitRepository CreateBareRepository( NormalizedPath folder, string repositoryName, out Uri repositoryUrl )
        {
            var gitPath = folder.AppendPart( repositoryName );
            Directory.Exists( gitPath ).ShouldBeFalse();

            Directory.CreateDirectory( gitPath );
            var committer = CKliRootEnv.DefaultCKliEnv.Committer;

            var git = GitRepository.InitBareRepository( TestHelper.Monitor,
                                                        CKliRootEnv.SecretsStore,
                                                        gitPath,
                                                        gitPath.LastPart,
                                                        isPublic: true,
                                                        committer ).ShouldNotBeNull();
            repositoryUrl = new Uri( gitPath );
            return git;
        }

        static GitRepository CloneGitRepository( NormalizedPath folder, string name, Uri remoteUrl )
        {
            var gitPath = folder.AppendPart( name );
            Directory.Exists( gitPath ).ShouldBeFalse();
            Directory.CreateDirectory( gitPath );
            var key = new GitRepositoryKey( CKliRootEnv.SecretsStore, remoteUrl, isPublic: true );
            return GitRepository.Clone( TestHelper.Monitor, key, CKliRootEnv.DefaultCKliEnv.Committer, gitPath, name ).ShouldNotBeNull();
        }


}
}



using CK.Core;
using LibGit2Sharp;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;

namespace CKli.Core.Tests;

/// <summary>
/// "ckli repo remove" loses nothing by default: a dirty working folder is refused, the repository is pulled and pushed
/// first (unless --no-push), and a folder that can't be moved out of the World leaves the World unchanged.
/// The check of the published versions is done by the HotZone plugin (Plugins.Tests). It never archives the remote:
/// "ckli remote archive" does (see <see cref="RemoteArchiveTests"/>).
/// </summary>
[TestFixture]
public class RepoRemoveTests
{
    const string _repoName = "CKt-ActivityMonitor";

    [OneTimeSetUp]
    public void OneTimeSetup() => TestEnv.SetFileSystemWritePAT();

    [OneTimeTearDown]
    public void OneTimeTearDown() => TestEnv.RemoveFileSystemWritePAT();

    [Test]
    public async Task a_dirty_working_folder_is_refused_Async()
    {
        var (context, remotes, clone, worldFile) = await SetupAsync().ConfigureAwait( false );

        File.WriteAllText( clone.AppendPart( "Uncommitted.txt" ), "Not committed." );
        foreach( var noPush in new[] { false, true } )
        {
            using( TestHelper.Monitor.CollectTexts( out var logs ) )
            {
                var args = noPush ? new[] { "repo", "remove", _repoName, "--no-push" } : new[] { "repo", "remove", _repoName };
                (await CKliCommands.ExecAsync( TestHelper.Monitor, context, args )).ShouldBeFalse();
                logs.ShouldContain( l => l.StartsWith( $"Repository '{_repoName}' has uncommitted changes (or its status can't be read): they would be lost." ) );
            }
            File.ReadAllText( worldFile ).ShouldContain( _repoName, customMessage: "Nothing has been removed." );
            File.Exists( clone.AppendPart( "Uncommitted.txt" ) ).ShouldBeTrue();
        }
    }

    [Test]
    public async Task unpushed_commits_are_pushed_first_Async()
    {
        var (context, remotes, clone, worldFile) = await SetupAsync().ConfigureAwait( false );
        var (branchName, sha) = CommitInClone( clone );
        GetRemoteBranchTipSha( remotes, branchName ).ShouldNotBe( sha );

        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName )).ShouldBeTrue();

        GetRemoteBranchTipSha( remotes, branchName ).ShouldBe( sha, "The commit has been pushed." );
        Directory.Exists( clone ).ShouldBeFalse();
        File.ReadAllText( worldFile ).ShouldNotContain( _repoName );
    }

    [Test]
    public async Task no_push_drops_the_unpushed_commits_Async()
    {
        var (context, remotes, clone, worldFile) = await SetupAsync().ConfigureAwait( false );
        var (branchName, sha) = CommitInClone( clone );

        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName, "--no-push" )).ShouldBeTrue();

        GetRemoteBranchTipSha( remotes, branchName ).ShouldNotBe( sha, "Not pushed." );
        Directory.Exists( clone ).ShouldBeFalse();
        File.ReadAllText( worldFile ).ShouldNotContain( _repoName );
    }

    [Test]
    public async Task a_failed_pull_removes_nothing_Async()
    {
        var (context, remotes, clone, worldFile) = await SetupAsync().ConfigureAwait( false );
        // The remote repository disappears. Its folder remains: the test remotes map the World's urls to their folders.
        var remotePath = remotes.GetUriFor( _repoName ).LocalPath;
        TestEnv.DeleteFolder( remotePath );
        Directory.CreateDirectory( remotePath );

        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName )).ShouldBeFalse();
            logs.ShouldContain( l => l.StartsWith( $"Unable to pull and push repository '{_repoName}': it has not been removed." ) );
        }
        Directory.Exists( clone ).ShouldBeTrue();
        File.ReadAllText( worldFile ).ShouldContain( _repoName );

        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName, "--no-push" )).ShouldBeTrue();
        Directory.Exists( clone ).ShouldBeFalse();
        File.ReadAllText( worldFile ).ShouldNotContain( _repoName );
    }

    /// <summary>
    /// A held file prevents the folder from being moved out of the World: the World is unchanged (definition file and
    /// folder). This is how Windows behaves (a held file doesn't prevent a move elsewhere).
    /// </summary>
    [Test]
    public async Task a_folder_that_cannot_be_moved_leaves_the_World_unchanged_Async()
    {
        if( !OperatingSystem.IsWindows() ) Assert.Ignore( "A held file prevents its folder from being moved on Windows only." );
        var (context, remotes, clone, worldFile) = await SetupAsync().ConfigureAwait( false );
        // An ignored file (the working folder is not dirty) that a process holds.
        File.AppendAllText( clone.Combine( ".git/info/exclude" ), $"{Environment.NewLine}/Held/{Environment.NewLine}" );
        Directory.CreateDirectory( clone.AppendPart( "Held" ) );
        using( var held = new FileStream( clone.Combine( "Held/File.txt" ), FileMode.Create, FileAccess.ReadWrite, FileShare.None ) )
        {
            using( TestHelper.Monitor.CollectTexts( out var logs ) )
            {
                (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName )).ShouldBeFalse();
                logs.ShouldContain( l => l.StartsWith( $"Unable to move the folder of '{_repoName}' out of the World: nothing has been changed." ) );
            }
            File.ReadAllText( worldFile ).ShouldContain( _repoName );
            File.Exists( clone.AppendPart( "CKt-ActivityMonitor.sln" ) ).ShouldBeTrue();
        }
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", _repoName )).ShouldBeTrue();
        Directory.Exists( clone ).ShouldBeFalse();
        File.ReadAllText( worldFile ).ShouldNotContain( _repoName );
        Directory.Exists( context.CurrentStackPath.Combine( "$Local/RemovedRepositories" ).AppendPart( _repoName ) ).ShouldBeFalse( "Deleted once removed." );
    }

    static async Task<(CKliEnv Context, TestEnv.RemotesCollection Remotes, NormalizedPath Clone, NormalizedPath WorldFile)> SetupAsync( [CallerMemberName] string? testName = null )
    {
        var context = TestEnv.EnsureCleanFolder( testName );
        var remotes = TestEnv.OpenRemotes( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", remotes.StackUri )).ShouldBeTrue();
        context = context.ChangeDirectory( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "add", remotes.GetUriFor( _repoName ) )).ShouldBeTrue();
        return (context, remotes, context.CurrentDirectory.AppendPart( _repoName ), context.CurrentStackPath.AppendPart( "CKt.xml" ));
    }

    static (string BranchName, string Sha) CommitInClone( NormalizedPath clone )
    {
        using var r = new Repository( clone );
        File.WriteAllText( clone.AppendPart( "Unpushed.txt" ), "Not pushed." );
        Commands.Stage( r, "*" );
        var signature = new Signature( "test", "(none)", DateTimeOffset.Now );
        var c = r.Commit( "Not pushed.", signature, signature );
        return (r.Head.FriendlyName, c.Sha);
    }

    static string? GetRemoteBranchTipSha( TestEnv.RemotesCollection remotes, string branchName )
    {
        using var bare = new Repository( remotes.GetUriFor( _repoName ).LocalPath );
        return bare.Branches[branchName]?.Tip?.Sha;
    }
}

using CK.Core;
using LibGit2Sharp;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;

namespace CKli.Core.Tests;

/// <summary>
/// "ckli remote archive", "ckli remote unarchive", "ckli remote status" and "ckli repo remove --archive".
/// The file system provider cannot archive: archiving is a warning here, the real archiving is covered by the
/// hosting providers' tests (<see cref="GitHosting.CommonProviderTests"/>).
/// </summary>
[TestFixture]
public class RemoteArchiveTests
{
    // "repo remove" pushes the repository first.
    [OneTimeSetUp]
    public void OneTimeSetup() => TestEnv.SetFileSystemWritePAT();

    [OneTimeTearDown]
    public void OneTimeTearDown() => TestEnv.RemoveFileSystemWritePAT();

    [Test]
    public async Task remote_archive_and_unarchive_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", remotes.StackUri )).ShouldBeTrue();
        context = context.ChangeDirectory( "CKt" );

        // A remote that is not in the World: the file system provider cannot archive, this is a warning.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "archive", remotes.GetUriFor( "CKt-ActivityMonitor" ) )).ShouldBeTrue();
            logs.ShouldContain( l => l.Contains( "cannot archive a repository" ) );
        }
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "add", remotes.GetUriFor( "CKt-ActivityMonitor" ) )).ShouldBeTrue();

        // A repository of the World cannot be archived.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "archive", "CKt-ActivityMonitor" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "Use 'ckli repo remove CKt-ActivityMonitor --archive'" ) );
        }
        // Neither can the Stack repository.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "archive", remotes.StackUri )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "is the Stack repository" ) );
        }
        // An unknown name, a missing remote.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "archive", "Unknown" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "'Unknown' is neither a repository of World 'CKt' nor an absolute url." ) );
        }
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            var missing = new Uri( Path.Combine( Path.GetDirectoryName( remotes.StackUri.LocalPath )!, "CKt-Missing" ) );
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "archive", missing )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "doesn't exist" ) );
        }
        // Unarchiving a repository of the World is allowed (it repairs a mistaken archive).
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "unarchive", "CKt-ActivityMonitor" )).ShouldBeTrue();
            logs.ShouldContain( l => l.Contains( "cannot archive a repository" ) );
        }
    }

    [Test]
    public async Task repo_remove_archive_requires_no_unpushed_work_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", remotes.StackUri )).ShouldBeTrue();
        context = context.ChangeDirectory( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "add", remotes.GetUriFor( "CKt-ActivityMonitor" ) )).ShouldBeTrue();
        var clone = context.CurrentDirectory.AppendPart( "CKt-ActivityMonitor" );
        var worldFile = context.CurrentStackPath.AppendPart( "CKt.xml" );

        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", "Unknown", "--archive" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "there is nothing to remove" ) );
        }

        // An uncommitted file: a dirty working folder is always refused.
        File.WriteAllText( clone.AppendPart( "Unpushed.txt" ), "Not pushed." );
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", "CKt-ActivityMonitor", "--archive" )).ShouldBeFalse();
            logs.ShouldContain( l => l.StartsWith( "Repository 'CKt-ActivityMonitor' has uncommitted changes" ) );
        }
        File.ReadAllText( worldFile ).ShouldContain( "CKt-ActivityMonitor", customMessage: "Nothing has been removed." );
        Directory.Exists( clone ).ShouldBeTrue();

        // A commit that no remote branch contains: with --no-push, it would be lost.
        string branchName;
        using( var r = new Repository( clone ) )
        {
            Commands.Stage( r, "*" );
            var signature = new Signature( "test", "(none)", DateTimeOffset.Now );
            r.Commit( "Not pushed.", signature, signature );
            branchName = r.Head.FriendlyName;
        }
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", "CKt-ActivityMonitor", "--archive", "--no-push" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( $"has unpushed work: branch '{branchName}' has 1 commit(s) that no remote branch contains" ) );
        }

        // By default, the commit is pushed: the repository is removed and its remote archived (here, a warning).
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "remove", "CKt-ActivityMonitor", "--archive" )).ShouldBeTrue();
            logs.ShouldContain( l => l.Contains( "cannot archive a repository" ) );
        }
        File.ReadAllText( worldFile ).ShouldNotContain( "CKt-ActivityMonitor" );
        Directory.Exists( clone ).ShouldBeFalse();
    }

    [Test]
    public async Task remote_status_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var remotes = TestEnv.OpenRemotes( "CKt" );
        var display = (StringScreen)context.Screen;
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", remotes.StackUri )).ShouldBeTrue();
        context = context.ChangeDirectory( "CKt" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "repo", "add", remotes.GetUriFor( "CKt-ActivityMonitor" ) )).ShouldBeTrue();

        display.Clear();
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "status" )).ShouldBeTrue();
            logs.ShouldNotContain( l => l.Contains( "doesn't exist" ) );
        }
        var text = display.ToString();
        text.ShouldContain( "Remote repositories of World CKt" );
        text.ShouldMatch( @"(?m)^CKt-Stack\s+ok\s+public\s+-\s+file://" );
        text.ShouldMatch( @"(?m)^CKt-ActivityMonitor\s+ok\s+public\s+-\s+file://" );

        // The remote of CKt-ActivityMonitor disappears. Its folder remains: the test remotes map the World's urls to
        // their folders.
        TestEnv.DeleteFolder( Path.Combine( remotes.GetUriFor( "CKt-ActivityMonitor" ).LocalPath, ".git" ) );
        display.Clear();
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "remote", "status" )).ShouldBeTrue();
            logs.ShouldContain( l => l.StartsWith( "The remote repository of 'CKt-ActivityMonitor' doesn't exist:" ) );
        }
        display.ToString().ShouldMatch( @"(?m)^CKt-ActivityMonitor\s+missing\s+-\s+-\s+file://" );
    }
}

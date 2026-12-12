using CK.Core;
using NUnit.Framework;
using Shouldly;
using System;
using System.IO;
using System.Threading.Tasks;
using static CK.Testing.MonitorTestHelper;

namespace CKli.Core.Tests;

/// <summary>
/// "ckli remote archive", "ckli remote unarchive" and "ckli remote status".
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
            logs.ShouldContain( l => l.Contains( "Remove it from the World first ('ckli repo remove CKt-ActivityMonitor')" ) );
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

    /// <summary>
    /// The same remote serves every World of the Stack that defines it: a repository that another World still defines
    /// can't be archived (its versions there may need a fix). Each World's "repo remove" checks its own versions.
    /// </summary>
    [Test]
    public async Task a_repository_of_another_World_cannot_be_archived_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var one = TestEnv.OpenRemotes( "One" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, context, "clone", one.StackUri )).ShouldBeTrue();
        var inStack = context.ChangeDirectory( "One" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, inStack, "world", "lts", "create", "@net8" )).ShouldBeTrue();
        var worldFile = inStack.CurrentStackPath.AppendPart( "One.xml" );

        // "repo remove" never archives: "remote archive" is the only way to archive a repository.
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inStack, "repo", "remove", "OneRepo", "--archive" )).ShouldBeFalse();
            logs.ShouldContain( "Unexpected arguments: '--archive'." );
        }
        File.ReadAllText( worldFile ).ShouldContain( "OneRepo", customMessage: "Nothing has been removed." );

        // Removed from the default World only: the LTS World still defines it.
        (await CKliCommands.ExecAsync( TestHelper.Monitor, inStack, "repo", "remove", "OneRepo" )).ShouldBeTrue();
        File.ReadAllText( worldFile ).ShouldNotContain( "OneRepo" );
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inStack, "remote", "archive", one.GetUriFor( "OneRepo" ) )).ShouldBeFalse();
            logs.ShouldContain( l => l.StartsWith( $"Repository '{one.GetUriFor( "OneRepo" )}' is still in World(s) 'One@net8'" ) );
        }
        // From the LTS World, it is a repository of the current World.
        var inLTS = inStack.ChangeDirectory( "@net8" );
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inLTS, "remote", "archive", "OneRepo" )).ShouldBeFalse();
            logs.ShouldContain( l => l.Contains( "Remove it from the World first ('ckli repo remove OneRepo')" ) );
        }

        // Once no World defines it, it can be archived (here, a warning).
        (await CKliCommands.ExecAsync( TestHelper.Monitor, inLTS, "repo", "remove", "OneRepo", "--allow-lts" )).ShouldBeTrue();
        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, inStack, "remote", "archive", one.GetUriFor( "OneRepo" ) )).ShouldBeTrue();
            logs.ShouldContain( l => l.Contains( "cannot archive a repository" ) );
        }
    }

    /// <summary>
    /// "remote archive" pulls the Stack first: a World that another developer has created is seen.
    /// </summary>
    [Test]
    public async Task remote_archive_sees_the_Worlds_of_the_remote_Stack_Async()
    {
        var context = TestEnv.EnsureCleanFolder();
        var one = TestEnv.OpenRemotes( "One" );
        var a = context.ChangeDirectory( "A" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "clone", one.StackUri )).ShouldBeTrue();
        a = a.ChangeDirectory( "One" );
        // The first lock ever taken pushes the Stack's LockPrefix with the ".gitignore" that the clone created (the
        // fixture has none): B clones after it, otherwise its own untracked ".gitignore" would prevent its pull.
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "world", "lock", "setup" )).ShouldBeTrue();
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "world", "unlock", "setup" )).ShouldBeTrue();
        // The Stack registry is machine global: a second clone of the same Stack needs it cleared.
        StackRepository.ClearRegistry( TestHelper.Monitor ).ShouldBeTrue();
        var b = context.ChangeDirectory( "B" );
        (await CKliCommands.ExecAsync( TestHelper.Monitor, b, "clone", one.StackUri )).ShouldBeTrue();
        b = b.ChangeDirectory( "One" );

        // A creates the LTS World and removes the repository from the default World: B's clone knows none of this.
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "world", "lts", "create", "@net8" )).ShouldBeTrue();
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "repo", "remove", "OneRepo" )).ShouldBeTrue();
        (await CKliCommands.ExecAsync( TestHelper.Monitor, a, "push", "--stack-only" )).ShouldBeTrue();
        Directory.Exists( b.CurrentStackPath.AppendPart( "@net8" ) ).ShouldBeFalse();
        File.ReadAllText( b.CurrentStackPath.AppendPart( "One.xml" ) ).ShouldContain( "OneRepo" );

        using( TestHelper.Monitor.CollectTexts( out var logs ) )
        {
            (await CKliCommands.ExecAsync( TestHelper.Monitor, b, "remote", "archive", one.GetUriFor( "OneRepo" ) )).ShouldBeFalse();
            logs.ShouldContain( l => l.StartsWith( $"Repository '{one.GetUriFor( "OneRepo" )}' is still in World(s) 'One@net8'" ) );
        }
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

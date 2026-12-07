using CK.Core;
using NUnit.Framework;
using Shouldly;
using System.Text.Json.Nodes;

namespace CKli.Core.Tests;

[TestFixture]
public class JsonScreenTests
{
    [TestCase( "status --json", true )]
    [TestCase( "--json status", true )]
    [TestCase( "--path . build --all --json", true )]
    [TestCase( "status", false )]
    [TestCase( "status --jsonx", false )]
    // "ckli exec" gives its whole command line to the process it runs.
    [TestCase( "exec dotnet tool list --json", false )]
    public void HasJsonFlag_detects_the_flag_anywhere_but_in_exec( string commandLine, bool expected )
    {
        var cmdLine = new CommandLineArguments( commandLine.Split( ' ' ) );
        cmdLine.HasJsonFlag.ShouldBe( expected );
        // The flag is not eaten: it belongs to the command.
        if( expected ) cmdLine.EatFlag( JsonScreen.FlagName ).ShouldBeTrue();
    }

    [Test]
    public void the_document_has_command_success_data_messages_and_display()
    {
        var screen = new JsonScreen();
        screen.SetData( "one", 1 );
        screen.AppendData( "items", "a" );
        screen.AppendData( "items", "b" );
        screen.ScreenLog( LogLevel.Warn, "A warning." );
        screen.Display( screen.ScreenType.Text( "Some help.   " ) );

        var doc = JsonNode.Parse( screen.ToString() )!.AsObject();
        // No command has been executed.
        doc["command"].ShouldBeNull();
        doc["success"]!.GetValue<bool>().ShouldBeFalse();
        doc["data"]!["one"]!.GetValue<int>().ShouldBe( 1 );
        doc["data"]!["items"]!.ToJsonString().ShouldBe( """["a","b"]""" );
        doc["messages"]!.ToJsonString().ShouldBe( """[{"level":"Warn","text":"A warning."}]""" );
        doc["display"]!.ToJsonString().ShouldBe( """["Some help."]""" );
    }

    [Test]
    public void display_is_absent_when_nothing_is_displayed()
    {
        var screen = new JsonScreen();
        var doc = JsonNode.Parse( screen.ToString() )!.AsObject();
        doc.ContainsKey( "display" ).ShouldBeFalse();
        doc["data"]!.ToJsonString().ShouldBe( "{}" );
        doc["messages"]!.ToJsonString().ShouldBe( "[]" );
    }
}

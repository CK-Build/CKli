using NUnit.Framework;
using Shouldly;
using System.Linq;
using System.Text.RegularExpressions;

namespace CKli.Core.Tests;

/// <summary>
/// Checks the declarations of the intrinsic commands: what their help displays.
/// </summary>
[TestFixture]
public partial class CommandDeclarationTests
{
    [Test]
    public void every_flag_and_option_name_is_a_single_name()
    {
        // A core command declares its names one by one (["--by-branch", "-b"]): unlike the plugin's OptionName
        // attribute, nothing splits a "--by-branch,-b" string. Such a name is displayed as-is by the help.
        var bad = CKliCommands.Commands.Namespace.Values.OfType<Command>()
                    .SelectMany( c => c.Flags.SelectMany( f => f.Names )
                                         .Concat( c.Options.SelectMany( o => o.Names ) )
                                         .Where( n => !ValidName().IsMatch( n ) )
                                         .Select( n => $"{c.CommandPath}: '{n}'" ) )
                    .ToList();
        bad.ShouldBeEmpty();
    }

    [Test]
    public void every_command_starts_its_description_and_summary_with_its_scope()
    {
        // The scope tells what the current folder selects: [Repo] (the repository it is run from), [Folders]
        // (the repositories below it, the whole World with --all), [World] (the current folder doesn't matter)
        // or [Anywhere] (no World is needed).
        var bad = CKliCommands.Commands.Namespace.Values.OfType<Command>()
                    .Where( c => !HasScope( c.Description ) || !HasScope( c.Summary ) )
                    .Select( c => c.CommandPath )
                    .ToList();
        bad.ShouldBeEmpty();
    }

    internal static bool HasScope( string text ) => ScopeTag().IsMatch( text );

    [GeneratedRegex( @"^\[(Repo|Folders|World|Anywhere)\] \S" )]
    private static partial Regex ScopeTag();

    [GeneratedRegex( "^(-[a-z]|--[a-z0-9]+(-[a-z0-9]+)*)$" )]
    private static partial Regex ValidName();
}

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

    [GeneratedRegex( "^(-[a-z]|--[a-z0-9]+(-[a-z0-9]+)*)$" )]
    private static partial Regex ValidName();
}

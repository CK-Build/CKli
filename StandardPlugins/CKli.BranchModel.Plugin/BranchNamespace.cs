using CK.Core;
using CKli.Core;
using LibGit2Sharp;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CKli.BranchModel.Plugin;

/// <summary>
/// Captures the opened branches that makes the hot zone.
/// </summary>
public sealed partial class BranchNamespace : IEquatable<BranchNamespace>
{
    static readonly string[] _autoPrevRootBranchNames = ["stable", "main", "master", "root", "trunk", "mother", "primary", "develop"];

    const string _defaultRootName = "stable";

    readonly BranchName _root;
    readonly ImmutableArray<BranchName> _branches;
    readonly Dictionary<string, BranchName> _byName;
    readonly string? _ltsName;
    readonly int _mainLineCount;

    /// <summary>
    /// Initializes a new namespace.
    /// <para>
    /// This constructor is public mainly for tests.
    /// </para>
    /// </summary>
    /// <param name="ltsName">Optional <see cref="WorldName.LTSName"/>.</param>
    /// <param name="configuration">
    /// The &lt;BranchModel&gt; configuration element (null or empty for the default namespace):
    /// its Root attribute names the root branch, its &lt;Prerelease&gt; elements are the opened prerelease
    /// branches (in any order: the <see cref="CSVersionKind"/> of their names is what orders them) and its
    /// &lt;Explo&gt; elements the opened exploratory ones. This is what
    /// <see cref="WriteConfiguration(XElement)"/> writes.
    /// </param>
    public BranchNamespace( string? ltsName, XElement? configuration )
    {
        Create( ltsName,
                ParseMainLine( configuration ),
                configuration?.Elements( XNames.Explo ) ?? [],
                out _branches,
                out _mainLineCount,
                out _byName );
        _root = _branches[0];
        _ltsName = ltsName;

        static void Create( string? ltsName,
                            List<(string BranchName, CSVersionKind Kind, BranchLinkType Link)> mainLine,
                            IEnumerable<XElement> exploratories,
                            out ImmutableArray<BranchName> branches,
                            out int mainLineCount,
                            out Dictionary<string, BranchName> byName )
        {
            Throw.DebugAssert( mainLine.Count > 0 );
            var result = ImmutableArray.CreateBuilder<BranchName>();
            byName = new Dictionary<string, BranchName>();
            var e = mainLine.GetEnumerator();
            e.MoveNext();
            // root branch.
            var name = e.Current.BranchName;
            int ltsPrefixLength = 0;
            if( ltsName != null )
            {
                name = ltsName + '/' + name;
                ltsPrefixLength = ltsName.Length + 1;
            }

            var b = new BranchName( ltsPrefixLength, BranchLinkType.None, name, 0, CSVersionKind.Stable, null );
            result.Add( b );
            byName.Add( b.Name, b );
            while( e.MoveNext() )
            {
                name = e.Current.BranchName;
                if( ltsName != null ) name = ltsName + '/' + name;
                b = new BranchName( ltsPrefixLength, e.Current.Link, name, b.Index + 1, e.Current.Kind, b );
                result.Add( b );
                byName.Add( b.Name, b );
            }
            mainLineCount = result.Count;
            AddExploBranches( ltsPrefixLength, exploratories, ltsName, result, byName, parent: null );
            branches = result.DrainToImmutable();
        }

        // The main line is the Root attribute followed by the <Prerelease> elements.
        // Both the configuration and the commands spell a link type by its name: there is no code string
        // ('->', '=>', ...) to type anywhere, those are display only.
        static List<(string BranchName, CSVersionKind Kind, BranchLinkType Link)> ParseMainLine( XElement? configuration )
        {
            var result = new List<(string BranchName, CSVersionKind Kind, BranchLinkType Link)>();
            var sRoot = (string?)configuration?.Attribute( XNames.Root );
            if( string.IsNullOrWhiteSpace( sRoot ) )
            {
                result.Add( (_defaultRootName, CSVersionKind.Stable, BranchLinkType.None) );
            }
            else
            {
                var h = sRoot.AsSpan();
                if( !MatchBranchSegment( ref h, out var name ) || h.Length > 0 )
                {
                    throw new CKException( $"""
                        Invalid Root branch name in BranchModel configuration.
                        Expected a lowercase ASCII identifier (which may contain dash '-' or underscore '_'), got:
                        {sRoot}
                        """ );
                }
                if( CSVersionKindExtensions.TryParse( name, out var kind, StringComparison.Ordinal ) && kind != CSVersionKind.Stable )
                {
                    throw new CKException( $"""
                        Invalid Root branch name in BranchModel configuration: '{name}' must not be one of the prerelease name nor 'explo'.
                        It is typically 'stable' or 'main'.
                        """ );
                }
                result.Add( (new string( name ), CSVersionKind.Stable, BranchLinkType.None) );
            }
            if( configuration == null ) return result;

            // The <Prerelease> element order is IRRELEVANT: the conformant prerelease names (alpha..zulu) carry a total order,
            // so the parent chain is a function of the names alone and nothing is gained by demanding that the
            // document agree with it. They are sorted here, exactly like AddOrUpdate sorts when it adds one
            // (WriteConfiguration then writes them back in that order).
            var prereleases = new List<(string BranchName, CSVersionKind Kind, BranchLinkType Link)>();
            foreach( var e in configuration.Elements( XNames.Prerelease ) )
            {
                var sName = (string?)e.Attribute( XNames.Name );
                var h = sName.AsSpan();
                CSVersionKind csKind = CSVersionKind.None;
                if( !CSVersionKindExtensions.TryMatch( ref h, ref csKind, StringComparison.Ordinal )
                    || h.Length > 0
                    || csKind is < CSVersionKind.Alpha or > CSVersionKind.Zulu )
                {
                    throw new CKException( $"""
                        Invalid Prerelease Name attribute in BranchModel configuration.
                        Expected lowercase Conformant SVersion prerelease name ('alpha', 'bravo',... 'zulu'), got:
                        {sName}
                        """ );
                }
                // A duplicate is the one thing the order cannot excuse: two elements with the same Name are
                // one branch with two link types. (Without this the name would reach the byName dictionary
                // twice and throw a bare ArgumentException.)
                if( prereleases.Any( p => p.Kind == csKind ) )
                {
                    throw new CKException( $"""
                        Duplicate Prerelease Name="{csKind.ToBranchName()}" in BranchModel configuration.
                        """ );
                }
                // Link is optional (defaults to Full), like <Explo>. WriteConfiguration always writes it.
                BranchLinkType linkType = BranchLinkType.Full;
                var sLink = (string?)e.Attribute( XNames.Link );
                if( !string.IsNullOrWhiteSpace( sLink ) )
                {
                    linkType = BranchLinkTypeExtensions.ParseLinkType( sLink );
                }
                prereleases.Add( (csKind.ToBranchName(), csKind, linkType) );
            }
            prereleases.Sort( ( a, b ) => b.Kind.CompareTo( a.Kind ) );
            result.AddRange( prereleases );
            return result;
        }

        _ltsName = ltsName;
    }

    static void AddExploBranches( int ltsPrefixLength,
                                  IEnumerable<XElement> exploratories,
                                  string? ltsName,
                                  ImmutableArray<BranchName>.Builder result,
                                  Dictionary<string, BranchName> byName,
                                  BranchName? parent )
    {
        foreach( var e in exploratories )
        {
            // The Parent name is required or rejected.
            // This is a local: the parent parameter is the one of a recursive call (it applies to every
            // element of the list), while a top level list can perfectly hold 2 elements with 2 different
            // Parent attributes - and GetExplo() emits exactly that.
            var parentAttr = e.Attribute( XNames.Parent );
            var theParent = parent;
            if( theParent == null )
            {
                var pName = (string?)parentAttr;
                if( !string.IsNullOrWhiteSpace( pName ) )
                {
                    // The configuration holds the name without the "{LTSName}/" prefix (this is what
                    // BranchName.ConfigurationName and GetExplo() write) but byName is keyed by the actual
                    // branch name. An already prefixed name is accepted, like the Name attribute below.
                    theParent = byName.GetValueOrDefault( pName );
                    if( theParent == null && ltsName != null )
                    {
                        theParent = byName.GetValueOrDefault( ltsName + '/' + pName );
                    }
                }
                if( theParent == null )
                {
                    throw new CKException( $"""Unable to find Parent="{pName}" parent branch in BranchModel configuration.""" );
                }
            }
            else if( parentAttr != null )
            {
                throw new CKException( $"""Unexpected Parent="..." attribute in BranchModel configuration (parent is '{theParent}' branch).""" );
            }
            var name = (string?)e.Attribute( XNames.Name );
            if( string.IsNullOrWhiteSpace( name ) )
            {
                throw new CKException( $"""
                            Expected Name="..." attribute in BranchModel configuration.
                            """ );
            }
            // LinkType is optional (defaults to Full).
            BranchLinkType linkType = BranchLinkType.Full;
            var sLink = (string?)e.Attribute( XNames.Link );
            if( !string.IsNullOrWhiteSpace( sLink ) )
            {
                linkType = BranchLinkTypeExtensions.ParseLinkType( sLink );
            }
            var hName = name.AsSpan();
            var h = hName;
            bool hasLTSName = ltsName != null && h.TryMatch( ltsName, StringComparison.Ordinal ) && h.TryMatch( '/' );
            bool hasExplo = h.TryMatch( "explo/", StringComparison.Ordinal );
            if( !MatchBranchSegment( ref h, out var bName ) || h.Length > 0 )
            {
                throw new CKException( $"""
                            Invalid exploratory branch Name attribute in BranchModel configuration.
                            Expected a lowercase ASCII identifier (which may contain dash '-' or underscore '_'), got:
                            {hName}
                            """ );
            }
            if( SVersion.IsReservedExploratoryName( bName ) )
            {
                throw new CKException( $"""
                            Invalid exploratory branch Name attribute in BranchModel configuration: '{hName}'.
                            {ReservedExploratoryNameError}
                            """ );
            }
            if( !hasExplo || (ltsName != null && !hasLTSName) )
            {
                name = new string( hName );
                if( !hasExplo ) name = "explo/" + name;
                if( ltsName != null )
                {
                    name = ltsName + '/' + name;
                }
            }

            if( byName.ContainsKey( name ) )
            {
                Throw.CKException( $"""
                            Duplicate branch name '{name}' in BranchModel configuration:
                            {e}
                            """ );
            }
            var b = new BranchName( ltsPrefixLength, linkType, name, result.Count, CSVersionKind.Exploratory, theParent );
            result.Add( b );
            byName.Add( b.Name, b );
            // Recursive call with explicit parent.
            AddExploBranches( ltsPrefixLength, e.Elements( XNames.Explo ), ltsName, result, byName, parent: b );
        }
    }


    BranchNamespace( string? ltsName,
                     ImmutableArray<BranchName> branches,
                     int mainLineCount,
                     Dictionary<string, BranchName> byName )
    {
        Throw.DebugAssert( branches.All( b => byName[b.Name] == b ) );
        _ltsName = ltsName;
        _branches = branches;
        _root = branches[0];
        _mainLineCount = mainLineCount;
        _byName = byName;
    }

    internal static bool MatchBranchSegment( ref ReadOnlySpan<char> h, out ReadOnlySpan<char> branchName )
    {
        var e = ValidBranchSegment().EnumerateMatches( h );
        if( e.MoveNext() )
        {
            Throw.DebugAssert( e.Current.Index == 0 );
            branchName = h.Slice( 0, e.Current.Length );
            h = h.Slice( branchName.Length );
            return true;
        }
        branchName = default;
        return false;
    }

    [GeneratedRegex( "^[a-z][0-9a-z_-]+", RegexOptions.CultureInvariant )]
    private static partial Regex ValidBranchSegment();

    /// <summary>
    /// The error tail shared by every site that refuses a <see cref="SVersion.IsReservedExploratoryName"/>
    /// exploratory name: one that starts with "ci-" or ends with "-ci".
    /// <para>
    /// A "-ci" suffix qualifies a branch name to distinguish its CI builds from its regular versions -
    /// this is what the Publish plugin's "Published/index.json" does - so an exploratory name must not be
    /// able to spell one: "explo/spike-ci" and the CI line of "explo/spike" would be the same name. Only
    /// the exploratory names need this: "alpha" to "zulu" are fixed and, by design, none of them collides.
    /// </para>
    /// <para>
    /// The rule itself belongs to <see cref="SVersion"/>, which applies it to the version side
    /// (SetExploratoryName and the parser). Only the wording is ours.
    /// </para>
    /// </summary>
    internal const string ReservedExploratoryNameError = """An exploratory branch name must not start with "ci-" nor end with "-ci".""";

    /// <summary>
    /// Gets the "stable" root branch name.
    /// </summary>
    public BranchName Root => _root;

    /// <summary>
    /// Gets the main line branches that start the <see cref="Branches"/> (from 'zulu' to 'alpha').
    /// </summary>
    public ReadOnlySpan<BranchName> MainLineBranches => _branches.AsSpan().Slice( 0, _mainLineCount );

    /// <summary>
    /// Gets the exploratory branches that follow the <see cref="MainLineBranches"/>.
    /// </summary>
    public ReadOnlySpan<BranchName> ExploratoryBranches => _branches.AsSpan().Slice( _mainLineCount );

    /// <summary>
    /// Gets the branches in increasing <see cref="BranchName.Index"/>.
    /// </summary>
    public ImmutableArray<BranchName> Branches => _branches;

    /// <summary>
    /// Gets an index of the branch names by their <see cref="BranchName.Name"/>.
    /// </summary>
    public IReadOnlyDictionary<string, BranchName> ByName => _byName;

    /// <summary>
    /// Finds a branch by its name.
    /// <para>
    /// This transparently prepends the <see cref="WorldName.LTSName"/> if it's missing.
    /// </para>
    /// </summary>
    /// <param name="name">The branch name.</param>
    /// <returns>The branch or null.</returns>
    public BranchName? Find( string name ) => _byName.GetValueOrDefault( WorldName.EnsureLTSPrefix( _ltsName, name ) );

    /// <summary>
    /// Normalizes a name that may designate the "dev/" branch of a branch "X": the command form "dev/X" (in a Long
    /// Term Support world, "dev/@lts/X" as well) and the actual git name of that branch - "dev/X" in the default
    /// world, "@lts/dev/X" in a LTS one (see <see cref="BranchName.DevName"/>) - all return "X" (or "@lts/X") with
    /// <paramref name="isDevName"/> set to true. Any other name is returned as-is.
    /// </summary>
    /// <param name="name">The branch name (as typed by the user or as git names it).</param>
    /// <param name="isDevName">Whether the name designates a "dev/" branch.</param>
    /// <returns>The name of the branch.</returns>
    public string RemoveDevPrefix( string name, out bool isDevName )
    {
        if( name.StartsWith( "dev/", StringComparison.OrdinalIgnoreCase ) )
        {
            isDevName = true;
            return name.Substring( 4 );
        }
        if( _ltsName != null
            && name.StartsWith( _ltsName, StringComparison.Ordinal )
            && name.AsSpan( _ltsName.Length ).StartsWith( "/dev/", StringComparison.OrdinalIgnoreCase ) )
        {
            isDevName = true;
            return string.Concat( _ltsName, name.AsSpan( _ltsName.Length + 4 ) );
        }
        isDevName = false;
        return name;
    }

    /// <summary>
    /// Finds the <paramref name="branchName"/> in this <see cref="BranchNamespace"/> or emits an error
    /// if this is not an existing branch name.
    /// <para>
    /// This transparently prepends the <see cref="WorldName.LTSName"/> if it's missing.
    /// </para>
    /// </summary>
    /// <param name="monitor">The monitor to emit the error.</param>
    /// <param name="branchName">The branch name to lookup.</param>
    /// <returns>The name or null on error.</returns>
    public BranchName? FindRequired( IActivityMonitor monitor, string branchName )
    {
        var b = Find( branchName );
        if( b == null )
        {
            monitor.Error( $"""
                Invalid opened branch '{WorldName.EnsureLTSPrefix( _ltsName, branchName )}'.
                Opened branches are '{_branches.Select( b => b.Name ).Concatenate( "', '" )}'.
                """ );
        }
        return b;
    }

    /// <summary>
    /// Finds the <paramref name="branchName"/> in this <see cref="BranchNamespace"/> or throws an <see cref="InvalidOperationException"/>.
    /// <para>
    /// This transparently prepends the <see cref="WorldName.LTSName"/> if it's missing.
    /// </para>
    /// </summary>
    /// <param name="branchName">The branch name to lookup.</param>
    /// <returns>The name.</returns>
    public BranchName FindRequired( string branchName )
    {
        var b = Find( branchName );
        if( b == null ) Throw.InvalidOperationException( $"Branch '{branchName}' doesn't exist." );
        return b;
    }

    /// <summary>
    /// Finds a <see cref="BranchName"/> that corresponds to a Conformant Semantic Version (see <see cref="CSVersionKind"/>).
    /// <para>
    /// See also <see cref="BranchName.Match(SVersion)"/>.
    /// </para>
    /// </summary>
    /// <param name="version">The version for which the associated branch should be found.</param>
    /// <returns>The branch name or null if not found.</returns>
    public BranchName? Find( SVersion version ) => _branches.FirstOrDefault( b => b.Match( version ) );


    /// <summary>
    /// Finds a <see cref="BranchName"/> that corresponds to a Conformant Semantic Version (see <see cref="CSVersionKind"/>)
    /// or returns null and logs an error if not found.
    /// <para>
    /// See also <see cref="BranchName.Match(SVersion)"/>.
    /// </para>
    /// </summary>
    /// <param name="version">The version for which the associated branch should be found.</param>
    /// <returns>The branch name or null if not found.</returns>
    public BranchName? FindRequired( IActivityMonitor monitor, SVersion version )
    {
        var b = Find( version );
        if( b == null )
        {
            monitor.Error( $"""
                Unable to find a branch for version '{version}'. Defined branches are:
                {_branches.Select( b => b.Name ).Concatenate()}
                """ );
        }
        return b;
    }

    /// <summary>
    /// Gets the &lt;Prerelease ... &gt; elements of the <see cref="MainLineBranches"/> that follow the <see cref="Root"/>,
    /// in decreasing <see cref="CSVersionKind"/> order (the constructor accepts any order: this one simply
    /// matches the parent chain and reads well).
    /// <para>
    /// Like <see cref="GetExplo()"/> this is configuration: the Name attribute uses
    /// <see cref="BranchName.ConfigurationName"/>, without the "<see cref="WorldName.LTSName"/>/" prefix.
    /// Use <see cref="GetDisplayTree()"/> to display the actual branch names.
    /// </para>
    /// </summary>
    /// <returns>The elements for the prerelease branches.</returns>
    public IEnumerable<XElement> GetPrereleases()
    {
        for( int i = 1; i < _mainLineCount; i++ )
        {
            var b = _branches[i];
            yield return ToXml( b.ConfigurationName, b.LinkType, null, XNames.Prerelease );
        }
    }

    /// <summary>
    /// Writes this namespace into a &lt;BranchModel&gt; <paramref name="configuration"/> element: sets its Root
    /// attribute and replaces its &lt;Prerelease&gt; and &lt;Explo&gt; elements. Any other attribute or element
    /// (<see cref="XNames.AutoFixDevBranch"/>) is left untouched.
    /// <para>
    /// The constructor reads back exactly this: the configuration always round trips.
    /// </para>
    /// </summary>
    /// <param name="configuration">The configuration element to update.</param>
    public void WriteConfiguration( XElement configuration )
    {
        Throw.CheckNotNullArgument( configuration );
        configuration.SetAttributeValue( XNames.Root, _root.ConfigurationName );
        configuration.Elements( XNames.Prerelease ).Remove();
        configuration.Elements( XNames.Explo ).Remove();
        configuration.Add( GetPrereleases() );
        configuration.Add( GetExplo() );
    }

    /// <summary>
    /// Gets this namespace as a new &lt;BranchModel&gt; element. See <see cref="WriteConfiguration(XElement)"/>.
    /// </summary>
    /// <returns>The configuration element.</returns>
    public XElement ToConfiguration()
    {
        var e = new XElement( XNames.BranchModel );
        WriteConfiguration( e );
        return e;
    }

    /// <summary>
    /// Gets the &lt;Explo ... &gt; elements if any.
    /// <para>
    /// Like <see cref="GetPrereleases()"/> this is configuration: the Name and Parent attributes use
    /// <see cref="BranchName.ConfigurationName"/>, without the "<see cref="WorldName.LTSName"/>/" prefix.
    /// </para>
    /// </summary>
    /// <returns>The elements for exploratory branches.</returns>
    public IEnumerable<XElement> GetExplo()
    {
        int nbExplo = _branches.Length - _mainLineCount;
        if( nbExplo == 0 ) return [];

        var exploNodes = new XElement[nbExplo];
        for( int i = 0; i < nbExplo; i++ )
        {
            var b = _branches[_mainLineCount + i];
            var parent = b.Parent;
            Throw.DebugAssert( parent != null );
            XElement e;
            int iParent = parent.Index - _mainLineCount;
            if( iParent >= 0 )
            {
                e = ToXml( b.ConfigurationName, b.LinkType, null, XNames.Explo );
                exploNodes[iParent].Add( e );
            }
            else
            {
                e = ToXml( b.ConfigurationName, b.LinkType, parent.ConfigurationName, XNames.Explo );
            }
            exploNodes[i] = e;
        }
        return exploNodes.Where( e => e.Attribute( XNames.Parent ) != null );
    }

    // The Link attribute is ALWAYS written, even for the Full default: a World definition file states what is
    // true instead of relying on a default the reader has to know. Reading it stays tolerant (absent = Full).
    static XElement ToXml( string name, BranchLinkType type, string? parentName, XName elementName )
    {
        Throw.DebugAssert( type is not BranchLinkType.None );
        return new XElement( elementName,
                                new XAttribute( XNames.Name, name ),
                                new XAttribute( XNames.Link, type.ToString() ),
                                parentName != null
                                    ? new XAttribute( XNames.Parent, parentName )
                                    : null );
    }

    /// <summary>
    /// Gets whether all <see cref="BranchName.Equals(BranchName?)"/> are equal between both <see cref="Branches"/>.
    /// </summary>
    /// <param name="other">The other namespace.</param>
    /// <returns><c>true</c> if the current object is equal to the <paramref name="other" /> parameter; otherwise, <c>false</c>.</returns>
    public bool Equals( BranchNamespace? other ) => other != null && _branches.SequenceEqual( other._branches );

    /// <summary>
    /// See <see cref="Equals(BranchNamespace?)"/>.
    /// </summary>
    /// <param name="obj">The object to compare with the current object.</param>
    /// <returns><c>true</c> if the specified object is equal to the current object; otherwise, <c>false</c>.</returns>
    public override bool Equals( object? obj ) => Equals( obj as BranchNamespace );

    /// <summary>
    /// See <see cref="Equals(BranchNamespace?)"/>.
    /// </summary>
    /// <returns>The hash code.</returns>
    public override int GetHashCode()
    {
        unchecked
        {
            int hash = 17;
            foreach( var b in _branches )
            {
                hash = hash * 31 + b.GetHashCode();
            }
            return hash;
        }
    }

    /// <summary>
    /// Gets every branch in tree order with its depth: the <see cref="Root"/> comes first at depth 0 and each
    /// branch is followed by its children. This is the order and the indentation of <see cref="GetDisplayTree()"/>
    /// and of "ckli branch list".
    /// <para>
    /// This is DISPLAY: the actual <see cref="BranchName.Name"/> is what a caller shows, not the
    /// <see cref="BranchName.ConfigurationName"/> the configuration uses.
    /// </para>
    /// </summary>
    /// <returns>The branches and their depth.</returns>
    public IEnumerable<(BranchName Branch, int Depth)> GetDisplayBranches() => Walk( _root, 0, _branches );

    static IEnumerable<(BranchName Branch, int Depth)> Walk( BranchName parent, int depth, ImmutableArray<BranchName> branches )
    {
        yield return (parent, depth);
        for( int i = parent.Index + 1; i < branches.Length; i++ )
        {
            var b = branches[i];
            if( b.Parent == parent )
            {
                foreach( var child in Walk( b, depth + 1, branches ) )
                {
                    yield return child;
                }
            }
        }
    }

    /// <summary>
    /// Gets the branches displayed in a tree, one branch per line, each one prefixed by
    /// its <see cref="BranchLinkTypeExtensions.ToCodeString(BranchLinkType)"/>.
    /// <para>
    /// This is the plain text form (logs and tests). A screen renders the same tree from
    /// <see cref="GetDisplayBranches()"/>: a multi line TextBlock trims each of its lines, so the
    /// indentation below cannot survive being handed to one.
    /// </para>
    /// </summary>
    /// <returns>The branches.</returns>
    public string GetDisplayTree()
    {
        var sb = new StringBuilder();
        foreach( var (b, depth) in GetDisplayBranches() )
        {
            if( sb.Length > 0 ) sb.AppendLine();
            if( depth == 0 )
            {
                sb.Append( b.Name );
            }
            else
            {
                sb.Append( ' ', 2 * depth ).Append( b.LinkType.ToCodeString() ).Append( ' ' ).Append( b.Name );
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Gets the <see cref="ToConfiguration()"/> element as a string.
    /// </summary>
    /// <returns>The &lt;BranchModel&gt; configuration.</returns>
    public override string ToString() => ToConfiguration().ToString();


    internal string GetNoPreviousRootBranchFoundMessage()
    {
        return $"""
            No '{_autoPrevRootBranchNames.Concatenate( "', '" )}' branch found.
            The '{_root.Name}' should be created manually.
            """;
    }

    internal Branch? GetPreviousRootBranch( IActivityMonitor monitor, GitRepository repository )
    {
        return _autoPrevRootBranchNames.Where( n => !n.Equals( Root.Name, StringComparison.OrdinalIgnoreCase ) )
                                       .Select( n => repository.GetBranch( monitor, n, CK.Core.LogLevel.Info ) )
                                       .FirstOrDefault( b => b != null );
    }

}

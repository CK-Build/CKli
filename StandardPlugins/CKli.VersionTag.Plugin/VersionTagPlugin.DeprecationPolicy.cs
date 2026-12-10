using CK.Core;
using CKli.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CKli.VersionTag.Plugin;

public sealed partial class VersionTagPlugin
{
    /// <summary>
    /// The World-wide deprecation policy: the "Keep*" attributes of the &lt;VersionTag&gt; element.
    /// There is no policy when no rule is set (every "Keep*" attribute absent or keeping).
    /// </summary>
    sealed record DeprecationPolicy( bool Enabled,
                                     int Days,
                                     bool KeepSupersededCI,
                                     int? KeepLastCICount,
                                     int? KeepLastCIDays,
                                     bool KeepSupersededPrerelease,
                                     bool KeepClosedBranchVersions )
    {
        public bool HasRule => !KeepSupersededCI || KeepLastCICount.HasValue || KeepLastCIDays.HasValue || !KeepSupersededPrerelease || !KeepClosedBranchVersions;

        public bool IsActive => Enabled && HasRule;
    }

    const int _defaultDeprecationDays = 30;

    static readonly XName[] _policyBooleans = [XNames.DeprecationPolicyEnabled, XNames.KeepSupersededCI, XNames.KeepSupersededPrerelease, XNames.KeepClosedBranchVersions];
    static readonly XName[] _policyIntegers = [XNames.DeprecationDays, XNames.KeepLastCICount, XNames.KeepLastCIDays];

    // Read at the point of use (the World file may have been edited by hand): an invalid value is an error.
    bool TryReadDeprecationPolicy( IActivityMonitor monitor, out DeprecationPolicy policy )
    {
        var e = PrimaryPluginContext.Configuration.XElement;
        bool success = true;
        bool Bool( XName n, bool def )
        {
            var a = (string?)e.Attribute( n );
            if( a == null ) return def;
            if( a == "true" ) return true;
            if( a == "false" ) return false;
            monitor.Error( $"Invalid '{n}' attribute '{a}' in the VersionTag configuration: it must be \"true\" or \"false\"." );
            success = false;
            return def;
        }
        int? Int( XName n )
        {
            var a = (string?)e.Attribute( n );
            if( a == null ) return null;
            if( int.TryParse( a, NumberStyles.None, CultureInfo.InvariantCulture, out var i ) ) return i;
            monitor.Error( $"Invalid '{n}' attribute '{a}' in the VersionTag configuration: it must be a positive (or zero) integer." );
            success = false;
            return null;
        }
        policy = new DeprecationPolicy( Bool( XNames.DeprecationPolicyEnabled, true ),
                                        Int( XNames.DeprecationDays ) ?? _defaultDeprecationDays,
                                        Bool( XNames.KeepSupersededCI, true ),
                                        Int( XNames.KeepLastCICount ),
                                        Int( XNames.KeepLastCIDays ),
                                        Bool( XNames.KeepSupersededPrerelease, true ),
                                        Bool( XNames.KeepClosedBranchVersions, true ) );
        return success;
    }

    bool? OnDeprecationPolicySet( IActivityMonitor monitor, string attributeName, string? attributeValue )
    {
        var b = _policyBooleans.FirstOrDefault( n => n.LocalName.Equals( attributeName, StringComparison.OrdinalIgnoreCase ) );
        if( b != null ) return PrimaryPluginContext.Configuration.SetBooleanAttribute( monitor, b, attributeValue );
        var i = _policyIntegers.FirstOrDefault( n => n.LocalName.Equals( attributeName, StringComparison.OrdinalIgnoreCase ) );
        if( i != null ) return PrimaryPluginContext.Configuration.SetPositiveIntegerAttribute( monitor, i, attributeValue );
        return null;
    }

    void AddDeprecationPolicyInfo( PluginInfoEventArgs e )
    {
        var s = e.ScreenType;
        if( !TryReadDeprecationPolicy( e.Monitor, out var p ) ) return;
        string text;
        if( !p.HasRule )
        {
            text = "No deprecation policy: no 'Keep*' attribute is set.";
        }
        else
        {
            var rules = new List<string>();
            if( !p.KeepSupersededCI ) rules.Add( "KeepSupersededCI=false" );
            if( p.KeepLastCICount.HasValue ) rules.Add( $"KeepLastCICount={p.KeepLastCICount}" );
            if( p.KeepLastCIDays.HasValue ) rules.Add( $"KeepLastCIDays={p.KeepLastCIDays}" );
            if( !p.KeepSupersededPrerelease ) rules.Add( "KeepSupersededPrerelease=false" );
            if( !p.KeepClosedBranchVersions ) rules.Add( "KeepClosedBranchVersions=false" );
            text = $"{(p.Enabled ? "is enabled" : "is disabled (DeprecationPolicyEnabled=false)")}: {rules.Concatenate()}, deprecated for {p.Days} days.";
        }
        e.AddMessage( PrimaryPluginContext,
                      s.Text( "DeprecationPolicy", foreColor: p.IsActive ? ConsoleColor.Green : ConsoleColor.DarkGray )
                       .AddRight( s.Text( text ).Box( marginLeft: 1 ) ) );
    }

    /// <summary>
    /// Selects the releases that the policy deprecates in the repositories (optionally restricted by a version
    /// filter), with the rule that selects each of them.
    /// </summary>
    Dictionary<TagCommit, string>? SelectPolicyDeprecations( IActivityMonitor monitor,
                                                            DeprecationPolicy policy,
                                                            IEnumerable<VersionTagInfo> infos,
                                                            Func<SVersion, bool>? filter,
                                                            IReadOnlyDictionary<Repo, SVersion>? justPublished )
    {
        var releaseDatabase = EnsureDatabase( monitor );
        if( releaseDatabase == null ) return null;
        var now = DateTimeOffset.UtcNow;
        var selected = new Dictionary<TagCommit, string>();
        foreach( var info in infos )
        {
            var published = info.AllTagCommits
                                .Where( tc => !tc.IsBuildingOrLocal && !tc.IsFakeVersion && tc.BuildContentInfo != null )
                                .ToList();
            // After a publication, the version just published may not be in this index yet: it supersedes.
            var superseding = published.Select( tc => tc.Version.SetBuildMetaData( null ) ).ToList();
            if( justPublished != null && justPublished.TryGetValue( info.Repo, out var newOne ) ) superseding.Add( newOne.SetBuildMetaData( null ) );
            var stables = superseding.Where( v => v.IsStable && !v.IsCI ).ToList();
            bool IsPublished( SVersion v ) => superseding.Contains( v );
            var candidates = published.Where( tc => !tc.IsDeprecatedVersion
                                                    && tc != info.CurrentStable
                                                    && (filter == null || filter( tc.Version )) ).ToList();
            // CI lines: the CI builds of the same base version, greatest first.
            var keptCI = new HashSet<TagCommit>();
            if( policy.KeepLastCICount.HasValue || policy.KeepLastCIDays.HasValue )
            {
                foreach( var line in published.Where( tc => tc.Version.IsCI )
                                              .GroupBy( tc => tc.Version.SetCINumber( -1, impactStablePatchNumber: false ) ) )
                {
                    int rank = 0;
                    foreach( var tc in line.OrderByDescending( tc => tc.Version ) )
                    {
                        bool keep = (policy.KeepLastCICount.HasValue && rank < policy.KeepLastCICount.Value)
                                    || (policy.KeepLastCIDays.HasValue && now - GetPublicationDate( tc ) < TimeSpan.FromDays( policy.KeepLastCIDays.Value ));
                        // A single rule: the other one keeps nothing.
                        if( keep ) keptCI.Add( tc );
                        ++rank;
                    }
                }
            }
            foreach( var tc in candidates )
            {
                var v = tc.Version.SetBuildMetaData( null );
                string? rule = null;
                if( v.IsCI )
                {
                    var baseVersion = v.SetCINumber( -1, impactStablePatchNumber: false );
                    if( !policy.KeepSupersededCI && IsPublished( baseVersion ) )
                    {
                        rule = $"superseded by v{baseVersion}";
                    }
                    else if( (policy.KeepLastCICount.HasValue || policy.KeepLastCIDays.HasValue) && !keptCI.Contains( tc ) )
                    {
                        rule = "older CI build";
                    }
                }
                if( rule == null && v.VersionKind is not CSVersionKind.Stable and not CSVersionKind.Exploratory )
                {
                    var stable = stables.Where( s => s > v ).DefaultIfEmpty().Min();
                    if( !policy.KeepSupersededPrerelease && stable != null )
                    {
                        rule = $"superseded by v{stable}";
                    }
                }
                if( rule == null && !policy.KeepClosedBranchVersions && v.VersionKind != CSVersionKind.Stable
                    && _branchModel.BranchNamespace.Find( v ) == null )
                {
                    rule = "its branch is closed";
                }
                if( rule != null ) selected.Add( tc, $"Deprecation policy: {rule}." );
            }
        }
        // A release that a living release consumes is kept: its deprecation would propagate to it. This is
        // repeated until nothing changes (a kept release keeps its producers).
        bool changed;
        do
        {
            changed = false;
            foreach( var tc in selected.Keys.ToList() )
            {
                var release = releaseDatabase.GetReleaseInfo( monitor, tc );
                var living = release.GetDirectConsumers( monitor )
                                    .FirstOrDefault( c => !c.TagCommit.IsDeprecatedVersion && !selected.ContainsKey( c.TagCommit ) );
                if( living != null )
                {
                    monitor.Trace( $"Policy: keeping '{release}': '{living}' consumes it." );
                    selected.Remove( tc );
                    changed = true;
                }
            }
        }
        while( changed );
        return selected;
    }

    static DateTimeOffset GetPublicationDate( TagCommit tc ) => tc.Tag.Annotation?.Tagger.When ?? tc.Commit.Committer.When;

    /// <summary>
    /// Applies the policy: deprecates what it selects (one propagation). Does nothing when there is no active policy.
    /// </summary>
    async Task<bool> ApplyDeprecationPolicyAsync( IActivityMonitor monitor,
                                                  CKliEnv context,
                                                  IEnumerable<VersionTagInfo> infos,
                                                  Func<SVersion, bool>? filter,
                                                  bool dryRun,
                                                  IReadOnlyDictionary<Repo, SVersion>? justPublished = null )
    {
        if( !TryReadDeprecationPolicy( monitor, out var policy ) ) return false;
        if( !policy.IsActive )
        {
            if( policy.HasRule ) monitor.Info( ScreenType.ScreenTag, "The deprecation policy is disabled (DeprecationPolicyEnabled=false)." );
            return true;
        }
        var selected = SelectPolicyDeprecations( monitor, policy, infos, filter, justPublished );
        if( selected == null ) return false;
        if( selected.Count == 0 )
        {
            monitor.Info( ScreenType.ScreenTag, "The deprecation policy selects no version." );
            return true;
        }
        var lines = selected.OrderBy( kv => kv.Key.Repo.DisplayPath.Path ).ThenByDescending( kv => kv.Key.Version )
                            .Select( kv => $"  {kv.Key.Repo.DisplayPath}/v{kv.Key.Version.SetBuildMetaData( null )}: {kv.Value}" );
        monitor.Info( ScreenType.ScreenTag, $"""
            The deprecation policy {(dryRun ? "would deprecate" : "deprecates")} {selected.Count} version(s) for {policy.Days} days:
            {lines.Concatenate( Environment.NewLine )}
            """ );
        // A dry run displays the whole propagation of these deprecations.
        return await DeprecateAsync( monitor,
                                     context,
                                     selected.Keys.Select( tc => (tc, ImmutableArray<string>.Empty) ).ToList(),
                                     "Deprecation policy.",
                                     policy.Days,
                                     allowUpdate: false,
                                     selected,
                                     dryRun ).ConfigureAwait( false );
    }
}

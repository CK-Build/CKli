using CK.Core;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// One deprecation recorded in a "+deprecated" tag: a reason, an expiration and the packages it covers.
/// </summary>
[DebuggerDisplay( "{Reason} {Expiration} {PackagesText}" )]
public sealed class DeprecationEntry : IEquatable<DeprecationEntry>
{
    readonly string _reason;
    readonly DateOnly _expiration;
    readonly int _daysDelay;
    readonly ImmutableArray<string> _packages;
    readonly DateOnly? _cleaned;
    readonly ImmutableArray<string> _kept;

    /// <summary>
    /// Initializes a new entry.
    /// </summary>
    /// <param name="expiration">The expiration day.</param>
    /// <param name="days">The delay used to compute the <paramref name="expiration"/> in days.</param>
    /// <param name="reason">The reason.</param>
    /// <param name="packages">
    /// The deprecated packages. Default (or empty) for every package the release produced.
    /// </param>
    /// <param name="cleaned">The day the expired packages have been cleaned (see <see cref="Cleaned"/>).</param>
    /// <param name="kept">The targets that kept the packages (see <see cref="Kept"/>). Requires a <paramref name="cleaned"/> day.</param>
    public DeprecationEntry( DateOnly expiration,
                             int days,
                             string reason,
                             ImmutableArray<string> packages = default,
                             DateOnly? cleaned = null,
                             ImmutableArray<string> kept = default )
    {
        Throw.CheckArgument( kept.IsDefaultOrEmpty || cleaned.HasValue );
        _cleaned = cleaned;
        _kept = kept.IsDefaultOrEmpty ? ImmutableArray<string>.Empty : kept.Distinct().Order( StringComparer.Ordinal ).ToImmutableArray();
        Throw.CheckNotNullArgument( reason );
        Throw.CheckOutOfRangeArgument( days >= 0 );
        _reason = reason;
        _expiration = expiration;
        _daysDelay = days;
        _packages = packages.IsDefaultOrEmpty
                        ? ImmutableArray<string>.Empty
                        : packages.Distinct( StringComparer.OrdinalIgnoreCase ).Order( StringComparer.OrdinalIgnoreCase ).ToImmutableArray();
    }

    /// <summary>
    /// Gets the reason.
    /// </summary>
    public string Reason => _reason;

    /// <summary>
    /// Gets the expiration day.
    /// </summary>
    public DateOnly Expiration => _expiration;

    /// <summary>
    /// Gets the delay used to compute the <see cref="Expiration"/> in days.
    /// </summary>
    public int DaysDelay => _daysDelay;

    /// <summary>
    /// Gets the deprecated packages, sorted. Empty when <see cref="IsWholeRelease"/> is true.
    /// </summary>
    public ImmutableArray<string> Packages => _packages;

    /// <summary>
    /// Gets whether this entry deprecates every package the release produced (it has no "Packages:" line).
    /// </summary>
    public bool IsWholeRelease => _packages.IsEmpty;

    /// <summary>
    /// Gets whether <see cref="Expiration"/> is before or equal to today (Universal Time Coordinate).
    /// </summary>
    public bool HasExpired => _expiration <= DateOnly.FromDateTime( DateTime.UtcNow );

    /// <summary>
    /// Gets the day the expired packages have been cleaned ("ckli version cleanup" removed them from the feeds,
    /// the caches and the Git provider): the "Cleaned:" line. Null until then.
    /// </summary>
    public DateOnly? Cleaned => _cleaned;

    /// <summary>
    /// Gets the targets that kept the packages when they have been cleaned (an immutable feed, a Git provider that
    /// refused to delete a release): the "Kept:" line. Empty when every target has been cleaned.
    /// </summary>
    public ImmutableArray<string> Kept => _kept;

    /// <summary>
    /// Gets whether this entry has expired but has not been cleaned yet: its packages are still alive.
    /// </summary>
    public bool IsExpiring => HasExpired && !_cleaned.HasValue;

    /// <summary>
    /// Gets whether this entry has expired and has been cleaned: its packages are dead.
    /// </summary>
    public bool IsDead => HasExpired && _cleaned.HasValue;

    /// <summary>
    /// Returns this entry, cleaned.
    /// </summary>
    /// <param name="cleaned">The cleaning day.</param>
    /// <param name="kept">The targets that kept the packages.</param>
    /// <returns>The cleaned entry.</returns>
    public DeprecationEntry WithCleaned( DateOnly cleaned, ImmutableArray<string> kept = default ) => new DeprecationEntry( _expiration, _daysDelay, _reason, _packages, cleaned, kept );

    /// <summary>
    /// Gets whether this entry covers the package.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if this entry deprecates the package.</returns>
    public bool Covers( string packageId ) => IsWholeRelease || _packages.Contains( packageId, StringComparer.OrdinalIgnoreCase );

    /// <summary>
    /// Gets whether this entry covers the same packages as the other one.
    /// </summary>
    /// <param name="other">The other entry.</param>
    /// <returns>True if both entries cover the same packages.</returns>
    public bool HasSamePackages( DeprecationEntry other ) => _packages.SequenceEqual( other._packages, StringComparer.OrdinalIgnoreCase );

    internal string PackagesText => IsWholeRelease ? "(every package)" : string.Join( ", ", _packages );

    internal IEnumerable<string> GetCoveredPackages( IEnumerable<string> produced ) => IsWholeRelease ? produced : produced.Where( Covers );

    /// <inheritdoc />
    public bool Equals( DeprecationEntry? other ) => other != null
                                                     && _reason == other._reason
                                                     && _expiration == other._expiration
                                                     && _daysDelay == other._daysDelay
                                                     && _cleaned == other._cleaned
                                                     && _kept.SequenceEqual( other._kept )
                                                     && HasSamePackages( other );

    /// <inheritdoc />
    public override bool Equals( object? obj ) => Equals( obj as DeprecationEntry );

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine( _reason, _expiration, _daysDelay, _packages.Length );
}

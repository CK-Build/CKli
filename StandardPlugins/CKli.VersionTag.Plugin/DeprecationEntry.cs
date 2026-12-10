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

    /// <summary>
    /// Initializes a new entry.
    /// </summary>
    /// <param name="expiration">The expiration day.</param>
    /// <param name="days">The delay used to compute the <paramref name="expiration"/> in days.</param>
    /// <param name="reason">The reason.</param>
    /// <param name="packages">
    /// The deprecated packages. Default (or empty) for every package the release produced.
    /// </param>
    public DeprecationEntry( DateOnly expiration, int days, string reason, ImmutableArray<string> packages = default )
    {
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
                                                     && HasSamePackages( other );

    /// <inheritdoc />
    public override bool Equals( object? obj ) => Equals( obj as DeprecationEntry );

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine( _reason, _expiration, _daysDelay, _packages.Length );
}

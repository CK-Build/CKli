using CK.Core;
using CKli.ArtifactHandler.Plugin;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Captures the "+deprecated" annotated tag message: one or more <see cref="Entries"/> followed by the
/// <see cref="ContentInfo"/> of the release.
/// <para>
/// A release's package is deprecated when an entry covers it, expired when the earliest expiration of the entries
/// that cover it has passed, and dead when an expired entry that covers it has been cleaned ("Cleaned:" line): until
/// then it is expiring, and still alive. The release is fully deprecated when every package it produced is deprecated
/// (<see cref="IsWholeRelease"/>), expired when every package is expired (<see cref="HasExpired"/>) and dead when every
/// package is dead (<see cref="IsDeadRelease"/>).
/// </para>
/// </summary>
[DebuggerDisplay( "{ToString()}" )]
public sealed class DeprecatedTagInfo
{
    /// <summary>
    /// Unspecified deprecation description.
    /// </summary>
    public const string UnspecifiedReason = "(unspecified)";

    readonly BuildContentInfo _contentInfo;
    readonly ImmutableArray<DeprecationEntry> _entries;

    /// <summary>
    /// Initializes a new info with a single whole release entry.
    /// </summary>
    /// <param name="contentInfo">The build content info from the original version tag.</param>
    /// <param name="expiration">The expiration day.</param>
    /// <param name="days">The delay used to compute the <paramref name="expiration"/> in days.</param>
    /// <param name="reason">The reason.</param>
    public DeprecatedTagInfo( BuildContentInfo contentInfo, DateOnly expiration, int days, string reason = UnspecifiedReason )
        : this( contentInfo, [new DeprecationEntry( expiration, days, reason )] )
    {
    }

    /// <summary>
    /// Initializes a new info.
    /// </summary>
    /// <param name="contentInfo">The build content info from the original version tag.</param>
    /// <param name="entries">The entries. Must not be empty.</param>
    public DeprecatedTagInfo( BuildContentInfo contentInfo, ImmutableArray<DeprecationEntry> entries )
    {
        Throw.CheckNotNullArgument( contentInfo );
        Throw.CheckArgument( !entries.IsDefaultOrEmpty );
        _contentInfo = contentInfo;
        _entries = entries;
    }

    /// <summary>
    /// Gets the build content info from the original version tag.
    /// </summary>
    public BuildContentInfo ContentInfo => _contentInfo;

    /// <summary>
    /// Gets the deprecation entries. Never empty.
    /// </summary>
    public ImmutableArray<DeprecationEntry> Entries => _entries;

    /// <summary>
    /// Gets whether every package the release produced is deprecated.
    /// </summary>
    public bool IsWholeRelease => _entries.Any( e => e.IsWholeRelease )
                                  || _contentInfo.Produced.All( p => _entries.Any( e => e.Covers( p ) ) );

    /// <summary>
    /// Gets whether the release has expired: every package it produced is expired.
    /// The version tag can be removed and the packages must leave the feeds (they are dead once cleaned).
    /// </summary>
    public bool HasExpired => IsWholeRelease
                              && (_contentInfo.Produced.Length > 0
                                    ? _contentInfo.Produced.All( IsExpired )
                                    : _entries.All( e => e.HasExpired ));

    /// <summary>
    /// Gets whether the release is dead: every package it produced is dead (expired and cleaned).
    /// </summary>
    public bool IsDeadRelease => IsWholeRelease
                                 && (_contentInfo.Produced.Length > 0
                                       ? _contentInfo.Produced.All( IsDead )
                                       : _entries.All( e => e.IsDead ));

    /// <summary>
    /// Gets the day the package dies: the earliest expiration of the entries that cover it.
    /// Null if the package is not deprecated.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>The expiration day or null.</returns>
    public DateOnly? GetExpiration( string packageId )
    {
        DateOnly? result = null;
        foreach( var e in _entries )
        {
            if( e.Covers( packageId ) && (result == null || e.Expiration < result.Value) )
            {
                result = e.Expiration;
            }
        }
        return result;
    }

    /// <summary>
    /// Gets whether the package is deprecated.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if an entry covers the package.</returns>
    public bool IsDeprecated( string packageId ) => _entries.Any( e => e.Covers( packageId ) );

    /// <summary>
    /// Gets whether the package is expired (it may not be cleaned yet).
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if the package is deprecated and its expiration has passed.</returns>
    public bool IsExpired( string packageId )
    {
        var d = GetExpiration( packageId );
        return d.HasValue && d.Value <= DateOnly.FromDateTime( DateTime.UtcNow );
    }

    /// <summary>
    /// Gets whether the package is dead: an entry that covers it has expired and has been cleaned.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if the package is dead.</returns>
    public bool IsDead( string packageId ) => _entries.Any( e => e.IsDead && e.Covers( packageId ) );

    /// <summary>
    /// Gets whether the package is expiring: its deprecation has expired but it has not been cleaned yet.
    /// It is still alive.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <returns>True if the package is expiring.</returns>
    public bool IsExpiring( string packageId ) => IsExpired( packageId ) && !IsDead( packageId );

    /// <summary>
    /// Finds the entry that covers exactly the same packages as <paramref name="packages"/>.
    /// </summary>
    /// <param name="packages">The packages. Default or empty for the whole release entry.</param>
    /// <returns>The entry or null.</returns>
    public DeprecationEntry? FindEntry( ImmutableArray<string> packages )
    {
        var probe = new DeprecationEntry( default, 0, UnspecifiedReason, packages );
        return _entries.FirstOrDefault( e => e.HasSamePackages( probe ) );
    }

    /// <summary>
    /// Returns a new info with the <paramref name="entry"/>: it replaces the entry that covers the same packages,
    /// or is added.
    /// </summary>
    /// <param name="entry">The entry to set.</param>
    /// <returns>A new info.</returns>
    public DeprecatedTagInfo SetEntry( DeprecationEntry entry )
    {
        int idx = _entries.IndexOf( _entries.FirstOrDefault( e => e.HasSamePackages( entry ) )! );
        return new DeprecatedTagInfo( _contentInfo, idx >= 0 ? _entries.SetItem( idx, entry ) : _entries.Add( entry ) );
    }

    /// <summary>
    /// Writes the <see cref="Entries"/> and the <see cref="ContentInfo"/>.
    /// This can be parsed back by <see cref="TryParse(ReadOnlySpan{char}, out DeprecatedTagInfo?)"/>.
    /// </summary>
    /// <param name="b">The target builder.</param>
    /// <returns>The builder.</returns>
    public StringBuilder Write( StringBuilder b )
    {
#if DEBUG
        int previousLength = b.Length;
#endif
        foreach( var e in _entries )
        {
            b.Append( "Reason: " ).Append( e.Reason ).AppendLine();
            b.Append( "Expiration: " ).Append( e.Expiration.ToString( "o" ) ).Append( " (" ).Append( e.DaysDelay ).Append( " days)" ).AppendLine();
            if( !e.IsWholeRelease )
            {
                b.Append( "Packages: " ).AppendJoin( ", ", e.Packages ).AppendLine();
            }
            if( e.Cleaned.HasValue )
            {
                b.Append( "Cleaned: " ).Append( e.Cleaned.Value.ToString( "o" ) ).AppendLine();
                if( !e.Kept.IsEmpty )
                {
                    b.Append( "Kept: " ).AppendJoin( ", ", e.Kept ).AppendLine();
                }
            }
        }
        _contentInfo.Write( b );
#if DEBUG
        Throw.Assert( TryParse( b.ToString().AsSpan( previousLength ), out var clone )
                      && clone._entries.SequenceEqual( _entries )
                      && clone.ContentInfo == _contentInfo );
#endif
        return b;
    }

    /// <summary>
    /// Tries to parse the text content info.
    /// </summary>
    /// <param name="text">The text to parse.</param>
    /// <param name="info">The resulting info on success.</param>
    /// <returns>True on success, false otherwise.</returns>
    public static bool TryParse( ReadOnlySpan<char> text, [NotNullWhen( true )] out DeprecatedTagInfo? info )
    {
        var entries = ImmutableArray.CreateBuilder<DeprecationEntry>();
        while( text.TryMatch( "Reason:" ) )
        {
            if( !(text.SkipWhiteSpaces()
                  && TryReadLine( ref text, out var reason )
                  && text.SkipWhiteSpaces()
                  && text.TryMatch( "Expiration:" )
                  && text.SkipWhiteSpaces()
                  && TryReadDateOnly( ref text, out var expiration )
                  && text.SkipWhiteSpaces()
                  && text.TryMatch( '(' )
                  && text.SkipWhiteSpaces()
                  && text.TryMatchInteger<int>( out var days )
                  && days >= 0
                  && text.SkipWhiteSpaces()
                  && text.TryMatch( "days" )
                  && text.SkipWhiteSpaces()
                  && text.TryMatch( ')' )
                  && text.SkipWhiteSpaces()) )
            {
                info = null;
                return false;
            }
            var packages = ImmutableArray<string>.Empty;
            if( text.TryMatch( "Packages:" ) )
            {
                if( !(text.SkipWhiteSpaces() && TryReadLine( ref text, out var line )) )
                {
                    info = null;
                    return false;
                }
                packages = line.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).ToImmutableArray();
                if( packages.IsEmpty )
                {
                    info = null;
                    return false;
                }
                text.SkipWhiteSpaces();
            }
            DateOnly? cleaned = null;
            var kept = ImmutableArray<string>.Empty;
            if( text.TryMatch( "Cleaned:" ) )
            {
                if( !(text.SkipWhiteSpaces() && TryReadDateOnly( ref text, out var c )) )
                {
                    info = null;
                    return false;
                }
                cleaned = c;
                text.SkipWhiteSpaces();
                if( text.TryMatch( "Kept:" ) )
                {
                    if( !(text.SkipWhiteSpaces() && TryReadLine( ref text, out var line )) )
                    {
                        info = null;
                        return false;
                    }
                    kept = line.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).ToImmutableArray();
                    if( kept.IsEmpty )
                    {
                        info = null;
                        return false;
                    }
                    text.SkipWhiteSpaces();
                }
            }
            entries.Add( new DeprecationEntry( expiration, days, reason, packages, cleaned, kept ) );
        }
        if( entries.Count > 0 && BuildContentInfo.TryParse( text, out var contentInfo ) )
        {
            info = new DeprecatedTagInfo( contentInfo, entries.ToImmutable() );
            return true;
        }
        info = null;
        return false;

        static bool TryReadLine( ref ReadOnlySpan<char> s, [NotNullWhen( true )] out string? text )
        {
            int i = s.IndexOfAny( "\r\n" );
            if( i < 0 )
            {
                text = null;
                return false;
            }
            text = new string( s.Slice( 0, i ) );
            s = s.Slice( i );
            return true;
        }

        static bool TryReadDateOnly( ref ReadOnlySpan<char> s, out DateOnly d )
        {
            // Always "yyyy-MM-dd".
            // https://learn.microsoft.com/en-us/dotnet/standard/base-types/standard-date-and-time-format-strings#the-round-trip-o-o-format-specifier
            if( s.Length >= 10 && DateOnly.TryParseExact( s.Slice( 0, 10 ), "o", out d ) )
            {
                s = s.Slice( 10 );
                return true;
            }
            d = default;
            return false;
        }
    }

    /// <summary>
    /// Gets the text content info.
    /// </summary>
    /// <returns>The content info.</returns>
    public override string ToString() => Write( new StringBuilder() ).ToString();

}

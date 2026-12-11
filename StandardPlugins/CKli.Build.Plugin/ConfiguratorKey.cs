using CKli.Core;
using System;
using System.Text;
using System.Text.Json;

namespace CKli.Build.Plugin;

/// <summary>
/// The <c>"$configurator": { "World": "...", "Version": "..." }</c> root key of a <c>ckonf.json</c> (the central
/// configuration of a solution edited by the CK configurator): the World whose profile is the catalog of the solution
/// and the version of that profile.
/// <para>
/// The file is never rewritten: only the <c>Version</c> string is replaced (or inserted after the <c>World</c> one),
/// so its comments and its layout are kept. The keys are case insensitive, as the configurator reads them.
/// </para>
/// </summary>
sealed class ConfiguratorKey
{
    /// <summary>
    /// The name of the file, at the root of a repository.
    /// </summary>
    public const string FileName = "ckonf.json";

    readonly string _world;
    readonly string? _version;
    // The byte range of the "World" string token (quotes included) and of the "Version" one when it exists.
    readonly int _worldEnd;
    readonly int _versionStart;
    readonly int _versionEnd;

    ConfiguratorKey( string world, int worldEnd, string? version, int versionStart, int versionEnd )
    {
        _world = world;
        _worldEnd = worldEnd;
        _version = version;
        _versionStart = versionStart;
        _versionEnd = versionEnd;
    }

    /// <summary>
    /// Gets the World: a Stack url (optionally followed by <c>/tree/main/@{LTS}</c>) or a local folder.
    /// </summary>
    public string World => _world;

    /// <summary>
    /// Gets the profile version. Null when the key has none.
    /// </summary>
    public string? Version => _version;

    /// <summary>
    /// Reads the key of a <c>ckonf.json</c> content (comments and trailing commas are allowed).
    /// </summary>
    /// <param name="utf8">The utf-8 content (a BOM is skipped).</param>
    /// <returns>The key or null when there is none, when it has no <c>World</c> string or when the content is not valid Json.</returns>
    public static ConfiguratorKey? Read( ReadOnlySpan<byte> utf8 )
    {
        int offset = utf8.StartsWith( "﻿"u8 ) ? 3 : 0;
        var r = new Utf8JsonReader( utf8.Slice( offset ), new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true } );
        try
        {
            if( !r.Read() || r.TokenType != JsonTokenType.StartObject ) return null;
            while( r.Read() && r.TokenType == JsonTokenType.PropertyName )
            {
                bool isKey = IsName( ref r, "$configurator" );
                r.Read();
                if( !isKey || r.TokenType != JsonTokenType.StartObject )
                {
                    r.Skip();
                    continue;
                }
                string? world = null, version = null;
                int worldEnd = -1, versionStart = -1, versionEnd = -1;
                while( r.Read() && r.TokenType == JsonTokenType.PropertyName )
                {
                    bool isWorld = IsName( ref r, "World" );
                    bool isVersion = !isWorld && IsName( ref r, "Version" );
                    r.Read();
                    if( r.TokenType == JsonTokenType.String && (isWorld || isVersion) )
                    {
                        int start = offset + (int)r.TokenStartIndex;
                        // ValueSpan is the raw (possibly escaped) content: the token is it and its 2 quotes.
                        int end = start + r.ValueSpan.Length + 2;
                        if( isWorld ) (world, worldEnd) = (r.GetString(), end);
                        else (version, versionStart, versionEnd) = (r.GetString(), start, end);
                    }
                    else
                    {
                        r.Skip();
                    }
                }
                return string.IsNullOrWhiteSpace( world ) ? null : new ConfiguratorKey( world, worldEnd, version, versionStart, versionEnd );
            }
            return null;
        }
        catch( JsonException )
        {
            return null;
        }

        static bool IsName( ref Utf8JsonReader r, string name ) => r.GetString()!.Equals( name, StringComparison.OrdinalIgnoreCase );
    }

    /// <summary>
    /// Gets whether the <see cref="World"/> designates a World Reference: the same Stack url (case insensitive,
    /// without ".git" nor trailing '/') and the same LTS name. The World is the Stack url, optionally followed by
    /// "/tree/main/@{LTS}" for a Long Term Support World (the GitHub url of its folder).
    /// </summary>
    /// <param name="reference">The World Reference.</param>
    /// <returns>True when the reference is the World of this key.</returns>
    public bool Designates( WorldReference reference )
    {
        if( reference.Url == null || !Uri.TryCreate( _world.Trim(), UriKind.Absolute, out var u ) ) return false;
        var stack = Normalize( u.AbsoluteUri );
        string? lts = null;
        int idx = stack.LastIndexOf( "/tree/main/@", StringComparison.Ordinal );
        if( idx > 0 && stack.IndexOf( '/', idx + 12 ) < 0 )
        {
            lts = stack.Substring( idx + 11 );
            stack = stack.Substring( 0, idx );
        }
        return Normalize( reference.Url.AbsoluteUri ).Equals( stack, StringComparison.OrdinalIgnoreCase )
               && string.Equals( reference.LTSName, lts, StringComparison.OrdinalIgnoreCase );

        static string Normalize( string url )
        {
            url = url.TrimEnd( '/' );
            return url.EndsWith( ".git", StringComparison.OrdinalIgnoreCase ) ? url[..^4] : url;
        }
    }

    /// <summary>
    /// Gets the content with the <see cref="Version"/> set: only the Version string changes (it is inserted after the
    /// World string when there is none).
    /// </summary>
    /// <param name="utf8">The content from which this key has been read.</param>
    /// <param name="version">The version to set.</param>
    /// <returns>The new content.</returns>
    public byte[] SetVersion( ReadOnlySpan<byte> utf8, string version )
    {
        var value = Encoding.UTF8.GetBytes( JsonSerializer.Serialize( version ) );
        if( _versionStart >= 0 )
        {
            return [.. utf8[.._versionStart], .. value, .. utf8[_versionEnd..]];
        }
        return [.. utf8[.._worldEnd], .. ", \"Version\": "u8, .. value, .. utf8[_worldEnd..]];
    }
}

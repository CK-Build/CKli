using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace CKli.Core;

public sealed partial class GitTagInfo
{
    /// <summary>
    /// Returns the JSON counterpart of the tag list, for the <see cref="JsonScreen"/>:
    /// <code>
    /// {
    ///   "tags": [ { "name": "v1.0.0", "commit": "sha", "annotated": true } ],   // "commit" is null when a fetch is required.
    ///   "invalid": [ "refs/tags/xxx" ]                                         // The ignored tags.
    /// }
    /// </code>
    /// </summary>
    /// <returns>A new JSON object.</returns>
    public JsonObject ToJson()
    {
        return new JsonObject
        {
            ["tags"] = new JsonArray( _tags.Select( t => (JsonNode)ToJson( t ) ).ToArray() ),
            ["invalid"] = new JsonArray( _invalidTags.Select( t => (JsonNode)t ).ToArray() )
        };
    }

    static JsonObject ToJson( TagInfo t ) => new JsonObject
    {
        ["name"] = t.ShortName.ToString(),
        ["commit"] = t.Commit?.Sha,
        ["annotated"] = t.Annotation != null
    };

    public sealed partial class Diff
    {
        /// <summary>
        /// Returns the JSON counterpart of <see cref="ToRenderable"/>, for the <see cref="JsonScreen"/>:
        /// <code>
        /// {
        ///   "localInvalid": [ "..." ],
        ///   "remoteInvalid": [ "..." ],
        ///   "conflicts": [ { "name": "v1.0.0", "localCommit": "sha", "remoteCommit": "sha" } ],
        ///   "localOnly": [ "v1.0.1" ],
        ///   "remoteOnly": [ "v0.9.0" ],
        ///   "differences": [ { "name": "v1.0.0", "diff": [ "AnnotationMessageDiffer" ] } ],
        ///   "common": [ "v0.1.0" ]                  // Only when withRegularTags is true.
        /// }
        /// </code>
        /// </summary>
        /// <param name="withRegularTags">True to list the tags that are the same locally and remotely.</param>
        /// <returns>A new JSON object.</returns>
        public JsonObject ToJson( bool withRegularTags )
        {
            var all = _entries.SelectMany( e => e.Tags ).ToList();
            var result = new JsonObject
            {
                ["localInvalid"] = new JsonArray( _local.InvalidTags.Select( t => (JsonNode)t ).ToArray() ),
                ["remoteInvalid"] = new JsonArray( _remote.InvalidTags.Select( t => (JsonNode)t ).ToArray() ),
                ["conflicts"] = new JsonArray( Conflicts.Select( c => (JsonNode)new JsonObject
                {
                    ["name"] = c.ShortName.ToString(),
                    ["localCommit"] = c.Commit.Sha,
                    ["remoteCommit"] = c.ConflictCommitId
                } ).ToArray() ),
                ["localOnly"] = Names( all.Where( t => t.Diff == TagDiff.LocalOnly ) ),
                ["remoteOnly"] = Names( all.Where( t => t.Diff == TagDiff.RemoteOnly ) ),
                ["differences"] = new JsonArray( all.Where( t => (t.Diff & TagDiff.CommitConflict) == 0 && (t.Diff & TagDiff.DifferMask) != 0 )
                                                    .Select( t => (JsonNode)new JsonObject
                                                    {
                                                        ["name"] = t.ShortName.ToString(),
                                                        ["diff"] = Flags( t.Diff & TagDiff.DifferMask )
                                                    } ).ToArray() )
            };
            if( withRegularTags )
            {
                result["common"] = Names( all.Where( t => t.Diff == TagDiff.None ) );
            }
            return result;

            static JsonArray Names( System.Collections.Generic.IEnumerable<LocalRemoteTag> tags )
            {
                return new JsonArray( tags.Select( t => (JsonNode)t.ShortName.ToString() ).ToArray() );
            }

            static JsonArray Flags( TagDiff diff )
            {
                var a = new JsonArray();
                foreach( var f in System.Enum.GetValues<TagDiff>() )
                {
                    if( BitOperations.IsPow2( (int)f ) && (diff & f) != 0 ) a.Add( f.ToString() );
                }
                return a;
            }
        }
    }
}

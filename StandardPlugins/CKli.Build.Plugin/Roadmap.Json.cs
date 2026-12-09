using CKli.Core;
using System;
using System.Linq;
using System.Text.Json.Nodes;

namespace CKli.Build.Plugin;

public sealed partial class Roadmap
{
    /// <summary>
    /// Returns the JSON counterpart of the roadmap display, for the <see cref="JsonScreen"/>:
    /// <code>
    /// {
    ///   "branch": "stable",
    ///   "ciBuildMode": "CI",              // "CI", "CIForce" ("--ci.0") or "Regular" ("--regular").
    ///   "isPullBuild": false,             // True for "*build" and "*publish".
    ///   "mustPublish": false,
    ///   "dryRun": false,
    ///   "focus": false,
    ///   "publishableStatus": "None",
    ///   "buildCount": 1,
    ///   "solutions": [ ... ]              // See BuildSolution.ToJson(), in build order.
    /// }
    /// </code>
    /// </summary>
    /// <returns>A new JSON object.</returns>
    public JsonObject ToJson()
    {
        return new JsonObject
        {
            ["branch"] = _graph.BranchName.Name,
            ["ciBuildMode"] = _ciBuildMode.ToString(),
            ["isPullBuild"] = _isPullBuild,
            ["mustPublish"] = _mustPublish,
            ["dryRun"] = _dryRun,
            ["focus"] = _focus,
            ["publishableStatus"] = _publishable.ToString(),
            ["buildCount"] = _buildSolutionCount,
            ["solutions"] = new JsonArray( _orderedSolutions.Select( s => (JsonNode)s.ToJson() ).ToArray() )
        };
    }

    /// <summary>
    /// Returns the names of the flags that are set in a [Flags] enum value: an empty array for 0.
    /// </summary>
    internal static JsonArray ToJsonFlags<T>( T value ) where T : struct, Enum
    {
        var result = new JsonArray();
        foreach( var f in Enum.GetValues<T>() )
        {
            var v = Convert.ToUInt64( f );
            if( v != 0 && (Convert.ToUInt64( value ) & v) == v ) result.Add( f.ToString() );
        }
        return result;
    }

    public sealed partial class BuildSolution
    {
        /// <summary>
        /// Returns the JSON counterpart of this solution's roadmap row:
        /// <code>
        /// {
        ///   "repo": "CK-Core",                // The Repo.DisplayPath.
        ///   "rank": 0,
        ///   "isPivot": true,
        ///   "isPivotUpstream": false,
        ///   "currentVersion": "1.0.0",        // The version of the last build.
        ///   "mustBuild": true,
        ///   "buildNumber": 1,                 // 1-based build order, 0 when not built.
        ///   "targetVersion": "1.0.1--ci.1",   // Null when not built.
        ///   "buildReasons": [ "CodeChange" ], // The MustBuildReason flags: empty when not built.
        ///   "updates": { "upstreams": 0, "configuration": 0, "discrepancies": 0 },
        ///   "hasPendingUpdates": false,       // Not built but upstream updates are available.
        ///   "isOutOfFocus": false,
        ///   "testStatus": "WillTest",
        ///   "publishableStatus": "None"
        /// }
        /// </code>
        /// </summary>
        /// <returns>A new JSON object.</returns>
        public JsonObject ToJson()
        {
            var b = BuildInfo;
            return new JsonObject
            {
                ["repo"] = Repo.DisplayPath.Path,
                ["rank"] = _solution.Rank,
                ["isPivot"] = _solution.IsPivot,
                ["isPivotUpstream"] = _solution.IsPivotUpstream,
                ["currentVersion"] = _lastBuild.Version.ToString(),
                ["mustBuild"] = b.MustBuild,
                ["buildNumber"] = _buildNumber,
                ["targetVersion"] = b.MustBuild ? b.TargetVersion.ToString() : null,
                ["buildReasons"] = ToJsonFlags( b.BuildReason ),
                ["updates"] = new JsonObject
                {
                    ["upstreams"] = b.UUpdates?.Count ?? 0,
                    ["configuration"] = b.CUpdates?.Count ?? 0,
                    ["discrepancies"] = b.DUpdates?.Count ?? 0
                },
                ["hasPendingUpdates"] = HasPendingUpdates,
                ["isOutOfFocus"] = _isOutOfFocus,
                ["testStatus"] = _testStatus.ToString(),
                ["publishableStatus"] = _publishable.ToString()
            };
        }
    }
}

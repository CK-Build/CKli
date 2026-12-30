using CK.Core;

namespace CKli.ShallowSolution.Plugin;

/// <summary>
/// Decides the version of a package that the two sides of a merge reference differently: see
/// <see cref="PackageVersionMerge"/>.
/// </summary>
public interface IPackageVersionResolver
{
    /// <summary>
    /// Gets the version that both sides must reference.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <param name="ours">The version referenced by the branch that receives the merge.</param>
    /// <param name="theirs">The version referenced by the merged commit.</param>
    /// <returns>The version to reference.</returns>
    SVersion Resolve( string packageId, SVersion ours, SVersion theirs );

    /// <summary>
    /// Gets whether a package is produced by the World and the version that the branch that receives the merge must
    /// reference.
    /// </summary>
    /// <param name="packageId">The package identifier.</param>
    /// <param name="version">
    /// The version to reference. Null for an external package and when the branch has no usable version of the package.
    /// </param>
    /// <returns>True for a package of the World, false for an external one.</returns>
    bool TryGetWorldVersion( string packageId, out SVersion? version );
}

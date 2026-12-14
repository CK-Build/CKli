using CK.Packaging.Abstractions;
using CKli.Core;

namespace CKli.Build.Plugin;

static class ConfiguratorKeyExtensions
{
    /// <summary>
    /// Gets whether the <see cref="ConfiguratorKey.World"/> designates a World Reference (see
    /// <see cref="ConfiguratorKey.Designates(System.Uri, string?)"/>).
    /// </summary>
    /// <param name="key">This key.</param>
    /// <param name="reference">The World Reference.</param>
    /// <returns>True when the reference is the World of this key.</returns>
    public static bool Designates( this ConfiguratorKey key, WorldReference reference )
    {
        return reference.Url != null && key.Designates( reference.Url, reference.LTSName );
    }
}

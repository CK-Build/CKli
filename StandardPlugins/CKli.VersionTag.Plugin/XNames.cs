using System.Xml.Linq;

namespace CKli.VersionTag.Plugin;

/// <summary>
/// Reusable pre allocated <see cref="System.Xml.Linq.XName"/>.
/// </summary>
public static class XNames
{
    #pragma warning disable 1591 //Missing XML comment for publicly visible type or member
    public static readonly XName InfVersion = XNamespace.None + "InfVersion";
    public static readonly XName SupVersion = XNamespace.None + "SupVersion";
    public static readonly XName AutoFixRemovableTag = XNamespace.None + "AutoFixRemovableTag";
    public static readonly XName RemoveUselessFakeTag = XNamespace.None + "RemoveUselessFakeTag";
    public static readonly XName DeprecationPolicyEnabled = XNamespace.None + "DeprecationPolicyEnabled";
    public static readonly XName DeprecationDays = XNamespace.None + "DeprecationDays";
    public static readonly XName KeepSupersededCI = XNamespace.None + "KeepSupersededCI";
    public static readonly XName KeepLastCICount = XNamespace.None + "KeepLastCICount";
    public static readonly XName KeepLastCIDays = XNamespace.None + "KeepLastCIDays";
    public static readonly XName KeepSupersededPrerelease = XNamespace.None + "KeepSupersededPrerelease";
    public static readonly XName KeepClosedBranchVersions = XNamespace.None + "KeepClosedBranchVersions";
    public static XName Version => CKli.ShallowSolution.Plugin.XNames.Version;
    public static XName Name => CKli.Core.XNames.Name;
}

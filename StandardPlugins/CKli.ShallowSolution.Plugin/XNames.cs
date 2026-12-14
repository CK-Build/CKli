using System;
using System.Collections.Generic;
using System.Text;
using System.Xml.Linq;

namespace CKli.ShallowSolution.Plugin;

public static class XNames
{
#pragma warning disable 1591 //Missing XML comment for publicly visible type or member
    public static readonly XName VersionOverride = XNamespace.None + "VersionOverride";
    public static readonly XName Path = XNamespace.None + "Path";
    public static readonly XName Project = XNamespace.None + "Project";
    public static readonly XName Folder = XNamespace.None + "Folder";
    public static readonly XName Name = XNamespace.None + "Name";
    public static readonly XName ProjectReference = XNamespace.None + "ProjectReference";
    public static readonly XName PropertyGroup = XNamespace.None + "PropertyGroup";
    public static readonly XName IsPackable = XNamespace.None + "IsPackable";
    public static readonly XName IsRoslynComponent = XNamespace.None + "IsRoslynComponent";
    public static readonly XName Remove = XNamespace.None + "Remove";
    public static readonly XName Update = XNamespace.None + "Update";
    public static XName Version => CKli.Core.XNames.Version;
    public static XName PackageVersion => CKli.Core.XNames.PackageVersion;
    public static XName PackageReference => CKli.Core.XNames.PackageReference;
    public static XName Include => CKli.Core.XNames.Include;
}

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;
using Xunit.Abstractions;

namespace DittoHopper.Grasshopper.Tests;

/// <summary>
/// A permanent guard: DittoHopper works offline, sends nothing anywhere and never records who the user is. Reads the
/// shipped assemblies' metadata (no loading, so no Rhino) and fails on any reference to networking, the user's or the
/// machine's name, or starting a process.
/// </summary>
public sealed class PrivacyTests(ITestOutputHelper output)
{
    /// <summary>The assemblies in the Yak package, as built beside these tests.</summary>
    private static readonly string[] Shipped = ["DittoHopper.Core.dll", "DittoHopper.Rhino.dll", "DittoHopper.Grasshopper.gha"];

    private static readonly string[] NetworkAssemblies =
        ["System.Net.Http", "System.Net.Sockets", "System.Net.WebClient", "System.Net.Requests", "System.Net.Mail"];

    /// <summary>Members nobody needs to diff a model: who and where the user is, and launching other programs.</summary>
    private static readonly (string Type, string Member)[] Forbidden =
    [
        ("System.Environment", "get_UserName"), ("System.Environment", "get_MachineName"), ("System.Environment", "get_UserDomainName"),
        ("System.Diagnostics.Process", "Start"),
    ];

    [Fact]
    public void ShippedAssembliesNeverTalkToTheNetwork()
    {
        foreach (var name in Shipped)
        {
            string path = Path.Combine(AppContext.BaseDirectory, name);
            Assert.True(File.Exists(path), $"{name} is not beside the tests.");
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            var md = pe.GetMetadataReader();

            var references = md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToList();
            output.WriteLine($"{name}: {string.Join(", ", references.Order())}");
            // Any System.Net assembly is networking; none is needed, so none is allowed (not even System.Net.Primitives).
            Assert.DoesNotContain(references, r => r.StartsWith("System.Net", StringComparison.Ordinal) || NetworkAssemblies.Contains(r));

            var types = md.TypeReferences.Select(h => md.GetTypeReference(h)).Select(t => $"{md.GetString(t.Namespace)}.{md.GetString(t.Name)}").ToList();
            Assert.DoesNotContain(types, t => t.StartsWith("System.Net.", StringComparison.Ordinal));

            foreach (var h in md.MemberReferences)
            {
                var member = md.GetMemberReference(h);
                string? parent = member.Parent.Kind == HandleKind.TypeReference ? FullName(md, (TypeReferenceHandle)member.Parent) : null;
                if (parent is null) continue;
                string memberName = md.GetString(member.Name);
                Assert.False(parent.StartsWith("System.Net.", StringComparison.Ordinal), $"{name} uses {parent}.{memberName}");
                Assert.DoesNotContain((parent, memberName), Forbidden);
            }
        }
    }

    private static string FullName(MetadataReader md, TypeReferenceHandle h)
    {
        var t = md.GetTypeReference(h);
        string ns = md.GetString(t.Namespace);
        // A nested type's namespace is its declaring type's.
        if (ns.Length == 0 && t.ResolutionScope.Kind == HandleKind.TypeReference) return FullName(md, (TypeReferenceHandle)t.ResolutionScope) + "+" + md.GetString(t.Name);
        return $"{ns}.{md.GetString(t.Name)}";
    }
}

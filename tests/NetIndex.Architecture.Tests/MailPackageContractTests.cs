using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace NetIndex.Architecture.Tests;

/// <summary>
/// What NetIndex.Ingestion.Mail promises about the libraries it stands on: only approved packages, no networking, and
/// nothing that checks a certificate.
/// </summary>
[Trait("Category", "SecurityContract")]
public class MailPackageContractTests
{
    private const string PackageName = "NetIndex.Ingestion.Mail";

    // What an earlier version stood on. MsgReader checks the certificate of a signed message unless told not to, and Windows
    // then connects to an address that the sender chose. OpenMcdf can be made to crawl; the tests use it to write files.
    private static readonly string[] DroppedPackages =
    [
        "MsgReader", "OpenMcdf", "RtfPipe", "UTF.Unknown", "Microsoft.Maui.Graphics", "Microsoft.IO.RecyclableMemoryStream",
        "System.Security.Cryptography.Pkcs", "Microsoft.Bcl.Cryptography", "System.Formats.Asn1", "System.Security.Cryptography.Cng",
        "System.Memory", "System.Numerics.Vectors", "System.Runtime.CompilerServices.Unsafe",
    ];

    private static readonly string[] AllowedAssemblies =
    [
        "Microsoft.Extensions.DependencyInjection.Abstractions", "Microsoft.Extensions.Options", "MimeKit.Core",
        "NetIndex.Core.Abstractions", "System.Collections", "System.Linq", "System.Memory", "System.Runtime",
        "System.Text.Encoding.CodePages", "System.Text.Encoding.Extensions", "System.Threading",
    ];

    [Fact]
    public void ResolvedPackages_AreTheOnesInTheNotices()
    {
        var notices = File.ReadAllLines(Path.Combine(FindRepoRoot(), "THIRD-PARTY-NOTICES.md"));
        var table = string.Join('\n', notices.SkipWhile(line => !line.StartsWith('|')).TakeWhile(line => line.StartsWith('|')));
        var listed = Regex.Matches(table, @"^\| \[([^\]]+)\]\([^)]+\) \| ([^ |]+) \| ([^|]+) \|", RegexOptions.Multiline)
            .Select(m => $"{m.Groups[1].Value} {m.Groups[2].Value}").Order(StringComparer.Ordinal).ToArray();

        // A new or updated package fails here. It needs approval, and a row with its licence, before it can ship.
        Assert.Equal(ResolvedPackages().Order(StringComparer.Ordinal), listed);
    }

    [Fact]
    public void Project_ReferencesCoreAbstractionsOnly()
    {
        var references = XDocument.Load(Path.Combine(ProjectDirectory(), PackageName + ".csproj"))
            .Descendants("ProjectReference").Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value));

        Assert.Equal(["NetIndex.Core.Abstractions"], references);
    }

    [Fact]
    public void Assembly_ReferencesNoNetworkingAndNoCertificates()
    {
        // A list of what is allowed, because more than System.Net.Http and System.Net.Sockets can connect: loading XML from
        // an address does, or starting a program. Before adding a name here, find out what is in it.
        var references = Assembly.Load(PackageName).GetReferencedAssemblies().Select(a => a.Name!);

        Assert.Equal(AllowedAssemblies.Order(StringComparer.Ordinal), references.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DroppedPackages_StayOut()
    {
        var resolved = ResolvedPackages().Select(p => p.Split(' ')[0]).ToArray();
        var referenced = Assembly.Load(PackageName).GetReferencedAssemblies().Select(a => a.Name!)
            .Where(name => name is not ("System.Memory" or "System.Runtime.CompilerServices.Unsafe" or "System.Numerics.Vectors")); // also names inside .NET itself

        Assert.Empty(DroppedPackages.Intersect(resolved.Concat(referenced), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The packages that a user of the mail package gets, from the restore of the project itself.</summary>
    private static HashSet<string> ResolvedPackages()
    {
        using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(ProjectDirectory(), "obj", "project.assets.json")));
        var libraries = Assert.Single(assets.RootElement.GetProperty("targets").EnumerateObject()).Value.EnumerateObject()
            .ToDictionary(l => l.Name.Split('/')[0], l => (Name: l.Name.Replace('/', ' '), l.Value), StringComparer.OrdinalIgnoreCase);

        // Build tools are referenced with PrivateAssets=all and go no further than this repository.
        var framework = Assert.Single(assets.RootElement.GetProperty("project").GetProperty("frameworks").EnumerateObject()).Value;
        var pending = new Stack<string>(framework.GetProperty("dependencies").EnumerateObject()
            .Where(d => !(d.Value.TryGetProperty("suppressParent", out var suppressed) && suppressed.GetString() == "All"))
            .Select(d => d.Name).Append("NetIndex.Core.Abstractions"));
        var found = new HashSet<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (pending.TryPop(out var name))
        {
            if (!seen.Add(name))
            {
                continue;
            }

            var (id, library) = libraries[name];
            if (library.GetProperty("type").GetString() == "package")
            {
                found.Add(id);
            }

            if (library.TryGetProperty("dependencies", out var dependencies))
            {
                foreach (var dependency in dependencies.EnumerateObject())
                {
                    pending.Push(dependency.Name);
                }
            }
        }

        return found;
    }

    private static string ProjectDirectory() => Path.Combine(FindRepoRoot(), "src", "Ingestion", PackageName);

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NetIndex.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Cannot locate repo root (NetIndex.sln not found)");
    }
}

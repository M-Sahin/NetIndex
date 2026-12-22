using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace NetIndex.Architecture.Tests;

/// <summary>
/// What NetIndex.Ingestion.Mail promises about the libraries it stands on: only approved packages, no networking, and
/// MsgReader opened in one place with its certificate check off.
/// </summary>
[Trait("Category", "SecurityContract")]
public class MailPackageContractTests
{
    private const string PackageName = "NetIndex.Ingestion.Mail";

    // Every use of MsgReader. Left to itself it checks the certificate of a signed message, and Windows then connects to
    // an address that the sender chose. Before adding a member here, find out whether it can lead to a connection, to a
    // file (ResolveExternalReference), or to the RTF converter (BodyHtml).
    private static readonly string[] AllowedMsgReaderMembers =
    [
        "Message..ctor", "Message.get_BodyText", "Message.get_Id", "Message.get_SentOn", "Message.get_Subject",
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
    public void Assembly_ReferencesNoNetworking()
    {
        var references = Assembly.Load(PackageName).GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        Assert.Contains("MsgReader", references);
        Assert.DoesNotContain(references, name => name.StartsWith("System.Net", StringComparison.Ordinal));
        Assert.DoesNotContain(references, name => name is "RtfPipe" or "Microsoft.Maui.Graphics" or "System.Security.Cryptography.Pkcs"
            or "System.Security.Cryptography" or "System.Diagnostics.Process");
    }

    [Fact]
    public void MsgReader_IsUsedThroughTheAllowedMembersOnly()
    {
        using var file = new PEReader(File.OpenRead(Assembly.Load(PackageName).Location));

        Assert.Equal(AllowedMsgReaderMembers.Order(StringComparer.Ordinal), MsgReaderMembers(file.GetMetadataReader()).Values.Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MsgReader_IsOpenedInOnePlace_WithTheCertificateCheckOff()
    {
        using var file = new PEReader(File.OpenRead(Assembly.Load(PackageName).Location));
        var metadata = file.GetMetadataReader();
        var constructors = MsgReaderMembers(metadata).Where(m => m.Value == "Message..ctor").Select(m => m.Key).ToArray();
        var constructor = Assert.Single(constructors);

        // A type of our own that derives from the library's could call the constructor with anything.
        Assert.DoesNotContain(metadata.TypeDefinitions.Select(t => metadata.GetTypeDefinition(t).BaseType), t => IsFromMsgReader(metadata, t));

        // Nor may anything else name its types, or look them up: reflection and accessors reach a constructor without a reference to it.
        var typeTokens = metadata.TypeReferences.Where(t => IsFromMsgReader(metadata, t)).Select(t => BitConverter.GetBytes(MetadataTokens.GetToken(t))).ToArray();
        for (var text = MetadataTokens.UserStringHandle(1); !text.IsNil; text = metadata.GetNextHandle(text))
        {
            Assert.DoesNotContain("MsgReader", metadata.GetUserString(text), StringComparison.OrdinalIgnoreCase);
        }

        var naming = metadata.MethodDefinitions.Where(m => metadata.GetMethodDefinition(m).DecodeSignature(new TypeNames(), null) is var s
            && s.ParameterTypes.Append(s.ReturnType).Any(t => t.Contains("MsgReader:", StringComparison.Ordinal)));
        Assert.Equal("Open", metadata.GetString(metadata.GetMethodDefinition(Assert.Single(naming)).Name));

        // Every use of the constructor counts, not only "new": a method that calls, wraps or looks it up.
        var token = BitConverter.GetBytes(MetadataTokens.GetToken(constructor));
        var calls = new List<(string Method, byte[] Before)>();
        foreach (var handle in metadata.MethodDefinitions)
        {
            var method = metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0)
            {
                continue;
            }

            var code = file.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
            Assert.DoesNotContain(typeTokens, t => code.AsSpan().IndexOf(t) >= 0);
            for (var at = code.AsSpan().IndexOf(token); at >= 0;)
            {
                var type = metadata.GetTypeDefinition(method.GetDeclaringType());
                calls.Add(($"{metadata.GetString(type.Name)}.{metadata.GetString(method.Name)}", code[Math.Max(0, at - 5)..at]));
                var next = code.AsSpan(at + 1).IndexOf(token);
                at = next < 0 ? -1 : at + 1 + next;
            }
        }

        var call = Assert.Single(calls);
        Assert.Equal("MsgReaderGateway.Open", call.Method);

        // new Message(message, verifySignature: false, FileAccess.Read, leaveStreamOpen: false)
        byte[] arguments = [(byte)OpCodes.Ldarg_0.Value, (byte)OpCodes.Ldc_I4_0.Value, (byte)OpCodes.Ldc_I4_1.Value, (byte)OpCodes.Ldc_I4_0.Value, (byte)OpCodes.Newobj.Value];
        Assert.Equal(arguments, call.Before);
        var signature = metadata.GetMemberReference(constructor).DecodeMethodSignature(new TypeNames(), null);
        Assert.Equal("Stream, Boolean, FileAccess, Boolean", string.Join(", ", signature.ParameterTypes));
    }

    [Fact]
    public void MsgReader_IsUsedByNoOtherPackage()
    {
        // By what each assembly refers to: a project can use the library without naming its package.
        var assemblies = Directory.EnumerateFiles(AppContext.BaseDirectory, "NetIndex.*.dll")
            .Where(path => !Path.GetFileNameWithoutExtension(path).EndsWith(".Tests", StringComparison.Ordinal))
            .Select(path => Assembly.Load(Path.GetFileNameWithoutExtension(path))).ToArray();
        var users = assemblies.Where(a => a.GetReferencedAssemblies().Any(r => r.Name == "MsgReader")).Select(a => a.GetName().Name);

        // All of them, except the package that only reserves the name and has no assembly.
        var projects = Directory.EnumerateFiles(Path.Combine(FindRepoRoot(), "src"), "*.csproj", SearchOption.AllDirectories);
        Assert.Equal(projects.Select(Path.GetFileNameWithoutExtension).Where(name => name != "NetIndex").Order(StringComparer.Ordinal), assemblies.Select(a => a.GetName().Name).Order(StringComparer.Ordinal));
        Assert.Equal([PackageName], users);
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

    private static Dictionary<MemberReferenceHandle, string> MsgReaderMembers(MetadataReader metadata)
    {
        var members = new Dictionary<MemberReferenceHandle, string>();
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
            {
                continue;
            }

            if (IsFromMsgReader(metadata, member.Parent))
            {
                var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
                members[handle] = $"{metadata.GetString(type.Name)}.{metadata.GetString(member.Name)}";
            }
        }

        return members;
    }

    private static bool IsFromMsgReader(MetadataReader metadata, EntityHandle type)
    {
        while (type.Kind == HandleKind.TypeReference)
        {
            type = metadata.GetTypeReference((TypeReferenceHandle)type).ResolutionScope;
        }

        return type.Kind == HandleKind.AssemblyReference
            && metadata.GetString(metadata.GetAssemblyReference((AssemblyReferenceHandle)type).Name) == "MsgReader";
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

    /// <summary>Names the types of a signature; all this test needs to know about them.</summary>
    private sealed class TypeNames : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => (IsFromMsgReader(reader, handle) ? "MsgReader:" : string.Empty) + reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => "?";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";

        public string GetByReferenceType(string elementType) => elementType + "&";

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPinnedType(string elementType) => elementType;

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments) => genericType;

        public string GetGenericMethodParameter(object? genericContext, int index) => "?";

        public string GetGenericTypeParameter(object? genericContext, int index) => "?";

        public string GetFunctionPointerType(MethodSignature<string> signature) => "?";
    }
}

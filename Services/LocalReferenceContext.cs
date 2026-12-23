using dnlib.DotNet;
using dnlib.DotNet.Writer;

namespace DotNetBundleStudio;

/// <summary>Metadata-only references for a method patch. The source module is
/// referenced using an in-memory friend copy; sibling dependencies are accepted
/// only when they match the requested assembly identity. No code is loaded.</summary>
internal sealed class LocalReferenceContext
{
    internal sealed record Reference(string Name, byte[] Image);
    internal List<Reference> References { get; } = new();
    private readonly Dictionary<string, IAssembly> identities = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> frameworkNames;
    private readonly string[] frameworkPaths;
    private const long ImageLimit = 128L * 1024 * 1024;
    private const long TotalLimit = 384L * 1024 * 1024;

    internal LocalReferenceContext(ModuleDefMD original, string path, string helperName, string? framework, CancellationToken ct, TypeDef declaringType)
    {
        frameworkPaths = CompilationEngine.FrameworkPaths(framework);
        frameworkNames = frameworkPaths.Select(Path.GetFileNameWithoutExtension)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        long total = 0;
        var pending = new Queue<(AssemblyRef Ref, int Depth)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The original assembly is unsigned (validated by MethodEditor). A friend
        // grant on a private metadata copy faithfully exposes assembly-internal
        // types/members to Roslyn. The actual destination never receives this grant.
        var bytes = ReadBounded(path);
        using (var copy = ModuleDefMD.Load(bytes))
        {
            var type = copy.CorLibTypes.GetTypeRef("System.Runtime.CompilerServices", "InternalsVisibleToAttribute");
            var ctor = new MemberRefUser(copy, ".ctor", MethodSig.CreateInstance(copy.CorLibTypes.Void, copy.CorLibTypes.String), type);
            copy.Assembly.CustomAttributes.Add(new CustomAttribute(ctor, [new CAArgument(copy.CorLibTypes.String, new UTF8String(helperName))]));
            // Expose only lexically accessible private/protected nested type identities on
            // the temporary friend reference. No actual member visibility changes.
            for (TypeDef? owner = declaringType; owner != null; owner = owner.DeclaringType)
            {
                var copiedOwner = copy.ResolveToken(owner.MDToken.Raw) as TypeDef
                    ?? throw new InvalidDataException("Missing lexical declaring type.");
                foreach (var nested in copiedOwner.NestedTypes)
                    if (nested.IsNestedPrivate || nested.IsNestedFamilyAndAssembly) nested.Visibility = TypeAttributes.NestedAssembly;
                    else if (nested.IsNestedFamily) nested.Visibility = TypeAttributes.NestedFamORAssem;
            }
            using var stream = new MemoryStream();
            var options = new ModuleWriterOptions(copy);
            options.MetadataOptions.Flags |= MetadataFlags.PreserveRids;
            copy.Write(stream, options);
            Add(original.Assembly, stream.ToArray());
        }
        foreach (var reference in original.GetAssemblyRefs()) pending.Enqueue((reference, 0));

        while (pending.Count != 0)
        {
            ct.ThrowIfCancellationRequested();
            var (reference, depth) = pending.Dequeue();
            if (!visited.Add(reference.FullNameToken)) continue;
            if (visited.Count > 1024 || depth > 16) throw new InvalidDataException("Dependency graph limit exceeded.");
            if (IsFramework(reference)) continue;
            string name = reference.Name.String;
            if (identities.TryGetValue(name, out var existing))
            {
                if (!AssemblyNameComparer.CompareAll.Equals(existing, reference))
                    throw new InvalidDataException("Conflicting dependency identities: " + name);
                continue;
            }
            if (!SafeSimpleName(name)) throw new InvalidDataException("Invalid dependency assembly name.");
            var candidates = new[] { Path.Combine(directory, name + ".dll"), Path.Combine(directory, name + ".exe") }
                .Where(File.Exists).ToArray();
            if (candidates.Length == 0) continue; // Roslyn diagnoses a missing reference if edited code needs it.
            if (candidates.Length != 1) throw new InvalidDataException("Ambiguous sibling dependency: " + name);
            if ((File.GetAttributes(candidates[0]) & System.IO.FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Dependency cannot be a symbolic link: " + name);
            byte[] image = ReadBounded(candidates[0]);
            using var dependency = ModuleDefMD.Load(image);
            if (dependency.Assembly == null || !AssemblyNameComparer.CompareAll.Equals(dependency.Assembly, reference))
                throw new InvalidDataException("Sibling dependency identity mismatch: " + name);
            Add(reference, image);
            foreach (var child in dependency.GetAssemblyRefs()) pending.Enqueue((new AssemblyRefUser(child), depth + 1));
        }

        void Add(IAssembly identity, byte[] image)
        {
            string name = identity.Name.String;
            if (frameworkNames.Contains(name)) throw new InvalidDataException("Local reference conflicts with a framework assembly: " + name);
            if (References.Count >= 64 || image.LongLength > ImageLimit || (total += image.LongLength) > TotalLimit)
                throw new InvalidDataException("Local reference size or count limit exceeded.");
            identities.Add(name, new AssemblyRefUser(identity));
            References.Add(new Reference(name, image));
        }
    }

    // Return a private metadata reader for base-constructor inspection only.
    // The caller owns the reader. Do not resolve through runtime assembly loading.
    internal ModuleDefMD? OpenTypeDefinition(ITypeDefOrRef reference)
    {
        var assembly = reference.DefinitionAssembly;
        if (assembly == null) return null;
        if (Contains(assembly))
        {
            var image = References.Single(r => r.Name.Equals(assembly.Name.String, StringComparison.OrdinalIgnoreCase)).Image;
            var reader = ModuleDefMD.Load(image);
            if (reader.GetTypes().Any(t => t.FullName == reference.FullName)) return reader;
            reader.Dispose();
            return null;
        }
        if (!IsFramework(assembly)) return null;
        var names = new[] { assembly.Name.String, "System.Runtime", "System.Private.CoreLib", "mscorlib", "netstandard" };
        foreach (var candidate in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var path in frameworkPaths.Where(p => Path.GetFileNameWithoutExtension(p).Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            {
                var reader = ModuleDefMD.Load(path);
                if (reader.GetTypes().Any(t => t.FullName == reference.FullName)) return reader;
                reader.Dispose();
            }
        }
        return null;
    }

    internal bool IsFramework(IAssembly assembly) => (frameworkNames.Contains(assembly.Name.String) || assembly.Name.String is "System.Private.CoreLib" or "mscorlib" or "System.Runtime" or "netstandard") &&
        assembly.PublicKeyOrToken.Token.ToString() is "7cec85d7bea7798e" or "b03f5f7f11d50a3a" or "cc7b13ffcd2ddd51" or "b77a5c561934e089" or "31bf3856ad364e35";

    internal bool Contains(IAssembly assembly) =>
        identities.TryGetValue(assembly.Name.String, out var identity) && AssemblyNameComparer.CompareAll.Equals(assembly, identity);

    private static bool SafeSimpleName(string name) =>
        name.Length is > 0 and <= 200 && name != "." && name != ".." &&
        name.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or ' ');

    private static byte[] ReadBounded(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length <= 0 || file.Length > ImageLimit) throw new InvalidDataException("Reference image size limit exceeded.");
        var image = new byte[(int)file.Length];
        file.ReadExactly(image);
        return image;
    }
}

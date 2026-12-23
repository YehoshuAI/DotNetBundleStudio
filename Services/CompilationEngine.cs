using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection.PortableExecutable;

namespace DotNetBundleStudio;

internal static class CompilationEngine
{
    internal sealed record Result(byte[]? Image, object[] Diagnostics, int Total);
    internal static string[] FrameworkPaths(string? targetFramework)
    {
        if (targetFramework != null)
        {
            var directories = ReferenceResolver.FindReferenceDirectories(targetFramework, ReferenceResolver.InstalledRoots());
            if (directories.Length == 0 || !directories.Any(d => File.Exists(Path.Combine(d, "System.Runtime.dll")) || File.Exists(Path.Combine(d, "netstandard.dll")) || File.Exists(Path.Combine(d, "mscorlib.dll"))))
                throw new InvalidDataException("Compatible reference pack unavailable: " + targetFramework);
            return directories.SelectMany(d => Directory.EnumerateFiles(d, "*.dll").OrderBy(p => p, StringComparer.Ordinal)).ToArray();
        }
        var paths = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (string.IsNullOrEmpty(runtime)) throw new InvalidOperationException("Runtime reference directory unavailable.");
        var desktop = paths.FirstOrDefault(p => string.Equals(Path.GetFileName(p), "System.Windows.Forms.dll", StringComparison.OrdinalIgnoreCase));
        desktop = desktop == null ? null : Path.GetDirectoryName(desktop);
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).Where(path =>
            string.Equals(Path.GetDirectoryName(path), runtime, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetDirectoryName(path), desktop, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    internal static Result Compile(string source, string name, string kind, string platform, bool debug, bool unsafeCode, string[] extra, CancellationToken ct, string? targetFramework = null, IReadOnlyList<LocalReferenceContext.Reference>? localReferences = null, Action<CSharpCompilation, SyntaxTree>? validate = null)
    {
        if (source.Length > 500_000) throw new InvalidDataException("Source exceeds 500,000 characters.");
        if (name.Length is < 1 or > 100 || !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z0-9_.-]*\z")) throw new InvalidDataException("Invalid assembly name.");
        var output = kind switch { "dll" => OutputKind.DynamicallyLinkedLibrary, "console" => OutputKind.ConsoleApplication, "windows" => OutputKind.WindowsApplication, _ => throw new InvalidDataException("Invalid output kind.") };
        var architecture = platform switch { "any" => Platform.AnyCpu, "x86" => Platform.X86, "x64" => Platform.X64, "arm64" => Platform.Arm64, _ => throw new InvalidDataException("Invalid platform.") };
        var references = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        long totalBytes = 0;
        void Add(string path, bool explicitReference)
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(path);
            if (info.Length > 128L * 1024 * 1024 || (totalBytes += info.Length) > 512L * 1024 * 1024) throw new InvalidDataException("Reference size limit exceeded.");
            using var stream = info.OpenRead(); using var pe = new PEReader(stream);
            if (!pe.HasMetadata) { if (explicitReference) throw new InvalidDataException("Not a managed reference: " + info.Name); return; }
            var key = Path.GetFileNameWithoutExtension(path);
            if (references.ContainsKey(key)) { if (explicitReference) throw new InvalidDataException("Duplicate reference filename: " + info.Name); return; }
            references.Add(key, MetadataReference.CreateFromFile(path));
        }
        foreach (var path in FrameworkPaths(targetFramework)) Add(path, false);
        if (localReferences != null)
        {
            if (localReferences.Count > 64) throw new InvalidDataException("Too many local assembly references.");
            foreach (var reference in localReferences)
            {
                ct.ThrowIfCancellationRequested();
                if (reference.Image.Length > 128L * 1024 * 1024 || (totalBytes += reference.Image.Length) > 512L * 1024 * 1024)
                    throw new InvalidDataException("Reference size limit exceeded.");
                if (!references.TryAdd(reference.Name, MetadataReference.CreateFromImage(reference.Image)))
                    throw new InvalidDataException("Conflicting local reference: " + reference.Name);
            }
        }
        if (extra.Length > 64) throw new InvalidDataException("At most 64 additional references.");
        foreach (var path in extra) Add(path, true);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp14), cancellationToken: ct);
        var compilation = CSharpCompilation.Create(name, new[] { tree }, references.Values,
            new CSharpCompilationOptions(output, optimizationLevel: debug ? OptimizationLevel.Debug : OptimizationLevel.Release, allowUnsafe: unsafeCode, platform: architecture, deterministic: true));
        validate?.Invoke(compilation, tree);
        using var image = new MemoryStream();
        var emit = compilation.Emit(image, cancellationToken: ct);
        var diagnostics = emit.Diagnostics.Where(d => d.Severity != DiagnosticSeverity.Hidden).ToArray();
        var rows = diagnostics.Take(1000).Select(d => { var pos = d.Location.GetLineSpan().StartLinePosition; return (object)new { id = d.Id, severity = d.Severity.ToString(), message = d.GetMessage(), line = d.Location.IsInSource ? pos.Line + 1 : 0, column = d.Location.IsInSource ? pos.Character + 1 : 0 }; }).ToArray();
        if (!emit.Success) return new(null, rows, diagnostics.Length);
        var bytes = image.ToArray();
        using var check = new PEReader(new MemoryStream(bytes));
        if (!check.HasMetadata || check.PEHeaders.CorHeader is null) throw new InvalidDataException("Compiler output failed PE validation.");
        return new(bytes, rows, diagnostics.Length);
    }
}

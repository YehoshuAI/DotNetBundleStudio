using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Disassembler;
using ICSharpCode.Decompiler.Metadata;

namespace DotNetBundleStudio;

internal sealed class DecompilerService
{
    private readonly DecompilerDocumentCache cache=new();
    internal int CachedDocumentCount => cache.Count;
    internal void Clear() => cache.Clear();
    internal void RemoveAssembly(string id) => cache.RemoveAssembly(id);
    internal string Run(string id, string path, string hash, int token, bool il, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var key=(id,path,hash.ToUpperInvariant(),token,il);
        var (cached,revision)=cache.Lookup(key);
        if(cached!=null)
        {
            // A cache hit never bypasses content verification. The exact
            // token was validated when this fingerprint was first decoded.
            using var guard=File.OpenRead(path);
            if(guard.Length>AssemblySnapshot.MaxModuleBytes)
                throw new InvalidDataException("Assembly exceeds the 128 MiB decompilation limit.");
            if(!string.Equals(Convert.ToHexString(OperationIO.Hash(guard,cancellation)),hash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Assembly changed. Reopen it.");
            cancellation.ThrowIfCancellationRequested();
            return cached;
        }
        // All readers of the selected assembly share one verified byte image.
        // Never reopen the named path after its fingerprint was checked.
        long bytes=0;
        var snapshot=AssemblySnapshot.ReadVerified(path,hash,ref bytes,cancellation);
        using var module=new PEFile(path,new MemoryStream(snapshot,false),PEStreamOptions.Default,MetadataReaderOptions.Default);
        var pe=module.Reader;
        if(!pe.HasMetadata)throw new InvalidDataException("No CLR metadata.");
        var md=module.Metadata;
        int table=token>>24,row=token&0xffffff;
        if(table is not (2 or 4 or 6 or 20 or 23)||row==0||row>md.GetTableRowCount((TableIndex)table))
            throw new InvalidDataException("Invalid member token.");
        cancellation.ThrowIfCancellationRequested();
        string code;
        if (il)
        {
            var output = new PlainTextOutput();
            var disassembler = new ReflectionDisassembler(output, cancellation);
            switch (table)
            {
                case 2: disassembler.DisassembleType(module, MetadataTokens.TypeDefinitionHandle(row)); break;
                case 4: disassembler.DisassembleField(module, MetadataTokens.FieldDefinitionHandle(row)); break;
                case 6: disassembler.DisassembleMethod(module, MetadataTokens.MethodDefinitionHandle(row)); break;
                case 20: disassembler.DisassembleEvent(module, MetadataTokens.EventDefinitionHandle(row)); break;
                case 23: disassembler.DisassembleProperty(module, MetadataTokens.PropertyDefinitionHandle(row)); break;
            }
            code = output.ToString();
            // Machine-readable comments carry exact metadata boundaries into
            // the IL editor without trying to reconstruct nested ILSpy braces.
            if(table==6){
                var method=md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                if(method.RelativeVirtualAddress!=0){
                    var body=pe.GetMethodBody(method.RelativeVirtualAddress);
                    if(body.ExceptionRegions.Length>0&&body.ExceptionRegions.Length<=IlTypedStack.MaxHandlers){
                        int size=body.GetILBytes()?.Length??0;
                        string Label(int offset)=>offset==size?"@end":"IL_"+offset.ToString("x4");
                        var directives=new List<string>();
                        foreach(var region in body.ExceptionRegions){
                            cancellation.ThrowIfCancellationRequested();
                            string? header=region.Kind switch{
                                ExceptionRegionKind.Catch=>"catch 0x"+MetadataTokens.GetToken(region.CatchType).ToString("X8"),
                                ExceptionRegionKind.Finally=>"finally",
                                ExceptionRegionKind.Fault=>"fault",
                                ExceptionRegionKind.Filter=>"filter",
                                _=>null};
                            if(header==null){directives.Clear();break;}
                            directives.Add("// .eh "+header+" try "+Label(region.TryOffset)+" to "+Label(region.TryOffset+region.TryLength)+
                                (region.Kind==ExceptionRegionKind.Filter?" filter "+Label(region.FilterOffset):"")+" handler "+Label(region.HandlerOffset)+" "+Label(region.HandlerOffset+region.HandlerLength));
                        }
                        if(directives.Count>0)code+="\n"+string.Join("\n",directives);
                    }
                }
            }
        }
        else
        {
            var settings = new DecompilerSettings();
            var resolver = new UniversalAssemblyResolver(path, true, module.DetectTargetFrameworkId());
            resolver.AddSearchDirectory(Path.GetDirectoryName(path)!);
            foreach (var directory in ReferenceResolver.FindReferenceDirectories(module.DetectTargetFrameworkId(), ReferenceResolver.InstalledRoots()))
                resolver.AddSearchDirectory(directory);
            // Runtime fallback is limited to the running framework version.
            if (md.AssemblyReferences.Select(md.GetAssemblyReference).Any(r => md.GetString(r.Name) == "System.Private.CoreLib" && r.Version.Major == Environment.Version.Major && r.Version.Minor == Environment.Version.Minor))
                resolver.AddSearchDirectory(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            var decompiler = new CSharpDecompiler(module, resolver, settings) { CancellationToken = cancellation };
            code = decompiler.DecompileAsString(MetadataTokens.EntityHandle(token));
            if (table == 6)
            {
                var methodDefinition = md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row));
                var methodName = md.GetString(methodDefinition.Name);
                // The existing decompiler omits GenericParam.AllowByRefLike
                // (0x20). Restore it on ordinary declarations, not overrides
                // or explicit implementations whose constraints are inherited.
                bool inheritsConstraints = (methodDefinition.Attributes & System.Reflection.MethodAttributes.Virtual) != 0 &&
                    (methodDefinition.Attributes & System.Reflection.MethodAttributes.NewSlot) == 0;
                if (!inheritsConstraints && !methodName.Contains('.') && code.Length <= 500_000)
                {
                    var antiConstraints = methodDefinition.GetGenericParameters().Select(md.GetGenericParameter)
                        .Where(g => ((int)g.Attributes & 0x20) != 0).Select(g => md.GetString(g.Name)).ToArray();
                    code = ModernGenericSource.Normalize(code, antiConstraints);
                }
                using var metadata=AssemblySnapshot.Load(snapshot);
                if(metadata.ResolveToken((uint)token) is dnlib.DotNet.MethodDef method)
                {
                    code=ModernParameterSource.Normalize(code,method);
                    if(methodName.StartsWith("get_",StringComparison.Ordinal)||methodName.StartsWith("set_",StringComparison.Ordinal)||
                        methodName.StartsWith("add_",StringComparison.Ordinal)||methodName.StartsWith("remove_",StringComparison.Ordinal))
                        code=AccessorSource.Normalize(code,method);
                }
            }
        }
        cancellation.ThrowIfCancellationRequested();
        if (code.Length > 500_000) throw new InvalidDataException("Generated code exceeds the 500,000 character display limit. Select a smaller member.");
        cache.Store(key,code,revision);
        return code;
    }
}


// Cache invalidation can run on the UI thread while decompilation is in flight.
// The revision prevents a completed worker from resurrecting evicted documents.
internal sealed class DecompilerDocumentCache
{
    internal const int MaxDocuments=8;
    internal const int MaxCharacters=2_000_000;
    private readonly object gate=new();
    private long revision;
    private int characters;
    private readonly Dictionary<(string Id,string Path,string Hash,int Token,bool Il),(string Code,LinkedListNode<(string Id,string Path,string Hash,int Token,bool Il)> Node)> documents=new();
    private readonly LinkedList<(string Id,string Path,string Hash,int Token,bool Il)> recency=new();
    internal int Count { get { lock(gate)return documents.Count; } }
    internal int Characters { get { lock(gate)return characters; } }
    internal (string? Code,long Revision) Lookup((string Id,string Path,string Hash,int Token,bool Il) key)
    {
        lock(gate)
        {
            if(!documents.TryGetValue(key,out var entry))return(null,revision);
            recency.Remove(entry.Node);recency.AddLast(entry.Node);
            return(entry.Code,revision);
        }
    }
    private void Remove((string Id,string Path,string Hash,int Token,bool Il) key)
    {
        if(!documents.Remove(key,out var entry))return;
        recency.Remove(entry.Node);characters-=entry.Code.Length;
    }
    internal void Store((string Id,string Path,string Hash,int Token,bool Il) key,string code,long observedRevision)
    {
        lock(gate)
        {
            if(observedRevision!=revision||code.Length>MaxCharacters)return;
            Remove(key);
            while(documents.Count>=MaxDocuments||characters>MaxCharacters-code.Length)
                Remove(recency.First!.Value);
            documents[key]=(code,recency.AddLast(key));characters+=code.Length;
        }
    }
    internal void RemoveAssembly(string id)
    {
        lock(gate)
        {
            revision++;
            foreach(var key in documents.Keys.Where(k=>k.Id==id).ToArray())Remove(key);
        }
    }
    internal void Clear()
    {
        lock(gate){revision++;documents.Clear();recency.Clear();characters=0;}
    }
}

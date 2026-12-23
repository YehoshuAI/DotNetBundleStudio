using dnlib.DotNet;

namespace DotNetBundleStudio;

// Read-only exact-identity resolver for existing external MemberRef operands.
// No runtime loading, importing, probing arbitrary paths or type forwarding.
internal sealed class IlExternalCalls : IDisposable
{
    private sealed record Dependency(ModuleDefMD Module,string Path,string Hash,bool Framework);
    private readonly Dictionary<string,Dependency> loaded=new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(MemberRef,bool,bool),IlTypedStack.Value?> checkedCalls=new();
    private readonly Dictionary<TypeRef,TypeDef> resolvedTypes=new();
    private readonly Dictionary<(TypeDef,TypeDef),bool> ancestry=new();
    private readonly string directory;
    private readonly ModuleDefMD original;
    private readonly CancellationToken ct;
    private string[]? frameworkPaths;
    private long bytes;
    private int comparisons;
    internal IlExternalCalls(ModuleDefMD original,string path,CancellationToken ct)
    {
        this.original=original;this.ct=ct;directory=Path.GetDirectoryName(Path.GetFullPath(path))!;
    }
    private static InvalidDataException Error(string detail)=>new("External IL call: "+detail+".");
    private static bool FrameworkToken(IAssembly a)=>a.PublicKeyOrToken.Token.ToString() is
        "7cec85d7bea7798e" or "b03f5f7f11d50a3a" or "cc7b13ffcd2ddd51" or "b77a5c561934e089" or "31bf3856ad364e35";
    private static bool Same(IAssembly a,IAssembly b)=>AssemblyNameComparer.CompareAll.Equals(a,b);
    private void Tick()
    {
        ct.ThrowIfCancellationRequested();
        if(++comparisons>1000000)throw Error("metadata lookup comparison limit exceeded");
    }
    private Dependency Open(AssemblyRef identity)
    {
        if(identity.IsRetargetable||!identity.IsContentTypeDefault)throw Error("unsupported assembly reference identity");
        if(loaded.TryGetValue(identity.FullNameToken,out var prior))return prior;
        string name=identity.Name.String;
        if(name.Length is <1 or >200||name is "." or ".."||!name.All(c=>char.IsLetterOrDigit(c)||c is '.' or '_' or '-' or ' '))
            throw Error("invalid assembly reference name");
        if(loaded.Count>=32)throw Error("dependency count limit exceeded");
        var local=new[]{Path.Combine(directory,name+".dll"),Path.Combine(directory,name+".exe")}.Where(File.Exists).ToArray();
        if(local.Length>1)throw Error("ambiguous sibling dependency "+name);
        bool framework=false;
        string path;
        if(local.Length==1){
            path=local[0];
            if((File.GetAttributes(path)&System.IO.FileAttributes.ReparsePoint)!=0)throw Error("symbolic-link dependency "+name);
        }else{
            if(!FrameworkToken(identity))throw Error("missing exact sibling dependency "+name);
            if(frameworkPaths==null){
                var attribute=original.Assembly.CustomAttributes.Find("System.Runtime.Versioning.TargetFrameworkAttribute");
                string? tfm=attribute==null?null:attribute.ConstructorArguments.Count==1?attribute.ConstructorArguments[0].Value?.ToString():null;
                if(attribute!=null&&string.IsNullOrWhiteSpace(tfm))throw Error("invalid declared target framework");
                frameworkPaths=CompilationEngine.FrameworkPaths(tfm);
            }
            var candidates=frameworkPaths.Where(p=>Path.GetFileNameWithoutExtension(p).Equals(name,StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if(candidates.Length!=1)throw Error("missing or ambiguous installed framework definition "+name);
            path=candidates[0];framework=true;
        }
        using var stream=File.OpenRead(path);
        long length=stream.Length;
        if(length<=0||length>AssemblySnapshot.MaxModuleBytes||bytes>AssemblySnapshot.MaxTotalBytes-length)
            throw Error("dependency metadata size limit exceeded");
        bytes+=length;
        var image=new byte[(int)length];int read=0;
        while(read<image.Length){
            ct.ThrowIfCancellationRequested();
            int n=stream.Read(image,read,Math.Min(128*1024,image.Length-read));if(n==0)throw Error("dependency changed while reading");
            read+=n;
        }
        if(stream.ReadByte()!=-1)throw Error("dependency changed while reading");
        using var snapshot=new MemoryStream(image,false);
        string hash=Convert.ToHexString(OperationIO.Hash(snapshot,ct));
        var options=new ModuleCreationOptions(new ModuleContext(NullResolver.Instance,NullResolver.Instance)){TryToLoadPdbFromDisk=false};
        var module=ModuleDefMD.Load(image,options);
        try{
            if(module.Assembly==null||!module.Assembly.IsContentTypeDefault||!Same(identity,module.Assembly))
                throw Error("dependency identity mismatch for "+name);
            var result=new Dependency(module,path,hash,framework);
            loaded.Add(identity.FullNameToken,result);return result;
        }catch{module.Dispose();throw;}
    }

    private static bool PublicReference(TypeDef t)=>t.IsPublic&&!t.IsNested&&!t.IsValueType&&!t.HasGenericParameters;

    // Canonical external definitions come from a single exact dependency snapshot.
    // A reference with a nested, module or forwarded scope is never guessed.
    internal TypeDef ResolveReference(TypeRef reference)
    {
        ct.ThrowIfCancellationRequested();
        if(resolvedTypes.TryGetValue(reference,out var cached))return cached;
        if(reference.ResolutionScope is not AssemblyRef assembly||Same(original.Assembly,assembly))
            throw Error("type reference requires a direct external assembly scope");
        var dep=Open(assembly);
        TypeDef? definition=null;
        foreach(var type in dep.Module.Types){
            Tick();
            if(type.Namespace!=reference.Namespace||type.Name!=reference.Name)continue;
            if(definition!=null)throw Error("ambiguous external declaring type");
            definition=type;
        }
        if(definition==null||!PublicReference(definition))throw Error("external reference type is unavailable, inaccessible or unsupported");
        resolvedTypes.Add(reference,definition);
        return definition;
    }

    // A base chain is followed only as far as needed; cycles and unsupported
    // scopes are rejected rather than assuming assignability from names.
    internal bool IsAssignable(TypeDef actual,TypeDef expected)
    {
        if(actual==expected)return true;
        if(ancestry.TryGetValue((actual,expected),out var cached))return cached;
        if(expected.IsInterface){
            var active=new HashSet<TypeDef>();var done=new HashSet<TypeDef>();
            bool Search(TypeDef node,int depth){
                Tick();
                if(node==expected)return true;
                if(depth>=64||active.Contains(node))throw Error("interface hierarchy depth or cycle limit exceeded");
                if(done.Contains(node))return false;
                active.Add(node);
                try{
                    foreach(var edge in node.Interfaces){
                        Tick();
                        // Generic interface instantiations are unsupported; never infer
                        // their inherited interfaces without a verified substitution.
                        if(edge.Interface is TypeSpec)continue;
                        var next=ResolveEdge(node,edge.Interface);
                        if(next==null||!next.IsInterface)throw Error("invalid interface inheritance edge");
                        if(Search(next,depth+1))return true;
                    }
                    if(!node.IsInterface&&node.BaseType is { } parent&&!IsCoreObject(node,parent)){
                        var next=ResolveEdge(node,parent);
                        if(next==null||next.IsInterface)throw Error("unsupported base class in interface hierarchy");
                        if(Search(next,depth+1))return true;
                    }
                    done.Add(node);return false;
                }finally{active.Remove(node);}
            }
            bool matches=Search(actual,0);ancestry[(actual,expected)]=matches;return matches;
        }
        if(actual.IsInterface)return false;
        var seen=new HashSet<TypeDef>();TypeDef? current=actual;bool found=false;
        for(int depth=0;current!=null;depth++){
            Tick();
            if(depth>=64||!seen.Add(current))throw Error("class hierarchy depth or cycle limit exceeded");
            if(current==expected){found=true;break;}
            var parent=current.BaseType;
            if(parent==null)break;
            if(IsCoreObject(current,parent))break;
            var next=ResolveEdge(current,parent);
            if(next==null||next.IsInterface)throw Error("unsupported base class definition");
            current=next;
        }
        ancestry[(actual,expected)]=found;return found;
    }

    private static bool IsCoreObject(TypeDef owner,ITypeDefOrRef parent)=>
        parent.FullName=="System.Object"&&parent.DefinitionAssembly is { } core&&
        FrameworkToken(core)&&Same(core,owner.Module.CorLibTypes.AssemblyRef);
    private TypeDef? ResolveEdge(TypeDef owner,ITypeDefOrRef? edge)=>edge switch{
        TypeDef td when td.Module==owner.Module&&IlTypedStack.PlainReference(td,owner.Module)=>td,
        TypeRef tr=>ResolveReference(tr),
        _=>null};
    internal bool IsExceptionClass(TypeDef type,ModuleDef caller)
    {
        var seen=new HashSet<TypeDef>();
        for(TypeDef? current=type;current!=null;current=ResolveEdge(current,current.BaseType)){
            Tick();
            if(seen.Count>=64||!seen.Add(current)||current.IsInterface||current.IsValueType)return false;
            if(current.FullName=="System.Exception"&&current.Module.Assembly is { } assembly&&
                FrameworkToken(assembly)&&Same(assembly,caller.CorLibTypes.AssemblyRef))return true;
            if(current.BaseType==null||IsCoreObject(current,current.BaseType))return false;
        }
        return false;
    }

    internal IlTypedStack.Value ReferenceValue(TypeRef reference,ModuleDef module)
    {
        var definition=ResolveReference(reference);
        bool intrinsic=reference.ResolutionScope is AssemblyRef assembly&&
            module.CorLibTypes.AssemblyRef is { } core&&Same(core,assembly)&&FrameworkToken(assembly);
        return intrinsic&&reference.FullName=="System.String"?new(IlTypedStack.Kind.String):
            intrinsic&&reference.FullName=="System.Object"?new(IlTypedStack.Kind.Object):
            new(IlTypedStack.Kind.Class,definition);
    }

    // Primitive boxing requires an existing direct core-library TypeRef.
    // A lookalike type or a forwarded/foreign definition is not a primitive.
    private readonly HashSet<TypeRef> verifiedPrimitives=new();
    internal void VerifyPrimitive(TypeRef reference,ModuleDef module)
    {
        if(reference.Module!=module||reference.ResolutionScope is not AssemblyRef assembly||
            module.CorLibTypes.AssemblyRef is not { } core||!Same(core,assembly)||!FrameworkToken(assembly))
            throw Error("boxing requires an existing exact core-library primitive TypeRef");
        if(verifiedPrimitives.Contains(reference))return;
        var dep=Open(assembly);TypeDef? found=null;
        foreach(var candidate in dep.Module.Types){
            Tick();
            if(candidate.FullName!=reference.FullName)continue;
            if(found!=null)throw Error("ambiguous primitive definition");
            found=candidate;
        }
        if(found==null||!found.IsPublic||!found.IsValueType||found.IsEnum||found.HasGenericParameters||found.IsNested)
            throw Error("primitive definition is unavailable or unsupported");
        verifiedPrimitives.Add(reference);
    }

    private static IAssembly? Scope(ITypeDefOrRef type)=>type switch{
        TypeDef td when !td.IsNested=>td.Module.Assembly,
        TypeRef tr when tr.ResolutionScope is AssemblyRef ar&&!ar.IsRetargetable&&ar.IsContentTypeDefault=>ar,
        _=>null};
    private static bool ExactStorage(TypeSig a,TypeSig b)
    {
        if(a.ElementType!=b.ElementType)return false;
        if(a.ElementType==ElementType.SZArray)return a is SZArraySig aa&&b is SZArraySig ba&&
            aa.Next.ElementType!=ElementType.SZArray&&ba.Next.ElementType!=ElementType.SZArray&&ExactStorage(aa.Next,ba.Next);
        if(a.ElementType!=ElementType.Class)return true;
        if(a is not ClassSig ac||b is not ClassSig bc)return false;
        var x=ac.TypeDefOrRef;var y=bc.TypeDefOrRef;
        return x.Namespace==y.Namespace&&x.Name==y.Name&&Scope(x) is { } sa&&Scope(y) is { } sb&&Same(sa,sb);
    }
    private static bool Signature(MethodSig a,MethodSig b)=>a.CallingConvention==b.CallingConvention&&
        a.GenParamCount==0&&b.GenParamCount==0&&a.ParamsAfterSentinel?.Count is not >0&&b.ParamsAfterSentinel?.Count is not >0&&
        ExactStorage(a.RetType,b.RetType)&&a.Params.Count==b.Params.Count&&
        a.Params.Zip(b.Params).All(p=>ExactStorage(p.First,p.Second));

    private bool Supported(TypeSig sig,ModuleDef owner,bool allowVoid=false)
    {
        if(sig.ElementType==ElementType.Void)return allowVoid;
        if(sig is SZArraySig array)return IlTypedStack.Type(sig,owner,this)!=null&&Supported(array.Next,owner);
        if(sig is ClassSig cs&&cs.TypeDefOrRef is TypeDef td&&owner!=original&&loaded.Values.Any(d=>d.Module==owner))
            return td.Module==owner&&PublicReference(td);
        return IlTypedStack.Type(sig,owner,this)!=null;
    }

    internal IlTypedStack.Value? Validate(MethodDef caller,MemberRef member,bool virtualCall,bool construct=false)
    {
        ct.ThrowIfCancellationRequested();
        if(checkedCalls.TryGetValue((member,virtualCall,construct),out var existing))return existing;
        if(!member.IsMethodRef||member.Module!=caller.Module||member.Class is not TypeRef owner||
            owner.ResolutionScope is not AssemblyRef assembly||owner.Module!=caller.Module||
            caller.Module.Assembly is { } local&&Same(local,assembly))
            throw Error("expected a direct existing external method reference");
        var sig=member.MethodSig;
        if(sig==null||sig.CallingConvention is not (CallingConvention.Default or CallingConvention.HasThis)||
            sig.GenParamCount!=0||sig.ParamsAfterSentinel?.Count>0||sig.Params.Count>256||
            !Supported(sig.RetType,caller.Module,true)||sig.Params.Any(p=>!Supported(p,caller.Module))||virtualCall&&!sig.HasThis||
            (construct?member.Name.String!=".ctor"||!sig.HasThis||sig.RetType.ElementType!=ElementType.Void||virtualCall:
            member.Name.String is ".ctor" or ".cctor"))throw Error("unsupported referenced method signature or opcode");
        var dep=Open(assembly);
        var definition=ResolveReference(owner);
        if(construct&&!IlTypedStack.ConstructibleClass(definition,dep.Module))throw Error("constructor requires a concrete non-generic reference class");
        if(definition.IsInterface&&(!virtualCall||!sig.HasThis))throw Error("interface methods require instance callvirt");
        IlTypedStack.Value? receiver=null;
        if(sig.HasThis){
            var core=caller.Module.CorLibTypes.AssemblyRef;
            bool intrinsic=core!=null&&Same(core,assembly)&&FrameworkToken(assembly);
            receiver=intrinsic&&owner.FullName=="System.String"?new(IlTypedStack.Kind.String):
                intrinsic&&owner.FullName=="System.Object"?new(IlTypedStack.Kind.Object):
                new(IlTypedStack.Kind.Class,definition);
        }
        MethodDef? exact=null;
        foreach(var candidate in definition.Methods){
            Tick();
            if(candidate.Name!=member.Name||candidate.MethodSig is not { } candidateSig||!Signature(sig,candidateSig))continue;
            if(exact!=null)throw Error("ambiguous external method definition");
            exact=candidate;
        }
        if(exact==null||!exact.IsPublic||(construct?!exact.IsInstanceConstructor||exact.IsVirtual||exact.IsAbstract:exact.IsConstructor)||exact.HasGenericParameters||exact.IsStatic==sig.HasThis||
            exact.IsPinvokeImpl||!exact.IsManaged||(!exact.IsIL&&!exact.IsRuntime)||
            (!dep.Framework&&(exact.IsInternalCall||!exact.IsIL||(!exact.HasBody&&!exact.IsAbstract)))||
            exact.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")||
            (exact.IsAbstract||definition.IsInterface)&&(!virtualCall||!exact.IsVirtual)||
            !Supported(exact.MethodSig.RetType,dep.Module,true)||exact.MethodSig.Params.Any(p=>!Supported(p,dep.Module)))
            throw Error("external method definition is unavailable, inaccessible or unsupported");
        // Framework metadata may contain intrinsic runtime implementations;
        // never treat an arbitrary sibling as a trusted runtime implementation.

        checkedCalls.Add((member,virtualCall,construct),receiver);
        return receiver;
    }
    internal void EnsureUnchanged()
    {
        foreach(var dep in loaded.Values){
            ct.ThrowIfCancellationRequested();using var stream=File.OpenRead(dep.Path);
            if(stream.Length>AssemblySnapshot.MaxModuleBytes||
                !string.Equals(Convert.ToHexString(OperationIO.Hash(stream,ct)),dep.Hash,StringComparison.Ordinal))
                throw Error("dependency changed during validation");
        }
    }
    public void Dispose(){foreach(var dep in loaded.Values)dep.Module.Dispose();loaded.Clear();}
}

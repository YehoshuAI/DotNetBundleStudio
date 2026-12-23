using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace DotNetBundleStudio;

// Static references within explicitly supplied, fingerprinted modules. No filesystem resolution.
internal static class MethodAnalysis
{
    internal const int MaxResults = 500;
    internal sealed class CandidateBudget(int limit = 5_000_000)
    {
        private int comparisons;
        internal void Check()
        {
            if (++comparisons > limit) throw new InvalidDataException("Method resolution comparison limit exceeded. Narrow the open assembly scope.");
        }
    }
    internal sealed record Source(string id, string path, string fingerprint);
    internal sealed record Reference(int token, string name, string signature, string opcode, int offset,
        string? assemblyId, string assembly, string? access = null);
    internal sealed record Result(string target, Reference[] incoming, Reference[] outgoing,
        int incomingTotal, int outgoingTotal, int methodsScanned, int unresolvedLocalReferences,
        int modulesScanned, int ambiguousReferences);
    private sealed record Loaded(Source Source, ModuleDefMD Module, Dictionary<string, List<TypeDef>> Types);
    private enum Resolution { Unknown, Exact, Unresolved, Ambiguous }
    private readonly record struct Match(MethodDef? Method, Resolution Status);
    private readonly record struct FieldMatch(FieldDef? Field, Resolution Status);
    private readonly record struct TypeMatch(TypeDef? Type, Resolution Status);

    internal static Result Analyze(string path, string fingerprint, int token, CancellationToken ct) =>
        Analyze([new Source("local", path, fingerprint)], "local", token, ct);

    internal static Result Analyze(IReadOnlyList<Source> sources, string selectedId, int token, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (sources.Count is < 1 or > 8 || sources.Select(s=>s.id).Distinct(StringComparer.Ordinal).Count()!=sources.Count ||
            !sources.Any(s=>s.id==selectedId)) throw new InvalidDataException("Invalid open assembly selection.");
        var loaded = new List<Loaded>();
        long totalBytes = 0;
        int typeCount = 0;
        try
        {
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                var module=AssemblySnapshot.Open(source.path,source.fingerprint,ref totalBytes,ct);
                var entry = new Loaded(source,module,new(StringComparer.Ordinal));
                loaded.Add(entry);
                foreach(var type in module.GetTypes())
                {
                    ct.ThrowIfCancellationRequested();
                    if(++typeCount>100000)throw new InvalidDataException("Type analysis limit exceeded.");
                    var key=TypeKey(type,out _);
                    if(key==null)continue;
                    if(!entry.Types.TryGetValue(key,out var list))entry.Types[key]=list=[];
                    list.Add(type);
                }
            }
            var selected=loaded.Single(x=>x.Source.id==selectedId).Module;
            if ((uint)token >> 24 is not (2 or 4 or 6 or 20 or 23) || (token&0xffffff)==0)
                throw new InvalidDataException("Select a valid type, method, field, property or event definition.");
            var definition=selected.ResolveToken((uint)token);
            if(definition==null||definition.MDToken.ToInt32()!=token)
                throw new InvalidDataException("Member definition not found.");
            if(definition is TypeDef typeTarget)return AnalyzeType(loaded,typeTarget,ct);
            var target=definition as MethodDef;
            var field=definition as FieldDef;
            var accessors=new Dictionary<MethodDef,string>();
            void AddAccessor(MethodDef? accessor,string role)
            {
                if(accessor!=null)accessors.TryAdd(accessor,role);
            }
            string targetName;
            switch(definition)
            {
                case MethodDef m: targetName=m.FullName;break;
                case FieldDef f: targetName=f.FullName;break;
                case PropertyDef p:
                    targetName=p.FullName;
                    foreach(var m in p.GetMethods)AddAccessor(m,"get");
                    foreach(var m in p.SetMethods)AddAccessor(m,"set");
                    foreach(var m in p.OtherMethods)AddAccessor(m,"other accessor");
                    break;
                case EventDef e:
                    targetName=e.FullName;
                    AddAccessor(e.AddMethod,"add");AddAccessor(e.RemoveMethod,"remove");AddAccessor(e.InvokeMethod,"raise");
                    foreach(var m in e.OtherMethods)AddAccessor(m,"other accessor");
                    break;
                default:throw new InvalidDataException("Unsupported member definition.");
            }
            var byModule=loaded.ToDictionary(x=>(ModuleDef)x.Module);
            var incoming = new List<Reference>();
            var outgoing = new List<Reference>();
            var cache=new Dictionary<MemberRef,Match>();
            var fieldCache=new Dictionary<MemberRef,FieldMatch>();
            int inCount=0,outCount=0,scanned=0,unresolved=0,ambiguous=0;
            long instructions=0;
            var resolutionBudget=new CandidateBudget();
            Reference Describe(IMethod operand,MethodDef? definition,Instruction i,string? access=null)
            {
                Loaded? owner=definition==null?null:byModule[definition.Module];
                string assembly=owner==null
                    ? operand.DeclaringType?.DefinitionAssembly?.FullNameToken ?? "Unresolved module"
                    : owner.Module.Assembly?.FullNameToken ?? owner.Module.Name.String;
                return new(definition?.MDToken.ToInt32()??0,MemberSignatures.Limit(operand.Name.String),
                    MemberSignatures.Limit(operand.FullName),i.OpCode.Name,(int)i.Offset,owner?.Source.id,MemberSignatures.Limit(assembly),access);
            }
            foreach(var item in loaded)
            foreach(var type in item.Module.GetTypes())
            foreach(var method in type.Methods)
            {
                ct.ThrowIfCancellationRequested();
                if(++scanned>100000)throw new InvalidDataException("Method analysis limit exceeded.");
                if(!method.HasBody)continue;
                foreach(var i in method.Body.Instructions)
                {
                    if(++instructions>5000000)throw new InvalidDataException("IL analysis limit exceeded.");
                    if((instructions&1023)==0)ct.ThrowIfCancellationRequested();
                    if(field!=null)
                    {
                        if(i.Operand is not IField fieldOperand || i.Operand is MemberRef fieldRef&&!fieldRef.IsFieldRef)continue;
                        string? access=i.OpCode.Code switch
                        {
                            Code.Ldfld or Code.Ldsfld=>"read",
                            Code.Stfld or Code.Stsfld=>"write",
                            Code.Ldflda or Code.Ldsflda=>"address",
                            Code.Ldtoken=>"token",
                            _=>null
                        };
                        if(access==null)continue;
                        var fieldMatch=ResolveField(fieldOperand,item,loaded,fieldCache,resolutionBudget,ct);
                        if(fieldMatch.Status==Resolution.Unresolved)unresolved++;
                        if(fieldMatch.Status==Resolution.Ambiguous)ambiguous++;
                        if(fieldMatch.Field==field)
                        {
                            inCount++;
                            if(incoming.Count<MaxResults)incoming.Add(Describe(method,method,i,access));
                        }
                        continue;
                    }
                    if(i.Operand is not IMethod operand || i.OpCode.Code is not
                        (Code.Call or Code.Callvirt or Code.Newobj or Code.Jmp or Code.Ldftn or Code.Ldvirtftn or Code.Ldtoken))continue;
                    if(operand is MemberRef mr&&!mr.IsMethodRef)continue;
                    var match=Resolve(operand,item,loaded,cache,resolutionBudget,ct);
                    if(match.Status==Resolution.Unresolved)unresolved++;
                    if(match.Status==Resolution.Ambiguous)ambiguous++;
                    string? role=null;
                    if(match.Method!=null&&(match.Method==target||accessors.TryGetValue(match.Method,out role)))
                    {
                        inCount++;
                        if(incoming.Count<MaxResults)incoming.Add(Describe(method,method,i,role));
                    }
                    if(target!=null&&method==target)
                    {
                        outCount++;
                        if(outgoing.Count<MaxResults)outgoing.Add(Describe(operand,match.Method,i));
                    }
                }
            }
            ct.ThrowIfCancellationRequested();
            return new(MemberSignatures.Limit(targetName),incoming.ToArray(),outgoing.ToArray(),
                inCount,outCount,scanned,unresolved,loaded.Count,ambiguous);
        }
        finally { foreach(var item in loaded)item.Module.Dispose(); }
    }

    // Type analysis reports resolved hierarchy, signature uses and IL operands.
    // A negative offset denotes a metadata relationship, not an IL location.
    private static Result AnalyzeType(List<Loaded> loaded,TypeDef target,CancellationToken ct)
    {
        var byModule=loaded.ToDictionary(x=>(ModuleDef)x.Module);
        var incoming=new List<Reference>();var outgoing=new List<Reference>();
        var cache=new Dictionary<ITypeDefOrRef,TypeMatch>();
        int inCount=0,outCount=0,scanned=0,unresolved=0,ambiguous=0;
        long instructions=0,edges=0,signatureNodes=0;
        var parents=new Dictionary<TypeDef,HashSet<TypeDef>>();
        var children=new Dictionary<TypeDef,HashSet<TypeDef>>();
        string Assembly(Loaded owner)=>MemberSignatures.Limit(owner.Module.Assembly?.FullNameToken??owner.Module.Name.String);
        TypeMatch MatchType(ITypeDefOrRef operand,Loaded origin)
        {
            if(!cache.TryGetValue(operand,out var match))
            {
                match=ResolveType(operand,origin,loaded);
                if(cache.Count<250000)cache.Add(operand,match);
            }
            if(match.Status==Resolution.Unresolved)unresolved++;
            if(match.Status==Resolution.Ambiguous)ambiguous++;
            return match;
        }
        void SignatureBudget(int depth)
        {
            ct.ThrowIfCancellationRequested();
            if(depth>64||++signatureNodes>5_000_000)throw new InvalidDataException("Type signature analysis limit exceeded.");
        }
        bool ContainsReference(ITypeDefOrRef? operand,Loaded origin,int depth=0)
        {
            if(operand==null)return false;
            SignatureBudget(depth);
            return operand is TypeSpec spec?ContainsSignature(spec.TypeSig,origin,depth+1):MatchType(operand,origin).Type==target;
        }
        bool ContainsSignature(TypeSig? sig,Loaded origin,int depth=0)
        {
            if(sig==null)return false;
            SignatureBudget(depth);
            if(sig is GenericInstSig generic)
            {
                if(ContainsSignature(generic.GenericType,origin,depth+1))return true;
                foreach(var arg in generic.GenericArguments)if(ContainsSignature(arg,origin,depth+1))return true;
            }
            else if(sig is TypeDefOrRefSig reference&&ContainsReference(reference.TypeDefOrRef,origin,depth+1))return true;
            else if(sig is ModifierSig modifier&&ContainsReference(modifier.Modifier,origin,depth+1))return true;
            else if(sig is FnPtrSig pointer&&pointer.Signature is MethodSig fn)
            {
                if(ContainsSignature(fn.RetType,origin,depth+1))return true;
                foreach(var param in fn.Params)if(ContainsSignature(param,origin,depth+1))return true;
                if(fn.ParamsAfterSentinel!=null)foreach(var param in fn.ParamsAfterSentinel)if(ContainsSignature(param,origin,depth+1))return true;
            }
            return ContainsSignature(sig.Next,origin,depth+1);
        }
        void MetadataUse(Loaded owner,int token,string name,string signature,string role)
        {
            inCount++;
            if(incoming.Count<MaxResults)incoming.Add(new(token,MemberSignatures.Limit(name),MemberSignatures.Limit(signature),"",-1,owner.Source.id,Assembly(owner),role));
        }
        bool AttributeArgument(CAArgument arg,Loaded owner,int depth=0)
        {
            SignatureBudget(depth);
            if(ContainsSignature(arg.Type,owner,depth+1))return true;
            switch(arg.Value)
            {
                case TypeSig type:return ContainsSignature(type,owner,depth+1);
                case ITypeDefOrRef reference:return ContainsReference(reference,owner,depth+1);
                case CAArgument boxed:return AttributeArgument(boxed,owner,depth+1);
                case IList<CAArgument> array:
                    foreach(var entry in array)if(AttributeArgument(entry,owner,depth+1))return true;
                    break;
            }
            return false;
        }
        void Attributes(Loaded owner,CustomAttributeCollection attributes,int token,string name,string signature,string scope="")
        {
            foreach(var attribute in attributes)
            {
                SignatureBudget(0);
                if(ContainsReference(attribute.Constructor?.DeclaringType,owner))
                    MetadataUse(owner,token,name,signature,scope+"attribute type");
                if(attribute.IsRawBlob)continue;
                bool matches=false;
                foreach(var arg in attribute.ConstructorArguments)
                    if(AttributeArgument(arg,owner)){matches=true;break;}
                if(!matches)foreach(var arg in attribute.NamedArguments)
                    if(ContainsSignature(arg.Type,owner)||AttributeArgument(arg.Argument,owner)){matches=true;break;}
                if(matches)MetadataUse(owner,token,name,signature,scope+"attribute argument");
            }
        }
        void Constraints(Loaded owner,IList<GenericParam> genericParameters,int token,string name,string signature)
        {
            foreach(var p in genericParameters)
            {
                Attributes(owner,p.CustomAttributes,token,name,signature,"generic parameter "+p.Number+" ");
                foreach(var constraint in p.GenericParamConstraints)
                {
                    if(ContainsReference(constraint.Constraint,owner))
                        MetadataUse(owner,token,name,signature,"generic constraint "+p.Number);
                    Attributes(owner,constraint.CustomAttributes,token,name,signature,"generic constraint "+p.Number+" ");
                }
            }
        }
        void Link(Dictionary<TypeDef,HashSet<TypeDef>> graph,TypeDef from,TypeDef to)
        {
            if(!graph.TryGetValue(from,out var set))graph[from]=set=[];
            set.Add(to);
        }
        void Transitive(Dictionary<TypeDef,HashSet<TypeDef>> graph,bool isIncoming)
        {
            var seen=new HashSet<TypeDef>{target};
            var queue=new Queue<(TypeDef Type,int Depth)>();
            if(graph.TryGetValue(target,out var direct))
                foreach(var node in direct)if(seen.Add(node))queue.Enqueue((node,1));
            while(queue.Count>0)
            {
                ct.ThrowIfCancellationRequested();
                var (node,depth)=queue.Dequeue();
                if(depth>1)
                {
                    string role=isIncoming?(target.IsInterface?(node.IsInterface?"indirect derived interface":"indirect interface implementation"):"indirect derived type")
                        :(node.IsInterface?"indirect base interface":"indirect base type");
                    var owner=byModule[node.Module];
                    if(isIncoming)MetadataUse(owner,node.MDToken.ToInt32(),node.Name.String,node.FullName,role);
                    else
                    {
                        outCount++;
                        if(outgoing.Count<MaxResults)outgoing.Add(new(node.MDToken.ToInt32(),MemberSignatures.Limit(node.Name.String),MemberSignatures.Limit(node.FullName),"",-1,owner.Source.id,Assembly(owner),role));
                    }
                }
                if(graph.TryGetValue(node,out var next))foreach(var candidate in next)if(seen.Add(candidate))queue.Enqueue((candidate,depth+1));
            }
        }
        void Relationship(Loaded item,TypeDef type,ITypeDefOrRef? operand,bool isInterface)
        {
            if(operand==null)return;
            ct.ThrowIfCancellationRequested();
            if(++edges>500000)throw new InvalidDataException("Type relationship limit exceeded.");
            var match=MatchType(operand,item);
            if(match.Type is { } related && related!=type)
            {
                Link(parents,type,related);
                Link(children,related,type);
            }
            if(type==target)
            {
                outCount++;
                if(outgoing.Count<MaxResults)
                {
                    var destination=match.Type;
                    var owner=destination==null?null:byModule[destination.Module];
                    outgoing.Add(new(destination?.MDToken.ToInt32()??0,
                        MemberSignatures.Limit(destination?.Name.String??operand.Name.String),MemberSignatures.Limit(operand.FullName),
                        "",-1,owner?.Source.id,owner==null?MemberSignatures.Limit(operand.DefinitionAssembly?.FullNameToken??"Unresolved module"):Assembly(owner),
                        isInterface?(type.IsInterface?"base interface":"declared interface"):"base type"));
                }
            }
            if(match.Type==target&&type!=target)
            {
                inCount++;
                if(incoming.Count<MaxResults)incoming.Add(new(type.MDToken.ToInt32(),MemberSignatures.Limit(type.Name.String),
                    MemberSignatures.Limit(type.FullName+" → "+operand.FullName),"",-1,item.Source.id,Assembly(item),
                    isInterface?(type.IsInterface?"derived interface":"implements interface"):"derived type"));
            }
        }
        foreach(var item in loaded)
        foreach(var type in item.Module.GetTypes())
        {
            ct.ThrowIfCancellationRequested();
            Relationship(item,type,type.BaseType,false);
            foreach(var implementation in type.Interfaces)Relationship(item,type,implementation.Interface,true);
        }
        Transitive(children,true);
        Transitive(parents,false);
        long members=0;
        void MemberBudget()
        {
            ct.ThrowIfCancellationRequested();
            if(++members>500000)throw new InvalidDataException("Type signature member limit exceeded.");
        }
        foreach(var item in loaded)
        foreach(var type in item.Module.GetTypes())
        {
            ct.ThrowIfCancellationRequested();
            if(type.HasCustomAttributes)Attributes(item,type.CustomAttributes,type.MDToken.ToInt32(),type.Name.String,type.FullName);
            if(type.HasGenericParameters)Constraints(item,type.GenericParameters,type.MDToken.ToInt32(),type.Name.String,type.FullName);
            foreach(var field in type.Fields)
            {
                MemberBudget();
                if(field.HasCustomAttributes)Attributes(item,field.CustomAttributes,field.MDToken.ToInt32(),field.Name.String,field.FullName);
                if(ContainsSignature(field.FieldSig?.Type,item))MetadataUse(item,field.MDToken.ToInt32(),field.Name.String,field.FullName,"field signature");
            }
            foreach(var property in type.Properties)
            {
                MemberBudget();
                if(property.HasCustomAttributes)Attributes(item,property.CustomAttributes,property.MDToken.ToInt32(),property.Name.String,property.FullName);
                if(property.PropertySig is not { } sig)continue;
                if(ContainsSignature(sig.RetType,item))MetadataUse(item,property.MDToken.ToInt32(),property.Name.String,property.FullName,"property type");
                for(int index=0;index<sig.Params.Count;index++)
                    if(ContainsSignature(sig.Params[index],item))MetadataUse(item,property.MDToken.ToInt32(),property.Name.String,property.FullName,"property parameter "+(index+1));
            }
            foreach(var evt in type.Events)
            {
                MemberBudget();
                if(evt.HasCustomAttributes)Attributes(item,evt.CustomAttributes,evt.MDToken.ToInt32(),evt.Name.String,evt.FullName);
                if(ContainsReference(evt.EventType,item))MetadataUse(item,evt.MDToken.ToInt32(),evt.Name.String,evt.FullName,"event type");
            }
            foreach(var method in type.Methods)
            {
                MemberBudget();
                if(method.HasCustomAttributes)Attributes(item,method.CustomAttributes,method.MDToken.ToInt32(),method.Name.String,method.FullName);
                foreach(var parameter in method.ParamDefs)
                    if(parameter.HasCustomAttributes)Attributes(item,parameter.CustomAttributes,method.MDToken.ToInt32(),method.Name.String,method.FullName,parameter.Sequence==0?"return ":"parameter "+parameter.Sequence+" ");
                if(method.HasGenericParameters)Constraints(item,method.GenericParameters,method.MDToken.ToInt32(),method.Name.String,method.FullName);
                if(method.MethodSig is not { } sig)continue;
                if(ContainsSignature(sig.RetType,item))MetadataUse(item,method.MDToken.ToInt32(),method.Name.String,method.FullName,"return type");
                for(int index=0;index<sig.Params.Count;index++)
                    if(ContainsSignature(sig.Params[index],item))MetadataUse(item,method.MDToken.ToInt32(),method.Name.String,method.FullName,"parameter "+(index+1));
                if(sig.ParamsAfterSentinel!=null)for(int index=0;index<sig.ParamsAfterSentinel.Count;index++)
                    if(ContainsSignature(sig.ParamsAfterSentinel[index],item))MetadataUse(item,method.MDToken.ToInt32(),method.Name.String,method.FullName,"vararg parameter "+(index+1));
            }
        }
        foreach(var item in loaded)
        foreach(var type in item.Module.GetTypes())
        foreach(var method in type.Methods)
        {
            ct.ThrowIfCancellationRequested();
            if(++scanned>100000)throw new InvalidDataException("Method analysis limit exceeded.");
            if(!method.HasBody)continue;
            var body=method.Body;
            foreach(var local in body.Variables)
                if(ContainsSignature(local.Type,item))
                    MetadataUse(item,method.MDToken.ToInt32(),method.Name.String,method.FullName,"local variable "+local.Index);
            foreach(var handler in body.ExceptionHandlers)
                if(ContainsReference(handler.CatchType,item))
                    MetadataUse(item,method.MDToken.ToInt32(),method.Name.String,method.FullName,"catch type");
            foreach(var instruction in body.Instructions)
            {
                if(++instructions>5000000)throw new InvalidDataException("IL analysis limit exceeded.");
                if((instructions&1023)==0)ct.ThrowIfCancellationRequested();
                string? role=null;
                if(instruction.Operand is ITypeDefOrRef operand)
                {
                    if(ContainsReference(operand,item))role="type operand";
                }
                else if(instruction.Operand is IMethod called && (called is not MemberRef mr||mr.IsMethodRef))
                {
                    if(ContainsReference(called.DeclaringType,item))role="method declaring type";
                    else if(called is MethodSpec spec&&spec.GenericInstMethodSig is { } generic)
                        foreach(var arg in generic.GenericArguments)
                            if(ContainsSignature(arg,item)){role="method generic argument";break;}
                }
                else if(instruction.Operand is IField field && (field is not MemberRef fr||fr.IsFieldRef))
                {
                    if(ContainsReference(field.DeclaringType,item))role="field declaring type";
                }
                if(role==null)continue;
                inCount++;
                if(incoming.Count<MaxResults)incoming.Add(new(method.MDToken.ToInt32(),MemberSignatures.Limit(method.Name.String),
                    MemberSignatures.Limit(method.FullName),instruction.OpCode.Name,(int)instruction.Offset,item.Source.id,Assembly(item),role));
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(MemberSignatures.Limit(target.FullName),incoming.ToArray(),outgoing.ToArray(),inCount,outCount,scanned,unresolved,loaded.Count,ambiguous);
    }

    // Namespace/name components are length-prefixed to avoid separator collisions.
    private static string? TypeKey(ITypeDefOrRef? type,out IResolutionScope? scope)
    {
        scope=null;
        var parts=new List<string>();
        while(type!=null)
        {
            if(parts.Count>=64)return null;
            var ns=type.Namespace??""; var name=type.Name?.String??"";
            parts.Add(ns.Length+":"+ns+name.Length+":"+name);
            if(type is TypeDef def)
            {
                if(def.DeclaringType!=null){type=def.DeclaringType;continue;}
                break;
            }
            if(type is TypeRef tr)
            {
                if(tr.ResolutionScope is TypeRef parent){type=parent;continue;}
                scope=tr.ResolutionScope;
                break;
            }
            return null;
        }
        if(parts.Count==0)return null;
        parts.Reverse();
        return string.Join("/",parts);
    }

    private static Match Resolve(IMethod operand,Loaded origin,List<Loaded> loaded,Dictionary<MemberRef,Match> cache,CandidateBudget budget,CancellationToken ct)
    {
        if(operand is MethodSpec spec)operand=spec.Method;
        if(operand is MethodDef def)return def.Module==origin.Module?new(def,Resolution.Exact):default;
        if(operand is not MemberRef member||!member.IsMethodRef)return default;
        if(cache.TryGetValue(member,out var previous))return previous;
        var match=ResolveMember(member,origin,loaded,budget,ct);
        if(cache.Count<250000)cache.Add(member,match);
        return match;
    }

    private static TypeMatch ResolveType(ITypeDefOrRef? declaring,Loaded origin,List<Loaded> loaded)
    {
        if(declaring is TypeSpec ts&&ts.TypeSig is GenericInstSig generic)declaring=generic.GenericType.TypeDefOrRef;
        TypeDef? type=null;
        if(declaring is TypeDef def&&def.Module==origin.Module)type=def;
        else if(declaring is TypeRef tr)
        {
            var key=TypeKey(tr,out var scope);
            if(key==null)return new(null,Resolution.Unresolved);
            Loaded? destination=null;
            if(scope is ModuleDef same&&same==origin.Module)destination=origin;
            else if(scope is AssemblyRef ar&&!ar.IsRetargetable&&ar.IsContentTypeDefault)
            {
                var candidates=loaded.Where(x=>x.Module.Assembly is { } a&&a.IsContentTypeDefault&&AssemblyNameComparer.CompareAll.Equals(a,ar)).ToArray();
                if(candidates.Length>1)return new(null,Resolution.Ambiguous);
                destination=candidates.SingleOrDefault();
            }
            if(destination==null)return default;
            if(!destination.Types.TryGetValue(key,out var types))return new(null,Resolution.Unresolved);
            if(types.Count!=1)return new(null,Resolution.Ambiguous);
            type=types[0];
        }
        return type==null?default:new(type,Resolution.Exact);
    }

    private static FieldMatch ResolveField(IField operand,Loaded origin,List<Loaded> loaded,Dictionary<MemberRef,FieldMatch> cache,CandidateBudget budget,CancellationToken ct)
    {
        if(operand is FieldDef def)return def.Module==origin.Module?new(def,Resolution.Exact):default;
        if(operand is not MemberRef member||!member.IsFieldRef)return default;
        if(cache.TryGetValue(member,out var previous))return previous;
        var resolved=ResolveType(member.DeclaringType,origin,loaded);
        var result=new FieldMatch(null,resolved.Status);
        if(resolved.Type is { } type)
        {
            var comparer=new SigComparer(SigComparerOptions.CompareAssemblyPublicKeyToken|SigComparerOptions.CompareAssemblyVersion|
                SigComparerOptions.CompareAssemblyLocale|SigComparerOptions.CompareSentinelParams|SigComparerOptions.MscorlibIsNotSpecial|
                SigComparerOptions.DontProjectWinMDRefs|SigComparerOptions.DontCheckTypeEquivalence);
            FieldDef? match=null;
            foreach(var candidate in type.Fields)
            {
                ct.ThrowIfCancellationRequested();budget.Check();
                if(candidate.Name!=member.Name||!comparer.Equals(candidate.FieldSig,member.FieldSig))continue;
                if(match!=null){result=new(null,Resolution.Ambiguous);goto Cache;}
                match=candidate;
            }
            result=match==null?new(null,Resolution.Unresolved):new(match,Resolution.Exact);
        }
        Cache:
        if(cache.Count<250000)cache.Add(member,result);
        return result;
    }

    private static Match ResolveMember(MemberRef member,Loaded origin,List<Loaded> loaded,CandidateBudget budget,CancellationToken ct)
    {
        var resolved=ResolveType(member.DeclaringType,origin,loaded);
        if(resolved.Type==null)return new(null,resolved.Status);
        var type=resolved.Type;
        var comparer=new SigComparer(SigComparerOptions.CompareAssemblyPublicKeyToken|SigComparerOptions.CompareAssemblyVersion|
            SigComparerOptions.CompareAssemblyLocale|SigComparerOptions.CompareSentinelParams|SigComparerOptions.MscorlibIsNotSpecial|
            SigComparerOptions.DontProjectWinMDRefs|SigComparerOptions.DontCheckTypeEquivalence);
        MethodDef? match=null;
        foreach(var candidate in type.Methods)
        {
            ct.ThrowIfCancellationRequested();
            budget.Check();
            if(candidate.Name!=member.Name||!comparer.Equals(candidate.MethodSig,member.MethodSig))continue;
            if(match!=null)return new(null,Resolution.Ambiguous);
            match=candidate;
        }
        return match==null?new(null,Resolution.Unresolved):new(match,Resolution.Exact);
    }
}

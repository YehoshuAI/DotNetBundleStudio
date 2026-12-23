using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace DotNetBundleStudio;

// Conservative typed CLI stack analysis, not a general verifier. Floating point
// values share the CLI F evaluation-stack category; locals/arguments retain
// their original storage types. Interned stack nodes keep long stacks bounded
// by the number of instruction transitions instead of copying whole arrays.
internal static class IlTypedStack
{
    internal enum Kind { I4,I8,F,Native,Object,String,Class,Array,Null,ManagedRef }
    // Preserve exact element identity, not only the CLI evaluation category:
    // int32[] and float32[] (or int8[] and int32[]) are never interchangeable.
    internal readonly record struct ArrayElement(ElementType Type,Kind StackKind,TypeDef? Definition=null)
    {
        internal Value Stack=>new(StackKind,Definition);
        public override string ToString()=>Definition?.FullName??Type.ToString();
    }

    internal readonly record struct Value(Kind Category,TypeDef? Definition=null,ArrayElement? Element=null,bool ReadOnly=false,int OutParameter=-1)
    {
        public static implicit operator Value(Kind kind)=>new(kind);
        internal bool IsReference=>Category is Kind.Object or Kind.String or Kind.Class or Kind.Array or Kind.Null;
        internal bool IsNumeric=>Category is Kind.I4 or Kind.I8 or Kind.F or Kind.Native;
        public override string ToString()=>Element is { } e?e+(Category==Kind.ManagedRef?"&":"[]"):Definition?.FullName??Category.ToString();
    }
    internal static bool PlainClass(TypeDef type,ModuleDef owner)=>!type.IsInterface&&PlainReference(type,owner);
    internal static bool PlainReference(TypeDef type,ModuleDef owner)
    {
        if(type.Module!=owner||type.IsValueType)return false;
        int depth=0;
        for(TypeDef? t=type;t!=null;t=t.DeclaringType)
            if(t.HasGenericParameters||++depth>64)return false;
        return true;
    }
    internal static Value? Type(TypeSig? sig,ModuleDef owner,IlExternalCalls external)=>sig?.ElementType switch
    {
        ElementType.I4 or ElementType.U4 or ElementType.Boolean or ElementType.Char or
        ElementType.I1 or ElementType.U1 or ElementType.I2 or ElementType.U2=>new(Kind.I4),
        ElementType.I8 or ElementType.U8=>new(Kind.I8),
        ElementType.R4 or ElementType.R8=>new(Kind.F),
        ElementType.Object=>new(Kind.Object),ElementType.String=>new(Kind.String),
        ElementType.SZArray when sig is SZArraySig array=>ArrayStorage(array.Next,owner,external),
        ElementType.Class when sig is ClassSig cs&&cs.TypeDefOrRef is TypeDef td&&PlainReference(td,owner)=>new(Kind.Class,td),
        ElementType.Class when sig is ClassSig externalSig&&externalSig.TypeDefOrRef is TypeRef tr=>external.ReferenceValue(tr,owner),
        _=>null
    };
    internal static ArrayElement? ElementStorage(TypeSig sig,ModuleDef module,IlExternalCalls external)
    {
        if(sig.ElementType is not (ElementType.Boolean or ElementType.Char or ElementType.I1 or ElementType.U1 or
            ElementType.I2 or ElementType.U2 or ElementType.I4 or ElementType.U4 or ElementType.I8 or ElementType.U8 or
            ElementType.R4 or ElementType.R8 or ElementType.Object or ElementType.String or ElementType.Class))return null;
        if(Type(sig,module,external) is not Value value)return null;
        return value.Category switch{
            Kind.String=>new(ElementType.String,Kind.String),
            Kind.Object=>new(ElementType.Object,Kind.Object),
            _=>new(sig.ElementType,value.Category,value.Definition)};
    }
    private static Value? ArrayStorage(TypeSig element,ModuleDef module,IlExternalCalls external)=>
        ElementStorage(element,module,external) is { } e?new Value(Kind.Array,null,e):null;
    private static ElementType? PrimitiveElement(string name)=>name switch{
        "System.Boolean"=>ElementType.Boolean,"System.Char"=>ElementType.Char,
        "System.SByte"=>ElementType.I1,"System.Byte"=>ElementType.U1,
        "System.Int16"=>ElementType.I2,"System.UInt16"=>ElementType.U2,
        "System.Int32"=>ElementType.I4,"System.UInt32"=>ElementType.U4,
        "System.Int64"=>ElementType.I8,"System.UInt64"=>ElementType.U8,
        "System.Single"=>ElementType.R4,"System.Double"=>ElementType.R8,_=>null};
    internal static ArrayElement ElementOperand(MethodDef caller,ITypeDefOrRef operand,IlExternalCalls external)
    {
        if(operand is TypeRef tr&&PrimitiveElement(tr.FullName) is { } element){
            external.VerifyPrimitive(tr,caller.Module);
            return new(element,PrimitiveStack(tr.FullName)!.Value.Category);
        }
        var value=CastTarget(caller,operand,external);
        return new(value.Category switch{Kind.String=>ElementType.String,Kind.Object=>ElementType.Object,_=>ElementType.Class},
            value.Category,value.Definition);
    }
    internal static bool ArrayTypeOpcode(Code code)=>code is Code.Newarr or Code.Ldelem or Code.Stelem or Code.Ldelema or Code.Ldobj or Code.Stobj or Code.Initobj;
    internal static bool ParameterSupported(TypeSig sig,ModuleDef module,IlExternalCalls external)=>
        sig is ByRefSig byref?ElementStorage(byref.Next,module,external)!=null:Type(sig,module,external)!=null;
    private static bool ReadOnlyParameter(Parameter p)=>p.ParamDef is { } def&&
        (def.IsIn||def.CustomAttributes.Any(a=>a.TypeFullName is "System.Runtime.CompilerServices.IsReadOnlyAttribute" or "System.Runtime.CompilerServices.RequiresLocationAttribute"));
    private static bool OutParameter(Parameter p)=>p.ParamDef is {IsOut:true,IsIn:false};
    private static Value Address(ArrayElement element,bool readOnly=false,int outParameter=-1)=>
        new(Kind.ManagedRef,null,element,readOnly,outParameter);
    internal static bool ReceiverAllowed(MethodDef method)=>PlainClass(method.DeclaringType,method.Module);
    internal static bool IsSupportedField(MethodDef method,FieldDef field,bool store,IlExternalCalls external)
    {
        // Own fields (including private) or public fields of a top-level
        // public class in this exact module. No protected/family inference.
        var owner=field.DeclaringType;
        return PlainClass(owner,method.Module)&&
            (owner==method.DeclaringType||field.IsPublic&&owner.IsPublic&&!owner.IsNested)&&
            !field.IsLiteral&&!field.HasFieldRVA&&(!store||!field.IsInitOnly)&&
            Type(field.FieldSig?.Type,method.Module,external)!=null;
    }
    internal static bool IsSupportedCall(MethodDef caller,MethodDef callee,bool virtualCall,IlExternalCalls external)
    {
        var owner=callee.DeclaringType;var sig=callee.MethodSig;
        if(!PlainReference(owner,caller.Module)||
            owner.IsInterface&&(!virtualCall||callee.IsStatic||!callee.IsVirtual||!callee.IsPublic)||
            !(owner==caller.DeclaringType||callee.IsPublic&&owner.IsPublic&&!owner.IsNested)||
            callee.IsConstructor||callee.HasGenericParameters||callee.IsPinvokeImpl||
            !callee.IsIL||!callee.IsManaged||callee.IsInternalCall||
            callee.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")||
            (virtualCall&&callee.IsStatic)||(!virtualCall&&callee.IsAbstract)||
            (!callee.HasBody&&!callee.IsAbstract)||sig==null)return false;
        if(sig.CallingConvention!=(callee.IsStatic?CallingConvention.Default:CallingConvention.HasThis)||
            sig.GenParamCount!=0||sig.ParamsAfterSentinel?.Count>0||sig.Params.Count>256)return false;
        return (sig.RetType.ElementType==ElementType.Void||Type(sig.RetType,caller.Module,external)!=null)&&
            sig.Params.All(p=>ParameterSupported(p,caller.Module,external));
    }
    internal static Value? CallReceiver(MethodDef caller,IMethod callee,bool virtualCall,IlExternalCalls external)
    {
        if(callee is MemberRef member)return external.Validate(caller,member,virtualCall);
        if(callee is not MethodDef definition||!IsSupportedCall(caller,definition,virtualCall,external))
            throw new InvalidDataException("Inaccessible, unsupported or mismatched IL method operand.");
        return definition.IsStatic?null:new Value(Kind.Class,definition.DeclaringType);
    }
    // newobj consumes only explicit arguments and pushes the exact constructed reference.
    internal static bool ConstructibleClass(TypeDef owner,ModuleDef module)=>
        PlainClass(owner,module)&&!owner.IsAbstract&&
        owner.BaseType?.FullName is not ("System.Delegate" or "System.MulticastDelegate");
    internal static Value ConstructionType(MethodDef caller,IMethod ctor,IlExternalCalls external)
    {
        if(ctor is MemberRef member)return external.Validate(caller,member,false,true)
            ??throw new InvalidDataException("Missing external constructor receiver type.");
        if(ctor is not MethodDef definition||definition.MethodSig is not { } sig||
            !ConstructibleClass(definition.DeclaringType,caller.Module)||
            !(definition.DeclaringType==caller.DeclaringType||definition.IsPublic&&definition.DeclaringType.IsPublic&&!definition.DeclaringType.IsNested)||
            !definition.IsInstanceConstructor||definition.IsStatic||definition.IsVirtual||definition.IsAbstract||
            definition.HasGenericParameters||definition.IsPinvokeImpl||!definition.IsIL||!definition.IsManaged||
            definition.IsInternalCall||!definition.HasBody||
            definition.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")||
            sig.CallingConvention!=CallingConvention.HasThis||sig.GenParamCount!=0||sig.ParamsAfterSentinel?.Count>0||
            sig.Params.Count>256||sig.RetType.ElementType!=ElementType.Void||
            sig.Params.Any(p=>Type(p,caller.Module,external)==null))
            throw new InvalidDataException("Inaccessible, unsupported or mismatched IL constructor operand.");
        return new(Kind.Class,definition.DeclaringType);
    }
    internal static Value CastTarget(MethodDef method,ITypeDefOrRef target,IlExternalCalls external)
    {
        if(target is TypeDef td&&PlainReference(td,method.Module)&&
            (!td.IsNested||td==method.DeclaringType))return new(Kind.Class,td);
        if(target is TypeRef tr&&tr.Module==method.Module)return external.ReferenceValue(tr,method.Module);
        throw new InvalidDataException("IL cast target must be an accessible existing non-generic reference TypeDef or TypeRef.");
    }
    internal static string? PrimitiveName(string alias)=>alias switch
    {
        "bool"=>"System.Boolean","char"=>"System.Char","int8"=>"System.SByte","uint8"=>"System.Byte",
        "int16"=>"System.Int16","uint16"=>"System.UInt16","int32"=>"System.Int32","uint32"=>"System.UInt32",
        "int64"=>"System.Int64","uint64"=>"System.UInt64","float32"=>"System.Single","float64"=>"System.Double",
        _=>null
    };
    internal static Value? PrimitiveStack(string name)=>name switch
    {
        "System.Boolean" or "System.Char" or "System.SByte" or "System.Byte" or "System.Int16" or
        "System.UInt16" or "System.Int32" or "System.UInt32"=>new(Kind.I4),
        "System.Int64" or "System.UInt64"=>new(Kind.I8),
        "System.Single" or "System.Double"=>new(Kind.F),
        _=>null
    };
    internal static Value TypeOperand(MethodDef caller,ITypeDefOrRef target,Code opcode,IlExternalCalls external)
    {
        if(ArrayTypeOpcode(opcode))return ElementOperand(caller,target,external).Stack;
        if(opcode is Code.Box or Code.Unbox_Any){
            if(target is TypeRef tr&&PrimitiveStack(tr.FullName) is Value primitive){
                external.VerifyPrimitive(tr,caller.Module);
                return primitive;
            }
            if(opcode==Code.Box)throw new InvalidDataException("box requires an existing supported core-library primitive value type.");
            // unbox.any on a reference type has castclass semantics.
        }
        return CastTarget(caller,target,external);
    }
    // Each instruction has an outer-to-inner region path. Nested groups
    // must be fully contained within one enclosing try, filter or handler.
    internal const int MaxHandlers=64;
    private enum RegionKind { Outside, Try, Catch, Finally, Filter, Fault }
    private sealed record Region(int Id,int Start,int End,RegionKind Kind);
    private sealed record Group(int Start,int End,int First,int Last,List<Region> Regions);
    private sealed record Regions(Region[][] Paths,List<(int Index,Value? Exception)> Entries);
    internal static Value CatchValue(MethodDef method,ITypeDefOrRef type,IlExternalCalls external)
    {
        var value=CastTarget(method,type,external);
        if(value.Category==Kind.Object||value.Category==Kind.Class&&external.IsExceptionClass(value.Definition!,method.Module))return value;
        throw new InvalidDataException("IL catch requires an exact supported exception class or core object catch-all.");
    }
    internal static void CheckRegions(MethodDef method,CancellationToken ct,IlExternalCalls external)=>
        BuildRegions(method,ct,external);
    private static Regions BuildRegions(MethodDef method,CancellationToken ct,IlExternalCalls external)
    {
        var body=method.Body;var il=body.Instructions;int n=il.Count;
        if(n==0||n>10000||body.ExceptionHandlers.Count>MaxHandlers)throw new InvalidDataException("IL exception region limit exceeded.");
        var indices=il.Select((inst,i)=>(inst,i)).ToDictionary(x=>x.inst,x=>x.i);
        var entries=new List<(int,Value?)>();var groups=new List<Group>();int next=0;
        int At(Instruction? inst,bool end=false){
            if(inst==null&&end)return n;
            if(inst==null||!indices.TryGetValue(inst,out int i))throw new InvalidDataException("Invalid IL exception region boundary.");
            return i;
        }
        Region Range(int a,int b,RegionKind kind){
            if(a>=b)throw new InvalidDataException("Empty or reversed IL exception region.");
            return new(++next,a,b,kind);
        }
        var rows=body.ExceptionHandlers.Select((eh,i)=>(EH:eh,Index:i,A:At(eh.TryStart),B:At(eh.TryEnd,true))).ToArray();
        foreach(var group in rows.GroupBy(x=>(x.A,x.B))){
            ct.ThrowIfCancellationRequested();
            int a=group.Key.A,b=group.Key.B,end=b;
            var regions=new List<Region>{Range(a,b,RegionKind.Try)};
            var clauses=group.ToArray();
            foreach(var row in clauses){
                ct.ThrowIfCancellationRequested();
                var eh=row.EH;
                int c=At(eh.HandlerStart),d=At(eh.HandlerEnd,true);
                RegionKind kind;Value? caught=null;
                switch(eh.HandlerType){
                    case ExceptionHandlerType.Catch:
                        if(eh.FilterStart!=null||eh.CatchType==null)throw new InvalidDataException("Invalid IL catch header.");
                        caught=CatchValue(method,eh.CatchType,external);kind=RegionKind.Catch;break;
                    case ExceptionHandlerType.Filter:
                        if(eh.FilterStart==null||eh.CatchType!=null)throw new InvalidDataException("Invalid IL filter header.");
                        int f=At(eh.FilterStart);
                        if(f!=end)throw new InvalidDataException("Filter must immediately follow its try or preceding handler.");
                        regions.Add(Range(f,c,RegionKind.Filter));entries.Add((f,new Value(Kind.Object)));
                        end=c;caught=new Value(Kind.Object);kind=RegionKind.Catch;break;
                    case ExceptionHandlerType.Finally:
                    case ExceptionHandlerType.Fault:
                        if(eh.FilterStart!=null||eh.CatchType!=null||clauses.Length!=1)
                            throw new InvalidDataException("Finally or fault must be the sole clause of its try group.");
                        kind=eh.HandlerType==ExceptionHandlerType.Finally?RegionKind.Finally:RegionKind.Fault;break;
                    default:throw new InvalidDataException("Unsupported IL exception handler kind.");
                }
                if(c!=end)throw new InvalidDataException("Exception handlers must be contiguous and ordered.");
                regions.Add(Range(c,d,kind));entries.Add((c,caught));end=d;
            }
            groups.Add(new(a,end,clauses[0].Index,clauses[^1].Index,regions));
        }
        static bool Inside(Group child,Group parent)=>parent.Regions.Any(r=>r.Kind!=RegionKind.Filter&&r.Start<=child.Start&&child.End<=r.End);
        for(int i=0;i<groups.Count;i++)for(int j=i+1;j<groups.Count;j++){
            ct.ThrowIfCancellationRequested();var x=groups[i];var y=groups[j];
            if(x.End<=y.Start||y.End<=x.Start)continue;
            if(Inside(x,y)){
                if(x.Last>=y.First)throw new InvalidDataException("Nested exception clauses must precede enclosing clauses.");
            }else if(Inside(y,x)){
                if(y.Last>=x.First)throw new InvalidDataException("Nested exception clauses must precede enclosing clauses.");
            }else throw new InvalidDataException("Overlapping exception groups must be completely nested within one region.");
        }
        var all=groups.SelectMany(g=>g.Regions).OrderBy(r=>r.Start).ThenByDescending(r=>r.End).ToArray();
        var paths=new Region[n][];
        for(int i=0;i<n;i++){
            ct.ThrowIfCancellationRequested();
            paths[i]=all.Where(r=>r.Start<=i&&i<r.End).ToArray();
        }
        if(paths[0].Any(r=>r.Kind!=RegionKind.Try||r.Start!=0))throw new InvalidDataException("Method entry cannot be a handler.");
        foreach(var (i,value) in entries)
            if(value!=null&&paths[i][^1].Kind==RegionKind.Try)
                throw new InvalidDataException("A catch or filter cannot begin directly inside a nested try with a nonempty stack.");
        return new(paths,entries);
    }
    private sealed class Node(Node? parent,Value kind)
    {
        internal readonly Node? Parent=parent;
        internal readonly Value Value=kind;
    }
    internal static void Verify(MethodDef method,CancellationToken ct,IlExternalCalls external)
    {
        var body=method.Body;
        var il=body.Instructions;
        if(il.Count is 0 or >10000)
            throw new InvalidDataException("Typed IL stack analysis requires a bounded body.");
        var regions=BuildRegions(method,ct,external);
        var indices=il.Select((inst,i)=>(inst,i)).ToDictionary(x=>x.inst,x=>x.i);
        var pool=new Dictionary<(Node? Parent,Value Value),Node>();
        var states=new Node?[il.Count];var visited=new bool[il.Count];
        var queue=new Queue<int>();
        InvalidDataException Error(int i,string text)=>new($"Invalid typed IL stack at instruction {i+1} ({il[i].OpCode.Name}): {text}.");
        void Enqueue(int n,Node? value,int from)
        {
            if(n<0||n>=il.Count)throw Error(from,"control falls outside method");
            if(visited[n])
            {
                if(!ReferenceEquals(states[n],value))throw Error(n,"incompatible stack types at control-flow join");
                return;
            }
            visited[n]=true;states[n]=value;queue.Enqueue(n);
        }
        Enqueue(0,null,0);
        foreach(var (entry,exception) in regions.Entries){
            Node? seed=null;
            if(exception is Value caught){
                if(!pool.TryGetValue((null,caught),out seed))pool[(null,caught)]=seed=new(null,caught);
            }
            Enqueue(entry,seed,entry);
        }
        var outParameters=method.Parameters.Where(p=>p.IsNormalMethodParameter&&p.Type is ByRefSig&&OutParameter(p)).Select(p=>p.Index).ToHashSet();
        var assignedOut=new HashSet<int>();
        if(outParameters.Count!=0&&(body.ExceptionHandlers.Count!=0||il.Any(x=>x.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch)))
            throw new InvalidDataException("IL out parameters currently require straight-line control flow without exception handlers.");
        bool returned=false;
        while(queue.Count!=0)
        {
            ct.ThrowIfCancellationRequested();
            int i=queue.Dequeue();var inst=il[i];var stack=states[i];
            var path=regions.Paths[i];
            var kind=path.Length==0?RegionKind.Outside:path[^1].Kind;
            Value Pop()
            {
                if(stack==null)throw Error(i,"stack underflow");
                var value=stack.Value;stack=stack.Parent;return value;
            }
            void Push(Value kind)
            {
                if(!pool.TryGetValue((stack,kind),out var node))pool[(stack,kind)]=node=new(stack,kind);
                stack=node;
            }
            void Expect(Value actual,Value expected)
            {
                if(actual==expected||expected.IsReference&&actual.IsReference&&
                    (actual.Category==Kind.Null||expected.Category==Kind.Object))return;
                if(actual.Category==Kind.Class&&expected.Category==Kind.Class&&external.IsAssignable(actual.Definition!,expected.Definition!))return;
                throw Error(i,$"expected {expected}, found {actual}");
            }
            Value Storage(TypeSig sig)=>Type(sig,method.Module,external)??throw Error(i,"unsupported storage type");
            Value Argument(int n,bool store=false)
            {
                if(n<0||n>=method.Parameters.Count)throw Error(i,"invalid argument index");
                var p=method.Parameters[n];
                if(p.IsHiddenThisParameter&&!store&&ReceiverAllowed(method))return new(Kind.Class,method.DeclaringType);
                if(!p.IsNormalMethodParameter)throw Error(i,"unsupported argument or receiver store");
                if(p.Type is ByRefSig byref){
                    if(store)throw Error(i,"managed reference argument reassignment unsupported");
                    return Address(ElementStorage(byref.Next,method.Module,external)??throw Error(i,"unsupported managed reference target"),
                        ReadOnlyParameter(p),outParameters.Contains(n)?n:-1);
                }
                return Storage(p.Type);
            }
            Value LocalType(int n)
            {
                if(n<0||n>=body.Variables.Count)throw Error(i,"invalid local index");
                return Storage(body.Variables[n].Type);
            }
            void Numeric(Value value)
            {
                if(!value.IsNumeric)throw Error(i,"numeric operand required");
            }
            void Integer(Value value)
            {
                if(value.Category is not (Kind.I4 or Kind.I8 or Kind.Native))throw Error(i,"integer operand required");
            }
            Value MatchingPair(bool integralOnly)
            {
                var right=Pop();var left=Pop();
                Numeric(left);Numeric(right);
                if(right!=left)throw Error(i,$"expected {left}, found {right}");
                if(integralOnly)Integer(left);
                return left;
            }
            void Compare(bool equality=false,bool nullGreater=false)
            {
                var right=Pop();var left=Pop();
                if(equality&&left.IsReference&&right.IsReference)return;
                if(nullGreater&&left.IsReference&&right.Category==Kind.Null)return;
                Numeric(left);Numeric(right);
                if(left!=right)throw Error(i,$"expected {left}, found {right}");
            }
            void FieldOperation(bool isStatic,bool store)
            {
                if(inst.Operand is not FieldDef field||field.IsStatic!=isStatic||!IsSupportedField(method,field,store,external))
                    throw Error(i,"inaccessible, unsupported or mismatched field operand");
                var fieldType=Storage(field.FieldSig.Type);
                if(store)Expect(Pop(),fieldType);
                if(!isStatic)Expect(Pop(),new(Kind.Class,field.DeclaringType));
                if(!store)Push(fieldType);
            }
            void CallOperation(bool virtualCall)
            {
                if(inst.Operand is not IMethod callee)throw Error(i,"missing call operand");
                Value? receiver=CallReceiver(method,callee,virtualCall,external);
                var sig=callee.MethodSig;
                // Arguments are consumed from last to first, then the receiver.
                for(int p=sig.Params.Count-1;p>=0;p--){
                    var value=Pop();
                    if(sig.Params[p] is ByRefSig reference){
                        if(callee is not MethodDef||value.Category!=Kind.ManagedRef||value.ReadOnly||
                            value.Element!=ElementStorage(reference.Next,method.Module,external)||
                            value.OutParameter>=0&&!assignedOut.Contains(value.OutParameter))
                            throw Error(i,"call requires an initialized writable managed reference with exact storage");
                    }else Expect(value,Storage(sig.Params[p]));
                }
                if(receiver is Value receiverValue)Expect(Pop(),receiverValue);
                if(sig.RetType.ElementType!=ElementType.Void)Push(Storage(sig.RetType));
            }
            Value AddressOf(TypeSig sig)=>Address(ElementStorage(sig,method.Module,external)??throw Error(i,"unsupported address storage type"));
            void Indirect(bool store,bool initialize=false)
            {
                var input=store&&!initialize?Pop():(Value?)null;
                var address=Pop();
                if(address.Category!=Kind.ManagedRef||address.Element is not { } e)
                    throw Error(i,"managed reference required for indirect access");
                if(store&&address.ReadOnly)throw Error(i,"cannot write through readonly managed reference");
                if(!store&&address.OutParameter>=0&&!assignedOut.Contains(address.OutParameter))
                    throw Error(i,"out parameter read before assignment");
                bool match=inst.OpCode.Code switch{
                    Code.Ldobj or Code.Stobj or Code.Initobj=>inst.Operand is ITypeDefOrRef operand&&e==ElementOperand(method,operand,external),
                    Code.Ldind_I1 or Code.Ldind_U1 or Code.Stind_I1=>e.Type is ElementType.Boolean or ElementType.I1 or ElementType.U1,
                    Code.Ldind_I2 or Code.Ldind_U2 or Code.Stind_I2=>e.Type is ElementType.Char or ElementType.I2 or ElementType.U2,
                    Code.Ldind_I4 or Code.Ldind_U4 or Code.Stind_I4=>e.Type is ElementType.I4 or ElementType.U4,
                    Code.Ldind_I8 or Code.Stind_I8=>e.Type is ElementType.I8 or ElementType.U8,
                    Code.Ldind_R4 or Code.Stind_R4=>e.Type==ElementType.R4,
                    Code.Ldind_R8 or Code.Stind_R8=>e.Type==ElementType.R8,
                    Code.Ldind_Ref or Code.Stind_Ref=>e.Stack.IsReference,
                    _=>false};
                if(!match)throw Error(i,"indirect opcode or token does not match exact storage");
                if(input is Value value)Expect(value,e.Stack);
                if(!store)Push(e.Stack);
                else if(address.OutParameter>=0)assignedOut.Add(address.OutParameter);
            }
            void ArrayIndex()
            {
                if(Pop().Category is not (Kind.I4 or Kind.Native))throw Error(i,"array index or length requires I4 or native integer");
            }
            ArrayElement ArrayValue()
            {
                if(Pop() is not { Category:Kind.Array,Element:{ } element })throw Error(i,"typed single-dimensional array required");
                return element;
            }
            void ArrayAccess(bool store)
            {
                Value? input=store?Pop():null;
                ArrayIndex();
                var e=ArrayValue();var op=inst.OpCode.Code;
                bool match=op switch{
                    Code.Ldelem or Code.Stelem=>inst.Operand is ITypeDefOrRef operand&&e==ElementOperand(method,operand,external),
                    Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Stelem_I1=>e.Type is ElementType.Boolean or ElementType.I1 or ElementType.U1,
                    Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Stelem_I2=>e.Type is ElementType.Char or ElementType.I2 or ElementType.U2,
                    Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Stelem_I4=>e.Type is ElementType.I4 or ElementType.U4,
                    Code.Ldelem_I8 or Code.Stelem_I8=>e.Type is ElementType.I8 or ElementType.U8,
                    Code.Ldelem_R4 or Code.Stelem_R4=>e.Type==ElementType.R4,
                    Code.Ldelem_R8 or Code.Stelem_R8=>e.Type==ElementType.R8,
                    Code.Ldelem_Ref or Code.Stelem_Ref=>e.Stack.IsReference,
                    _=>false};
                if(!match)throw Error(i,"array element opcode or token does not match exact element storage");
                if(input is Value v)Expect(v,e.Stack);else Push(e.Stack);
            }
            var code=inst.OpCode.Code;
            switch(code)
            {
                case Code.Nop:break;
                case Code.Ldc_I4:case Code.Ldc_I4_S:case Code.Ldc_I4_M1:
                case Code.Ldc_I4_0:case Code.Ldc_I4_1:case Code.Ldc_I4_2:case Code.Ldc_I4_3:
                case Code.Ldc_I4_4:case Code.Ldc_I4_5:case Code.Ldc_I4_6:case Code.Ldc_I4_7:case Code.Ldc_I4_8:Push(Kind.I4);break;
                case Code.Ldc_I8:Push(Kind.I8);break;
                case Code.Ldc_R4:case Code.Ldc_R8:Push(Kind.F);break;
                case Code.Castclass:case Code.Isinst:
                    if(inst.Operand is not ITypeDefOrRef castType)throw Error(i,"missing cast target");
                    if(!Pop().IsReference)throw Error(i,"cast requires an object reference");
                    Push(CastTarget(method,castType,external));break;
                case Code.Box:
                    if(inst.Operand is not ITypeDefOrRef boxType)throw Error(i,"missing box type");
                    Expect(Pop(),TypeOperand(method,boxType,code,external));
                    Push(Kind.Object);break;
                case Code.Unbox_Any:
                    if(inst.Operand is not ITypeDefOrRef unboxType)throw Error(i,"missing unbox.any type");
                    if(!Pop().IsReference)throw Error(i,"unbox.any requires an object reference");
                    Push(TypeOperand(method,unboxType,code,external));break;
                case Code.Newarr:
                    if(inst.Operand is not ITypeDefOrRef arrayType)throw Error(i,"missing array element type");
                    ArrayIndex();Push(new(Kind.Array,null,ElementOperand(method,arrayType,external)));break;
                case Code.Ldlen:ArrayValue();Push(Kind.Native);break;
                case Code.Ldelema:
                    ArrayIndex();var element=ArrayValue();
                    if(inst.Operand is not ITypeDefOrRef elementType||element!=ElementOperand(method,elementType,external))
                        throw Error(i,"ldelema requires exact array element storage");
                    Push(Address(element));break;
                case Code.Ldelem:case Code.Ldelem_I1:case Code.Ldelem_U1:case Code.Ldelem_I2:case Code.Ldelem_U2:
                case Code.Ldelem_I4:case Code.Ldelem_U4:case Code.Ldelem_I8:case Code.Ldelem_R4:case Code.Ldelem_R8:
                case Code.Ldelem_Ref:ArrayAccess(false);break;
                case Code.Stelem:case Code.Stelem_I1:case Code.Stelem_I2:case Code.Stelem_I4:case Code.Stelem_I8:
                case Code.Stelem_R4:case Code.Stelem_R8:case Code.Stelem_Ref:ArrayAccess(true);break;
                case Code.Ldnull:Push(Kind.Null);break;
                case Code.Ldstr:Push(Kind.String);break;
                case Code.Newobj:
                    if(inst.Operand is not IMethod ctor)throw Error(i,"missing constructor operand");
                    var constructed=ConstructionType(method,ctor,external);
                    for(int p=ctor.MethodSig.Params.Count-1;p>=0;p--)Expect(Pop(),Storage(ctor.MethodSig.Params[p]));
                    Push(constructed);break;
                case Code.Call:CallOperation(false);break;
                case Code.Callvirt:CallOperation(true);break;
                case Code.Ldfld:FieldOperation(false,false);break;
                case Code.Stfld:FieldOperation(false,true);break;
                case Code.Ldsfld:FieldOperation(true,false);break;
                case Code.Ldflda:case Code.Ldsflda:
                    if(inst.Operand is not FieldDef addressField||addressField.IsStatic!=(code==Code.Ldsflda)||
                        !IsSupportedField(method,addressField,true,external))throw Error(i,"inaccessible, readonly or unsupported field address");
                    if(!addressField.IsStatic)Expect(Pop(),new(Kind.Class,addressField.DeclaringType));
                    Push(AddressOf(addressField.FieldSig.Type));break;
                case Code.Stsfld:FieldOperation(true,true);break;
                case Code.Ldarg_0:case Code.Ldarg_1:case Code.Ldarg_2:case Code.Ldarg_3:
                    Push(Argument(code switch{Code.Ldarg_0=>0,Code.Ldarg_1=>1,Code.Ldarg_2=>2,_=>3}));break;
                case Code.Ldarga:case Code.Ldarga_S:
                    var parameter=(Parameter)inst.Operand;
                    if(!parameter.IsNormalMethodParameter)throw Error(i,"receiver address unsupported");
                    Push(AddressOf(parameter.Type));break;
                case Code.Ldloca:case Code.Ldloca_S:Push(AddressOf(((Local)inst.Operand).Type));break;
                case Code.Ldind_I1:case Code.Ldind_U1:case Code.Ldind_I2:case Code.Ldind_U2:case Code.Ldind_I4:case Code.Ldind_U4:
                case Code.Ldind_I8:case Code.Ldind_R4:case Code.Ldind_R8:case Code.Ldind_Ref:case Code.Ldobj:Indirect(false);break;
                case Code.Stind_I1:case Code.Stind_I2:case Code.Stind_I4:case Code.Stind_I8:
                case Code.Stind_R4:case Code.Stind_R8:case Code.Stind_Ref:case Code.Stobj:Indirect(true);break;
                case Code.Initobj:Indirect(true,true);break;
                case Code.Ldarg:case Code.Ldarg_S:Push(Argument(((Parameter)inst.Operand).Index));break;
                case Code.Starg:case Code.Starg_S:Expect(Pop(),Argument(((Parameter)inst.Operand).Index,true));break;
                case Code.Ldloc_0:case Code.Ldloc_1:case Code.Ldloc_2:case Code.Ldloc_3:
                    Push(LocalType(code switch{Code.Ldloc_0=>0,Code.Ldloc_1=>1,Code.Ldloc_2=>2,_=>3}));break;
                case Code.Stloc_0:case Code.Stloc_1:case Code.Stloc_2:case Code.Stloc_3:
                    Expect(Pop(),LocalType(code switch{Code.Stloc_0=>0,Code.Stloc_1=>1,Code.Stloc_2=>2,_=>3}));break;
                case Code.Ldloc:case Code.Ldloc_S:Push(LocalType(((Local)inst.Operand).Index));break;
                case Code.Stloc:case Code.Stloc_S:Expect(Pop(),LocalType(((Local)inst.Operand).Index));break;
                case Code.Dup:{var k=Pop();Push(k);Push(k);break;}
                case Code.Pop:Pop();break;
                case Code.Add:case Code.Sub:case Code.Mul:case Code.Div:case Code.Rem:
                    Push(MatchingPair(false));break;
                case Code.Add_Ovf:case Code.Add_Ovf_Un:case Code.Sub_Ovf:case Code.Sub_Ovf_Un:
                case Code.Mul_Ovf:case Code.Mul_Ovf_Un:case Code.Div_Un:case Code.Rem_Un:
                case Code.And:case Code.Or:case Code.Xor:Push(MatchingPair(true));break;
                case Code.Shl:case Code.Shr:case Code.Shr_Un:
                    Expect(Pop(),Kind.I4);var shifted=Pop();Integer(shifted);Push(shifted);break;
                case Code.Neg:var negated=Pop();Numeric(negated);Push(negated);break;
                case Code.Not:var inverted=Pop();Integer(inverted);Push(inverted);break;
                case Code.Ceq:Compare(equality:true);Push(Kind.I4);break;
                case Code.Cgt_Un:Compare(nullGreater:true);Push(Kind.I4);break;
                case Code.Cgt:case Code.Clt:case Code.Clt_Un:Compare();Push(Kind.I4);break;
                case Code.Conv_I1:case Code.Conv_U1:case Code.Conv_I2:case Code.Conv_U2:
                case Code.Conv_I4:case Code.Conv_U4:Numeric(Pop());Push(Kind.I4);break;
                case Code.Conv_I8:case Code.Conv_U8:Numeric(Pop());Push(Kind.I8);break;
                case Code.Conv_I:case Code.Conv_U:Numeric(Pop());Push(Kind.Native);break;
                case Code.Conv_R4:case Code.Conv_R8:Numeric(Pop());Push(Kind.F);break;
                case Code.Conv_R_Un:Integer(Pop());Push(Kind.F);break;
                case Code.Throw:
                    var thrown=Pop();
                    if(thrown.Category!=Kind.Null&&(thrown.Category!=Kind.Class||!external.IsExceptionClass(thrown.Definition!,method.Module)))
                        throw Error(i,"throw requires a verified exception reference or null");
                    if(stack!=null)throw Error(i,"throw leaves extra stack values");
                    returned=true;continue;
                case Code.Rethrow:
                    if(kind!=RegionKind.Catch||stack!=null)throw Error(i,"rethrow requires an empty stack in catch");
                    returned=true;continue;
                case Code.Endfinally:
                    if(kind is not (RegionKind.Finally or RegionKind.Fault)||stack!=null)throw Error(i,"endfinally requires an empty stack in finally or fault");
                    continue;
                case Code.Endfilter:
                    if(kind!=RegionKind.Filter)throw Error(i,"endfilter requires a filter region");
                    Expect(Pop(),Kind.I4);
                    if(stack!=null)throw Error(i,"endfilter must consume exactly one I4 result");
                    continue;
                case Code.Leave:case Code.Leave_S:
                    if(kind is not (RegionKind.Try or RegionKind.Catch)||stack!=null)
                        throw Error(i,"leave requires an empty stack in try or catch");
                    break;
                case Code.Switch:Expect(Pop(),Kind.I4);break;
                case Code.Br:case Code.Br_S:break;
                case Code.Brtrue:case Code.Brtrue_S:case Code.Brfalse:case Code.Brfalse_S:var condition=Pop();if(!condition.IsReference)Integer(condition);break;
                case Code.Beq:case Code.Beq_S:case Code.Bne_Un:case Code.Bne_Un_S:Compare(equality:true);break;
                case Code.Bge:case Code.Bge_S:case Code.Bge_Un:case Code.Bge_Un_S:
                case Code.Bgt:case Code.Bgt_S:case Code.Bgt_Un:case Code.Bgt_Un_S:
                case Code.Ble:case Code.Ble_S:case Code.Ble_Un:case Code.Ble_Un_S:
                case Code.Blt:case Code.Blt_S:case Code.Blt_Un:case Code.Blt_Un_S:Compare();break;
                case Code.Ret:
                    if(!outParameters.IsSubsetOf(assignedOut))throw Error(i,"out parameter not assigned before return");
                    if(path.Length!=0)throw Error(i,"ret inside protected region");
                    if(method.MethodSig.RetType.ElementType!=ElementType.Void)Expect(Pop(),Storage(method.MethodSig.RetType));
                    if(stack!=null)throw Error(i,"return leaves extra stack values");
                    returned=true;continue;
                default:throw Error(i,"opcode outside typed verifier");
            }
            void Edge(int destination,bool fallthrough=false)
            {
                if(destination<0||destination>=il.Count)throw Error(i,"control falls outside method");
                var dest=regions.Paths[destination];
                int shared=0;
                while(shared<path.Length&&shared<dest.Length&&path[shared].Id==dest[shared].Id)shared++;
                if(code is Code.Leave or Code.Leave_S){
                    if(shared!=dest.Length||shared==path.Length||
                        path.Skip(shared).Any(r=>r.Kind is RegionKind.Finally or RegionKind.Fault or RegionKind.Filter))
                        throw Error(i,"leave may exit try/catch regions only, without entering another region or leaving cleanup/filter");
                }else if(shared!=path.Length||shared!=dest.Length){
                    if(!fallthrough||shared!=path.Length||stack!=null||
                        dest.Skip(shared).Any(r=>r.Kind!=RegionKind.Try||r.Start!=destination))
                        throw Error(i,"ordinary control flow crosses an exception region boundary");
                }
                Enqueue(destination,stack,i);
            }
            if(inst.Operand is Instruction target)Edge(indices[target]);
            if(code==Code.Switch){
                if(inst.Operand is not IList<Instruction> targets||targets.Count>IlBodyEditor.MaxSwitchTargets)
                    throw Error(i,"invalid switch target table");
                foreach(var branch in targets){
                    ct.ThrowIfCancellationRequested();
                    if(branch==null||!indices.TryGetValue(branch,out int destination))throw Error(i,"invalid switch destination");
                    Edge(destination);
                }
            }
            if(inst.OpCode.FlowControl!=FlowControl.Branch)Edge(i+1,true);
        }
        if(!returned||visited.Any(v=>!v))throw new InvalidDataException("IL must have a reachable return or throw and no unreachable instructions.");
    }
}

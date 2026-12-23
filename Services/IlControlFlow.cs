using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace DotNetBundleStudio;

/// <summary>Bounded structural and evaluation-stack-height checks for new CIL
/// bodies. This does not prove type safety, memory safety, or verifiability.</summary>
internal static class IlControlFlow
{
    internal static int Verify(MethodDef method, CancellationToken ct, bool checkHeader=true)
    {
        var body=method.Body ?? throw Error(method,"missing body");
        var il=body.Instructions;
        if(il.Count is 0 or > 250000)throw Error(method,"unsupported instruction count");
        var index=new Dictionary<Instruction,int>();
        for(int i=0;i<il.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            if(il[i]==null || !index.TryAdd(il[i],i))throw Error(method,"duplicate or missing instruction");
        }
        bool Prefix(int i)=>il[i].OpCode.OpCodeType==OpCodeType.Prefix;
        int Location(Instruction? target,bool allowEnd=false)
        {
            if(target==null && allowEnd)return il.Count;
            if(target==null || !index.TryGetValue(target,out int i))throw Error(method,"invalid branch or exception target");
            if(i>0 && Prefix(i-1))throw Error(method,"target enters the middle of a prefix sequence");
            return i;
        }
        // Every prefix must attach to a compatible instruction. Walk each
        // contiguous sequence once, so malformed repeated prefixes do not
        // turn validation into a quadratic scan.
        for(int i=0;i<il.Count;)
        {
            if(!Prefix(i)){i++;continue;}
            int start=i;while(i<il.Count&&Prefix(i))i++;
            if(i==il.Count)throw Error(method,"dangling IL prefix");
            var terminal=il[i].OpCode.Code;
            string mnemonic=il[i].OpCode.Name;
            bool indirect=mnemonic.StartsWith("ldind.",StringComparison.Ordinal)||mnemonic.StartsWith("stind.",StringComparison.Ordinal);
            var seen=new HashSet<Code>();
            for(int j=start;j<i;j++)
            {
                var prefix=il[j];
                if(!seen.Add(prefix.OpCode.Code))throw Error(method,"duplicate IL prefix");
                bool allowed=prefix.OpCode.Code switch
                {
                    Code.Volatile=>indirect || terminal is Code.Ldfld or Code.Ldsfld or Code.Stfld or Code.Stsfld or Code.Ldobj or Code.Stobj or Code.Cpblk or Code.Initblk,
                    Code.Unaligned=>(prefix.Operand is byte n && n is 1 or 2 or 4 || prefix.Operand is sbyte m && m is 1 or 2 or 4) &&
                        (indirect || terminal is Code.Ldfld or Code.Stfld or Code.Ldobj or Code.Stobj or Code.Cpblk or Code.Initblk),
                    Code.Readonly=>terminal==Code.Ldelema,
                    Code.Constrained=>terminal is Code.Call or Code.Callvirt or Code.Ldftn,
                    Code.Tailcall=>(terminal is Code.Call or Code.Callvirt or Code.Calli) && i+1<il.Count && il[i+1].OpCode.Code==Code.Ret,
                    _=>false
                };
                if(!allowed)throw Error(method,"incompatible IL prefix "+prefix.OpCode.Name);
            }
        }
        // Validate operands even in unreachable code. Macro arguments/locals
        // are checked by their implicit indices.
        for(int i=0;i<il.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            var inst=il[i];
            var code=inst.OpCode.Code;
            bool valid=inst.OpCode.OperandType switch
            {
                OperandType.InlineNone=>inst.Operand==null,
                OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget=>inst.Operand is Instruction b && Location(b)>=0,
                OperandType.InlineSwitch=>inst.Operand is IList<Instruction> branches && branches.All(b=>Location(b)>=0),
                OperandType.InlineField=>inst.Operand is IField f && f.FieldSig!=null,
                OperandType.InlineMethod=>inst.Operand is IMethod m && m.MethodSig!=null,
                OperandType.InlineSig=>inst.Operand is MethodSig sig && PointerSignatures.SupportedCallSite(sig),
                OperandType.InlineTok=>inst.Operand is IType or IField or IMethod,
                OperandType.InlineType=>inst.Operand is ITypeDefOrRef,
                OperandType.InlineString=>inst.Operand is string,
                OperandType.InlineI=>inst.Operand is int,
                OperandType.InlineI8=>inst.Operand is long,
                OperandType.ShortInlineI=>inst.Operand is byte or sbyte,
                OperandType.InlineR=>inst.Operand is double,
                OperandType.ShortInlineR=>inst.Operand is float,
                OperandType.InlineVar or OperandType.ShortInlineVar=>inst.Operand switch
                {
                    Local l=>l.Index>=0 && l.Index<body.Variables.Count && ReferenceEquals(body.Variables[l.Index],l),
                    Parameter p=>p.Index>=0 && p.Index<method.Parameters.Count && ReferenceEquals(method.Parameters[p.Index],p),
                    _=>false
                },
                _=>false
            };
            if(inst.OpCode.OperandType is OperandType.InlineVar or OperandType.ShortInlineVar)
            {
                bool isArg=code is Code.Ldarg or Code.Ldarg_S or Code.Ldarga or Code.Ldarga_S or Code.Starg or Code.Starg_S;
                bool isLocal=code is Code.Ldloc or Code.Ldloc_S or Code.Ldloca or Code.Ldloca_S or Code.Stloc or Code.Stloc_S;
                valid &= isArg&&inst.Operand is Parameter || isLocal&&inst.Operand is Local;
            }
            if(!valid)throw Error(method,"invalid operand at instruction "+i);
            int arg=code switch{Code.Ldarg_0=>0,Code.Ldarg_1=>1,Code.Ldarg_2=>2,Code.Ldarg_3=>3,_=>-1};
            int local=code switch{Code.Ldloc_0 or Code.Stloc_0=>0,Code.Ldloc_1 or Code.Stloc_1=>1,Code.Ldloc_2 or Code.Stloc_2=>2,Code.Ldloc_3 or Code.Stloc_3=>3,_=>-1};
            if(arg>=method.Parameters.Count || local>=body.Variables.Count)throw Error(method,"invalid implicit local or argument");
            if(code==Code.Jmp)throw Error(method,"jmp is not supported in a new body");
            if(Prefix(i) && i==il.Count-1)throw Error(method,"dangling IL prefix");
        }

        if(body.ExceptionHandlers.Count>4096)throw Error(method,"exception handler limit");
        var protectedRegion=new int[il.Count+1];var catchRegion=new int[il.Count+1];
        var filterRegion=new int[il.Count+1];var cleanupRegion=new int[il.Count+1];
        static void Mark(int[] regions,int start,int end){regions[start]++;regions[end]--;}
        var heights=new int[il.Count];Array.Fill(heights,-1);
        var pending=new Queue<int>();
        int max=0;
        void Enqueue(int i,int height)
        {
            if(i<0||i>=il.Count)throw Error(method,"control falls outside the method");
            if(height<0||height>ushort.MaxValue)throw Error(method,"evaluation stack exceeds bounds");
            if(heights[i]>=0)
            {
                if(heights[i]!=height)throw Error(method,"inconsistent evaluation stack at instruction "+i);
                return;
            }
            heights[i]=height;max=Math.Max(max,height);pending.Enqueue(i);
        }
        Enqueue(0,0);
        foreach(var eh in body.ExceptionHandlers)
        {
            ct.ThrowIfCancellationRequested();
            int a=Location(eh.TryStart),b=Location(eh.TryEnd,true),c=Location(eh.HandlerStart),d=Location(eh.HandlerEnd,true);
            if(a>=b||c>=d||a<d&&c<b)throw Error(method,"invalid exception region");
            Mark(protectedRegion,a,b);Mark(protectedRegion,c,d);
            switch(eh.HandlerType)
            {
                case ExceptionHandlerType.Catch:
                    if(eh.CatchType==null||eh.FilterStart!=null)throw Error(method,"invalid catch header");
                    Mark(catchRegion,c,d);Enqueue(c,1);break;
                case ExceptionHandlerType.Filter:
                    int filter=Location(eh.FilterStart);
                    if(filter>=c||a<c&&filter<b||eh.CatchType!=null)throw Error(method,"invalid filter region");
                    Mark(protectedRegion,filter,c);Mark(filterRegion,filter,c);Mark(catchRegion,c,d);
                    Enqueue(filter,1);Enqueue(c,1);break;
                case ExceptionHandlerType.Finally:
                case ExceptionHandlerType.Fault:
                    if(eh.CatchType!=null||eh.FilterStart!=null)throw Error(method,"invalid finally or fault header");
                    Mark(cleanupRegion,c,d);Enqueue(c,0);break;
                default:throw Error(method,"unknown exception handler");
            }
        }
        int protectedDepth=0,catchDepth=0,filterDepth=0,cleanupDepth=0;
        for(int i=0;i<il.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            protectedDepth+=protectedRegion[i];catchDepth+=catchRegion[i];filterDepth+=filterRegion[i];cleanupDepth+=cleanupRegion[i];
            if(il[i].OpCode.Code switch
            {
                Code.Ret=>protectedDepth!=0,
                Code.Rethrow=>catchDepth==0,
                Code.Endfilter=>filterDepth==0,
                Code.Endfinally=>cleanupDepth==0,
                _=>false
            })throw Error(method,"terminal opcode outside its permitted exception region");
        }
        var ret=method.MethodSig.RetType;
        while(ret is ModifierSig or PinnedSig)ret=ret.Next;
        bool returns=ret.ElementType!=ElementType.Void;
        while(pending.Count!=0)
        {
            ct.ThrowIfCancellationRequested();
            int i=pending.Dequeue();
            var inst=il[i];int before=heights[i];
            inst.CalculateStackUsage(returns,out int pushes,out int pops);
            if(pushes<0 || pops< -1 || pops>before)throw Error(method,"evaluation stack underflow at instruction "+i);
            int after=pops==-1?0:before-pops+pushes;
            max=Math.Max(max,after);
            var code=inst.OpCode.Code;
            if(code is Code.Ret or Code.Throw or Code.Rethrow or Code.Endfilter or Code.Endfinally)
            {
                int required=code is Code.Throw or Code.Endfilter ? 1 : code==Code.Ret && returns ? 1 : 0;
                if(before!=required||after!=0)throw Error(method,"invalid stack at terminal instruction "+i);
                continue;
            }
            switch(inst.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    if(inst.Operand is not Instruction destination)throw Error(method,"branch operand missing");
                    Enqueue(Location(destination),code is Code.Leave or Code.Leave_S?0:after);break;
                case FlowControl.Cond_Branch:
                    if(inst.Operand is Instruction branch)Enqueue(Location(branch),after);
                    else if(inst.Operand is IList<Instruction> branches)
                        foreach(var b in branches)Enqueue(Location(b),after);
                    else throw Error(method,"conditional branch operand missing");
                    Enqueue(i+1,after);break;
                case FlowControl.Next:
                case FlowControl.Call:
                case FlowControl.Meta:
                case FlowControl.Break:
                    Enqueue(i+1,after);break;
                default:throw Error(method,"unsupported control-flow opcode "+code);
            }
        }
        if(checkHeader&&max>body.MaxStack)throw Error(method,"computed stack exceeds MaxStack header");
        return max;
    }
    private static InvalidDataException Error(MethodDef m,string detail)=>new("Invalid generated IL ("+m.Name+"): "+detail+".");
}

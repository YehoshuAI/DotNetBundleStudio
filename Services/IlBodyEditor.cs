using System.Globalization;
using System.Text.RegularExpressions;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;

namespace DotNetBundleStudio;

// Typed textual IL assembler: numeric values, bounded object/reference types,
// strings, bounded managed references, exception regions and existing metadata. No unmanaged pointers or imports.
internal static class IlBodyEditor
{
    private const int MaxInstructions=10000;
    private const int MaxSource=100000;
    internal const int MaxSwitchTargets=4096;
    internal const int MaxTotalSwitchTargets=32768;
    private static readonly Dictionary<string,OpCode> Allowed=new[]{
        OpCodes.Nop,OpCodes.Ret,OpCodes.Dup,OpCodes.Pop,OpCodes.Ldnull,OpCodes.Ldstr,OpCodes.Castclass,OpCodes.Isinst,OpCodes.Box,OpCodes.Unbox_Any,
        OpCodes.Newarr,OpCodes.Ldlen,OpCodes.Ldelem,OpCodes.Stelem,OpCodes.Ldelema,
        OpCodes.Ldarga,OpCodes.Ldarga_S,OpCodes.Ldloca,OpCodes.Ldloca_S,
        OpCodes.Ldind_I1,OpCodes.Ldind_U1,OpCodes.Ldind_I2,OpCodes.Ldind_U2,OpCodes.Ldind_I4,OpCodes.Ldind_U4,
        OpCodes.Ldind_I8,OpCodes.Ldind_R4,OpCodes.Ldind_R8,OpCodes.Ldind_Ref,
        OpCodes.Stind_I1,OpCodes.Stind_I2,OpCodes.Stind_I4,OpCodes.Stind_I8,OpCodes.Stind_R4,OpCodes.Stind_R8,OpCodes.Stind_Ref,
        OpCodes.Ldobj,OpCodes.Stobj,OpCodes.Initobj,
        OpCodes.Ldelem_I1,OpCodes.Ldelem_U1,OpCodes.Ldelem_I2,OpCodes.Ldelem_U2,
        OpCodes.Ldelem_I4,OpCodes.Ldelem_U4,OpCodes.Ldelem_I8,OpCodes.Ldelem_R4,OpCodes.Ldelem_R8,OpCodes.Ldelem_Ref,
        OpCodes.Stelem_I1,OpCodes.Stelem_I2,OpCodes.Stelem_I4,OpCodes.Stelem_I8,OpCodes.Stelem_R4,OpCodes.Stelem_R8,OpCodes.Stelem_Ref,
        OpCodes.Ldfld,OpCodes.Stfld,OpCodes.Ldsfld,OpCodes.Stsfld,OpCodes.Ldflda,OpCodes.Ldsflda,OpCodes.Call,OpCodes.Callvirt,OpCodes.Newobj,
        OpCodes.Ldc_I4,OpCodes.Ldc_I4_S,OpCodes.Ldc_I4_M1,OpCodes.Ldc_I4_0,OpCodes.Ldc_I4_1,
        OpCodes.Ldc_I4_2,OpCodes.Ldc_I4_3,OpCodes.Ldc_I4_4,OpCodes.Ldc_I4_5,OpCodes.Ldc_I4_6,OpCodes.Ldc_I4_7,OpCodes.Ldc_I4_8,OpCodes.Ldc_I8,OpCodes.Ldc_R4,OpCodes.Ldc_R8,
        OpCodes.Ldarg,OpCodes.Ldarg_S,OpCodes.Ldarg_0,OpCodes.Ldarg_1,OpCodes.Ldarg_2,OpCodes.Ldarg_3,
        OpCodes.Starg,OpCodes.Starg_S,
        OpCodes.Ldloc,OpCodes.Ldloc_S,OpCodes.Ldloc_0,OpCodes.Ldloc_1,OpCodes.Ldloc_2,OpCodes.Ldloc_3,
        OpCodes.Stloc,OpCodes.Stloc_S,OpCodes.Stloc_0,OpCodes.Stloc_1,OpCodes.Stloc_2,OpCodes.Stloc_3,
        OpCodes.Add,OpCodes.Sub,OpCodes.Mul,OpCodes.Div,OpCodes.Div_Un,OpCodes.Rem,OpCodes.Rem_Un,
        OpCodes.Add_Ovf,OpCodes.Add_Ovf_Un,OpCodes.Sub_Ovf,OpCodes.Sub_Ovf_Un,OpCodes.Mul_Ovf,OpCodes.Mul_Ovf_Un,
        OpCodes.Neg,OpCodes.Not,OpCodes.And,OpCodes.Or,OpCodes.Xor,OpCodes.Shl,OpCodes.Shr,OpCodes.Shr_Un,
        OpCodes.Ceq,OpCodes.Cgt,OpCodes.Cgt_Un,OpCodes.Clt,OpCodes.Clt_Un,
        OpCodes.Conv_I,OpCodes.Conv_U,OpCodes.Conv_I1,OpCodes.Conv_U1,OpCodes.Conv_I2,OpCodes.Conv_U2,OpCodes.Conv_I4,OpCodes.Conv_U4,OpCodes.Conv_I8,OpCodes.Conv_U8,OpCodes.Conv_R4,OpCodes.Conv_R8,OpCodes.Conv_R_Un,
        OpCodes.Throw,OpCodes.Rethrow,OpCodes.Leave,OpCodes.Leave_S,OpCodes.Endfinally,OpCodes.Endfilter,OpCodes.Switch,OpCodes.Br,OpCodes.Br_S,OpCodes.Brtrue,OpCodes.Brtrue_S,OpCodes.Brfalse,OpCodes.Brfalse_S,
        OpCodes.Beq,OpCodes.Beq_S,OpCodes.Bne_Un,OpCodes.Bne_Un_S,OpCodes.Bge,OpCodes.Bge_S,
        OpCodes.Bge_Un,OpCodes.Bge_Un_S,OpCodes.Bgt,OpCodes.Bgt_S,OpCodes.Bgt_Un,OpCodes.Bgt_Un_S,
        OpCodes.Ble,OpCodes.Ble_S,OpCodes.Ble_Un,OpCodes.Ble_Un_S,OpCodes.Blt,OpCodes.Blt_S,OpCodes.Blt_Un,OpCodes.Blt_Un_S
    }.ToDictionary(o=>o.Name,StringComparer.OrdinalIgnoreCase);

    private static bool Supported(TypeSig? sig,ModuleDef module,IlExternalCalls external)=>IlTypedStack.Type(sig,module,external)!=null;
    private static InvalidDataException Error(int line,string detail)=>new($"IL line {line}: {detail}.");
    private static bool Label(string name)=>Regex.IsMatch(name,@"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z",RegexOptions.CultureInvariant);
    private static int Integer(string value,int line)
    {
        if(value.StartsWith("0x",StringComparison.OrdinalIgnoreCase)&&uint.TryParse(value.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var hex))
            return unchecked((int)hex);
        if(int.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out int n))return n;
        throw Error(line,"expected a signed decimal or 32-bit hexadecimal integer");
    }
    private static long LongInteger(string value,int line)
    {
        if(value.StartsWith("0x",StringComparison.OrdinalIgnoreCase)&&ulong.TryParse(value.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var hex))
            return unchecked((long)hex);
        if(long.TryParse(value,NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var n))return n;
        throw Error(line,"expected a signed decimal or 64-bit hexadecimal integer");
    }
    // Exact IEEE bits may be supplied as 0x..., float32/64(0x...), or
    // a parenthesized little-endian byte list as emitted by IL disassemblers.
    private static ulong? FloatingBits(string value,int width,int line)
    {
        string wrapper=width==4?"float32(":"float64(";
        if(value.StartsWith(wrapper,StringComparison.OrdinalIgnoreCase)&&value.EndsWith(')'))
            value=value[wrapper.Length..^1].Trim();
        if(value.StartsWith("0x",StringComparison.OrdinalIgnoreCase))
        {
            if(value.Length!=2+width*2||!ulong.TryParse(value.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var bits))
                throw Error(line,"floating-point hexadecimal literal must have exactly "+width*2+" digits");
            return bits;
        }
        if(value.StartsWith('(')&&value.EndsWith(')'))
        {
            var bytes=value[1..^1].Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
            if(bytes.Length!=width)throw Error(line,"invalid floating-point byte count");
            ulong bits=0;
            for(int i=0;i<bytes.Length;i++){
                if(bytes[i].Length!=2||!byte.TryParse(bytes[i],NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out var b))throw Error(line,"invalid floating-point byte");
                bits|=(ulong)b<<(i*8);
            }
            return bits;
        }
        return null;
    }
    private static float SingleLiteral(string value,int line)
    {
        if(FloatingBits(value,4,line) is ulong bits)return BitConverter.Int32BitsToSingle(unchecked((int)bits));
        if(float.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)&&float.IsFinite(n))return n;
        throw Error(line,"expected a finite invariant float or exact IEEE 32-bit pattern");
    }
    private static double DoubleLiteral(string value,int line)
    {
        if(FloatingBits(value,8,line) is ulong bits)return BitConverter.Int64BitsToDouble(unchecked((long)bits));
        if(double.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out var n)&&double.IsFinite(n))return n;
        throw Error(line,"expected a finite invariant double or exact IEEE 64-bit pattern");
    }
    private static string StripComment(string text)
    {
        bool quoted=false,escaped=false;
        for(int i=0;i<text.Length;i++){
            char c=text[i];
            if(quoted){
                if(escaped){escaped=false;continue;}
                if(c=='\\'){escaped=true;continue;}
                if(c=='"')quoted=false;
            }else if(c=='"')quoted=true;
            else if(c=='/'&&i+1<text.Length&&text[i+1]=='/')return text[..i];
        }
        return text;
    }
    private static string StringLiteral(string value,int line)
    {
        if(value.Length<2||value[0]!='"'||value[^1]!='"')throw Error(line,"expected a quoted string literal");
        var result=new StringBuilder();
        for(int i=1;i<value.Length-1;i++){
            char c=value[i];
            if(c=='"')throw Error(line,"unescaped quote inside string");
            if(c!='\\'){
                if(char.IsControl(c))throw Error(line,"control character must be escaped");
                result.Append(c);continue;
            }
            if(++i>=value.Length-1)throw Error(line,"dangling string escape");
            char e=value[i];
            if(e is 'u' or 'U'){
                int width=e=='u'?4:8;
                if(i+width>=value.Length-1||!uint.TryParse(value.AsSpan(i+1,width),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint code))
                    throw Error(line,"invalid Unicode string escape");
                if(width==4)result.Append((char)code);
                else if(code<=0x10ffff&&code is not (>=0xd800 and <=0xdfff))result.Append(char.ConvertFromUtf32((int)code));
                else throw Error(line,"invalid Unicode scalar");
                i+=width;continue;
            }
            result.Append(e switch{'0'=>'\0','a'=>'\a','b'=>'\b','f'=>'\f','n'=>'\n','r'=>'\r','t'=>'\t','v'=>'\v','\\'=>'\\','"'=>'"','\''=>'\'',_=>throw Error(line,"unsupported string escape")});
        }
        return result.ToString();
    }
    private static FieldDef ResolveField(MethodDef target,string operand,OpCode op,int line,CancellationToken ct,ref int comparisons,IlExternalCalls external)
    {
        var module=target.Module;FieldDef? result=null;
        if(operand.StartsWith("0x",StringComparison.OrdinalIgnoreCase)){
            if(operand.Length!=10||!uint.TryParse(operand.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint token)||token>>24!=4)
                throw Error(line,"expected an existing field definition token 0x04XXXXXX");
            result=module.ResolveToken(token) as FieldDef;
        }else{
            // Exact Owner::Name, optionally with the ILSpy storage-type prefix.
            int separator=operand.LastIndexOf("::",StringComparison.Ordinal);
            if(separator<=0||separator+2>=operand.Length)throw Error(line,"expected Owner::Field or 0x04XXXXXX");
            var ownerText=operand[..separator].Trim();string fieldName=operand[(separator+2)..].Trim();
            int space=ownerText.LastIndexOfAny([' ','\t']);
            string prefix=space<0?"":ownerText[..space].Trim();string ownerName=space<0?ownerText:ownerText[(space+1)..];
            TypeDef? owner=null;
            if(ownerName==target.DeclaringType.FullName)owner=target.DeclaringType;
            else{
                foreach(var type in module.Types){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"field lookup comparison budget exceeded; use exact tokens");
                    if(type.FullName!=ownerName)continue;
                    if(owner!=null)throw Error(line,"ambiguous declaring type; use field token");
                    owner=type;
                }
            }
            if(owner!=null){
                foreach(var field in owner.Fields){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"field lookup comparison budget exceeded; use exact tokens");
                    if(field.Name.String!=fieldName)continue;
                    if(result!=null)throw Error(line,"ambiguous field name; use field token");
                    result=field;
                }
            }
            if(result!=null&&prefix.Length>0){
                var sig=result.FieldSig?.Type??throw Error(line,"field signature missing");
                if(!MatchesType(prefix,sig))throw Error(line,"field signature prefix does not match metadata");
            }
        }
        bool isStatic=op.Code is Code.Ldsfld or Code.Stsfld or Code.Ldsflda,store=op.Code is Code.Stfld or Code.Stsfld or Code.Ldflda or Code.Ldsflda;
        if(result==null||result.IsStatic!=isStatic||!IlTypedStack.IsSupportedField(target,result,store,external))
            throw Error(line,"inaccessible, unsupported or mismatched field; use an existing accessible same-module field");
        return result;
    }
    private static ITypeDefOrRef ResolveCastType(MethodDef target,string operand,Code opcode,int line,CancellationToken ct,ref int comparisons,IlExternalCalls external)
    {
        var module=target.Module;ITypeDefOrRef? result=null;
        bool? valuePrefix=null;
        if(operand.StartsWith("0x",StringComparison.OrdinalIgnoreCase)){
            if(operand.Length!=10||!uint.TryParse(operand.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint token)||token>>24 is not (1 or 2))
                throw Error(line,"expected existing TypeRef or TypeDef token (0x01XXXXXX or 0x02XXXXXX)");
            result=module.ResolveToken(token) as ITypeDefOrRef;
        }else{
            if(operand.StartsWith("class ",StringComparison.Ordinal)){valuePrefix=false;operand=operand[6..].Trim();}
            if((opcode is Code.Box or Code.Unbox_Any||IlTypedStack.ArrayTypeOpcode(opcode))&&operand.StartsWith("valuetype ",StringComparison.Ordinal)){valuePrefix=true;operand=operand[10..].Trim();}
            string? primitive=opcode is Code.Box or Code.Unbox_Any||IlTypedStack.ArrayTypeOpcode(opcode)?IlTypedStack.PrimitiveName(operand):null;
            bool scoped=operand.StartsWith('['),intrinsic=operand is "string" or "object"||primitive!=null;
            string scope="",name=operand;
            if(scoped){
                int close=operand.IndexOf(']');
                if(close<=1||close==operand.Length-1)throw Error(line,"invalid assembly-qualified cast type");
                scope=operand[1..close];name=operand[(close+1)..];
            }else if(intrinsic)name=primitive??(operand=="string"?"System.String":"System.Object");
            if(scoped||intrinsic){
                foreach(var type in module.GetTypeRefs()){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"type lookup comparison budget exceeded; use exact tokens");
                    if(type.FullName!=name||type.ResolutionScope is not AssemblyRef ar||
                        (scoped?!string.Equals(ar.Name.String,scope,StringComparison.OrdinalIgnoreCase):
                        !AssemblyNameComparer.CompareAll.Equals(ar,module.CorLibTypes.AssemblyRef)))continue;
                    if(result!=null)throw Error(line,"ambiguous cast type; use exact TypeRef token");
                    result=type;
                }
            }else{
                foreach(var type in module.GetTypes()){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"type lookup comparison budget exceeded; use exact tokens");
                    if(type.FullName!=name)continue;
                    if(result!=null)throw Error(line,"ambiguous cast type; use exact TypeDef token");
                    result=type;
                }
            }
        }
        if(result==null)throw Error(line,"cast type not found in existing metadata");
        var stackType=IlTypedStack.TypeOperand(target,result,opcode,external);
        if(valuePrefix.HasValue&&valuePrefix.Value!=stackType.IsNumeric)
            throw Error(line,"type prefix does not match the resolved operand");
        return result;
    }

    private static bool MatchesType(string text,TypeSig sig)
    {
        // Require a scope for external class names; unqualified names can
        // refer to distinct types in different assemblies.
        if(sig is ByRefSig reference)return text.EndsWith("&",StringComparison.Ordinal)&&MatchesType(text[..^1],reference.Next);
        if(sig is SZArraySig array)return array.Next.ElementType!=ElementType.SZArray&&text.EndsWith("[]",StringComparison.Ordinal)&&MatchesType(text[..^2],array.Next);
        if(sig is ClassSig cs&&cs.TypeDefOrRef is TypeRef tr&&tr.ResolutionScope is AssemblyRef ar){
            string qualified="["+ar.Name.String+"]"+tr.FullName;
            return text==qualified||text=="class "+qualified;
        }
        string alias=sig.ElementType switch{
            ElementType.Void=>"void",ElementType.Boolean=>"bool",ElementType.Char=>"char",ElementType.I1=>"int8",ElementType.U1=>"uint8",
            ElementType.I2=>"int16",ElementType.U2=>"uint16",ElementType.I4=>"int32",ElementType.U4=>"uint32",
            ElementType.I8=>"int64",ElementType.U8=>"uint64",ElementType.R4=>"float32",ElementType.R8=>"float64",
            ElementType.String=>"string",ElementType.Object=>"object",ElementType.Class=>"class "+sig.FullName,_=>sig.FullName};
        return text==alias||text==sig.FullName;
    }

    private static IMethod ResolveMethod(MethodDef target,string operand,OpCode op,int line,CancellationToken ct,ref int comparisons,IlExternalCalls external)
    {
        var module=target.Module;IMethod? result=null;
        if(operand.StartsWith("0x",StringComparison.OrdinalIgnoreCase)){
            if(operand.Length!=10||!uint.TryParse(operand.AsSpan(2),NumberStyles.AllowHexSpecifier,CultureInfo.InvariantCulture,out uint token)||token>>24 is not (6 or 10))
                throw Error(line,"expected existing MethodDef or MemberRef token (0x06XXXXXX or 0x0AXXXXXX)");
            result=module.ResolveToken(token) as IMethod;
        }else{
            // Full IL form: [instance] ReturnType Owner::Name(ParamType,...).
            // Short form omits return and instance prefix but never parameter types.
            int open=operand.IndexOf('('),separator=operand.IndexOf("::",StringComparison.Ordinal);
            if(separator<=0||open<=separator+2||!operand.EndsWith(')')||operand.IndexOf(')',open)!=operand.Length-1)
                throw Error(line,"expected Owner::Method(parameter types) or 0x06XXXXXX/0x0AXXXXXX");
            var left=operand[..separator].Trim();string name=operand[(separator+2)..open].Trim();
            int space=left.LastIndexOfAny([' ','\t']);
            string prefix=space<0?"":left[..space].Trim();string ownerName=space<0?left:left[(space+1)..];
            bool? instance=null;
            if(prefix.StartsWith("instance ",StringComparison.Ordinal)){
                instance=true;prefix=prefix[9..].Trim();
            }else if(prefix=="instance")throw Error(line,"instance prefix requires a return type");
            else if(prefix.Length>0)instance=false;
            string parameterText=operand[(open+1)..^1].Trim();
            string[] parameters=parameterText.Length==0?[]:parameterText.Split(',').Select(p=>p.Trim()).ToArray();
            if(parameters.Length>256||parameters.Any(p=>p.Length==0))throw Error(line,"invalid method parameter type list");
            bool scoped=ownerName.StartsWith('[');
            bool intrinsicOwner=ownerName is "string" or "object";
            if(scoped||intrinsicOwner){
                string scope="",typeName=ownerName;
                if(scoped){
                    int close=ownerName.IndexOf(']');
                    if(close<=1||close==ownerName.Length-1)throw Error(line,"invalid assembly-qualified owner");
                    scope=ownerName[1..close];typeName=ownerName[(close+1)..];
                }else typeName=ownerName=="string"?"System.String":"System.Object";
                foreach(var member in module.GetMemberRefs()){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"method lookup comparison budget exceeded; use exact tokens");
                    if(!member.IsMethodRef||member.Class is not TypeRef tr||tr.ResolutionScope is not AssemblyRef ar||
                        tr.FullName!=typeName||member.Name.String!=name||
                        (scoped?!string.Equals(ar.Name.String,scope,StringComparison.OrdinalIgnoreCase):
                            !AssemblyNameComparer.CompareAll.Equals(ar,module.CorLibTypes.AssemblyRef)))continue;
                    var ms=member.MethodSig;
                    if(ms==null||ms.Params.Count!=parameters.Length||(instance.HasValue&&ms.HasThis!=instance.Value)||
                        (prefix.Length>0&&!MatchesType(prefix,ms.RetType)))continue;
                    bool exact=true;
                    for(int pi=0;pi<parameters.Length;pi++){
                        if(++comparisons>1000000)throw Error(line,"method lookup comparison budget exceeded; use exact tokens");
                        if(!MatchesType(parameters[pi],ms.Params[pi])){exact=false;break;}
                    }
                    if(!exact)continue;
                    if(result!=null)throw Error(line,"ambiguous external method reference; use exact MemberRef token");
                    result=member;
                }
            }
            TypeDef? owner=null;
            if(!scoped&&!intrinsicOwner){
                owner=target.DeclaringType.FullName==ownerName?target.DeclaringType:null;
                if(owner==null)foreach(var type in module.Types){
                    ct.ThrowIfCancellationRequested();
                    if(++comparisons>1000000)throw Error(line,"method lookup comparison budget exceeded; use exact tokens");
                    if(type.FullName!=ownerName)continue;
                    if(owner!=null)throw Error(line,"ambiguous declaring type; use method token");
                    owner=type;
                }
            }
            if(owner!=null)foreach(var method in owner.Methods){
                ct.ThrowIfCancellationRequested();
                if(++comparisons>1000000)throw Error(line,"method lookup comparison budget exceeded; use exact tokens");
                var sig=method.MethodSig;
                if(method.Name.String!=name||sig==null||sig.Params.Count!=parameters.Length||
                    (instance.HasValue&&sig.HasThis!=instance.Value)||
                    (prefix.Length>0&&!MatchesType(prefix,sig.RetType)))continue;
                bool match=true;
                for(int i=0;i<parameters.Length;i++){
                    if(++comparisons>1000000)throw Error(line,"method lookup comparison budget exceeded; use exact tokens");
                    if(!MatchesType(parameters[i],sig.Params[i])){match=false;break;}
                }
                if(!match)continue;
                if(result!=null)throw Error(line,"ambiguous method signature; use exact method token");
                result=method;
            }
        }
        if(result==null)
            throw Error(line,"method reference not found; use exact existing method signature or token");
        if(op.Code==Code.Newobj)IlTypedStack.ConstructionType(target,result,external);
        else IlTypedStack.CallReceiver(target,result,op.Code==Code.Callvirt,external);
        return result;
    }

    private static void CheckTarget(MethodDef target,IlExternalCalls external,CancellationToken ct)
    {
        if(!target.HasBody||target.IsConstructor||target.DeclaringType.IsInterface||target.DeclaringType.IsValueType||
            target.HasGenericParameters||!IlTypedStack.ReceiverAllowed(target)||target.IsPinvokeImpl||!target.IsIL||!target.IsManaged||
            target.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute")||
            GeneratedCodeMerger.StateMachineKind(target)!=null)
            throw new InvalidDataException("IL editor supports ordinary managed, nongeneric, non-constructor methods on classes.");
        var sig=target.MethodSig;
        if(sig==null||sig.IsVarArg||sig.ParamsAfterSentinel?.Count>0||
            !(sig.RetType.ElementType==ElementType.Void||Supported(sig.RetType,target.Module,external))||sig.Params.Any(p=>!IlTypedStack.ParameterSupported(p,target.Module,external)))
            throw new InvalidDataException("IL editor supports only void, numeric, string, object, resolved non-generic reference classes or supported single-dimensional array signatures and bounded managed reference parameters.");
        var body=target.Body;
        if(body.Variables.Count>256||body.Variables.Any(l=>!Supported(l.Type,target.Module,external))||
            body.Variables.Count>0&&!body.InitLocals||body.Instructions.Count>MaxInstructions)
            throw new InvalidDataException("IL editor requires existing initialized supported locals and at most 10,000 instructions.");
        IlTypedStack.CheckRegions(target,ct,external);
        int switchTargets=0;HashSet<Instruction>? originalInstructions=null;
        foreach(var i in body.Instructions){
            ct.ThrowIfCancellationRequested();
            if(!Allowed.ContainsKey(i.OpCode.Name))throw new InvalidDataException("The original method contains an instruction outside the IL editor subset. Use the C# editor or a supported method.");
            if(i.OpCode.Code==Code.Switch){
                if(i.Operand is not IList<Instruction> branches||branches.Count>MaxSwitchTargets||
                    (switchTargets+=branches.Count)>MaxTotalSwitchTargets)
                    throw new InvalidDataException("Original switch table missing or exceeds the target limit.");
                originalInstructions??=body.Instructions.ToHashSet();
                foreach(var branch in branches){
                    ct.ThrowIfCancellationRequested();
                    if(branch==null||!originalInstructions.Contains(branch))throw new InvalidDataException("Original switch has an invalid destination.");
                }
            }
            if(i.OpCode.Code is Code.Castclass or Code.Isinst or Code.Box or Code.Unbox_Any||IlTypedStack.ArrayTypeOpcode(i.OpCode.Code)){
                if(i.Operand is not ITypeDefOrRef type)throw new InvalidDataException("Original cast target missing.");
                IlTypedStack.TypeOperand(target,type,i.OpCode.Code,external);
            }
            if(i.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj){
                if(i.Operand is not IMethod method)throw new InvalidDataException("Original call operand missing.");
                if(i.OpCode.Code==Code.Newobj)IlTypedStack.ConstructionType(target,method,external);
                else IlTypedStack.CallReceiver(target,method,i.OpCode.Code==Code.Callvirt,external);
            }
        }
    }

    private static void Assemble(MethodDef target,string source,CancellationToken ct,IlExternalCalls external)
    {
        if(source.Length>MaxSource)throw new InvalidDataException("IL source exceeds 100,000 characters.");
        var body=target.Body;
        var labels=new Dictionary<string,Instruction>(StringComparer.Ordinal);
        var pending=new List<(Instruction Inst,string Label,int Line)>();
        var pendingSwitches=new List<(Instruction Inst,string[] Labels,int Line)>();
        int switchTargetCount=0;
        var originalHandlers=body.ExceptionHandlers.Select(e=>(e.HandlerType,Token:e.CatchType?.MDToken.Raw)).ToArray();
        var clauses=new List<(ExceptionHandlerType Kind,ITypeDefOrRef? Type,string TryStart,string TryEnd,string HandlerStart,string HandlerEnd,string? FilterStart,int Line)>();
        var instructions=new List<Instruction>();
        var fieldCache=new Dictionary<(Code,string),FieldDef>();int fieldComparisons=0;
        var methodCache=new Dictionary<(Code,string),IMethod>();int methodComparisons=0;
        var typeCache=new Dictionary<(Code,string),ITypeDefOrRef>();int typeComparisons=0;
        string? waitingLabel=null;
        var lines=source.Replace("\r\n","\n").Replace('\r','\n').Split('\n');
        for(int i=0;i<lines.Length;i++)
        {
            ct.ThrowIfCancellationRequested();int line=i+1;
            var text=StripComment(lines[i]).Trim();
            if(text.Length==0)continue;
            if(text.StartsWith(".eh ",StringComparison.OrdinalIgnoreCase)){
                if(waitingLabel!=null||clauses.Count>=IlTypedStack.MaxHandlers)throw Error(line,"invalid exception directive or handler limit");
                var eh=text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
                bool catchClause=eh.Length==10&&eh[1]=="catch";
                bool cleanupClause=eh.Length==9&&eh[1] is "finally" or "fault";
                bool filterClause=eh.Length==11&&eh[1]=="filter";
                int st=catchClause?3:2,handler=filterClause?8:st+4;
                if(!(catchClause||cleanupClause||filterClause)||eh[st]!="try"||eh[st+2]!="to"||
                    (filterClause&&(eh[6]!="filter"||!Label(eh[7])))||eh[handler]!="handler"||
                    !Label(eh[st+1])||!(Label(eh[st+3])||eh[st+3]=="@end")||
                    !Label(eh[handler+1])||!(Label(eh[handler+2])||eh[handler+2]=="@end"))
                    throw Error(line,"expected .eh catch TOKEN / finally / fault / filter with try start to end, optional filter start, handler start end");
                ITypeDefOrRef? catchType=null;
                if(catchClause){
                    catchType=ResolveCastType(target,eh[2],Code.Castclass,line,ct,ref typeComparisons,external);
                    IlTypedStack.CatchValue(target,catchType,external);
                }
                var kind=eh[1] switch{"catch"=>ExceptionHandlerType.Catch,"finally"=>ExceptionHandlerType.Finally,
                    "fault"=>ExceptionHandlerType.Fault,_=>ExceptionHandlerType.Filter};
                clauses.Add((kind,catchType,eh[st+1],eh[st+3],eh[handler+1],eh[handler+2],filterClause?eh[7]:null,line));
                continue;
            }
            var labelMatch=Regex.Match(text,@"\A([A-Za-z_][A-Za-z0-9_]{0,63})\s*:(?!:)",RegexOptions.CultureInvariant);
            if(labelMatch.Success)
            {
                string label=labelMatch.Groups[1].Value;
                if(!Label(label)||labels.ContainsKey(label)||waitingLabel!=null)throw Error(line,"invalid or duplicate label");
                waitingLabel=label;text=text[labelMatch.Length..].Trim();
                if(text.Length==0)continue;
            }
            if(instructions.Count>=MaxInstructions)throw Error(line,"instruction limit exceeded");
            var parts=text.Split((char[]?)null,2,StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
            if(!Allowed.TryGetValue(parts[0],out var op))throw Error(line,"unsupported opcode "+parts[0]);
            string operand=parts.Length==2?parts[1]:"";
            Instruction inst;
            Parameter Argument(int index,bool store=false)
            {
                if(index<0||index>=target.Parameters.Count)throw Error(line,"argument index out of range");
                var parameter=target.Parameters[index];
                if(parameter.IsHiddenThisParameter&&!store&&IlTypedStack.ReceiverAllowed(target))return parameter;
                if(!parameter.IsNormalMethodParameter||!IlTypedStack.ParameterSupported(parameter.Type,target.Module,external))throw Error(line,"argument type or receiver store unsupported");
                return parameter;
            }
            Local Variable(int index)
            {
                if(index<0||index>=body.Variables.Count)throw Error(line,"local index out of range");
                return body.Variables[index];
            }
            int ArgIndex(string value)
            {
                if(value.Length==0)throw Error(line,"missing argument operand");
                if(int.TryParse(value,NumberStyles.None,CultureInfo.InvariantCulture,out var index))return index;
                var matches=target.Parameters.Where(p=>p.IsNormalMethodParameter&&p.Name==value).ToArray();
                if(matches.Length!=1)throw Error(line,"use an exact argument name or numeric IL argument index");
                return matches[0].Index;
            }
            int LocalIndex(string value)=>Integer(value.StartsWith("V_",StringComparison.OrdinalIgnoreCase)?value[2..]:value,line);
            if(op.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget)
            {
                if(!Label(operand))throw Error(line,"expected a branch label");
                // All short branches are widened, so arbitrary valid insertions
                // cannot overflow an original 8-bit relative displacement.
                if(op.OperandType==OperandType.ShortInlineBrTarget)op=Allowed[op.Name[..^2]];
                inst=new Instruction(op);pending.Add((inst,operand,line));
            }
            else if(op.Code==Code.Switch)
            {
                // The disassembler can emit a table on several lines. Only this
                // opcode accepts continuation lines; no other instruction is swallowed.
                var table=new StringBuilder(operand);
                bool closed=operand.Contains(')');
                while(!closed)
                {
                    ct.ThrowIfCancellationRequested();
                    if(i+1>=lines.Length)throw Error(line,"unterminated switch table; expected (label, label)");
                    string next=StripComment(lines[i+1]).Trim();
                    if(next.Length>0&&!Regex.IsMatch(next,@"\A[A-Za-z0-9_,()\s]+\z",RegexOptions.CultureInvariant))
                        throw Error(line,"unterminated or malformed switch table");
                    i++;table.Append(' ').Append(next);
                    closed=next.Contains(')');
                }
                string list=table.ToString().Trim();
                if(list.Length<2||list[0]!='('||list[^1]!=')'||list.IndexOf(')',1)!=list.Length-1)
                    throw Error(line,"expected switch target list (label, label)");
                string inner=list[1..^1].Trim();
                string[] names=inner.Length==0?[]:inner.Split(',').Select(x=>x.Trim()).ToArray();
                if(names.Length>MaxSwitchTargets||(switchTargetCount+=names.Length)>MaxTotalSwitchTargets)
                    throw Error(line,"switch target limit exceeded");
                foreach(var name in names){
                    ct.ThrowIfCancellationRequested();
                    if(!Label(name))throw Error(line,"invalid switch target label");
                }
                inst=new Instruction(op);pendingSwitches.Add((inst,names,line));
            }
            else if(op.Code is Code.Ldc_I4 or Code.Ldc_I4_S)
            {
                int n=Integer(operand,line);
                if(op.Code==Code.Ldc_I4_S&&n is <sbyte.MinValue or >sbyte.MaxValue)throw Error(line,"ldc.i4.s requires -128 to 127");
                inst=new Instruction(OpCodes.Ldc_I4,n);
            }
            else if(op.Code==Code.Ldc_I8)inst=new Instruction(op,LongInteger(operand,line));
            else if(op.Code==Code.Ldc_R4)inst=new Instruction(op,SingleLiteral(operand,line));
            else if(op.Code==Code.Ldc_R8)inst=new Instruction(op,DoubleLiteral(operand,line));
            else if(op.Code==Code.Ldstr)inst=new Instruction(op,StringLiteral(operand,line));
            else if(op.Code is Code.Ldfld or Code.Stfld or Code.Ldsfld or Code.Stsfld or Code.Ldflda or Code.Ldsflda){
                if(!fieldCache.TryGetValue((op.Code,operand),out var field))
                    fieldCache[(op.Code,operand)]=field=ResolveField(target,operand,op,line,ct,ref fieldComparisons,external);
                inst=new Instruction(op,field);
            }
            else if(op.Code is Code.Castclass or Code.Isinst or Code.Box or Code.Unbox_Any||IlTypedStack.ArrayTypeOpcode(op.Code)){
                if(!typeCache.TryGetValue((op.Code,operand),out var type))
                    typeCache[(op.Code,operand)]=type=ResolveCastType(target,operand,op.Code,line,ct,ref typeComparisons,external);
                inst=new Instruction(op,type);
            }
            else if(op.Code is Code.Call or Code.Callvirt or Code.Newobj){
                if(!methodCache.TryGetValue((op.Code,operand),out var callee))
                    methodCache[(op.Code,operand)]=callee=ResolveMethod(target,operand,op,line,ct,ref methodComparisons,external);
                inst=new Instruction(op,callee);
            }
            else if(op.Code is Code.Ldarga or Code.Ldarga_S)
                inst=new Instruction(OpCodes.Ldarga,Argument(ArgIndex(operand),true));
            else if(op.Code is Code.Ldloca or Code.Ldloca_S)
                inst=new Instruction(OpCodes.Ldloca,Variable(LocalIndex(operand)));
            else if(op.Code is Code.Ldarg or Code.Ldarg_S or Code.Starg or Code.Starg_S)
                inst=new Instruction(op.Code is Code.Ldarg or Code.Ldarg_S?OpCodes.Ldarg:OpCodes.Starg,Argument(ArgIndex(operand),op.Code is Code.Starg or Code.Starg_S));
            else if(op.Code is Code.Ldloc or Code.Ldloc_S or Code.Stloc or Code.Stloc_S)
                inst=new Instruction(op.Code is Code.Ldloc or Code.Ldloc_S?OpCodes.Ldloc:OpCodes.Stloc,Variable(LocalIndex(operand)));
            else
            {
                if(operand.Length!=0)throw Error(line,"unexpected operand");
                int arg=op.Code switch{Code.Ldarg_0=>0,Code.Ldarg_1=>1,Code.Ldarg_2=>2,Code.Ldarg_3=>3,_=>-1};
                int local=op.Code switch{Code.Ldloc_0 or Code.Stloc_0=>0,Code.Ldloc_1 or Code.Stloc_1=>1,Code.Ldloc_2 or Code.Stloc_2=>2,Code.Ldloc_3 or Code.Stloc_3=>3,_=>-1};
                if(arg>=0)Argument(arg);if(local>=0)Variable(local);
                inst=new Instruction(op);
            }
            instructions.Add(inst);
            if(waitingLabel!=null){labels.Add(waitingLabel,inst);waitingLabel=null;}
        }
        if(waitingLabel!=null)throw new InvalidDataException("A label must identify an actual instruction.");
        if(instructions.Count==0)throw new InvalidDataException("Enter an IL method body.");
        foreach(var (inst,label,line) in pending)
        {
            ct.ThrowIfCancellationRequested();
            if(!labels.TryGetValue(label,out var destination))throw Error(line,"unknown branch label "+label);
            inst.Operand=destination;
        }
        foreach(var (inst,names,line) in pendingSwitches)
        {
            var destinations=new Instruction[names.Length];
            for(int j=0;j<names.Length;j++){
                ct.ThrowIfCancellationRequested();
                if(!labels.TryGetValue(names[j],out var destination))throw Error(line,"unknown switch label "+names[j]);
                destinations[j]=destination;
            }
            inst.Operand=destinations;
        }
        if(originalHandlers.Length!=0&&(originalHandlers.Length!=clauses.Count||
            originalHandlers.Where((old,j)=>old.HandlerType!=clauses[j].Kind||old.Token!=clauses[j].Type?.MDToken.Raw).Any()))
            throw new InvalidDataException("Existing exception handler count, order, kind and catch tokens must be preserved; include all .eh directives.");
        body.Instructions.Clear();foreach(var inst in instructions)body.Instructions.Add(inst);
        body.ExceptionHandlers.Clear();
        foreach(var clause in clauses){
            ct.ThrowIfCancellationRequested();
            Instruction? Boundary(string name,bool end=false){
                if(end&&name=="@end")return null;
                if(!labels.TryGetValue(name,out var dest))throw Error(clause.Line,"unknown exception boundary "+name);
                return dest;
            }
            body.ExceptionHandlers.Add(new ExceptionHandler(clause.Kind){
                CatchType=clause.Type,TryStart=Boundary(clause.TryStart),TryEnd=Boundary(clause.TryEnd,true),
                HandlerStart=Boundary(clause.HandlerStart),HandlerEnd=Boundary(clause.HandlerEnd,true),
                FilterStart=clause.FilterStart==null?null:Boundary(clause.FilterStart)});
        }
        body.MaxStack=checked((ushort)IlControlFlow.Verify(target,ct,false));
        IlTypedStack.Verify(target,ct,external);
        body.KeepOldMaxStack=false;
    }

    internal static CompilationEngine.Result Patch(string path,string fingerprint,int token,string source,CancellationToken ct)
    {
        if(token>>>24!=6||(token&0xffffff)==0)throw new InvalidDataException("Select a method definition token.");
        ct.ThrowIfCancellationRequested();
        using var guard=File.OpenRead(path);
        if(guard.Length>AssemblySnapshot.MaxModuleBytes)throw new InvalidDataException("Assembly exceeds the IL editing size limit.");
        if(!string.Equals(Convert.ToHexString(OperationIO.Hash(guard,ct)),fingerprint,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Original assembly changed.");
        long bytes=0;
        using var module=AssemblySnapshot.Open(path,fingerprint,ref bytes,ct);
        if(!module.IsILOnly||module.Assembly==null||module.Assembly.PublicKey.Data.Length!=0||module.IsStrongNameSigned)
            throw new InvalidDataException("Only unsigned IL-only assemblies are supported.");
        if(module.ResolveToken((uint)token) is not MethodDef target)throw new InvalidDataException("Method definition not found.");
        using var external=new IlExternalCalls(module,path,ct);
        CheckTarget(target,external,ct);
        guard.Position=0;var interop=InteropMetadata.Capture(guard,ct);
        guard.Position=0;var fields=FieldMetadata.Capture(guard,ct);
        guard.Position=0;var references=ReferenceMetadata.Capture(guard,ct);
        var rva=module.GetTypes().SelectMany(t=>t.Fields).Where(f=>f.HasFieldRVA).Select(f=>(f.MDToken.Raw,f.InitialValue,f.FullName,Aligned:(uint)f.RVA%GeneratedCodeMerger.KnownDataAlignment(f)==0)).ToArray();
        if(rva.Any(f=>f.InitialValue==null))throw new InvalidDataException("Original RVA field data cannot be read.");
        Assemble(target,source,ct,external);
        using var output=new MemoryStream();
        var options=new ModuleWriterOptions(module);options.MetadataOptions.Flags|=MetadataFlags.PreserveRids;
        ct.ThrowIfCancellationRequested();module.Write(output,options);ct.ThrowIfCancellationRequested();
        var image=output.ToArray();
        using(var stream=new MemoryStream(image,false))InteropMetadata.Verify(interop,stream,ct);
        using(var stream=new MemoryStream(image,false))FieldMetadata.Verify(fields,stream,ct);
        using(var stream=new MemoryStream(image,false))ReferenceMetadata.Verify(references,stream,ct);
        using var written=ModuleDefMD.Load(image);
        if(written.ResolveToken((uint)token) is not MethodDef edited||edited.FullName!=target.FullName||
            edited.Attributes!=target.Attributes||edited.ImplAttributes!=target.ImplAttributes||
            PointerSignatures.MethodKey(edited.MethodSig)!=PointerSignatures.MethodKey(target.MethodSig))
            throw new InvalidDataException("Edited method identity or signature changed.");
        GeneratedCodeMerger.VerifyBody(target,edited,ct);IlControlFlow.Verify(edited,ct);IlTypedStack.Verify(edited,ct,external);
        if(!target.Body.ExceptionHandlers.Select(e=>e.CatchType?.MDToken.Raw).SequenceEqual(edited.Body.ExceptionHandlers.Select(e=>e.CatchType?.MDToken.Raw)))
            throw new InvalidDataException("Edited catch type did not preserve its exact metadata token.");
        for(int i=0;i<target.Body.Instructions.Count;i++){
            ct.ThrowIfCancellationRequested();
            if(target.Body.Instructions[i].Operand is FieldDef field&&
                (edited.Body.Instructions[i].Operand is not FieldDef after||field.MDToken.Raw!=after.MDToken.Raw))
                throw new InvalidDataException("An edited field operand did not preserve its exact definition token.");
            if(target.Body.Instructions[i].Operand is ITypeDefOrRef type&&
                (edited.Body.Instructions[i].Operand is not ITypeDefOrRef afterType||type.MDToken.Raw!=afterType.MDToken.Raw))
                throw new InvalidDataException("An edited cast operand did not preserve its exact metadata token.");
            if(target.Body.Instructions[i].Operand is IMethod callee&&
                (edited.Body.Instructions[i].Operand is not IMethod afterMethod||callee.MDToken.Raw!=afterMethod.MDToken.Raw))
                throw new InvalidDataException("An edited method operand did not preserve its exact metadata token.");
        }
        guard.Position=0;using(var baseline=ModuleDefMD.Load(guard))OriginalMethodVerifier.Verify(baseline,written,(uint)token,ct);
        foreach(var f in rva)
        {
            ct.ThrowIfCancellationRequested();
            if(written.ResolveToken(f.Raw) is not FieldDef field||field.FullName!=f.FullName||field.InitialValue==null||!field.InitialValue.SequenceEqual(f.InitialValue!)||f.Aligned&&(uint)field.RVA%GeneratedCodeMerger.KnownDataAlignment(field)!=0)
                throw new InvalidDataException("Original RVA field data changed.");
        }
        ct.ThrowIfCancellationRequested();
        external.EnsureUnchanged();
        return new(image,[],0);
    }
}

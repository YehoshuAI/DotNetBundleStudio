using System.Text.RegularExpressions;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;

namespace DotNetBundleStudio;

// Conservative metadata edits. No execution, no imports, no public renames,
// no virtual contract changes and no deleting referenced definitions.
internal static class StructuralEditor
{
    internal static CompilationEngine.Result Patch(string path,string hash,int token,string operation,string value,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(operation is not ("rename" or "visibility" or "addMethod" or "addField" or "delete"))
            throw new InvalidDataException("Unsupported structural operation.");
        if(operation is "rename" or "addMethod" or "addField")
        {
            if(value.Length is <1 or >128||!Regex.IsMatch(value,@"\A[A-Za-z_][A-Za-z0-9_]*\z",RegexOptions.CultureInvariant)||
                Microsoft.CodeAnalysis.CSharp.SyntaxFacts.GetKeywordKind(value)!=Microsoft.CodeAnalysis.CSharp.SyntaxKind.None)
                throw new InvalidDataException("Enter an ordinary C# identifier (letters, digits and underscore).");
        }
        if(operation=="delete"&&value!="DELETE")throw new InvalidDataException("Type DELETE to confirm removal.");
        long bytes=0;
        using var module=AssemblySnapshot.Open(path,hash,ref bytes,ct);
        if(!module.IsILOnly||module.Assembly==null||module.Assembly.PublicKey.Data.Length!=0||module.IsStrongNameSigned||module.Assembly.Modules.Count!=1)
            throw new InvalidDataException("Structural editing requires an unsigned, single-module IL assembly.");
        var types=module.GetTypes().ToArray();
        if(types.Length>10000||types.Sum(t=>(long)t.Methods.Count+t.Fields.Count)>100000)
            throw new InvalidDataException("Structural edit exceeds the definition limit.");
        if(module.Assembly.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.CompilerServices.InternalsVisibleToAttribute")&&(operation is "rename" or "delete"))
            throw new InvalidDataException("Rename/delete is disabled for assemblies with friend-assembly declarations.");
        var definition=module.ResolveToken((uint)token);
        if(definition==null||definition.MDToken.ToInt32()!=token)
            throw new InvalidDataException("Select a valid definition.");
        TypeDef owner=definition switch{TypeDef t=>t,MethodDef m=>m.DeclaringType,FieldDef f=>f.DeclaringType,_=>throw new InvalidDataException("Select a class, method or field.")};
        bool OrdinaryClass(TypeDef t)=>!t.IsGlobalModuleType&&!t.IsValueType&&!t.IsInterface&&!t.HasGenericParameters&&
            !t.IsNested&&t.IsAutoLayout&&!t.IsSerializable&&!t.IsImport&&t.BaseType?.FullName=="System.Object"&&
            !t.CustomAttributes.Any(a=>a.TypeFullName is "System.Runtime.CompilerServices.CompilerGeneratedAttribute" or "System.SerializableAttribute");
        if(!OrdinaryClass(owner))throw new InvalidDataException("Structural edits are limited to ordinary top-level non-generic auto-layout classes.");
        bool OrdinaryMethod(MethodDef m)=>m.IsPrivate&&!m.IsConstructor&&!m.IsSpecialName&&!m.IsVirtual&&!m.HasGenericParameters&&m.HasBody&&
            m.IsIL&&m.IsManaged&&!m.IsPinvokeImpl&&!m.IsInternalCall&&m.Overrides.Count==0&&m.CustomAttributes.Count==0&&
            !owner.Properties.Any(p=>p.GetMethods.Contains(m)||p.SetMethods.Contains(m)||p.OtherMethods.Contains(m))&&
            !owner.Events.Any(e=>e.AddMethod==m||e.RemoveMethod==m||e.InvokeMethod==m||e.OtherMethods.Contains(m));
        bool OrdinaryField(FieldDef f)=>f.IsPrivate&&f.IsStatic&&!f.IsLiteral&&!f.IsInitOnly&&!f.HasFieldRVA&&f.CustomAttributes.Count==0&&!f.IsSpecialName;
        bool IsCollision(string name)=>owner.Methods.Any(m=>m.Name==name)||owner.Fields.Any(f=>f.Name==name)||owner.Properties.Any(p=>p.Name==name)||owner.Events.Any(e=>e.Name==name)||owner.NestedTypes.Any(t=>t.Name==name);
        var oldName=definition switch{TypeDef t=>t.Name.String,MethodDef m=>m.Name.String,FieldDef f=>f.Name.String,_=>""};
        bool removing=operation=="delete";
        if(operation is "rename" or "delete")
        {
            if(definition is MethodDef m&&!OrdinaryMethod(m)||definition is FieldDef f&&!OrdinaryField(f)||
                definition is TypeDef t&&(t.IsPublic||t.NestedTypes.Count!=0||t.CustomAttributes.Count!=0||removing&&(t.Methods.Count!=0||t.Fields.Count!=0||t.Properties.Count!=0||t.Events.Count!=0||t.Interfaces.Count!=0)))
                throw new InvalidDataException("Only private ordinary methods, private mutable static fields and internal ordinary classes can be renamed; deletion is limited to unused private methods, static fields or empty internal classes.");
            // Ref rows with this name can represent indirect references; do not
            // guess resolution, including generic instantiations and aliases.
            if(definition is TypeDef&&module.GetTypeRefs().Any(r=>r.Name==oldName)||
                module.GetMemberRefs().Any(r=>r.Name==oldName))
                throw new InvalidDataException("An indirect metadata reference may target this definition. Edit rejected.");
            long instructions=0;
            foreach(var type in types)
            foreach(var method in type.Methods)
            {
                ct.ThrowIfCancellationRequested();
                if(!method.HasBody)continue;
                foreach(var i in method.Body.Instructions)
                {
                    if(++instructions>5_000_000)throw new InvalidDataException("Structural reference scan limit exceeded.");
                    if((instructions&1023)==0)ct.ThrowIfCancellationRequested();
                    if(i.OpCode.Code==Code.Ldstr&&i.Operand is string text&&text.Contains(oldName,StringComparison.Ordinal))
                        throw new InvalidDataException("Potential reflection/name-based usage detected. Edit rejected.");
                    if(removing&&method!=definition&&i.Operand is IMDTokenProvider operand&&
                        (ReferenceEquals(operand,definition)||operand.MDToken.Raw==(uint)token))
                        throw new InvalidDataException("Definition is referenced by another method. Delete rejected.");
                }
            }
            if(removing&&definition is TypeDef){
                var analysis=MethodAnalysis.Analyze(path,hash,token,ct);
                if(analysis.incomingTotal!=0)throw new InvalidDataException("Class is referenced. Delete rejected.");
            }
            if(removing&&definition is MethodDef deleteMethod&&module.EntryPoint==deleteMethod)
                throw new InvalidDataException("Cannot delete the entry point.");
        }
        using var input=File.OpenRead(path);
        if(!string.Equals(Convert.ToHexString(OperationIO.Hash(input,ct)),hash,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Original assembly changed.");
        if(operation is "rename" or "delete")
        {
            // Serialized custom-attribute arguments can name a type/member
            // without an IL operand (including assembly/module attributes).
            input.Position=0;
            using var pe=new PEReader(input,PEStreamOptions.LeaveOpen);
            var md=pe.GetMetadataReader();
            var needle=Encoding.UTF8.GetBytes(oldName);
            var seen=new HashSet<BlobHandle>();
            long checkedBytes=0;int checkedRows=0;
            foreach(var handle in md.CustomAttributes)
            {
                ct.ThrowIfCancellationRequested();
                if(++checkedRows>100000)throw new InvalidDataException("Custom attribute scan limit exceeded.");
                var blob=md.GetCustomAttribute(handle).Value;
                if(!seen.Add(blob))continue;
                var raw=md.GetBlobBytes(blob);
                if((checkedBytes+=raw.Length)>64L*1024*1024)throw new InvalidDataException("Custom attribute scan size limit exceeded.");
                if(raw.AsSpan().IndexOf(needle)>=0)
                    throw new InvalidDataException("Potential serialized custom attribute name reference detected. Edit rejected.");
            }
        }
        input.Position=0;var refs=ReferenceMetadata.Capture(input,ct);
        input.Position=0;var fields=FieldMetadata.Capture(input,ct);
        input.Position=0;var interop=InteropMetadata.Capture(input,ct);
        // Affected field metadata is verified separately below; other field
        // rows, layout, and all old reference identities must remain exact.
        if(definition is FieldDef&&operation is "rename" or "visibility" or "delete")fields.Remove(token);
        if(removing)interop.Remove(token);
        if(removing&&definition is MethodDef dm)foreach(var parameter in dm.ParamDefs)interop.Remove(parameter.MDToken.ToInt32());
        object? added=null;
        switch(operation)
        {
            case "rename":
                if(value==oldName)throw new InvalidDataException("Choose a different name.");
                if(definition is TypeDef t){
                    if(types.Any(x=>x.Namespace==t.Namespace&&x.Name==value))throw new InvalidDataException("Type name already exists.");
                    t.Name=value;
                }else{
                    if(IsCollision(value))throw new InvalidDataException("Member name already exists.");
                    if(definition is MethodDef m)m.Name=value;else ((FieldDef)definition).Name=value;
                }
                break;
            case "visibility":
                if(value!="internal")throw new InvalidDataException("Only widening private visibility to internal is supported.");
                if(definition is MethodDef m2&&OrdinaryMethod(m2))m2.Attributes=(m2.Attributes&~MethodAttributes.MemberAccessMask)|MethodAttributes.Assembly;
                else if(definition is FieldDef f2&&OrdinaryField(f2))f2.Attributes=(f2.Attributes&~FieldAttributes.FieldAccessMask)|FieldAttributes.Assembly;
                else throw new InvalidDataException("Only private ordinary methods or mutable static fields can be widened.");
                break;
            case "addMethod":
                if(definition is not TypeDef||IsCollision(value))throw new InvalidDataException("Select a class and a unique member name.");
                var method=new MethodDefUser(value,MethodSig.CreateStatic(module.CorLibTypes.Int32),MethodImplAttributes.IL|MethodImplAttributes.Managed,
                    MethodAttributes.Private|MethodAttributes.Static|MethodAttributes.HideBySig){Body=new CilBody()};
                method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
                owner.Methods.Add(method);added=method;break;
            case "addField":
                if(definition is not TypeDef||IsCollision(value))throw new InvalidDataException("Select a class and a unique member name.");
                var field=new FieldDefUser(value,new FieldSig(module.CorLibTypes.Int32),FieldAttributes.Private|FieldAttributes.Static);
                owner.Fields.Add(field);added=field;break;
            case "delete":
                if(definition is MethodDef m3)owner.Methods.Remove(m3);
                else if(definition is FieldDef f3)owner.Fields.Remove(f3);
                else if(definition is TypeDef t3)module.Types.Remove(t3);
                else throw new InvalidDataException("Unsupported delete target.");
                break;
        }
        var expectedTypes=types.Where(t=>!(removing&&ReferenceEquals(t,definition))).Select(t=>(t.MDToken.Raw,t.FullName,t.Attributes)).ToArray();
        var expectedMethods=types.SelectMany(t=>t.Methods).Where(m=>m!=added).ToArray();
        var expectedFields=types.SelectMany(t=>t.Fields).Where(f=>f!=added).ToArray();
        using var output=new MemoryStream();var options=new ModuleWriterOptions(module);
        options.MetadataOptions.Flags|=MetadataFlags.PreserveRids;
        ct.ThrowIfCancellationRequested();module.Write(output,options);ct.ThrowIfCancellationRequested();
        var image=output.ToArray();
        using(var stream=new MemoryStream(image,false))ReferenceMetadata.Verify(refs,stream,ct);
        using(var stream=new MemoryStream(image,false))FieldMetadata.Verify(fields,stream,ct);
        using(var stream=new MemoryStream(image,false))InteropMetadata.Verify(interop,stream,ct);
        using var after=ModuleDefMD.Load(image);
        foreach(var t in expectedTypes){
            ct.ThrowIfCancellationRequested();
            if(after.ResolveToken(t.Raw) is not TypeDef current||current.FullName!=t.FullName||current.Attributes!=t.Attributes)
                throw new InvalidDataException("Original type identity changed after writing.");
        }
        foreach(var m in expectedMethods){
            ct.ThrowIfCancellationRequested();
            if(after.ResolveToken(m.MDToken.Raw) is not MethodDef current||current.FullName!=m.FullName||current.Attributes!=m.Attributes||current.ImplAttributes!=m.ImplAttributes||
                current.DeclaringType.MDToken.Raw!=m.DeclaringType.MDToken.Raw)
                throw new InvalidDataException("Original method identity changed after writing.");
            GeneratedCodeMerger.VerifyBody(m,current,ct);
        }
        foreach(var f in expectedFields){
            ct.ThrowIfCancellationRequested();
            if(after.ResolveToken(f.MDToken.Raw) is not FieldDef current||current.FullName!=f.FullName||current.Attributes!=f.Attributes||
                current.DeclaringType.MDToken.Raw!=f.DeclaringType.MDToken.Raw)
                throw new InvalidDataException("Original field identity changed after writing.");
        }
        if(removing&&definition is TypeDef&&after.GetTypes().Any(t=>t.FullName==owner.FullName))
            throw new InvalidDataException("Writer did not remove the selected class.");
        var actualOwner=after.ResolveToken(owner.MDToken.Raw) as TypeDef;
        if(removing&&definition is not TypeDef&&actualOwner!=null&&(actualOwner.Methods.Any(m=>m.MDToken.Raw==(uint)token)||actualOwner.Fields.Any(f=>f.MDToken.Raw==(uint)token)))
            throw new InvalidDataException("Writer did not remove the selected definition.");
        if(operation=="addMethod"&&(actualOwner==null||!actualOwner.Methods.Any(m=>m.Name==value&&m.IsPrivate&&m.IsStatic&&m.MethodSig.RetType.ElementType==ElementType.I4)))
            throw new InvalidDataException("Added method could not be verified.");
        if(operation=="addField"&&(actualOwner==null||!actualOwner.Fields.Any(f=>f.Name==value&&f.IsPrivate&&f.IsStatic&&f.FieldSig.Type.ElementType==ElementType.I4)))
            throw new InvalidDataException("Added field could not be verified.");
        ct.ThrowIfCancellationRequested();
        return new(image,[],0);
    }
}

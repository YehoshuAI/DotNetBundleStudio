using dnlib.DotNet;
using dnlib.DotNet.Emit;
using System.Text.RegularExpressions;

namespace DotNetBundleStudio;

/// <summary>Clones compiler-created artifacts into the destination module without
/// copying the synthetic context class itself. All definitions are allocated
/// before signatures and bodies are imported, including cyclic references.</summary>
internal sealed class GeneratedCodeMerger : ImportMapper
{
    private readonly ModuleDef module;
    private readonly TypeDef patchType;
    private readonly MethodDef target;
    private readonly MethodDef replacement;
    private readonly CancellationToken ct;
    private readonly Dictionary<TypeDef, TypeDef> types = new();
    private readonly Dictionary<MethodDef, MethodDef> methods = new();
    private readonly Dictionary<FieldDef, FieldDef> fields = new();
    private readonly List<(MethodDef Source, MethodDef Destination)> generatedMethods = new();
    private readonly List<(FieldDef Source, FieldDef Destination)> generatedFields = new();
    private readonly List<(TypeDef Source, TypeDef Destination)> generatedTypes = new();
    private const int MaxDataBytes = 16 * 1024 * 1024;
    private int generatedDataBytes;
    private const string Generated = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    internal GeneratedCodeMerger(ModuleDef module, TypeDef patchType, MethodDef target, MethodDef replacement,
        IReadOnlyDictionary<string, FieldDef> fieldMap, IReadOnlyDictionary<string, MethodDef> methodMap,
        Func<IMethod, string> methodKey, CancellationToken ct)
    {
        this.module = module;
        this.patchType = patchType;
        this.target = target;
        this.replacement = replacement;
        this.ct = ct;
        types.Add(patchType, target.DeclaringType);
        methods.Add(replacement, target);
        foreach (var f in patchType.Fields)
        {
            if (!fieldMap.TryGetValue(f.Name.String,out var original)) throw Unsupported("unexpected field on synthetic context");
            var from=LayoutContracts.ReadFixed(f);
            var to=LayoutContracts.ReadFixed(original);
            if (from!=null && to!=null && LayoutContracts.SameFixed(from,to))
            {
                types.Add(from.Holder,to.Holder);
                fields.Add(from.Element,to.Element);
            }
            else if (from!=null || to!=null || f.FieldSig.Type.FullName!=original.FieldSig.Type.FullName)
                throw Unsupported("contextual field signature");
            fields.Add(f,original);
        }
        foreach (var m in patchType.Methods)
        {
            if (m == replacement) continue;
            if (methodMap.TryGetValue(methodKey(m), out var original))
                methods.Add(m, original);
            else if (m.IsInstanceConstructor || m.IsStaticConstructor && patchType.Fields.Any(FieldContracts.HasDecimalConstant)) continue; // never copied, no mapped constructor
            else if (IsGenerated(m.CustomAttributes) && m.Name.String.StartsWith("<", StringComparison.Ordinal))
                AllocateMethod(m, target.DeclaringType, unique: true);
            else throw Unsupported("unexpected method on synthetic context");
        }
        foreach (var nested in patchType.NestedTypes)
            if (!types.ContainsKey(nested)) AllocateType(nested, target.DeclaringType);
        foreach (var additional in patchType.Module.Types.Where(t => t != patchType && !t.IsGlobalModuleType))
        {
            if (additional.Name == "<PrivateImplementationDetails>")
            {
                AllocateDataHolder(additional);
                continue;
            }
            if (IsInlineArray(additional))
            {
                AllocateType(additional, null);
                continue;
            }
            if (!additional.IsNotPublic || !additional.IsSealed || additional.Namespace.String != "" ||
                !(additional.Name.String.StartsWith("<>f__AnonymousType", StringComparison.Ordinal) ||
                  additional.Name.String is "<>z__ReadOnlyArray`1" or "<>z__ReadOnlySingleElementList`1" or "<>z__ReadOnlyList`1") ||
                !IsGenerated(additional.CustomAttributes))
                throw Unsupported("unsupported top-level generated type " + additional.Name);
            AllocateType(additional, null);
        }
        if (generatedTypes.Count > 128 || generatedMethods.Count > 1024 || generatedFields.Count > 4096)
            throw Unsupported("generated member limit exceeded");
    }

    private static InvalidDataException Unsupported(string detail) => new("Generated code cannot be merged safely: " + detail + ".");
    private static bool IsGenerated(CustomAttributeCollection attributes) => attributes.Any(a => a.TypeFullName == Generated);

    private static string UniqueName(string name, Func<string, bool> occupied)
    {
        if (!occupied(name)) return name;
        // Keep Roslyn's generated-name prefix. Never reuse a previously generated
        // definition, as its body or capture layout may differ.
        for (int n = 1; n <= 10000; n++)
        {
            int arity = name.LastIndexOf('`');
            var candidate = arity < 0 ? name + "__DBS" + n : name[..arity] + "__DBS" + n + name[arity..];
            if (!occupied(candidate)) return candidate;
        }
        throw Unsupported("generated name collision limit");
    }

    private static bool IsInlineArray(TypeDef type)
    {
        var match = Regex.Match(type.Name.String, @"^<>y__InlineArray([1-9][0-9]*)`1$");
        if (!match.Success) return false;
        var attribute = type.CustomAttributes.SingleOrDefault(a => a.TypeFullName == "System.Runtime.CompilerServices.InlineArrayAttribute");
        if (!type.IsNotPublic || !type.IsSealed || type.Namespace.String != "" ||
            type.BaseType?.FullName != "System.ValueType" || type.IsExplicitLayout ||
            type.GenericParameters.Count != 1 || type.Fields.Count != 1 || type.Methods.Count != 0 ||
            type.NestedTypes.Count != 0 || type.HasEvents || type.HasProperties || type.Interfaces.Count != 0 ||
            !int.TryParse(match.Groups[1].Value, out var length) || length is < 1 or > 65536 ||
            attribute?.ConstructorArguments.Count != 1 || attribute.ConstructorArguments[0].Value is not int n || n != length ||
            type.Fields[0].Name != "_element0" || type.Fields[0].IsStatic || type.Fields[0].FieldSig.Type is not GenericVar variable || variable.Number != 0)
            throw Unsupported("invalid compiler inline-array layout");
        return true;
    }

    private static (int Size, int Alignment)? DataLayout(TypeDef type)
    {
        var match = Regex.Match(type.Name.String, @"^__StaticArrayInitTypeSize=([1-9][0-9]*)(?:_Align=([1-9][0-9]*))?$");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out var size) || size > MaxDataBytes)
            return null;
        int alignment = 1;
        if (match.Groups[2].Success && !int.TryParse(match.Groups[2].Value, out alignment)) return null;
        if (alignment is not (1 or 2 or 4 or 8 or 16) || !type.IsNestedAssembly || !type.IsExplicitLayout ||
            !type.IsSealed || type.BaseType?.FullName != "System.ValueType" || type.ClassLayout?.ClassSize != size ||
            type.ClassLayout.PackingSize != alignment || type.Fields.Count != 0 || type.Methods.Count != 0 ||
            type.GenericParameters.Count != 0 || type.NestedTypes.Count != 0 || type.Interfaces.Count != 0 ||
            type.HasProperties || type.HasEvents || type.HasDeclSecurities)
            return null;
        return (size, alignment);
    }

    private static (int Size, int Alignment)? RvaLayout(FieldDef field)
    {
        if (field.FieldSig.Type is CorLibTypeSig primitive)
        {
            int size = primitive.ElementType switch {
                ElementType.I1 or ElementType.U1 => 1, ElementType.I2 or ElementType.U2 => 2,
                ElementType.I4 or ElementType.U4 => 4, ElementType.I8 or ElementType.U8 => 8, _ => 0 };
            return size == 0 ? null : (size, size);
        }
        if (field.FieldSig.Type is ValueTypeSig value && value.TypeDefOrRef.ResolveTypeDef() is { } type &&
            type.DeclaringType == field.DeclaringType)
            return DataLayout(type);
        return null;
    }

    internal static int KnownDataAlignment(FieldDef field) => RvaLayout(field)?.Alignment ?? 1;

    private void AllocateDataHolder(TypeDef source)
    {
        ct.ThrowIfCancellationRequested();
        if (!source.IsNotPublic || !source.IsSealed || source.Namespace.String != "" ||
            source.BaseType?.FullName != "System.Object" || source.GenericParameters.Count != 0 ||
            !IsGenerated(source.CustomAttributes) || source.HasProperties || source.HasEvents ||
            source.HasDeclSecurities || source.IsExplicitLayout || source.Interfaces.Count != 0 ||
            source.Fields.Count > 4096 || source.NestedTypes.Count > 128)
            throw Unsupported("invalid compiler static-data container");
        var name = UniqueName(source.Name.String, n => module.Types.Any(t => t.Namespace == source.Namespace && t.Name.String == n));
        var destination = new TypeDefUser(source.Namespace, name) { Attributes = source.Attributes };
        module.Types.Add(destination);
        types.Add(source, destination);
        generatedTypes.Add((source, destination));

        // Empty explicit-layout value types describe the exact size and
        // alignment of a compiler blob. No executable code or user fields
        // are accepted in these carriers.
        foreach (var nested in source.NestedTypes)
        {
            ct.ThrowIfCancellationRequested();
            if (DataLayout(nested) == null) throw Unsupported("invalid static-data carrier " + nested.Name);
            var copy = new TypeDefUser(nested.Namespace, nested.Name) { Attributes = nested.Attributes };
            destination.NestedTypes.Add(copy);
            types.Add(nested, copy);
            generatedTypes.Add((nested, copy));
        }
        foreach (var field in source.Fields)
        {
            ct.ThrowIfCancellationRequested();
            var layout = RvaLayout(field);
            var bytes = field.InitialValue;
            if (!field.IsStatic || !field.IsInitOnly || !field.IsAssembly || !field.HasFieldRVA ||
                field.HasConstant || field.HasMarshalType || field.HasImplMap || layout == null || bytes == null ||
                bytes.Length != layout.Value.Size || bytes.Length > MaxDataBytes - generatedDataBytes)
                throw Unsupported("invalid or oversized compiler RVA field " + field.Name);
            generatedDataBytes += bytes.Length;
            var copy = new FieldDefUser(field.Name) { Attributes = field.Attributes, InitialValue = (byte[])bytes.Clone() };
            destination.Fields.Add(copy);
            fields.Add(field, copy);
            generatedFields.Add((field, copy));
        }
        foreach (var method in source.Methods)
        {
            // Roslyn emits these small generic helpers for inline-array
            // collection expressions. Other container code remains rejected.
            if (!method.IsStatic || !method.IsAssembly || method.Name.String is not
                ("InlineArrayAsSpan" or "InlineArrayAsReadOnlySpan" or "InlineArrayElementRef" or "InlineArrayFirstElementRef"))
                throw Unsupported("unsupported static-data helper " + method.Name);
            AllocateMethod(method, destination, unique: false);
        }
    }

    internal void VerifyData(ModuleDefMD output)
    {
        foreach (var (source, destination) in generatedFields.Where(f => f.Source.HasFieldRVA))
        {
            ct.ThrowIfCancellationRequested();
            var field = output.Types.SingleOrDefault(t => t.FullName == destination.DeclaringType.FullName)?
                .Fields.SingleOrDefault(f => f.Name == destination.Name);
            if (field == null || !field.HasFieldRVA || field.RVA == 0 || field.InitialValue == null ||
                !field.InitialValue.SequenceEqual(source.InitialValue) ||
                RvaLayout(field) is not { } layout || (uint)field.RVA % layout.Alignment != 0 ||
                field.Attributes != source.Attributes || field.DeclaringType.FullName != destination.DeclaringType.FullName)
                throw Unsupported("written static data failed byte/layout verification");
        }
    }

    private void AllocateType(TypeDef s, TypeDef? parent)
    {
        ct.ThrowIfCancellationRequested();
        bool collectionEnumerator = s.Name == "Enumerator" && s.DeclaringType?.Name.String is
            ("<>z__ReadOnlyArray`1" or "<>z__ReadOnlySingleElementList`1" or "<>z__ReadOnlyList`1") && s.IsSealed && s.IsNested &&
            s.BaseType?.FullName is ("System.Object" or "System.ValueType");
        if ((!IsGenerated(s.CustomAttributes) && s.DeclaringType == patchType) ||
            !s.Name.String.StartsWith("<", StringComparison.Ordinal) && !collectionEnumerator ||
            s.HasEvents || s.IsExplicitLayout || s.HasDeclSecurities || generatedTypes.Count >= 128)
            throw Unsupported("unsupported generated nested type " + s.Name);
        var siblings = parent == null ? module.Types : parent.NestedTypes;
        var name = UniqueName(s.Name.String, n => siblings.Any(t => t.Namespace == s.Namespace && t.Name.String == n));
        var d = new TypeDefUser(s.Namespace, name) { Attributes = s.Attributes };
        siblings.Add(d);
        foreach (var parameter in s.GenericParameters)
            d.GenericParameters.Add(new GenericParamUser(parameter.Number, parameter.Flags, parameter.Name));
        types.Add(s, d);
        generatedTypes.Add((s, d));
        foreach (var f in s.Fields)
        {
            if (f.HasFieldRVA || f.HasConstant || f.HasMarshalType || f.HasImplMap) throw Unsupported("unsupported generated field metadata");
            var copy = new FieldDefUser(f.Name) { Attributes = f.Attributes };
            d.Fields.Add(copy);
            fields.Add(f, copy);
            generatedFields.Add((f, copy));
        }
        foreach (var m in s.Methods) AllocateMethod(m, d, unique: false);
        foreach (var nested in s.NestedTypes) AllocateType(nested, d);
    }

    private void AllocateMethod(MethodDef s, TypeDef owner, bool unique)
    {
        ct.ThrowIfCancellationRequested();
        if (!s.HasBody || s.HasImplMap || s.HasDeclSecurities || generatedMethods.Count >= 1024)
            throw Unsupported("unsupported generated method " + s.Name);
        var name = unique ? UniqueName(s.Name.String, n => owner.Methods.Any(m => m.Name.String == n)) : s.Name.String;
        var d = new MethodDefUser(name) { Attributes = s.Attributes, ImplAttributes = s.ImplAttributes };
        owner.Methods.Add(d);
        foreach (var parameter in s.GenericParameters)
            d.GenericParameters.Add(new GenericParamUser(parameter.Number, parameter.Flags, parameter.Name));
        methods.Add(s, d);
        generatedMethods.Add((s, d));
    }

    public override ITypeDefOrRef? Map(ITypeDefOrRef source)
    {
        if (source is TypeDef def && types.TryGetValue(def, out var mapped)) return mapped;
        if (source is TypeRef reference && reference.DefinitionAssembly is { } assembly &&
            AssemblyNameComparer.CompareAll.Equals(assembly, module.Assembly))
            return module.GetTypes().SingleOrDefault(t => t.FullName == reference.FullName)
                ?? throw Unsupported("unresolved original type " + reference.FullName);
        return null;
    }
    public override IMethod? Map(MethodDef source) => methods.GetValueOrDefault(source);
    public override IField? Map(FieldDef source) => fields.GetValueOrDefault(source);

    private Importer ImporterFor(MethodDef? method = null) =>
        new(module, ImporterOptions.TryToUseDefs, method == null ? default : GenericParamContext.Create(method), this);

    private Importer ImporterForType(TypeDef type) =>
        new(module, ImporterOptions.TryToUseDefs, new GenericParamContext(type), this);

    internal static string? StateMachineKind(MethodDef method)
    {
        var kinds = method.CustomAttributes.Where(IsStateMachineAttribute).Select(a => a.TypeFullName).ToArray();
        if (kinds.Length > 1) throw Unsupported("ambiguous state-machine metadata");
        return kinds.SingleOrDefault();
    }
    private static bool IsStateMachineAttribute(CustomAttribute a) => a.TypeFullName is
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute" or
        "System.Runtime.CompilerServices.IteratorStateMachineAttribute" or
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute";

    internal void Merge()
    {
        // Pass 2: import declaration signatures after all definitions exist.
        foreach (var (s, d) in generatedTypes)
        {
            ct.ThrowIfCancellationRequested();
            var scoped = ImporterForType(d);
            CopyGenericParameters(s.GenericParameters, d.GenericParameters, scoped);
            d.BaseType = s.BaseType == null ? null : scoped.Import(s.BaseType);
            if (s.ClassLayout != null) d.ClassLayout = new ClassLayoutUser(s.ClassLayout.PackingSize, s.ClassLayout.ClassSize);
            foreach (var iface in s.Interfaces)
            {
                var copy = new InterfaceImplUser(scoped.Import(iface.Interface));
                CopyAttributes(iface.CustomAttributes, copy.CustomAttributes, scoped);
                d.Interfaces.Add(copy);
            }
            CopyAttributes(s.CustomAttributes, d.CustomAttributes, scoped);
        }
        foreach (var (s, d) in generatedFields)
        {
            ct.ThrowIfCancellationRequested();
            var scoped = ImporterForType(d.DeclaringType);
            d.FieldSig = scoped.Import(s.FieldSig) ?? throw Unsupported("field signature");
            CopyAttributes(s.CustomAttributes, d.CustomAttributes, scoped);
        }
        foreach (var (s, d) in generatedMethods)
        {
            ct.ThrowIfCancellationRequested();
            var scoped = ImporterFor(d);
            d.MethodSig = scoped.Import(s.MethodSig) ?? throw Unsupported("method signature");
            CopyGenericParameters(s.GenericParameters, d.GenericParameters, scoped);
            foreach (var param in s.ParamDefs)
            {
                if (param.HasMarshalType) throw Unsupported("generated parameter metadata");
                var copy = new ParamDefUser(param.Name, param.Sequence, param.Attributes);
                if (param.Constant != null) copy.Constant = new ConstantUser(param.Constant.Value, param.Constant.Type);
                CopyAttributes(param.CustomAttributes, copy.CustomAttributes, scoped);
                d.ParamDefs.Add(copy);
            }
            d.Parameters.UpdateParameterTypes();
            CopyAttributes(s.CustomAttributes, d.CustomAttributes, scoped);
        }
        // Pass 3: associations, interface overrides and executable bodies.
        foreach (var (s, d) in generatedTypes)
        {
            var scoped = ImporterForType(d);
            foreach (var p in s.Properties)
            {
                if (p.HasConstant) throw Unsupported("generated property constant");
                var copy = new PropertyDefUser(p.Name, scoped.Import(p.PropertySig), p.Attributes);
                foreach (var m in p.GetMethods) copy.GetMethods.Add(methods[m]);
                foreach (var m in p.SetMethods) copy.SetMethods.Add(methods[m]);
                foreach (var m in p.OtherMethods) copy.OtherMethods.Add(methods[m]);
                CopyAttributes(p.CustomAttributes, copy.CustomAttributes, scoped);
                d.Properties.Add(copy);
            }
        }
        foreach (var (s, d) in generatedMethods)
        {
            var scoped = ImporterFor(d);
            foreach (var ov in s.Overrides)
                d.Overrides.Add(new MethodOverride((IMethodDefOrRef)scoped.Import(ov.MethodBody),
                    (IMethodDefOrRef)scoped.Import(ov.MethodDeclaration)));
            d.Body = CloneBody(s, d, scoped);
        }
        target.Body = CloneBody(replacement, target, ImporterFor(target));
        IlControlFlow.Verify(target,ct,false);
        foreach(var (_, generated) in generatedMethods) if(generated.HasBody) IlControlFlow.Verify(generated,ct,false);
        // Preserve unrelated original attributes, replacing only state-machine links.
        for (int i = target.CustomAttributes.Count - 1; i >= 0; i--)
            if (IsStateMachineAttribute(target.CustomAttributes[i])) target.CustomAttributes.RemoveAt(i);
        foreach (var a in replacement.CustomAttributes.Where(IsStateMachineAttribute))
            target.CustomAttributes.Add(CloneAttribute(a, ImporterFor(target)));
    }

    /// <summary>Round-trip verification of transplanted IL. This is a
    /// structural comparison, not a general-purpose IL type/stack verifier.</summary>
    internal void VerifyBodies(ModuleDefMD output)
    {
        if (output.ResolveToken(target.MDToken.Raw) is not MethodDef verified)
            throw Unsupported("edited method missing after writing");
        VerifyBody(target, verified, ct);
        IlControlFlow.Verify(verified,ct);
        if (generatedMethods.Count == 0) return;
        var owners = output.GetTypes().ToLookup(t => t.FullName, StringComparer.Ordinal);
        foreach (var (_, destination) in generatedMethods)
        {
            ct.ThrowIfCancellationRequested();
            var matches = owners[destination.DeclaringType.FullName].SelectMany(t => t.Methods)
                .Where(m => m.FullName == destination.FullName).Take(2).ToArray();
            if (matches.Length != 1) throw Unsupported("generated method identity changed after writing");
            VerifyBody(destination, matches[0], ct);
            if(matches[0].HasBody)IlControlFlow.Verify(matches[0],ct);
        }
    }

    internal static void VerifyBody(MethodDef expected, MethodDef actual, CancellationToken ct)
    {
        if (expected.Body == null || actual.Body == null)
        {
            if (expected.Body != actual.Body) throw Unsupported("method body presence changed");
            return;
        }
        var a = expected.Body;
        var b = actual.Body;
        if (a.Instructions.Count != b.Instructions.Count || a.Variables.Count != b.Variables.Count ||
            a.ExceptionHandlers.Count != b.ExceptionHandlers.Count ||
            a.Variables.Count != 0 && a.InitLocals != b.InitLocals ||
            !a.Variables.Select(l => PointerSignatures.TypeKey(l.Type)).SequenceEqual(b.Variables.Select(l => PointerSignatures.TypeKey(l.Type))))
            throw Unsupported("method body layout changed after writing");
        var ai = a.Instructions.Select((x,i) => (x,i)).ToDictionary(x => x.x, x => x.i);
        var bi = b.Instructions.Select((x,i) => (x,i)).ToDictionary(x => x.x, x => x.i);
        int Index(Dictionary<Instruction,int> map, Instruction? instruction, bool allowEnd = false)
        {
            if (instruction == null && allowEnd) return map.Count;
            if (instruction == null || !map.TryGetValue(instruction, out int i))
                throw Unsupported("invalid IL instruction reference");
            return i;
        }
        string? Scope(IType? t) => t?.DefinitionAssembly?.FullNameToken;
        bool EqualOperand(object? x, object? y) => (x,y) switch
        {
            (MethodSig m, MethodSig n) => PointerSignatures.MethodKey(m) == PointerSignatures.MethodKey(n),
            (Instruction m, Instruction n) => Index(ai,m) == Index(bi,n),
            (IList<Instruction> m, IList<Instruction> n) => m.Select(i => Index(ai,i)).SequenceEqual(n.Select(i => Index(bi,i))),
            (Local m, Local n) => m.Index == n.Index && m.Index >= 0 && m.Index < a.Variables.Count &&
                ReferenceEquals(a.Variables[m.Index],m) && ReferenceEquals(b.Variables[n.Index],n),
            (Parameter m, Parameter n) => m.Index == n.Index && m.Index >= 0 && m.Index < expected.Parameters.Count &&
                ReferenceEquals(expected.Parameters[m.Index],m) && ReferenceEquals(actual.Parameters[n.Index],n),
            (MemberRef { IsFieldRef: true } m, IField n) => m.FullName == n.FullName && Scope(m.DeclaringType) == Scope(n.DeclaringType) && (!PointerSignatures.HasSensitiveSignature(m.FieldSig.Type) && !PointerSignatures.HasSensitiveSignature(n.FieldSig.Type) || PointerSignatures.TypeKey(m.FieldSig.Type) == PointerSignatures.TypeKey(n.FieldSig.Type)),
            (IField m, MemberRef { IsFieldRef: true } n) => m.FullName == n.FullName && Scope(m.DeclaringType) == Scope(n.DeclaringType) && (!PointerSignatures.HasSensitiveSignature(m.FieldSig.Type) && !PointerSignatures.HasSensitiveSignature(n.FieldSig.Type) || PointerSignatures.TypeKey(m.FieldSig.Type) == PointerSignatures.TypeKey(n.FieldSig.Type)),
            (IMethod m, IMethod n) => m.FullName == n.FullName && Scope(m.DeclaringType) == Scope(n.DeclaringType) &&
                (!PointerSignatures.HasSensitiveSignature(m.MethodSig) && !PointerSignatures.HasSensitiveSignature(n.MethodSig) || PointerSignatures.MethodKey(m.MethodSig) == PointerSignatures.MethodKey(n.MethodSig)),
            (IField m, IField n) => m.FullName == n.FullName && Scope(m.DeclaringType) == Scope(n.DeclaringType) && (!PointerSignatures.HasSensitiveSignature(m.FieldSig.Type) && !PointerSignatures.HasSensitiveSignature(n.FieldSig.Type) || PointerSignatures.TypeKey(m.FieldSig.Type) == PointerSignatures.TypeKey(n.FieldSig.Type)),
            (IType m, IType n) => m.FullName == n.FullName && Scope(m) == Scope(n) &&
                (m is not TypeSpec mt || n is not TypeSpec nt || PointerSignatures.TypeKey(mt.TypeSig) == PointerSignatures.TypeKey(nt.TypeSig)),
            (float m, float n) => BitConverter.SingleToInt32Bits(m) == BitConverter.SingleToInt32Bits(n),
            (double m, double n) => BitConverter.DoubleToInt64Bits(m) == BitConverter.DoubleToInt64Bits(n),
            _ => Equals(x,y)
        };
        for (int i = 0; i < a.Instructions.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (a.Instructions[i].OpCode.Code != b.Instructions[i].OpCode.Code ||
                !EqualOperand(a.Instructions[i].Operand,b.Instructions[i].Operand))
                throw Unsupported("IL instruction changed after writing (" + expected.Name + ", instruction " + i + ")");
        }
        foreach (var (x,y) in a.ExceptionHandlers.Zip(b.ExceptionHandlers))
        {
            int ts = Index(ai,x.TryStart), te = Index(ai,x.TryEnd,true);
            int hs = Index(ai,x.HandlerStart), he = Index(ai,x.HandlerEnd,true);
            if (ts >= te || hs >= he || x.HandlerType != y.HandlerType ||
                ts != Index(bi,y.TryStart) || te != Index(bi,y.TryEnd,true) ||
                hs != Index(bi,y.HandlerStart) || he != Index(bi,y.HandlerEnd,true) ||
                (x.FilterStart == null) != (y.FilterStart == null) ||
                x.FilterStart != null && (Index(ai,x.FilterStart) >= hs || Index(ai,x.FilterStart) != Index(bi,y.FilterStart)) ||
                !EqualOperand(x.CatchType,y.CatchType))
                throw Unsupported("exception handler changed after writing");
        }
    }

    private static void CopyGenericParameters(IList<GenericParam> source, IList<GenericParam> destination, Importer importer)
    {
        for (int i = 0; i < source.Count; i++)
        {
            var original = source[i];
            var copy = destination[i];
            foreach (var constraint in original.GenericParamConstraints)
            {
                var imported = new GenericParamConstraintUser(importer.Import(constraint.Constraint));
                CopyAttributes(constraint.CustomAttributes, imported.CustomAttributes, importer);
                copy.GenericParamConstraints.Add(imported);
            }
            CopyAttributes(original.CustomAttributes, copy.CustomAttributes, importer);
        }
    }

    private static void CopyAttributes(CustomAttributeCollection source, CustomAttributeCollection destination, Importer importer)
    {
        foreach (var a in source) destination.Add(CloneAttribute(a, importer));
    }
    private static CustomAttribute CloneAttribute(CustomAttribute a, Importer importer)
    {
        if (a.IsRawBlob) throw Unsupported("opaque generated attribute");
        CAArgument CloneArgument(CAArgument arg)
        {
            object? value = arg.Value switch
            {
                TypeSig t => importer.Import(t),
                ITypeDefOrRef t => importer.Import(t),
                IList<CAArgument> args => args.Select(CloneArgument).ToList(),
                null or string or UTF8String or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double => arg.Value,
                _ => throw Unsupported("generated attribute argument")
            };
            return new CAArgument(importer.Import(arg.Type), value);
        }
        return new CustomAttribute((ICustomAttributeType)importer.Import(a.Constructor),
            a.ConstructorArguments.Select(CloneArgument),
            a.NamedArguments.Select(n => new CANamedArgument(n.IsField, importer.Import(n.Type), n.Name, CloneArgument(n.Argument))));
    }

    private CilBody CloneBody(MethodDef source, MethodDef destination, Importer importer)
    {
        var original = source.Body;
        original.SimplifyMacros(source.Parameters);
        var body = new CilBody { InitLocals = original.InitLocals, MaxStack = original.MaxStack };
        var locals = new Dictionary<Local, Local>();
        foreach (var local in original.Variables)
        {
            ct.ThrowIfCancellationRequested();
            var copy = new Local(importer.Import(local.Type) ?? throw Unsupported("local type"));
            body.Variables.Add(copy);
            locals.Add(local, copy);
        }
        var map = new Dictionary<Instruction, Instruction>();
        foreach (var instruction in original.Instructions)
        {
            ct.ThrowIfCancellationRequested();
            object? operand = instruction.Operand switch
            {
                Parameter parameter => destination.Parameters[parameter.Index],
                Local local => locals[local],
                MemberRef { IsFieldRef: true } member => ImportField(member, importer),
                IMethod called => ImportMethod(called, importer),
                IField field => ImportField(field, importer),
                MethodSig signature when instruction.OpCode == OpCodes.Calli && PointerSignatures.SupportedCallSite(signature) =>
                    importer.Import(signature) ?? throw Unsupported("calli signature"),
                IType type => importer.Import(type) ?? throw Unsupported("type operand"),
                null or string or int or long or float or double or byte or sbyte or Instruction or IList<Instruction> => instruction.Operand,
                _ => throw Unsupported("IL operand")
            };
            var copy = new Instruction(instruction.OpCode, operand);
            map.Add(instruction, copy);
            body.Instructions.Add(copy);
        }
        foreach (var copy in body.Instructions)
        {
            if (copy.Operand is Instruction branch) copy.Operand = map[branch];
            else if (copy.Operand is IList<Instruction> branches) copy.Operand = branches.Select(x => map[x]).ToArray();
        }
        foreach (var handler in original.ExceptionHandlers)
        {
            ct.ThrowIfCancellationRequested();
            body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
            {
                TryStart = map[handler.TryStart],
                TryEnd = handler.TryEnd == null ? null : map[handler.TryEnd],
                HandlerStart = map[handler.HandlerStart],
                HandlerEnd = handler.HandlerEnd == null ? null : map[handler.HandlerEnd],
                FilterStart = handler.FilterStart == null ? null : map[handler.FilterStart],
                CatchType = handler.CatchType == null ? null : importer.Import(handler.CatchType)
            });
        }
        body.SimplifyBranches();
        body.OptimizeBranches();
        return body;
    }
    private TypeDef? SourceDefinition(ITypeDefOrRef? reference)
    {
        if (reference is TypeSpec spec && spec.TypeSig is GenericInstSig generic)
            reference = generic.GenericType.TypeDefOrRef;
        if (reference is TypeDef def && def.Module == patchType.Module) return def;
        return null;
    }
    private IMethod ImportMethod(IMethod called, Importer importer)
    {
        if (called is MethodDef def && def.Module == patchType.Module)
            return methods.TryGetValue(def, out var mapped) ? mapped : throw Unsupported("unmapped helper method " + def.Name);
        if (called is MethodSpec spec)
            return new MethodSpecUser((IMethodDefOrRef)ImportMethod(spec.Method, importer),
                importer.Import(spec.GenericInstMethodSig));
        if (called is MemberRef member && member.DeclaringType?.DefinitionAssembly?.Name == patchType.Module.Assembly.Name)
        {
            var declaring = SourceDefinition(member.DeclaringType);
            var candidates = declaring?.Methods.Where(m => m.Name == member.Name &&
                new SigComparer().Equals(m.MethodSig, member.MethodSig)).ToArray();
            var original = candidates?.Length == 1 ? candidates[0] : null;
            if (original == null || !methods.TryGetValue(original, out var mapped))
                throw Unsupported("unmapped generic method " + member.Name);
            return new MemberRefUser(module, mapped.Name, importer.Import(member.MethodSig),
                importer.Import((ITypeDefOrRef)member.Class));
        }
        return importer.Import(called) ?? throw Unsupported("method operand");
    }
    private IField ImportField(IField field, Importer importer)
    {
        if (field is FieldDef def && def.Module == patchType.Module)
            return fields.TryGetValue(def, out var mapped) ? mapped : throw Unsupported("unmapped helper field " + def.Name);
        if (field is MemberRef member && member.DeclaringType?.DefinitionAssembly?.Name == patchType.Module.Assembly.Name)
        {
            var declaring = SourceDefinition(member.DeclaringType);
            var candidates = declaring?.Fields.Where(f => f.Name == member.Name &&
                new SigComparer().Equals(f.FieldSig, member.FieldSig)).ToArray();
            var original = candidates?.Length == 1 ? candidates[0] : null;
            if (original == null || !fields.TryGetValue(original, out var mapped))
                throw Unsupported("unmapped generic field " + member.Name);
            return new MemberRefUser(module, mapped.Name, importer.Import(member.FieldSig),
                importer.Import((ITypeDefOrRef)member.Class));
        }
        return importer.Import(field) ?? throw Unsupported("field operand");
    }
}

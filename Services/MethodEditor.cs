using Microsoft.CodeAnalysis;
using dnlib.DotNet;
using dnlib.DotNet.Writer;
using dnlib.DotNet.Emit;
using System.Globalization;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace DotNetBundleStudio;

internal static class MethodEditor
{
    internal static CompilationEngine.Result Patch(string path, string hash, int token, string source, CancellationToken ct)
    {
        using var guard = File.OpenRead(path);
        if (ResourceInspector.Fingerprint(path) != hash) throw new InvalidDataException("Original assembly changed.");
        using var module = ModuleDefMD.Load(path);
        if (!module.IsILOnly || module.Assembly == null || module.Assembly.PublicKey.Data.Length != 0 || module.IsStrongNameSigned)
            throw new InvalidDataException("Only unsigned IL-only assemblies are supported in this preview.");
        if (module.ResolveToken((uint)token) is not MethodDef target || !target.HasBody || target.DeclaringType.IsInterface || target.DeclaringType.IsEnum)
            throw new InvalidDataException("Select a supported method with an IL body.");
        const string unmanagedEntry = "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute";
        const string skipLocals = "System.Runtime.CompilerServices.SkipLocalsInitAttribute";
        bool unmanagedTarget = target.CustomAttributes.Any(a => a.TypeFullName == unmanagedEntry);
        bool explicitSkipLocals = target.CustomAttributes.Any(a => a.TypeFullName == skipLocals);
        bool skipLocalsContext = explicitSkipLocals || module.CustomAttributes.Any(a => a.TypeFullName == skipLocals) ||
            target.DeclaringType.Properties.Any(p => (p.GetMethod == target || p.SetMethod == target) && p.CustomAttributes.Any(a => a.TypeFullName == skipLocals)) ||
            target.DeclaringType.Events.Any(e => (e.AddMethod == target || e.RemoveMethod == target) && e.CustomAttributes.Any(a => a.TypeFullName == skipLocals));
        for (TypeDef? owner = target.DeclaringType; owner != null; owner = owner.DeclaringType)
            skipLocalsContext |= owner.CustomAttributes.Any(a => a.TypeFullName == skipLocals);

        if (source.Length > 100000) throw new InvalidDataException("Source too large.");
        bool structTarget = target.DeclaringType.IsValueType;
        bool constructorTarget = target.IsConstructor;
        if(target.IsStaticConstructor && target.DeclaringType.Fields.Any(FieldContracts.HasDecimalConstant))
            throw new InvalidDataException("Static constructors with decimal constant initializers are not supported.");
        bool refStructTarget = structTarget && target.DeclaringType.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsByRefLikeAttribute");
        const string unscoped = "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute";
        static bool UnscopedReceiver(MethodDef m) =>
            m.CustomAttributes.Any(a => a.TypeFullName == "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute") ||
            m.DeclaringType.Properties.Any(p => p.GetMethod == m &&
                p.CustomAttributes.Any(a => a.TypeFullName == "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute"));
        bool unscopedTarget = UnscopedReceiver(target);

        bool accessorTarget = AccessorSource.IsAccessor(target);
        if (unmanagedTarget && (!target.IsStatic || constructorTarget || accessorTarget || target.HasGenericParameters ||
            target.DeclaringType.HasGenericParameters))
            throw new InvalidDataException("Unsupported unmanaged entry-point declaration.");
        var accessorBacking = accessorTarget ? AccessorSource.BackingField(target) : null;
        if (accessorTarget) source = AccessorSource.Normalize(source, target);
        if (unscopedTarget && (!structTarget || target.IsStatic || constructorTarget ||
            accessorTarget && !target.DeclaringType.Properties.Any(p => p.GetMethod == target && p.SetMethod == null &&
                RefElement(target.MethodSig.RetType) != null && p.CustomAttributes.Any(a => a.TypeFullName == unscoped))))
            throw new InvalidDataException("Unsupported UnscopedRef receiver contract.");
        bool initTarget = accessorTarget && IsInitSetter(target);
        bool realInit = initTarget && target.Parameters.Count(p => p.IsNormalMethodParameter) == 1 &&
            target.Parameters.Single(p => p.IsNormalMethodParameter).Name == "value";
        if (accessorTarget && (target.MethodSig.RetType is ModifierSig && RefElement(target.MethodSig.RetType) == null && !initTarget || target.Overrides.Count != 0 && target.Name.String.Contains('.')))
            throw new InvalidDataException("Unsupported accessor signature or explicit interface accessor.");
        ct.ThrowIfCancellationRequested();
        var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp14), cancellationToken: ct).GetCompilationUnitRoot();
        // Parse the member inside a synthetic class, preserving using directives separately.
        if (root.DescendantTokens().Any(t => t.IsKind(SyntaxKind.IdentifierToken) && (t.ValueText is "__Patch" or "__StudioExplicitMethod" or "__StudioInterfaceCheck" or "__StudioAccessor" or "__StudioOperator" or "__StudioInit" or "set___StudioInit" || t.ValueText.StartsWith("__StudioCastCheck", StringComparison.Ordinal) || t.ValueText.StartsWith("__StudioLayoutField", StringComparison.Ordinal) ||
            t.ValueText == AccessorSource.FieldAlias && accessorBacking == null)))
            throw new InvalidDataException("The synthetic patch type is not available to edited code.");
        var usings = string.Join("\n", root.Usings.Select(x => x.ToFullString()));
        var memberText = source.Remove(0, root.Usings.Count == 0 ? 0 : root.Usings.Last().FullSpan.End);
        // The decompiler emits only the block for a selected accessor token.
        // Reconstruct its signature from the original metadata below.
        var wrapper = CSharpSyntaxTree.ParseText("class __Patch {\n" +
            (accessorTarget ? "void __StudioAccessor() " : "") + memberText + "\n}").GetCompilationUnitRoot();
        if (wrapper.Members.Count != 1 || wrapper.Members[0] is not ClassDeclarationSyntax cls || cls.Members.Count != 1 || wrapper.ContainsDiagnostics)
            throw new InvalidDataException("Only one member declaration is supported.");
        var declarationSyntax = cls.Members[0];
        var constructorSyntax = declarationSyntax as ConstructorDeclarationSyntax;
        bool operatorTarget = declarationSyntax is OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax;
        MethodDeclarationSyntax method;
        if (constructorTarget)
        {
            var typeName = target.DeclaringType.Name.String.Split('`')[0];
            if (constructorSyntax == null || constructorSyntax.Identifier.ValueText != typeName ||
                constructorSyntax.AttributeLists.SelectMany(a => a.Attributes).Any(a => !IsSkipLocalsName(a.Name.ToString()) || !explicitSkipLocals) ||
                constructorSyntax.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword)) != target.IsStatic ||
                (target.IsStatic || structTarget) && constructorSyntax.Initializer != null)
                throw new InvalidDataException("Unsupported constructor declaration or initializer.");
            method = SyntaxFactory.MethodDeclaration(SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword)), target.Name.String)
                .WithParameterList(constructorSyntax.ParameterList).WithBody(constructorSyntax.Body)
                .WithExpressionBody(constructorSyntax.ExpressionBody).WithModifiers(constructorSyntax.Modifiers).WithAttributeLists(constructorSyntax.AttributeLists);
        }
        else if (declarationSyntax is OperatorDeclarationSyntax op && target.IsSpecialName && target.IsStatic)
        {
            var name = OperatorName(op.OperatorToken.Text, op.ParameterList.Parameters.Count, op.CheckedKeyword.IsKind(SyntaxKind.CheckedKeyword));
            if (name != target.Name.String || op.AttributeLists.Count != 0)
                throw new InvalidDataException("Operator identity must remain unchanged.");
            method = SyntaxFactory.MethodDeclaration(op.ReturnType, name).WithParameterList(op.ParameterList)
                .WithBody(op.Body).WithExpressionBody(op.ExpressionBody).WithSemicolonToken(op.SemicolonToken).WithModifiers(op.Modifiers);
        }
        else if (declarationSyntax is ConversionOperatorDeclarationSyntax conversion && target.IsSpecialName && target.IsStatic)
        {
            var name = conversion.ImplicitOrExplicitKeyword.IsKind(SyntaxKind.ImplicitKeyword) ? "op_Implicit" :
                conversion.CheckedKeyword.IsKind(SyntaxKind.CheckedKeyword) ? "op_CheckedExplicit" : "op_Explicit";
            if (name != target.Name.String || conversion.AttributeLists.Count != 0)
                throw new InvalidDataException("Conversion operator identity must remain unchanged.");
            method = SyntaxFactory.MethodDeclaration(conversion.Type, name).WithParameterList(conversion.ParameterList)
                .WithBody(conversion.Body).WithExpressionBody(conversion.ExpressionBody).WithSemicolonToken(conversion.SemicolonToken).WithModifiers(conversion.Modifiers);
        }
        else if (declarationSyntax is MethodDeclarationSyntax ordinary && (!target.IsSpecialName || accessorTarget)) method = ordinary;
        else throw new InvalidDataException("Unsupported member declaration.");
        var declarationAttrs = method.AttributeLists.SelectMany(a => a.Attributes).ToArray();
        if (declarationAttrs.Any(a => !(unscopedTarget && IsUnscopedAttributeName(a.Name.ToString()) ||
                unmanagedTarget && IsUnmanagedEntryName(a.Name.ToString()) ||
                explicitSkipLocals && IsSkipLocalsName(a.Name.ToString()) ||
                !accessorTarget && !constructorTarget && !operatorTarget && DeclarationContracts.KnownSource(a.Name.ToString()) ||
                !accessorTarget && IsMarshalName(a.Name.ToString()) && a.Parent is AttributeListSyntax list && list.Target?.Identifier.ValueText=="return")) ||
            unscopedTarget && !accessorTarget && declarationAttrs.Count(a => IsUnscopedAttributeName(a.Name.ToString())) != 1 ||
            unmanagedTarget && declarationAttrs.Count(a => IsUnmanagedEntryName(a.Name.ToString())) != 1 ||
            accessorTarget && (method.Body == null || method.Identifier.ValueText != "__StudioAccessor"))
            throw new InvalidDataException("Accessor edits require a single body block; declaration attributes are not supported.");
        // An explicit implementation is a MethodImpl row, not an ordinary
        // simple C# identifier. Validate the interface and preserve that row.
        IMethodDefOrRef? interfaceDeclaration = null;
        if (method.ExplicitInterfaceSpecifier != null)
        {
            if (target.IsStatic || target.Overrides.Count != 1 || target.Overrides[0].MethodDeclaration is not { } declaration ||
                declaration.Name.String != method.Identifier.ValueText || !target.Name.String.EndsWith("." + declaration.Name.String, StringComparison.Ordinal))
                throw new InvalidDataException("Explicit interface identity must remain unchanged.");
            interfaceDeclaration = declaration;
        }
        else if (!accessorTarget && (method.Identifier.ValueText != target.Name.String || target.Overrides.Count != 0 && target.Name.String.Contains('.') && !constructorTarget))
            throw new InvalidDataException("Method name or explicit interface identity changed.");
        if (!(method.TypeParameterList?.Parameters.Select(p => p.Identifier.ValueText) ?? Enumerable.Empty<string>())
            .SequenceEqual(target.GenericParameters.Select(p => p.Name.String)))
            throw new InvalidDataException("Generic parameter names and arity must remain unchanged.");
        if (!accessorTarget && method.Modifiers.Any(x => x.IsKind(SyntaxKind.StaticKeyword)) != target.IsStatic)
            throw new InvalidDataException("Method static/instance modifier must remain unchanged.");
        // The emitted parameter contracts are compared below; only known source
        // attributes are permitted in the selected declaration.
        var declaredParameterAttributes = method.ParameterList.Parameters.SelectMany(p => p.AttributeLists).SelectMany(a => a.Attributes);
        if (declaredParameterAttributes.Any(a => !AllowedAttributeName(a.Name.ToString())))
            throw new InvalidDataException("Unsupported parameter attribute.");
        // Direct use of the synthetic receiver as a value can change overload
        // resolution. Allow only ordinary receiver/member/indexer syntax, with
        // C# access checks handled by the actual base-class projection; explicit
        // receiver casts are verified against directly implemented interfaces below.
        var interfaceCasts = declarationSyntax.DescendantNodes().OfType<CastExpressionSyntax>()
            .Where(c => c.Expression is ThisExpressionSyntax).Select(c => c.Type.WithoutTrivia().ToString())
            .Distinct(StringComparer.Ordinal).ToArray();
        if (declarationSyntax.DescendantNodes().Any(n => (n is ThisExpressionSyntax or BaseExpressionSyntax) &&
            !(n.Parent is ElementAccessExpressionSyntax element && element.Expression == n ||
              n.Parent is MemberAccessExpressionSyntax access && access.Expression == n ||
              n is ThisExpressionSyntax && n.Parent is CastExpressionSyntax cast && cast.Expression == n)))
            throw new InvalidDataException("Unmapped this/base expression.");
        // Use the declared target framework when present; do not silently retarget.
        var frameworkAttribute = module.Assembly.CustomAttributes.Find("System.Runtime.Versioning.TargetFrameworkAttribute");
        string? framework = frameworkAttribute is null ? null : frameworkAttribute.ConstructorArguments.Count == 1
            ? frameworkAttribute.ConstructorArguments[0].Value?.ToString() : null;
        if (frameworkAttribute is not null && string.IsNullOrWhiteSpace(framework))
            throw new InvalidDataException("Invalid target framework attribute.");
        var helperName = "StudioMethodPatch_" + Guid.NewGuid().ToString("N");
        var references = new LocalReferenceContext(module, path, helperName, framework, ct, target.DeclaringType);
        if (interfaceDeclaration != null)
        {
            var reference = interfaceDeclaration.DeclaringType;
            var definition = reference.ToTypeSig() is GenericInstSig instance ? instance.GenericType.TypeDefOrRef : reference;
            using var reader = references.OpenTypeDefinition(definition);
            if (reader?.GetTypes().SingleOrDefault(t => t.FullName == definition.FullName)?.IsInterface != true)
                throw new InvalidDataException("Explicit interface definition is unavailable.");
        }
        // FullName by itself does not distinguish identically named types in
        // different assemblies. Preserve scopes for non-framework type operands.
        string? UnmanagedDeclaration(MethodDef m)
        {
            var attrs = m.CustomAttributes.Where(a => a.TypeFullName == unmanagedEntry).ToArray();
            if (attrs.Length == 0) return "";
            if (attrs.Length != 1 || !m.IsStatic || m.HasGenericParameters || m.DeclaringType.HasGenericParameters ||
                attrs[0].ConstructorArguments.Count != 0 || attrs[0].AttributeType.DefinitionAssembly is not { } scope ||
                !references.IsFramework(scope)) return null;
            var named = new SortedDictionary<string,string>(StringComparer.Ordinal);
            foreach (var arg in attrs[0].NamedArguments)
            {
                string? value = null;
                if (arg.Name == "EntryPoint")
                    value = arg.Argument.Value switch { null => "null", UTF8String text => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text.String,true), _ => null };
                if (arg.Name == "CallConvs")
                {
                    if (arg.Argument.Value == null) value = "null";
                    else if (arg.Argument.Value is IList<CAArgument> items)
                    {
                        var types = new List<string>();
                        foreach (var item in items)
                        {
                            if (item.Value is not TypeSig t || t.DefinitionAssembly is not { } assembly || !references.IsFramework(assembly) ||
                                t.FullName is not ("System.Runtime.CompilerServices.CallConvCdecl" or "System.Runtime.CompilerServices.CallConvStdcall" or
                                    "System.Runtime.CompilerServices.CallConvThiscall" or "System.Runtime.CompilerServices.CallConvFastcall" or
                                    "System.Runtime.CompilerServices.CallConvSuppressGCTransition" or "System.Runtime.CompilerServices.CallConvMemberFunction"))
                                return null;
                            types.Add("typeof(global::" + t.FullName + ")");
                        }
                        value = "new global::System.Type[] {" + string.Join(",",types) + "}";
                    }
                }
                if (value == null || !arg.IsField || !named.TryAdd(arg.Name.String,value)) return null;
            }
            return "[global::" + unmanagedEntry + "(" + string.Join(",",named.Select(e=>e.Key+"="+e.Value)) + ")] ";
        }
        var unmanagedContract = UnmanagedDeclaration(target) ?? throw new InvalidDataException("Unsupported unmanaged entry-point metadata.");
        string TypeKey(TypeSig sig) => PointerSignatures.TypeKey(sig, references.IsFramework);
        bool unsafeContext = skipLocalsContext || root.DescendantTokens().Any(t => t.IsKind(SyntaxKind.UnsafeKeyword)) ||
            PointerSignatures.ContainsPointer(target.MethodSig);
        string UnsafeModifier(bool requiresUnsafe)
        {
            if (!requiresUnsafe) return "";
            unsafeContext = true;
            return "unsafe ";
        }
        // C# resolves non-generic nested types by their simple names inside
        // their lexical owner. Alias those types without projecting their bodies.
        var nestedAliases = new System.Text.StringBuilder();
        var nestedNames = new HashSet<string>(StringComparer.Ordinal);
        for (TypeDef? owner = target.DeclaringType; owner != null; owner = owner.DeclaringType)
        {
            foreach (var nested in owner.NestedTypes)
            {
                if (!Identifier(nested.Name.String) || !nestedNames.Add(nested.Name.String) ||
                    nested.GenericParameters.Count != 0) continue;
                if (NamedTypeAlias(nested, []) is { } alias)
                    nestedAliases.AppendLine("using " + nested.Name.String + " = " + alias + ";");
            }
        }
        // Project supported field types, preserving readonly and static semantics.
        if (initTarget && target.MethodSig.RetType is CModReqdSig initModifier &&
            (initModifier.Modifier.DefinitionAssembly == null || !references.IsFramework(initModifier.Modifier.DefinitionAssembly)))
            throw new InvalidDataException("Unrecognized init-only modifier identity.");
        if (initTarget && accessorBacking?.IsInitOnly == true &&
            declarationSyntax.DescendantNodes().OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == AccessorSource.FieldAlias &&
                (n.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or RefExpressionSyntax) ||
                 n.Parent is ArgumentSyntax arg && arg.RefKindKeyword.RawKind != 0)))
            throw new InvalidDataException("Readonly init backing fields cannot escape the accessor.");
        var ownerLayout = LayoutContracts.Source(target.DeclaringType);
        var exactLayout = LayoutContracts.NeedsExactFields(target.DeclaringType);
        var fieldMap = new Dictionary<string, FieldDef>(StringComparer.Ordinal);
        var declarations = new System.Text.StringBuilder();
        var eventFields = new Dictionary<EventDef, FieldDef>();
        foreach (var evt in target.DeclaringType.Events)
        {
            var backing = target.DeclaringType.Fields.SingleOrDefault(f => f.Name == evt.Name &&
                f.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute") &&
                f.FieldSig.Type.FullName == evt.EventType.FullName &&
                evt.AddMethod != null && f.IsStatic == evt.AddMethod.IsStatic);
            if (backing != null) eventFields.Add(evt, backing);
        }
        foreach (var field in target.DeclaringType.Fields)
        {
            if (eventFields.ContainsValue(field) || field.HasImplMap) continue;
            bool selectedBacking=exactLayout && field==accessorBacking;
            string fieldName=selectedBacking ? AccessorSource.FieldAlias : field.Name.String;
            if (!selectedBacking && (!Identifier(fieldName) || fieldName==target.Name.String))
            {
                if (!exactLayout || field.IsStatic) continue;
                fieldName="__StudioLayoutField"+field.MDToken.Rid;
            }
            if (field.IsLiteral || FieldContracts.HasDecimalConstant(field))
            {
                var constantType=Alias(field.FieldSig.Type);
                var literal=constantType==null ? null : FieldContracts.ConstantSource(field,constantType,references.IsFramework);
                // Editing a static constructor with projected decimal field
                // initializers would introduce synthetic assignments.
                if (literal==null) continue;
                fieldMap.Add(fieldName,field);
                declarations.AppendLine("private const "+constantType+" "+fieldName+" = "+literal+";");
                continue;
            }
            if (field.CustomAttributes.Any(a => a.TypeFullName == LayoutContracts.FixedBuffer))
            {
                var fixedBuffer = LayoutContracts.ReadFixed(field);
                if (fixedBuffer == null || fieldName!=field.Name.String) continue;
                fieldMap.Add(fieldName,field);
                declarations.AppendLine(LayoutContracts.FieldPrefix(field)+"private "+UnsafeModifier(true)+"fixed "+fixedBuffer.Alias+" "+fieldName+"["+fixedBuffer.Length+"];");
                continue;
            }
            bool volatileField=FieldContracts.IsVolatile(field,references.IsFramework);
            var fieldType=volatileField ? field.FieldSig.Type.Next : field.FieldSig.Type;
            var fieldElement = RefElement(fieldType);
            if (fieldElement != null && (!refStructTarget || field.IsStatic)) continue;
            var typeName = fieldElement == null ? Alias(fieldType) : Alias(fieldElement);
            if (fieldElement != null && typeName != null)
                typeName = (FieldRefReadOnly(field) ? "ref readonly " : "ref ") + typeName;
            if (typeName is null or "void") continue;
            if (!fieldMap.TryAdd(fieldName, field)) throw new InvalidDataException("Ambiguous contextual field.");
            bool readonlyField=field.IsInitOnly && !(selectedBacking && initTarget && !realInit);
            declarations.AppendLine(LayoutContracts.FieldPrefix(field) + "private " + UnsafeModifier(PointerSignatures.ContainsPointer(field.FieldSig.Type)) + (field.IsStatic ? "static " : "") + (readonlyField ? "readonly " : volatileField ? "volatile " : "") + typeName + " " + fieldName + ";");
        }
        if (accessorBacking != null && !fieldMap.ContainsKey(AccessorSource.FieldAlias))
        {
            var backingType = Alias(accessorBacking.FieldSig.Type) ?? throw new InvalidDataException("Unsupported backing field type.");
            fieldMap.Add(AccessorSource.FieldAlias, accessorBacking);
            declarations.AppendLine(LayoutContracts.FieldPrefix(accessorBacking) + "private " + UnsafeModifier(PointerSignatures.ContainsPointer(accessorBacking.FieldSig.Type)) + (accessorBacking.IsStatic ? "static " : "") + (accessorBacking.IsInitOnly && (!initTarget || realInit) ? "readonly " : "") +
                backingType + " " + AccessorSource.FieldAlias + ";");
        }
        // Project ordinary helper methods as compile-time stubs; never import their bodies.
        var methodMap = new Dictionary<string, MethodDef>(StringComparer.Ordinal);
        string Key(IMethod m) => m.Name.String + "|" + SignatureKey(m);
        string SignatureKey(IMethod m) => PointerSignatures.MethodKey(m.MethodSig, references.IsFramework);
        string? Alias(TypeSig t, MethodDef? context = null) => t is GenericVar gv
            ? target.DeclaringType.GenericParameters.FirstOrDefault(p => p.Number == gv.Number)?.Name.String
            : t is GenericMVar mv ? (context ?? target).GenericParameters.FirstOrDefault(p => p.Number == mv.Number)?.Name.String
            : t is PtrSig pointer ? Alias(pointer.Next, context) is { } item ? item + "*" : null
            : t is FnPtrSig function ? PointerSignatures.Source(function, t => Alias(t, context), references.IsFramework)
            : t is SZArraySig array
            ? Alias(array.Next, context) is { } element && element != "void" ? element + "[]" : null
            : t is ArraySig matrix && matrix.Rank is >= 2 and <= 32 && matrix.Sizes.Count == 0 && matrix.LowerBounds.All(b => b == 0)
            ? Alias(matrix.Next, context) is { } component && component != "void" ? component + "[" + new string(',', (int)matrix.Rank - 1) + "]" : null
            : t is GenericInstSig generic ? FrameworkAlias(generic.GenericType.TypeDefOrRef, generic.GenericArguments, context)
            : t is TypeDefOrRefSig reference && t is not CorLibTypeSig ? FrameworkAlias(reference.TypeDefOrRef, [], context)
            : t is CorLibTypeSig ? t.ElementType switch {
            ElementType.Void => "void", ElementType.Boolean => "bool", ElementType.Char => "char", ElementType.I1 => "sbyte", ElementType.U1 => "byte", ElementType.I2 => "short", ElementType.U2 => "ushort", ElementType.I4 => "int", ElementType.U4 => "uint", ElementType.I8 => "long", ElementType.U8 => "ulong", ElementType.R4 => "float", ElementType.R8 => "double", ElementType.String => "string", ElementType.Object => "object", ElementType.I => "nint", ElementType.U => "nuint", _ => null } : null;
        // Only well-known framework types from framework assembly identities can
        // be declared without adding arbitrary assembly references to the compiler.
        string? FrameworkAlias(ITypeDefOrRef type, IList<TypeSig> arguments, MethodDef? context)
        {
            var assembly = type.DefinitionAssembly;
            if (assembly == null) return null;
            if (references.Contains(assembly)) return LocalTypeAlias(type, arguments, context);
            if (assembly.Name.String is not ("System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard" or "System.Threading.Tasks" or "System.Threading.Tasks.Extensions" or "System.Collections" or "System.Memory" or "System.Numerics" or "System.Runtime.Numerics"))
                return null;
            var token = assembly.PublicKeyOrToken.Token.ToString();
            if (token is not ("7cec85d7bea7798e" or "b03f5f7f11d50a3a" or "cc7b13ffcd2ddd51" or "b77a5c561934e089"))
                return null;
            var name = type.FullName;
            var arity = arguments.Count;
            if (name is "System.Action" or "System.EventHandler" or "System.EventArgs" && arity == 0)
                return "global::" + name;
            if (arity is >= 1 and <= 17 && (name == "System.Func`" + arity ||
                arity <= 16 && name == "System.Action`" + arity || arity == 1 && name == "System.EventHandler`1"))
                return NamedTypeAlias(type, arguments.Select(t => Alias(t, context)).ToArray());
            if (arity == 1 && name is ("System.Numerics.INumber`1" or "System.Numerics.INumberBase`1" or
                "System.Numerics.IBinaryNumber`1" or "System.Numerics.IBinaryInteger`1" or "System.Numerics.IFloatingPoint`1" or
                "System.Numerics.IFloatingPointIeee754`1" or "System.Numerics.ISignedNumber`1" or
                "System.Numerics.IUnsignedNumber`1" or "System.Numerics.IMinMaxValue`1") ||
                arity == 2 && name is ("System.Numerics.IAdditiveIdentity`2" or "System.Numerics.IMultiplicativeIdentity`2") ||
                arity == 3 && name is ("System.Numerics.IAdditionOperators`3" or "System.Numerics.ISubtractionOperators`3" or
                "System.Numerics.IMultiplyOperators`3" or "System.Numerics.IDivisionOperators`3" or "System.Numerics.IModulusOperators`3" or
                "System.Numerics.IComparisonOperators`3" or "System.Numerics.IEqualityOperators`3" or
                "System.Numerics.IBitwiseOperators`3" or "System.Numerics.IShiftOperators`3"))
                return NamedTypeAlias(type, arguments.Select(t => Alias(t, context)).ToArray());
            if (arity == 0)
                return name is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask" or "System.DateTime" or "System.TimeSpan" or "System.Guid" or "System.Decimal" or "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler" or "System.Threading.CancellationToken" or "System.IDisposable" or "System.IComparable" or "System.Enum" or "System.Delegate" or "System.MulticastDelegate"
                    ? "global::" + name : null;
            if (arity == 1 && name is not ("System.Span`1" or "System.ReadOnlySpan`1" or "System.Memory`1" or "System.ReadOnlyMemory`1" or "System.Threading.Tasks.Task`1" or "System.Threading.Tasks.ValueTask`1" or "System.Nullable`1" or "System.Collections.Generic.List`1" or "System.Collections.Generic.IEnumerable`1" or "System.Collections.Generic.IAsyncEnumerable`1" or "System.Collections.Generic.HashSet`1" or "System.IComparable`1" or "System.IEquatable`1" or "System.Collections.Generic.ICollection`1" or "System.Collections.Generic.IList`1" or "System.Collections.Generic.IReadOnlyList`1" or "System.Collections.Generic.IReadOnlyCollection`1") ||
                arity == 2 && name is not ("System.Collections.Generic.Dictionary`2" or "System.Collections.Generic.KeyValuePair`2") || arity is < 1 or > 2) return null;
            var aliases = arguments.Select(t => Alias(t, context)).ToArray();
            if (aliases.Any(a => a is null or "void")) return null;
            return "global::" + name[..name.LastIndexOf('`')] + "<" + string.Join(",", aliases) + ">";
        }
        string? LocalTypeAlias(ITypeDefOrRef type, IList<TypeSig> arguments, MethodDef? context) =>
            NamedTypeAlias(type, arguments.Select(a => Alias(a, context)).ToArray());
        string? NamedTypeAlias(ITypeDefOrRef type, IList<string?> arguments)
        {
            var parts = type.FullName.Split('/');
            var result = new List<string>();
            int consumed = 0;
            foreach (var part in parts)
            {
                int tick = part.LastIndexOf('`');
                string name = tick < 0 ? part : part[..tick];
                if (name.Split('.').Any(n => !Identifier(n))) return null;
                if (tick >= 0)
                {
                    if (!int.TryParse(part[(tick + 1)..], out int arity) || arity <= 0 || consumed + arity > arguments.Count)
                        return null;
                    var aliases = arguments.Skip(consumed).Take(arity).ToArray();
                    if (aliases.Any(a => a is null or "void")) return null;
                    name += "<" + string.Join(",", aliases) + ">";
                    consumed += arity;
                }
                result.Add(name);
            }
            return consumed == arguments.Count ? "global::" + string.Join(".", result) : null;
        }

        // Only strip the well-known C# by-reference custom modifiers for
        // source projection; metadata identity is still checked verbatim.
        static TypeSig? RefElement(TypeSig sig)
        {
            while (sig is ModifierSig modifier)
            {
                if (modifier.Modifier.FullName is not ("System.Runtime.InteropServices.InAttribute" or
                    "System.Runtime.CompilerServices.RequiresLocationAttribute")) return null;
                sig = modifier.Next;
            }
            return sig is ByRefSig byRef ? byRef.Next : null;
        }
        static bool FieldRefReadOnly(FieldDef field) => field.CustomAttributes.Any(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");
        static bool ReturnReadOnly(MethodDef method) => method.ParamDefs.Any(p => p.Sequence == 0 &&
            p.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute"));
        string? ReturnAlias(MethodDef context)
        {
            if (RefElement(context.MethodSig.RetType) is { } element)
            {
                var alias = Alias(element, context);
                return alias == null || alias == "void" ? null : (ReturnReadOnly(context) ? "ref readonly " : "ref ") + alias;
            }
            return Alias(context.MethodSig.RetType, context);
        }
        static string? Direction(Parameter p)
        {
            if (RefElement(p.Type) == null) return p.Type is ModifierSig or ByRefSig ? null : "";
            var metadata = p.ParamDef;
            if (metadata?.IsIn == true && metadata.IsOut) return null;
            if (HasParameterAttribute(p, "RequiresLocationAttribute"))
                return metadata?.IsIn == true ? "ref readonly " : null;
            return metadata?.IsOut == true ? "out " : metadata?.IsIn == true ? "in " : "ref ";
        }
        string? ParameterAlias(Parameter p, MethodDef context)
        {
            var direction = Direction(p);
            var alias = Alias(RefElement(p.Type) ?? p.Type, context);
            if (direction == null || alias is null or "void") return null;
            return (HasParameterAttribute(p, "ScopedRefAttribute") ? "scoped " : "") + direction + alias;
        }
        static bool HasParameterAttribute(Parameter p, string name) =>
            p.ParamDef?.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices." + name ||
                a.TypeFullName == "System." + name) == true;
        static bool IsInitSetter(MethodDef m) =>
            m.Name.String.StartsWith("set_", StringComparison.Ordinal) && !m.IsStatic &&
            m.MethodSig.RetType is CModReqdSig req && req.Next.ElementType == ElementType.Void &&
            req.Modifier.FullName == "System.Runtime.CompilerServices.IsExternalInit" &&
            m.DeclaringType.Properties.Any(p => p.SetMethod == m);
        static string? ContractAttribute(string fullName) => DeclarationContracts.Parameter(fullName) ? fullName : fullName switch
        {
            "System.Runtime.CompilerServices.CallerMemberNameAttribute" or
            "System.Runtime.CompilerServices.CallerLineNumberAttribute" or
            "System.Runtime.CompilerServices.CallerFilePathAttribute" or
            "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute" or
            "System.Runtime.CompilerServices.DecimalConstantAttribute" or
            "System.Runtime.CompilerServices.DateTimeConstantAttribute" or
            "System.Runtime.CompilerServices.ParamCollectionAttribute" or
            "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute" or
            "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute" => fullName,
            _ => null
        };
        static bool IsUnmanagedEntryName(string name) =>
            name.Split('.').Last().Split(':').Last() is "UnmanagedCallersOnly" or "UnmanagedCallersOnlyAttribute";
        static bool IsSkipLocalsName(string name) =>
            name.Split('.').Last().Split(':').Last() is "SkipLocalsInit" or "SkipLocalsInitAttribute";
        static bool IsUnscopedAttributeName(string name) =>
            name.Split('.').Last().Split(':').Last() is "UnscopedRef" or "UnscopedRefAttribute";
        static bool IsMarshalName(string name) =>
            name.Split('.').Last().Split(':').Last() is "MarshalAs" or "MarshalAsAttribute";
        static bool AllowedAttributeName(string name)
        {
            var simple = name.Split('.').Last().Split(':').Last();
            if (!simple.EndsWith("Attribute", StringComparison.Ordinal)) simple += "Attribute";
            return ContractAttribute("System.Runtime.CompilerServices." + simple) != null && simple != "ParamCollectionAttribute" ||
                simple == "OptionalAttribute" || IsUnscopedAttributeName(name) || IsMarshalName(name) || DeclarationContracts.Name(name,DeclarationContracts.Parameter)!=null;
        }
        static bool NamedContract(Parameter p) => p.ParamDef?.CustomAttributes.Any(a =>
            a.TypeFullName is "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute" or "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute" or
            "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute") == true;
        static bool UnsupportedParameterContract(Parameter p) =>
            p.ParamDef?.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute" &&
                // Receiver-injected handlers depend on the real declaring type,
                // which is not the synthetic compiler context. Fail closed.
                a.ConstructorArguments.Any(arg => arg.Value is UTF8String text && text.String.Length == 0 ||
                    arg.Value is IList<CAArgument> array && array.Any(e => e.Value is UTF8String item && item.String.Length == 0))) == true;
        static string ArgumentKey(CAArgument a) => a.Type.FullName + ":" + (a.Value switch
        {
            null => "null",
            IList<CAArgument> items => System.Text.Json.JsonSerializer.Serialize(items.Select(ArgumentKey)),
            CAArgument wrapped => ArgumentKey(wrapped),
            _ => System.Text.Json.JsonSerializer.Serialize(Convert.ToString(a.Value, CultureInfo.InvariantCulture))
        });
        static string AttributeKey(CustomAttribute a) => a.TypeFullName + "|" +
            System.Text.Json.JsonSerializer.Serialize(a.ConstructorArguments.Select(ArgumentKey)) + "|" +
            System.Text.Json.JsonSerializer.Serialize(a.NamedArguments.Select(n => n.Name.String + ":" + n.IsField + ":" + ArgumentKey(n.Argument)).OrderBy(x => x, StringComparer.Ordinal));
        IEnumerable<string> ParameterAttributes(Parameter p) =>
            (p.ParamDef?.CustomAttributes ?? new CustomAttributeCollection()).Where(a => ContractAttribute(a.TypeFullName) != null)
                .Select(a=>DeclarationContracts.Parameter(a.TypeFullName) ? DeclarationContracts.Render(a,references.IsFramework) ?? throw new InvalidDataException("Unsupported flow attribute.") : AttributeKey(a)).OrderBy(x => x, StringComparer.Ordinal);
        string? ParameterDeclaration(Parameter p, MethodDef context, string name)
        {
            var alias = ParameterAlias(p, context);
            if (alias == null || UnsupportedParameterContract(p)) return null;
            bool array = HasParameterAttribute(p, "ParamArrayAttribute");
            bool collection = HasParameterAttribute(p, "ParamCollectionAttribute");
            if (array && (p.Type is not SZArraySig || collection) || collection && p.Type is SZArraySig) return null;
            var attrs = new List<string>();
            bool customConstant = false;
            foreach (var attr in p.ParamDef?.CustomAttributes ?? new CustomAttributeCollection())
            {
                if (ContractAttribute(attr.TypeFullName) == null || attr.TypeFullName.EndsWith(".ParamCollectionAttribute", StringComparison.Ordinal)) continue;
                if (DeclarationContracts.Parameter(attr.TypeFullName))
                {
                    var flow=DeclarationContracts.Render(attr,references.IsFramework);
                    if(flow==null)return null;
                    attrs.Add("["+flow+"] ");
                    continue;
                }
                if (attr.NamedArguments.Count != 0) return null;
                string? rendered = attr.TypeFullName switch
                {
                    "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute" when attr.ConstructorArguments.Count == 0 => "",
                    "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute" when attr.ConstructorArguments.Count == 1 &&
                        attr.ConstructorArguments[0].Value is UTF8String handlerArg => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(handlerArg.String, true),
                    "System.Runtime.CompilerServices.InterpolatedStringHandlerArgumentAttribute" when attr.ConstructorArguments.Count == 1 &&
                        attr.ConstructorArguments[0].Value is IList<CAArgument> handlerArgs && handlerArgs.All(a => a.Value is UTF8String) =>
                        "new string[] { " + string.Join(", ", handlerArgs.Select(a => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(((UTF8String)a.Value!).String, true))) + " }",
                    "System.Runtime.CompilerServices.CallerMemberNameAttribute" or
                    "System.Runtime.CompilerServices.CallerLineNumberAttribute" or
                    "System.Runtime.CompilerServices.CallerFilePathAttribute" when attr.ConstructorArguments.Count == 0 => "",
                    "System.Runtime.CompilerServices.CallerArgumentExpressionAttribute" when attr.ConstructorArguments.Count == 1 &&
                        attr.ConstructorArguments[0].Value is UTF8String text => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(text.String, true),
                    "System.Runtime.CompilerServices.DateTimeConstantAttribute" when attr.ConstructorArguments.Count == 1 &&
                        attr.ConstructorArguments[0].Value is long ticks && ticks >= 0 && ticks <= DateTime.MaxValue.Ticks => ticks.ToString(CultureInfo.InvariantCulture) + "L",
                    "System.Runtime.CompilerServices.DecimalConstantAttribute" when attr.ConstructorArguments.Count == 5 =>
                        string.Join(", ", attr.ConstructorArguments.Select(a => a.Value switch {
                            byte b => "(byte)" + b.ToString(CultureInfo.InvariantCulture),
                            int i => i.ToString(CultureInfo.InvariantCulture),
                            uint u => u.ToString(CultureInfo.InvariantCulture) + "U",
                            _ => "INVALID"
                        })),
                    _ => null
                };
                if (rendered == null || attr.TypeFullName == "System.Runtime.CompilerServices.DecimalConstantAttribute" && rendered.Contains("INVALID", StringComparison.Ordinal)) return null;
                if (attr.TypeFullName is "System.Runtime.CompilerServices.DecimalConstantAttribute" or "System.Runtime.CompilerServices.DateTimeConstantAttribute")
                {
                    if (customConstant) return null;
                    customConstant = true;
                }
                attrs.Add("[global::" + attr.TypeFullName + "(" + rendered + ")] ");
            }
            var metadata = p.ParamDef;
            var constant = metadata?.Constant;
            if (customConstant)
            {
                if (metadata?.IsOptional != true || constant != null) return null;
                attrs.Add("[global::System.Runtime.InteropServices.Optional] ");
            }
            else if (metadata?.IsOptional == true && constant == null || constant != null && metadata?.IsOptional != true) return null;
            string? literal = null;
            if (constant != null)
            {
                literal = constant.Value switch {
                    null => "default",
                    bool b => b ? "true" : "false",
                    char c => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(c, true),
                    string str => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(str, true),
                    sbyte or byte or short or ushort or int => Convert.ToString(constant.Value, CultureInfo.InvariantCulture),
                    uint u => u.ToString(CultureInfo.InvariantCulture) + "U",
                    long l => l.ToString(CultureInfo.InvariantCulture) + "L",
                    ulong ul => ul.ToString(CultureInfo.InvariantCulture) + "UL",
                    float f when float.IsFinite(f) => f.ToString("R", CultureInfo.InvariantCulture) + "F",
                    double d when double.IsFinite(d) => d.ToString("R", CultureInfo.InvariantCulture) + "D",
                    _ => null
                };
                if (literal == null) return null;
                // Enum metadata stores the underlying integral constant; an
                // explicit cast gives the original enum-typed default.
                if (constant.Value != null && p.Type is TypeDefOrRefSig && p.Type is not CorLibTypeSig)
                    literal = "(" + alias + ")" + literal;
            }
            return string.Concat(attrs) + (array || collection ? "params " : "") + alias + " " + name + (literal == null ? "" : " = " + literal);
        }
        bool SameParameterContract(MethodDef first, MethodDef second)
        {
            var a = first.Parameters.Where(p => p.IsNormalMethodParameter).ToArray();
            var b = second.Parameters.Where(p => p.IsNormalMethodParameter).ToArray();
            if ((a.Any(NamedContract) || DeclarationContracts.ReturnAttributes(first).Any(a=>a.TypeFullName=="System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute")) &&
                !a.Select(p => p.Name).SequenceEqual(b.Select(p => p.Name))) return false;
            return a.Length == b.Length && a.Zip(b).All(pair =>
            {
                var x = pair.First; var y = pair.Second;
                if (UnsupportedParameterContract(x) || UnsupportedParameterContract(y)) return false;
                var xc = x.ParamDef?.Constant; var yc = y.ParamDef?.Constant;
                return Direction(x) == Direction(y) && Direction(x) != null &&
                    HasParameterAttribute(x, "ScopedRefAttribute") == HasParameterAttribute(y, "ScopedRefAttribute") &&
                    (x.ParamDef?.IsOptional == true) == (y.ParamDef?.IsOptional == true) &&
                    HasParameterAttribute(x, "ParamArrayAttribute") == HasParameterAttribute(y, "ParamArrayAttribute") &&
                    ParameterAttributes(x).SequenceEqual(ParameterAttributes(y)) &&
                    (xc == null && yc == null || xc != null && yc != null && xc.Type == yc.Type && Equals(xc.Value, yc.Value));
            });
        }
        static bool Identifier(string name) => SyntaxFacts.IsValidIdentifier(name) && SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None;
        static string Access(MethodDef m) => m.IsPublic ? "public" : m.IsFamily ? "protected" :
            m.IsFamilyOrAssembly ? "protected internal" : m.IsFamilyAndAssembly ? "private protected" :
            m.IsAssembly ? "internal" : "private";
        static bool OverridesBase(MethodDef m) => m.IsVirtual && !m.IsNewSlot && !m.IsStatic;
        static bool ReadOnly(MethodDef m) => m.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute");
        string StubModifiers(MethodDef m) => OverridesBase(m)
            ? Access(m) + (m.IsFinal ? " sealed override " : " override ") + (structTarget && ReadOnly(m) ? "readonly " : "")
            : (!structTarget && m.IsVirtual ? "protected virtual " : "private ") + (m.IsStatic ? "static " : structTarget && ReadOnly(m) ? "readonly " : "");
        var baseDeclaration = "";
        var syntheticConstructor = "";
        var baseConstructorInitializer = "";
        var originalBase = target.DeclaringType.BaseType;
        if (!structTarget && originalBase != null && originalBase.FullName != "System.Object")
        {
            var baseSig = originalBase.ToTypeSig();
            ITypeDefOrRef? definition = baseSig is GenericInstSig generic ? generic.GenericType.TypeDefOrRef : originalBase;
            IList<TypeSig> typeArguments = baseSig is GenericInstSig instance ? instance.GenericArguments : [];
            string? BaseAlias(TypeSig sig, IList<TypeSig>? substitution = null)
            {
                if (sig is GenericVar v && substitution != null)
                    return v.Number < substitution.Count ? BaseAlias(substitution[(int)v.Number]) : null;
                if (sig is GenericVar) return Alias(sig);
                if (sig is SZArraySig array) return BaseAlias(array.Next, substitution) is { } item ? item + "[]" : null;
                if (sig is ArraySig matrix && matrix.Rank is >= 2 and <= 32 && matrix.Sizes.Count == 0 && matrix.LowerBounds.All(b => b == 0))
                    return BaseAlias(matrix.Next, substitution) is { } item ? item + "[" + new string(',', (int)matrix.Rank - 1) + "]" : null;
                if (sig is GenericInstSig genericType && genericType.GenericType.TypeDefOrRef.DefinitionAssembly is { } a &&
                    (references.Contains(a) || references.IsFramework(a)))
                    return NamedTypeAlias(genericType.GenericType.TypeDefOrRef, genericType.GenericArguments.Select(p => BaseAlias(p, substitution)).ToArray());
                if (sig is TypeDefOrRefSig reference && sig is not CorLibTypeSig && reference.TypeDefOrRef.DefinitionAssembly is { } identity &&
                    (references.Contains(identity) || references.IsFramework(identity)))
                    return NamedTypeAlias(reference.TypeDefOrRef, []);
                return Alias(sig);
            }
            var baseAlias = BaseAlias(baseSig);
            if (baseAlias == null) throw new InvalidDataException("Unsupported base class reference: " + originalBase.FullName);
            baseDeclaration = " : " + baseAlias;
            using var reader = references.OpenTypeDefinition(definition);
            var baseType = reader?.GetTypes().SingleOrDefault(t => t.FullName == definition.FullName);
            if (baseType != null)
            {
                bool sameAssembly = AssemblyNameComparer.CompareAll.Equals(baseType.Module.Assembly, module.Assembly);
                var constructors = baseType.Methods.Where(m => m.IsInstanceConstructor &&
                    (m.IsPublic || m.IsFamily || m.IsFamilyOrAssembly || sameAssembly && (m.IsAssembly || m.IsFamilyAndAssembly)))
                    .OrderBy(m => m.MethodSig.Params.Count).ToArray();
                if (constructors.Length == 0) throw new InvalidDataException("No accessible base constructor for the compilation context.");
                if (constructors[0].MethodSig.Params.Count != 0)
                {
                    string? ArgumentType(TypeSig sig) => sig is ByRefSig or PtrSig or FnPtrSig ? null : BaseAlias(sig, typeArguments);
                    var constructor = constructors.FirstOrDefault(c => c.MethodSig.Params.All(p => ArgumentType(p) != null));
                    if (constructor == null) throw new InvalidDataException("Unsupported base constructor signature.");
                    baseConstructorInitializer = " : base(" +
                        string.Join(", ", constructor.MethodSig.Params.Select(p => "default(" + ArgumentType(p) + ")")) + ")";
                    syntheticConstructor = "private __Patch()" + baseConstructorInitializer + " { }\n";
                }
            }
        }

        string GenericList(IList<GenericParam> parameters)
        {
            var names = parameters.Select(p => p.Name.String).ToArray();
            if (names.Any(n => !Identifier(n) || n == "__Patch") || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
                throw new InvalidDataException("Unsupported generic parameter identifiers.");
            return names.Length == 0 ? "" : "<" + string.Join(",", names) + ">";
        }
        static bool IsUnmanagedConstraint(ITypeDefOrRef constraint) =>
            constraint.ToTypeSig() is CModReqdSig modifier &&
            modifier.Modifier.FullName == "System.Runtime.InteropServices.UnmanagedType" &&
            modifier.Next.FullName == "System.ValueType";
        static byte[]? NullableFlags(CustomAttributeCollection attrs)
        {
            var attribute = attrs.SingleOrDefault(a => a.TypeFullName == "System.Runtime.CompilerServices.NullableAttribute");
            if (attribute == null) return null;
            if (attribute.ConstructorArguments.Count != 1) throw new InvalidDataException("Malformed nullable metadata.");
            var value = attribute.ConstructorArguments[0].Value;
            if (value is byte flag && flag <= 2) return [flag];
            if (value is IList<CAArgument> list && list.Count != 0 && list.All(x => x.Value is byte b && b <= 2))
                return list.Select(x => (byte)x.Value!).ToArray();
            throw new InvalidDataException("Malformed nullable metadata.");
        }
        static byte NullableContext(GenericParam parameter)
        {
            byte? Context(CustomAttributeCollection attrs)
            {
                var a = attrs.SingleOrDefault(x => x.TypeFullName == "System.Runtime.CompilerServices.NullableContextAttribute");
                if (a == null) return null;
                if (a.ConstructorArguments.Count != 1 || a.ConstructorArguments[0].Value is not byte flag || flag > 2)
                    throw new InvalidDataException("Malformed nullable context.");
                return flag;
            }
            var owner = parameter.Owner;
            if (owner is MethodDef method && Context(method.CustomAttributes) is { } methodContext) return methodContext;
            for (TypeDef? type = owner is MethodDef m ? m.DeclaringType : owner as TypeDef; type != null; type = type.DeclaringType)
                if (Context(type.CustomAttributes) is { } typeContext) return typeContext;
            return 0;
        }
        static byte ParameterNullable(GenericParam p) => NullableFlags(p.CustomAttributes)?[0] ?? NullableContext(p);
        static bool IsNotNullConstraint(GenericParam p) =>
            !p.HasReferenceTypeConstraint && !p.HasNotNullableValueTypeConstraint && ParameterNullable(p) == 1;
        // Roslyn records a preorder transform: arrays and reference/generic
        // nodes consume a flag, non-generic value types consume none, and
        // constructed value types consume a zero placeholder. Nullable<T>
        // itself is represented in the CLR signature, not as another flag.
        (string? Text, string Key) NullableConstraint(GenericParam p, GenericParamConstraint c, MethodDef? context, bool render)
        {
            var flags = NullableFlags(c.CustomAttributes);
            int offset = 0;
            var key = new System.Text.StringBuilder();
            bool valid = true;
            byte Read(bool valueNode)
            {
                byte f = flags == null ? (valueNode ? (byte)0 : NullableContext(p)) :
                    flags.Length == 1 ? flags[0] : offset < flags.Length ? flags[offset] : (byte)255;
                offset++;
                if (f > 2 || valueNode && f != 0) valid = false;
                key.Append(f == 2 && !valueNode ? '?' : '.');
                return f;
            }
            string? Walk(TypeSig sig, int depth)
            {
                if (depth > 64) { valid = false; return null; }
                if (sig is GenericInstSig g)
                {
                    if (g.GenericType.FullName == "System.Nullable`1" && g.GenericArguments.Count == 1)
                    {
                        var inner = Walk(g.GenericArguments[0], depth + 1);
                        return inner == null ? null : inner + "?";
                    }
                    bool valueNode = g.GenericType.IsValueType;
                    var nullable = Read(valueNode);
                    var args = g.GenericArguments.Select(t => Walk(t, depth + 1)).ToArray();
                    if (!render) return "";
                    if (Alias(sig, context) == null || args.Any(x => x == null)) return null;
                    var name = NamedTypeAlias(g.GenericType.TypeDefOrRef, args);
                    return name == null ? null : name + (nullable == 2 && !valueNode ? "?" : "");
                }
                if (sig is SZArraySig || sig is ArraySig)
                {
                    var f = Read(false);
                    var element = Walk(sig.Next, depth + 1);
                    if (!render) return "";
                    if (Alias(sig, context) == null || element == null) return null;
                    return element + (sig is ArraySig matrix ? "[" + new string(',', (int)matrix.Rank - 1) + "]" : "[]") +
                        (f == 2 ? "?" : "");
                }
                if (sig is not (TypeDefOrRefSig or GenericVar or GenericMVar)) { valid = false; return null; }
                byte flag = sig.IsValueType ? (byte)0 : Read(false);
                if (!render) return "";
                var basic = Alias(sig, context);
                return basic == null ? null : basic + (flag == 2 ? "?" : "");
            }
            var text = Walk(c.Constraint.ToTypeSig(), 0);
            if (flags?.Length > 1 && flags.Length != offset) valid = false;
            return valid ? (text, key.ToString()) :
                (null, "raw:" + (flags == null ? "context:" + NullableContext(p) : string.Join(",", flags)));
        }
        // Compare effective nullable annotations rather than their compressed
        // representation. Oblivious vs nonnullable continues to be treated
        // equivalently, but nullable positions (including nested ones) cannot drift.
        string NullableConstraintKey(GenericParam p) =>
            (p.HasReferenceTypeConstraint && ParameterNullable(p) == 2 ? "class?" :
             IsNotNullConstraint(p) ? "notnull" : "") + "|" +
            string.Join(";", p.GenericParamConstraints.Where(c => c.Constraint.FullName != "System.ValueType" &&
                !IsUnmanagedConstraint(c.Constraint)).Select(c =>
                TypeKey(c.Constraint.ToTypeSig()) + ":" + NullableConstraint(p, c, null, false).Key)
                .OrderBy(x => x, StringComparer.Ordinal));
        string? Constraints(IList<GenericParam> parameters, MethodDef? context)
        {
            var clauses = new List<string>();
            foreach (var p in parameters)
            {
                if (!p.IsNonVariant) return null;
                bool unmanaged = p.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsUnmanagedAttribute");
                if (unmanaged && (!p.HasNotNullableValueTypeConstraint || !p.HasDefaultConstructorConstraint ||
                    !p.GenericParamConstraints.Any(c => IsUnmanagedConstraint(c.Constraint)))) return null;
                var constraints = new List<string>();
                if (p.HasReferenceTypeConstraint) constraints.Add(ParameterNullable(p) == 2 ? "class?" : "class");
                else if (IsNotNullConstraint(p)) constraints.Add("notnull");
                if (p.HasNotNullableValueTypeConstraint) constraints.Add(unmanaged ? "unmanaged" : "struct");
                foreach (var c in p.GenericParamConstraints)
                {
                    if (p.HasNotNullableValueTypeConstraint && (c.Constraint.FullName == "System.ValueType" || unmanaged && IsUnmanagedConstraint(c.Constraint))) continue;
                    var alias = NullableConstraint(p, c, context, true).Text;
                    if (alias == null) return null;
                    constraints.Add(alias);
                }
                if (p.HasDefaultConstructorConstraint && !p.HasNotNullableValueTypeConstraint) constraints.Add("new()");
                if (p.AllowsByRefLike) constraints.Add("allows ref struct");
                if (constraints.Count != 0) clauses.Add(" where " + p.Name.String + " : " + string.Join(", ", constraints));
            }
            return string.Concat(clauses);
        }
        bool SameConstraints(IList<GenericParam> original, IList<GenericParam> replacement)
        {
            if (original.Count != replacement.Count) return false;
            return original.Zip(replacement).All(pair =>
                pair.First.Number == pair.Second.Number && pair.First.Name == pair.Second.Name &&
                pair.First.Flags == pair.Second.Flags &&
                NullableConstraintKey(pair.First) == NullableConstraintKey(pair.Second) &&
                pair.First.GenericParamConstraints.Select(c => TypeKey(c.Constraint.ToTypeSig())).OrderBy(x => x, StringComparer.Ordinal)
                    .SequenceEqual(pair.Second.GenericParamConstraints.Select(c => TypeKey(c.Constraint.ToTypeSig())).OrderBy(x => x, StringComparer.Ordinal)) &&
                pair.First.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsUnmanagedAttribute") ==
                pair.Second.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsUnmanagedAttribute"));
        }
        var classGenerics = GenericList(target.DeclaringType.GenericParameters);
        var classConstraints = Constraints(target.DeclaringType.GenericParameters, null) ?? throw new InvalidDataException("Unsupported declaring type constraints.");
        if (Constraints(target.GenericParameters, target) == null)
            throw new InvalidDataException("Unsupported method constraints.");
        foreach (var candidate in target.DeclaringType.Methods) {
            var name = candidate.Name.String;
            if (candidate == target || candidate.IsConstructor || candidate.IsSpecialName || !SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || fieldMap.ContainsKey(name)) continue;
            var unmanagedStub = UnmanagedDeclaration(candidate);
            var knownStub=DeclarationContracts.Source(candidate,references.IsFramework);
            if (unmanagedStub == null || knownStub==null) continue;
            if (UnscopedReceiver(candidate) && (!structTarget || candidate.IsStatic)) continue;
            var ret = ReturnAlias(candidate);
            var candidateConstraints = Constraints(candidate.GenericParameters, candidate);
            if (candidateConstraints == null) continue;
            string candidateGenerics;
            try { candidateGenerics = GenericList(candidate.GenericParameters); }
            catch (InvalidDataException) { continue; }
            var parameters = candidate.Parameters.Where(p => p.IsNormalMethodParameter).ToArray();
            var names = parameters.Select(p => p.Name).ToArray();
            if (names.Any(n => !Identifier(n)) || names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            {
                if (parameters.Any(NamedContract) || DeclarationContracts.ReturnAttributes(candidate).Any(a=>a.TypeFullName=="System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute")) continue;
                names = names.Select((_, i) => "arg" + i).ToArray();
            }
            var args = parameters.Select((p,i) => ParameterDeclaration(p, candidate, names[i])).ToArray();
            if (ret == null || args.Any(a => a == null)) continue;
            methodMap.Add(Key(candidate), candidate);
            declarations.AppendLine(knownStub + unmanagedStub + (UnscopedReceiver(candidate) ? "[global::System.Diagnostics.CodeAnalysis.UnscopedRef] " : "") + StubModifiers(candidate) + UnsafeModifier(PointerSignatures.ContainsPointer(candidate.MethodSig)) + ret + " " + name + candidateGenerics + "(" + string.Join(", ", args) + ")" + (OverridesBase(candidate) ? "" : candidateConstraints) + " => throw new global::System.NotImplementedException();");
        }
        foreach (var property in target.DeclaringType.Properties) {
            var name = property.Name.String;
            var getter = property.GetMethod;
            var setter = property.SetMethod;
            bool unscopedProperty = property.CustomAttributes.Any(a => a.TypeFullName == unscoped);
            if (unscopedProperty && (!structTarget || getter == null || getter.IsStatic || setter != null ||
                RefElement(getter.MethodSig.RetType) == null) ||
                getter?.CustomAttributes.Any(a => a.TypeFullName == unscoped) == true ||
                setter?.CustomAttributes.Any(a => a.TypeFullName == unscoped) == true) continue;
            var type = getter != null && RefElement(property.PropertySig.RetType) != null ? ReturnAlias(getter) : Alias(property.PropertySig.RetType);
            var indexArgs = property.PropertySig.Params.Select(t => Alias(t)).ToArray();
            bool indexed = indexArgs.Length != 0;
            if (type is null or "void" || indexArgs.Any(a => a is null or "void") ||
                (indexed && name != "Item") || !SyntaxFacts.IsValidIdentifier(name) ||
                SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || fieldMap.ContainsKey(name) || name == target.Name.String) continue;
            // Project only recognized init modreqs as genuine init accessors.
            // Roslyn enforces the allowed assignment contexts.
            bool initStub = setter != null && IsInitSetter(setter) &&
                setter.MethodSig.RetType is CModReqdSig modifier && modifier.Modifier.DefinitionAssembly != null &&
                references.IsFramework(modifier.Modifier.DefinitionAssembly);
            if (setter?.MethodSig.RetType is CModReqdSig && !initStub) setter = null;
            if (getter == null && setter == null || !accessorTarget && (getter == target || setter == target)) continue;
            bool Matches(IList<TypeSig> pars, IEnumerable<TypeSig> expected) =>
                pars.Select(p => p.FullName).SequenceEqual(expected.Select(p => p.FullName));
            if (getter != null && (!Matches(getter.MethodSig.Params, property.PropertySig.Params) || getter.MethodSig.RetType.FullName != property.PropertySig.RetType.FullName)) continue;
            if (setter != null && (!Matches(setter.MethodSig.Params, property.PropertySig.Params.Append(property.PropertySig.RetType)) || !initStub && setter.MethodSig.RetType.ElementType != ElementType.Void)) continue;
            if (getter != null && setter != null && (getter.IsStatic != setter.IsStatic || getter.IsVirtual != setter.IsVirtual)) continue;
            static int Visibility(MethodDef m) => m.IsPublic ? 6 : m.IsFamilyOrAssembly ? 5 : m.IsFamily ? 4 :
                m.IsAssembly ? 3 : m.IsFamilyAndAssembly ? 2 : 1;
            var accessor = getter == null ? setter! : setter == null || Visibility(getter) >= Visibility(setter) ? getter : setter;
            if (indexed && accessor.IsStatic) continue;
            if (getter != null) methodMap.Add(Key(getter), getter);
            if (setter != null) methodMap.Add(Key(setter), setter);
            var declarationName = indexed ? "this[" + string.Join(",", indexArgs.Select((a,i) => a + " arg" + i)) + "]" : name;
            string AccessorModifier(MethodDef m) => getter != null && setter != null && OverridesBase(accessor) &&
                Visibility(m) < Visibility(accessor) ? Access(m) + " " : "";
            declarations.AppendLine((unscopedProperty ? "[global::System.Diagnostics.CodeAnalysis.UnscopedRef] " : "") + StubModifiers(accessor) + UnsafeModifier(PointerSignatures.ContainsPointer(accessor.MethodSig)) + type + " " + declarationName + " { " +
                (getter != null ? AccessorModifier(getter) + "get => throw new global::System.NotImplementedException(); " : "") +
                (setter != null ? AccessorModifier(setter) + (initStub ? "init" : "set") + " => throw new global::System.NotImplementedException(); " : "") + "}");
        }
        if (constructorTarget && !target.IsStatic && constructorSyntax!.Initializer?.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword) == true)
        {
            // The compiler binds this(...) to stubs with the exact original
            // signatures; the merger maps the constructor call back to the
            // existing original constructor, never the stub body.
            foreach (var candidate in target.DeclaringType.Methods.Where(m => m.IsInstanceConstructor && m != target))
            {
                var parameters = candidate.Parameters.Where(p => p.IsNormalMethodParameter).ToArray();
                var args = parameters.Select(p => Identifier(p.Name) ? ParameterDeclaration(p, candidate, p.Name) : null).ToArray();
                if (args.Any(a => a == null)) continue;
                methodMap.Add(Key(candidate), candidate);
                declarations.AppendLine("private " + UnsafeModifier(PointerSignatures.ContainsPointer(candidate.MethodSig)) + "__Patch(" + string.Join(", ", args) + ")" + baseConstructorInitializer + " { }");
            }
        }
        var projectedEvents = new HashSet<EventDef>();
        foreach (var evt in target.DeclaringType.Events)
        {
            var name = evt.Name.String;
            var add = evt.AddMethod;
            var remove = evt.RemoveMethod;
            var type = Alias(evt.EventType.ToTypeSig());
            if (!Identifier(name) || type == null || add == null || remove == null ||
                !accessorTarget && (add == target || remove == target) || add.IsStatic != remove.IsStatic ||
                add.IsVirtual != remove.IsVirtual || Access(add) != Access(remove) ||
                fieldMap.ContainsKey(name) || name == target.Name.String ||
                new[] { add, remove }.Any(m => m.MethodSig.Params.Count != 1 ||
                    TypeKey(m.MethodSig.Params[0]) != TypeKey(evt.EventType.ToTypeSig()) ||
                    m.MethodSig.RetType.ElementType != ElementType.Void)) continue;
            methodMap.Add(Key(add), add);
            methodMap.Add(Key(remove), remove);
            if (eventFields.TryGetValue(evt, out var backing))
            {
                fieldMap.Add(name, backing);
                declarations.AppendLine(LayoutContracts.FieldPrefix(backing,true) + StubModifiers(add) + "event " + type + " " + name + ";");
            }
            else
                declarations.AppendLine(StubModifiers(add) + "event " + type + " " + name +
                    " { add => throw new global::System.NotImplementedException(); remove => throw new global::System.NotImplementedException(); }");
            projectedEvents.Add(evt);
        }
        if (exactLayout && target.DeclaringType.Fields.Any(f => !f.IsStatic && !fieldMap.ContainsValue(f)))
            throw new InvalidDataException("Layout-sensitive context requires every instance field to be projected.");
        if (structTarget && constructorTarget && !target.IsStatic && target.DeclaringType.Fields.Any(f => !f.IsStatic && !fieldMap.ContainsValue(f)))
            throw new InvalidDataException("Struct constructor requires every instance field to be projected.");
        // A missing projected member can otherwise bind to a same-named member
        // on a base type (or a different overload), silently changing behavior.
        var unprojected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var own in target.DeclaringType.Fields)
            if (Identifier(own.Name.String) && !fieldMap.ContainsKey(own.Name.String)) unprojected.Add(own.Name.String);
        var projectedMethods = methodMap.Values.ToHashSet();
        foreach (var own in target.DeclaringType.Methods)
            if (own != target && !own.IsConstructor && !own.IsSpecialName && Identifier(own.Name.String) &&
                !projectedMethods.Contains(own)) unprojected.Add(own.Name.String);
        foreach (var own in target.DeclaringType.Properties)
            if (!projectedMethods.Contains(own.GetMethod!) && !projectedMethods.Contains(own.SetMethod!))
                unprojected.Add(own.Name.String);
        foreach (var own in target.DeclaringType.Events) if (!projectedEvents.Contains(own)) unprojected.Add(own.Name.String);
        if (declarationSyntax.DescendantNodes().OfType<SimpleNameSyntax>().Any(n => unprojected.Contains(n.Identifier.ValueText) &&
            !(n.Parent is MemberAccessExpressionSyntax access && access.Name == n && access.Expression is BaseExpressionSyntax)) ||
            unprojected.Contains("Item") && declarationSyntax.DescendantNodes().OfType<ElementAccessExpressionSyntax>().Any(e => e.Expression is ThisExpressionSyntax))
            throw new InvalidDataException("Edited code references a declaring-type member that cannot be projected safely.");
        var modifierText = !accessorTarget && OverridesBase(target) ? Access(target) + (target.IsFinal ? " sealed override " : " override ") + (structTarget && ReadOnly(target) ? "readonly " : "") :
            target.IsStatic ? "public static " : !accessorTarget && !structTarget && target.IsVirtual ? "public virtual " : structTarget && ReadOnly(target) ? "public readonly " : "public ";
        var modifiers = SyntaxFactory.TokenList(SyntaxFactory.ParseTokens(modifierText).Where(t => !t.IsKind(SyntaxKind.EndOfFileToken)));
        if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)) || PointerSignatures.ContainsPointer(target.MethodSig))
            modifiers = modifiers.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword));
        if (method.Modifiers.Any(m => m.IsKind(SyntaxKind.AsyncKeyword))) modifiers = modifiers.Add(SyntaxFactory.Token(SyntaxKind.AsyncKeyword));
        if (operatorTarget) method = method.WithIdentifier(SyntaxFactory.Identifier("__StudioOperator"));
        if (accessorTarget)
        {
            var returnAlias = (initTarget ? "void" : ReturnAlias(target)) ?? throw new InvalidDataException("Unsupported accessor return type.");
            var parameters = target.Parameters.Where(p => p.IsNormalMethodParameter).Select(p =>
                (ParameterAlias(p, target) ?? throw new InvalidDataException("Unsupported accessor parameter.")) + " " +
                (Identifier(p.Name) ? p.Name : throw new InvalidDataException("Unsupported accessor parameter name.")));
            method = method.WithReturnType(SyntaxFactory.ParseTypeName(returnAlias))
                .WithParameterList(SyntaxFactory.ParseParameterList("(" + string.Join(", ", parameters) + ")"));
            if (unscopedTarget)
                method = method.WithAttributeLists(SyntaxFactory.SingletonList(SyntaxFactory.AttributeList(
                    SyntaxFactory.SingletonSeparatedList(SyntaxFactory.Attribute(SyntaxFactory.ParseName("global::" + unscoped))))));
        }
        if (interfaceDeclaration != null)
        {
            if (method.ConstraintClauses.Count != 0)
                throw new InvalidDataException("Explicit interface constraints are inherited; omit constraint clauses.");
            declarations.AppendLine("private " + method.ExplicitInterfaceSpecifier!.Name.NormalizeWhitespace() + " __StudioInterfaceCheck;");
            method = method.WithExplicitInterfaceSpecifier(null).WithIdentifier(SyntaxFactory.Identifier("__StudioExplicitMethod"));
            // The actual MethodImpl supplies inherited constraints. The ordinary
            // synthetic method needs an equivalent explicit constraint list.
            var constraintText = Constraints(target.GenericParameters, target)!;
            if (constraintText.Length != 0)
            {
                var declaration = SyntaxFactory.ParseMemberDeclaration("void X" + GenericList(target.GenericParameters) + "()" + constraintText + " {}") as MethodDeclarationSyntax;
                if (declaration == null || declaration.ContainsDiagnostics) throw new InvalidDataException("Unsupported explicit interface constraints.");
                method = method.WithConstraintClauses(declaration.ConstraintClauses);
            }
        }
        // A cast of the synthetic receiver to an interface is allowed only
        // when the exact constructed interface is declared on the real target.
        for (int i = 0; i < interfaceCasts.Length; i++)
            declarations.AppendLine("private " + interfaceCasts[i] + " __StudioCastCheck" + i + ";");
        if (constructorTarget && PointerSignatures.ContainsPointer(target.MethodSig) &&
            !constructorSyntax!.Modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)))
            constructorSyntax = constructorSyntax.WithModifiers(constructorSyntax.Modifiers.Add(SyntaxFactory.Token(SyntaxKind.UnsafeKeyword)));
        bool checkKnownDeclarations=!accessorTarget && !constructorTarget && !operatorTarget;
        bool explicitMethodImpl=method.AttributeLists.SelectMany(l=>l.Attributes).Any(a=>DeclarationContracts.Name(a.Name.ToString(),n=>n==DeclarationContracts.MethodImpl)!=null);
        if(checkKnownDeclarations)
        {
            var existing=DeclarationContracts.Source(target,references.IsFramework) ?? throw new InvalidDataException("Unsupported method/return attribute contract.");
            var parsed=SyntaxFactory.ParseMemberDeclaration(existing+"void __Contract() {}") as MethodDeclarationSyntax
                ?? throw new InvalidDataException("Invalid framework attribute contract.");
            var present=method.AttributeLists.SelectMany(l=>l.Attributes).Select(a=>DeclarationContracts.Name(a.Name.ToString(),n=>DeclarationContracts.Method(n)||DeclarationContracts.Return(n))).Where(n=>n!=null).ToHashSet();
            foreach(var list in parsed.AttributeLists)
            {
                var projected=list.Attributes.Single();
                var name=DeclarationContracts.Name(projected.Name.ToString(),n=>DeclarationContracts.Method(n)||DeclarationContracts.Return(n));
                if(!present.Contains(name))method=method.AddAttributeLists(list);
            }
        }
        var normalized = constructorTarget
            ? constructorSyntax!.WithIdentifier(SyntaxFactory.Identifier("__Patch")).NormalizeWhitespace().WithBody(constructorSyntax.Body).WithExpressionBody(constructorSyntax.ExpressionBody).WithInitializer(constructorSyntax.Initializer).ToFullString()
            : method.WithModifiers(modifiers).NormalizeWhitespace().WithBody(method.Body).WithExpressionBody(method.ExpressionBody).ToFullString();
        if (realInit)
        {
            var valueAlias = Alias(target.Parameters.Single(p => p.IsNormalMethodParameter).Type, target) ??
                throw new InvalidDataException("Unsupported init value type.");
            normalized = "public " + (PointerSignatures.ContainsPointer(target.MethodSig) ? "unsafe " : "") + valueAlias + " __StudioInit { init " + method.Body!.ToFullString() + " }";
        }
        if (constructorTarget && !target.IsStatic) syntheticConstructor = "";
        var typeHeader = structTarget
            ? "internal " + (target.DeclaringType.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.IsReadOnlyAttribute") ? "readonly " : "") +
                (refStructTarget ? "ref " : "") + "struct "
            : "internal abstract class ";
        var result = CompilationEngine.Compile(usings + "\n" + nestedAliases + "\n" + (skipLocalsContext ? "[module: global::System.Runtime.CompilerServices.SkipLocalsInit]\n" : "") + ownerLayout + typeHeader + "__Patch" + classGenerics + baseDeclaration + classConstraints + " {\n" + syntheticConstructor + declarations + normalized + "\n}", helperName, "dll", "any", false, unsafeContext, [], ct, framework, references.References, ValidateCallerInfo);
        void ValidateCallerInfo(CSharpCompilation compilation, SyntaxTree tree)
        {
            var semantic = compilation.GetSemanticModel(tree);
            foreach (var attr in tree.GetRoot(ct).DescendantNodes().OfType<AttributeSyntax>().Where(a => a.Parent?.Parent is ParameterSyntax p && p.Parent?.Parent is BaseMethodDeclarationSyntax))
            {
                if (semantic.GetSymbolInfo(attr, ct).Symbol is not IMethodSymbol ctor) continue;
                var type = ctor.ContainingType.ToDisplayString();
                if (DeclarationContracts.Parameter(type) && !FrameworkSymbol(ctor.ContainingType)) throw new InvalidDataException("Unrecognized flow attribute identity.");
                if (ContractAttribute(type) == null && type != "System.Runtime.InteropServices.OptionalAttribute" && type != "System.Runtime.InteropServices.MarshalAsAttribute")
                    throw new InvalidDataException("Unrecognized parameter attribute identity.");
            }
            foreach (var attr in tree.GetRoot(ct).DescendantNodes().OfType<AttributeSyntax>().Where(a => a.Parent?.Parent is BaseMethodDeclarationSyntax))
            {
                var name = attr.Name.ToString();
                var required = IsUnscopedAttributeName(name) ? unscoped : IsUnmanagedEntryName(name) ? unmanagedEntry : IsSkipLocalsName(name) ? skipLocals : IsMarshalName(name) ? "System.Runtime.InteropServices.MarshalAsAttribute" : DeclarationContracts.Name(name,n=>DeclarationContracts.Method(n)||DeclarationContracts.Return(n)||n==DeclarationContracts.MethodImpl);
                if (required != null && semantic.GetSymbolInfo(attr, ct).Symbol is IMethodSymbol ctor && (ctor.ContainingType.ToDisplayString() != required || DeclarationContracts.KnownSource(name) && !FrameworkSymbol(ctor.ContainingType)))
                    throw new InvalidDataException("Unrecognized declaration attribute.");
            }
            bool FrameworkSymbol(INamedTypeSymbol type)
            {
                var identity=type.ContainingAssembly.Identity;
                return identity.PublicKeyToken.Length==8 && references.IsFramework(new AssemblyRefUser(identity.Name,identity.Version,new PublicKeyToken(identity.PublicKeyToken.ToArray())));
            }
            // Conditional calls may be omitted based on build symbols that
            // are not recoverable from the original PE. Reject rather than
            // silently introduce or drop such calls.
            // Walk complete operation trees, including implicit collection
            // initializer calls, object creations and nested local functions.
            foreach (var member in tree.GetRoot(ct).DescendantNodes().Where(n => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax))
            {
                ct.ThrowIfCancellationRequested();
                var operation = semantic.GetOperation(member, ct);
                if (operation == null) continue;
                foreach(var item in operation.DescendantsAndSelf())
                {
                    var called=item switch{IInvocationOperation x=>x.TargetMethod,IMethodReferenceOperation x=>x.Method,_=>null};
                    if(called?.GetAttributes().Any(a=>a.AttributeClass?.ToDisplayString()==DeclarationContracts.Conditional)==true)
                        throw new InvalidDataException("Conditional method calls require original build symbols and are not supported.");
                }
                foreach (var argument in operation.DescendantsAndSelf().OfType<IArgumentOperation>().Where(a => a.ArgumentKind == ArgumentKind.DefaultValue))
                {
                    if (argument.Parameter?.GetAttributes().Any(a =>
                        a.AttributeClass?.ToDisplayString() is "System.Runtime.CompilerServices.CallerFilePathAttribute" or "System.Runtime.CompilerServices.CallerLineNumberAttribute" ||
                        (accessorTarget || operatorTarget || interfaceDeclaration != null) &&
                        a.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.CallerMemberNameAttribute") == true)
                        throw new InvalidDataException("Pass caller file/line or synthetic member-name arguments explicitly; the original source location is unavailable.");
                }
            }
        }
        if (result.Image == null) return result;
        using var helper = ModuleDefMD.Load(result.Image);
        var patchType = helper.Types.Single(t => t.Name == "__Patch" || t.Name.String.StartsWith("__Patch`", StringComparison.Ordinal));
        if (interfaceDeclaration != null)
        {
            var marker = patchType.Fields.SingleOrDefault(f => f.Name == "__StudioInterfaceCheck");
            if (marker == null || TypeKey(marker.FieldSig.Type) != TypeKey(interfaceDeclaration.DeclaringType.ToTypeSig()))
                throw new InvalidDataException("Explicit interface type must remain unchanged.");
            patchType.Fields.Remove(marker);
        }
        for (int i = 0; i < interfaceCasts.Length; i++)
        {
            var marker = patchType.Fields.SingleOrDefault(f => f.Name == "__StudioCastCheck" + i);
            if (marker == null || !target.DeclaringType.Interfaces.Any(x =>
                TypeKey(x.Interface.ToTypeSig()) == TypeKey(marker.FieldSig.Type)))
                throw new InvalidDataException("Receiver casts require an interface declared by the target type.");
            patchType.Fields.Remove(marker);
        }
        var replacement = patchType.Methods.SingleOrDefault(m => realInit ? m.Name == "set___StudioInit" && SignatureKey(m) == SignatureKey(target) :
            accessorTarget ? m.Name == "__StudioAccessor" && (initTarget ? m.MethodSig.RetType.ElementType == ElementType.Void && m.MethodSig.HasThis == target.MethodSig.HasThis && m.MethodSig.Params.Select(TypeKey).SequenceEqual(target.MethodSig.Params.Select(TypeKey)) : SignatureKey(m) == SignatureKey(target)) :
            operatorTarget ? m.Name == "__StudioOperator" && SignatureKey(m) == SignatureKey(target) : interfaceDeclaration == null ? Key(m) == Key(target) :
            m.Name == "__StudioExplicitMethod" && SignatureKey(m) == SignatureKey(target))
            ?? throw new InvalidDataException("Method signature must remain unchanged.");
        if (replacement.MethodSig.Params.Count != target.MethodSig.Params.Count || !initTarget && replacement.MethodSig.RetType.FullName != target.MethodSig.RetType.FullName || !replacement.MethodSig.Params.Select(p => p.FullName).SequenceEqual(target.MethodSig.Params.Select(p => p.FullName)))
            throw new InvalidDataException("Method signature must remain unchanged.");
        if (!SameConstraints(target.GenericParameters, replacement.GenericParameters) ||
            !SameConstraints(target.DeclaringType.GenericParameters, patchType.GenericParameters))
            throw new InvalidDataException("Generic constraints must remain unchanged.");
        if (checkKnownDeclarations && !DeclarationContracts.Same(target,replacement,references.IsFramework))
            throw new InvalidDataException("Method or return attribute contract changed.");
        if(explicitMethodImpl && target.ImplAttributes!=replacement.ImplAttributes)
            throw new InvalidDataException("Method implementation flags changed.");
        if (unmanagedContract != UnmanagedDeclaration(replacement))
            throw new InvalidDataException("Unmanaged entry-point metadata changed.");
        if (UnscopedReceiver(target) != UnscopedReceiver(replacement))
            throw new InvalidDataException("Unscoped receiver contract changed.");
        if (ReturnReadOnly(target) != ReturnReadOnly(replacement)) throw new InvalidDataException("Return reference contract changed.");
        if (!SameParameterContract(target, replacement))
            throw new InvalidDataException("Parameter reference, scoped, optional default and params contracts must remain unchanged.");
        foreach (var stub in patchType.Methods)
            if (stub != replacement && methodMap.TryGetValue(Key(stub), out var originalStub) && (!DeclarationContracts.Same(originalStub,stub,references.IsFramework) || !SameParameterContract(originalStub, stub) || UnmanagedDeclaration(originalStub) != UnmanagedDeclaration(stub) || UnscopedReceiver(originalStub) != UnscopedReceiver(stub) || ReturnReadOnly(originalStub) != ReturnReadOnly(stub) ||
                    !SameConstraints(originalStub.GenericParameters, stub.GenericParameters)))
                throw new InvalidDataException("Contextual reference, parameter or generic contract changed.");
        if (constructorTarget && !target.IsStatic && !structTarget)
        {
            // Retain the exact original initializer target (base or this).
            // Its arguments may be edited, but switching overloads or
            // creating a new constructor chain is outside body-editing scope.
            string? Initializer(MethodDef m)
            {
                var owner = m.DeclaringType;
                var baseType = owner.BaseType;
                static string DefinitionName(ITypeDefOrRef t) => t.ToTypeSig() is GenericInstSig generic
                    ? generic.GenericType.TypeDefOrRef.FullName : t.FullName;
                var calls = m.Body.Instructions.Where(i => i.OpCode == OpCodes.Call && i.Operand is IMethod call &&
                    call.Name == ".ctor" && (DefinitionName(call.DeclaringType) == owner.FullName ||
                    call.DeclaringType.FullName == baseType?.FullName)).Select(i => (IMethod)i.Operand).ToArray();
                if (calls.Length != 1) return null;
                var initializer = m.Body.Instructions.First(i => i.OpCode == OpCodes.Call && ReferenceEquals(i.Operand, calls[0]));
                if (m.Body.Instructions.TakeWhile(i => i != initializer).Any(i => i.OpCode == OpCodes.Stfld))
                    return null; // Field initializer ordering cannot be reconstructed safely.
                return (DefinitionName(calls[0].DeclaringType) == owner.FullName ? "self" : TypeKey(calls[0].DeclaringType.ToTypeSig())) +
                    "|" + SignatureKey(calls[0]);
            }
            var originalInitializer = Initializer(target);
            if (originalInitializer == null || originalInitializer != Initializer(replacement))
                throw new InvalidDataException("The original constructor initializer overload must remain unchanged.");
        }
        var originalDirections = target.Parameters.Where(p => p.IsNormalMethodParameter).Select(Direction).ToArray();
        var replacementDirections = replacement.Parameters.Where(p => p.IsNormalMethodParameter).Select(Direction).ToArray();
        if (originalDirections.Any(d => d == null) || !originalDirections.SequenceEqual(replacementDirections))
            throw new InvalidDataException("Parameter ref/in/out modifiers must remain unchanged.");
        guard.Position=0;
        var interop=InteropMetadata.Capture(guard,ct);
        guard.Position=0;
        var fieldMetadata=FieldMetadata.Capture(guard,ct);
        guard.Position=0;
        var referenceMetadata=ReferenceMetadata.Capture(guard,ct);
        if (!accessorTarget)
        {
            using var helperStream=new MemoryStream(result.Image,false);
            var projectedInterop=InteropMetadata.Capture(helperStream,ct);
            string MarshalKey(MethodDef m,ushort seq,IReadOnlyDictionary<int,string> data)
            {
                var p=m.ParamDefs.SingleOrDefault(p=>p.Sequence==seq);
                if(p==null)return "-";
                if(!data.TryGetValue(p.MDToken.ToInt32(),out var key))
                    throw new InvalidDataException("Missing parameter metadata.");
                return key;
            }
            foreach(var seq in target.ParamDefs.Select(p=>p.Sequence).Union(replacement.ParamDefs.Select(p=>p.Sequence)))
                if(MarshalKey(target,seq,interop)!=MarshalKey(replacement,seq,projectedInterop))
                    throw new InvalidDataException("Parameter or return marshaling contract changed.");
        }
        if (!LayoutContracts.SameOwner(target.DeclaringType, patchType))
            throw new InvalidDataException("Synthetic declaring type layout changed.");
        foreach (var field in patchType.Fields)
        {
            if (!fieldMap.TryGetValue(field.Name.String, out var original))
                throw new InvalidDataException("Unexpected contextual field.");
            var fixedOriginal=LayoutContracts.ReadFixed(original);
            var fixedProjection=LayoutContracts.ReadFixed(field);
            if (fixedOriginal!=null ? fixedProjection==null || !LayoutContracts.SameFixed(fixedOriginal,fixedProjection) :
                fixedProjection!=null || TypeKey(field.FieldSig.Type)!=TypeKey(original.FieldSig.Type) || FieldRefReadOnly(field)!=FieldRefReadOnly(original))
                throw new InvalidDataException("Contextual field type or fixed-buffer layout changed.");
            if (!FieldContracts.SameConstant(original,field,references.IsFramework))
                throw new InvalidDataException("Contextual constant value changed.");
            if (original.FieldOffset != field.FieldOffset)
                throw new InvalidDataException("Contextual field offset changed.");
        }
        if (exactLayout && !target.DeclaringType.IsExplicitLayout &&
            !patchType.Fields.Where(f=>!f.IsStatic).Select(f=>fieldMap[f.Name.String].MDToken.Raw)
             .SequenceEqual(target.DeclaringType.Fields.Where(f=>!f.IsStatic).Select(f=>f.MDToken.Raw)))
            throw new InvalidDataException("Sequential field order changed in the compiler context.");
        var oldState = GeneratedCodeMerger.StateMachineKind(target);
        var newState = GeneratedCodeMerger.StateMachineKind(replacement);
        if (oldState != null && oldState != newState) throw new InvalidDataException("Existing async/iterator state-machine kind must remain unchanged.");
        bool hadSelfReference = module.GetAssemblyRefs().Any(r => AssemblyNameComparer.CompareAll.Equals(r, module.Assembly));
        // Capture existing rows before the merge allocates new generated
        // definitions. Post-write verification uses those immutable RID keys,
        // not the positions of newly allocated members.
        var originalOwner = target.DeclaringType;
        uint ownerToken = originalOwner.MDToken.Raw;
        var ownerFields = originalOwner.Fields.Select(f => (Token: f.MDToken.Raw, f.Name, f.Attributes, Type: TypeKey(f.FieldSig.Type), ReadOnlyRef: FieldRefReadOnly(f))).ToArray();
        var ownerMethods = originalOwner.Methods.Select(m => (Token: m.MDToken.Raw, Key: Key(m), m.Attributes, m.ImplAttributes, Method: m)).ToArray();
        var ownerProperties = originalOwner.Properties.Select(p => (Token: p.MDToken.Raw, p.FullName, p.Attributes,
            Unscoped: p.CustomAttributes.Where(a => a.TypeFullName == unscoped).Select(AttributeKey).ToArray(),
            Get: p.GetMethods.Select(m => m.MDToken.Raw).ToArray(), Set: p.SetMethods.Select(m => m.MDToken.Raw).ToArray(),
            Other: p.OtherMethods.Select(m => m.MDToken.Raw).ToArray())).ToArray();
        var ownerEvents = originalOwner.Events.Select(e => (Token: e.MDToken.Raw, e.FullName, e.Attributes,
            Add: e.AddMethod?.MDToken.Raw, Remove: e.RemoveMethod?.MDToken.Raw, Invoke: e.InvokeMethod?.MDToken.Raw,
            Other: e.OtherMethods.Select(m => m.MDToken.Raw).ToArray())).ToArray();
        var originalRvaFields = module.GetTypes().SelectMany(t => t.Fields).Where(f => f.HasFieldRVA)
            .Select(f => (Token: f.MDToken.Raw, f.FullName, f.Attributes, Bytes: f.InitialValue, Aligned: (uint)f.RVA % GeneratedCodeMerger.KnownDataAlignment(f) == 0, Alignment: GeneratedCodeMerger.KnownDataAlignment(f))).ToArray();
        if (originalRvaFields.Any(f => f.Bytes == null)) throw new InvalidDataException("An original RVA field has no readable data.");
        var merger = new GeneratedCodeMerger(module, patchType, target, replacement, fieldMap, methodMap, Key, ct);
        merger.Merge();
        using var output = new MemoryStream();
        var writerOptions = new ModuleWriterOptions(module);
        writerOptions.MetadataOptions.Flags |= MetadataFlags.PreserveRids;
        module.Write(output, writerOptions);
        ct.ThrowIfCancellationRequested();
        var bytes = output.ToArray();
        using(var metadataStream=new MemoryStream(bytes,false)) InteropMetadata.Verify(interop,metadataStream,ct);
        using(var metadataStream=new MemoryStream(bytes,false)) FieldMetadata.Verify(fieldMetadata,metadataStream,ct);
        using(var metadataStream=new MemoryStream(bytes,false)) ReferenceMetadata.Verify(referenceMetadata,metadataStream,ct);
        using var check = ModuleDefMD.Load(bytes);
        merger.VerifyData(check);
        merger.VerifyBodies(check);
        guard.Position=0;
        using(var unchangedBaseline=ModuleDefMD.Load(guard)) OriginalMethodVerifier.Verify(unchangedBaseline,check,(uint)token,ct);
        foreach (var original in originalRvaFields)
        {
            ct.ThrowIfCancellationRequested();
            if (check.ResolveToken(original.Token) is not FieldDef f || f.FullName != original.FullName ||
                f.Attributes != original.Attributes || !f.HasFieldRVA || f.InitialValue == null ||
                !f.InitialValue.SequenceEqual(original.Bytes!) || original.Aligned && (uint)f.RVA % original.Alignment != 0)
                throw new InvalidDataException("Original static data changed during merge.");
        }
        if (check.GetAssemblyRefs().Any(r => AssemblyNameComparer.CompareAll.Equals(r, check.Assembly)) &&
            !hadSelfReference)
            throw new InvalidDataException("A reference to the output assembly itself escaped the transplant.");
        if (check.GetAssemblyRefs().Any(r => r.Name.String == helperName) ||
            check.GetModuleRefs().Any(r => r.Name.String == helperName || r.Name.String == helperName + ".dll"))
            throw new InvalidDataException("Synthetic patch assembly reference escaped the method transplant.");
        if (check.ResolveToken((uint)token) is not MethodDef verifiedMethod || verifiedMethod.FullName != target.FullName)
            throw new InvalidDataException("Edited method token changed during merge.");
        if (check.ResolveToken(ownerToken) is not TypeDef verifiedOwner || verifiedOwner.FullName != originalOwner.FullName ||
            verifiedOwner.Attributes != originalOwner.Attributes || !SameConstraints(originalOwner.GenericParameters, verifiedOwner.GenericParameters))
            throw new InvalidDataException("Declaring type identity or constraints changed during merge.");
        foreach (var original in ownerFields)
        {
            ct.ThrowIfCancellationRequested();
            if (check.ResolveToken(original.Token) is not FieldDef field || field.DeclaringType != verifiedOwner ||
                field.Name != original.Name || field.Attributes != original.Attributes || TypeKey(field.FieldSig.Type) != original.Type ||
                FieldRefReadOnly(field) != original.ReadOnlyRef)
                throw new InvalidDataException("Original field metadata changed during merge.");
        }
        foreach (var original in ownerMethods)
        {
            ct.ThrowIfCancellationRequested();
            if (check.ResolveToken(original.Token) is not MethodDef m || m.DeclaringType != verifiedOwner ||
                Key(m) != original.Key || m.Attributes != original.Attributes || m.ImplAttributes != original.ImplAttributes ||
                !SameConstraints(original.Method.GenericParameters, m.GenericParameters) ||
                !SameParameterRows(original.Method, m) || !DeclarationContracts.Same(original.Method,m,references.IsFramework) || UnmanagedDeclaration(original.Method) != UnmanagedDeclaration(m) || UnscopedReceiver(original.Method) != UnscopedReceiver(m) || !original.Method.Overrides.Select(o => o.MethodDeclaration.FullName)
                    .SequenceEqual(m.Overrides.Select(o => o.MethodDeclaration.FullName)))
                throw new InvalidDataException("Original method metadata changed during merge.");
        }
        foreach (var original in ownerProperties)
            if (check.ResolveToken(original.Token) is not PropertyDef p || p.DeclaringType != verifiedOwner ||
                p.FullName != original.FullName || p.Attributes != original.Attributes ||
                !p.CustomAttributes.Where(a => a.TypeFullName == unscoped).Select(AttributeKey).SequenceEqual(original.Unscoped) ||
                !p.GetMethods.Select(m => m.MDToken.Raw).SequenceEqual(original.Get) ||
                !p.SetMethods.Select(m => m.MDToken.Raw).SequenceEqual(original.Set) ||
                !p.OtherMethods.Select(m => m.MDToken.Raw).SequenceEqual(original.Other))
                throw new InvalidDataException("Original property metadata changed during merge.");
        foreach (var original in ownerEvents)
            if (check.ResolveToken(original.Token) is not EventDef e || e.DeclaringType != verifiedOwner ||
                e.FullName != original.FullName || e.Attributes != original.Attributes ||
                e.AddMethod?.MDToken.Raw != original.Add || e.RemoveMethod?.MDToken.Raw != original.Remove ||
                e.InvokeMethod?.MDToken.Raw != original.Invoke || !e.OtherMethods.Select(m => m.MDToken.Raw).SequenceEqual(original.Other))
                throw new InvalidDataException("Original event metadata changed during merge.");
        static bool SameParameterRows(MethodDef a, MethodDef b)
        {
            var x = a.ParamDefs.OrderBy(p => p.Sequence).ToArray();
            var y = b.ParamDefs.OrderBy(p => p.Sequence).ToArray();
            return x.Length == y.Length && x.Zip(y).All(pair =>
                pair.First.Sequence == pair.Second.Sequence && pair.First.Name == pair.Second.Name &&
                pair.First.Attributes == pair.Second.Attributes &&
                (pair.First.Constant == null && pair.Second.Constant == null ||
                    pair.First.Constant != null && pair.Second.Constant != null &&
                    pair.First.Constant.Type == pair.Second.Constant.Type && Equals(pair.First.Constant.Value, pair.Second.Constant.Value)) &&
                pair.First.CustomAttributes.Select(AttributeKey).OrderBy(n => n, StringComparer.Ordinal)
                    .SequenceEqual(pair.Second.CustomAttributes.Select(AttributeKey).OrderBy(n => n, StringComparer.Ordinal)));
        }
        foreach (var attribute in verifiedMethod.CustomAttributes.Where(a => a.TypeFullName == newState))
        {
            if (attribute.ConstructorArguments.Count != 1 || attribute.ConstructorArguments[0].Value is not TypeDefOrRefSig sig ||
                sig.TypeDefOrRef.ResolveTypeDef() is not TypeDef stateType || stateType.Module != check ||
                stateType.DeclaringType != verifiedMethod.DeclaringType)
                throw new InvalidDataException("State-machine metadata does not resolve inside the output module.");
        }
        if (check.Assembly?.FullName != module.Assembly.FullName) throw new InvalidDataException("Assembly identity changed.");
        return new(bytes, result.Diagnostics, result.Total);
    }
    private static string? OperatorName(string token, int arity, bool checkedOperator)
    {
        var suffix = (token, arity) switch {
            ("+",1) => "UnaryPlus", ("-",1) => "UnaryNegation", ("!",1) => "LogicalNot", ("~",1) => "OnesComplement",
            ("++",1) => "Increment", ("--",1) => "Decrement", ("true",1) => "True", ("false",1) => "False",
            ("+",2) => "Addition", ("-",2) => "Subtraction", ("*",2) => "Multiply", ("/",2) => "Division", ("%",2) => "Modulus",
            ("&",2) => "BitwiseAnd", ("|",2) => "BitwiseOr", ("^",2) => "ExclusiveOr", ("<<",2) => "LeftShift",
            (">>",2) => "RightShift", (">>>",2) => "UnsignedRightShift", ("==",2) => "Equality", ("!=",2) => "Inequality",
            ("<",2) => "LessThan", (">",2) => "GreaterThan", ("<=",2) => "LessThanOrEqual", (">=",2) => "GreaterThanOrEqual",
            _ => null
        };
        return suffix == null ? null : "op_" + (checkedOperator ? "Checked" : "") + suffix;
    }

}

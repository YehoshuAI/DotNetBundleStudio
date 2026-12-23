using dnlib.DotNet;

namespace DotNetBundleStudio;

/// <summary>Function pointer calling conventions are not included in
/// dnlib's TypeSig.FullName. Decode only known C# forms and include the
/// exact convention, nested signatures, and metadata scopes in comparisons.</summary>
internal static class PointerSignatures
{
    internal static bool ContainsPointer(TypeSig type) =>
        type is PtrSig or FnPtrSig ||
        type is GenericInstSig g && g.GenericArguments.Any(ContainsPointer) ||
        type.Next != null && ContainsPointer(type.Next);

    internal static bool ContainsPointer(MethodSig sig) =>
        ContainsPointer(sig.RetType) || sig.Params.Any(ContainsPointer);

    internal static bool HasSensitiveSignature(TypeSig type) =>
        type is ModifierSig or PtrSig or FnPtrSig ||
        type is GenericInstSig g && g.GenericArguments.Any(HasSensitiveSignature) ||
        type.Next != null && HasSensitiveSignature(type.Next);

    internal static bool HasSensitiveSignature(MethodSig sig) =>
        HasSensitiveSignature(sig.RetType) || sig.Params.Any(HasSensitiveSignature) ||
        sig.ParamsAfterSentinel?.Any(HasSensitiveSignature)==true;

    internal static bool SupportedCallSite(MethodSig sig) =>
        sig.CallingConvention is CallingConvention.Default or CallingConvention.C or CallingConvention.StdCall or
            CallingConvention.ThisCall or CallingConvention.FastCall or CallingConvention.Unmanaged &&
        !sig.HasThis && !sig.ExplicitThis && sig.GenParamCount == 0 &&
        (sig.ParamsAfterSentinel == null || sig.ParamsAfterSentinel.Count == 0);

    internal static string TypeKey(TypeSig type, Func<IAssembly,bool>? ignoreScope = null)
    {
        var details = new List<string>();
        void Scope(IAssembly? a)
        {
            if (a != null && !(ignoreScope?.Invoke(a) ?? false)) details.Add(a.FullNameToken);
        }
        void Walk(TypeSig t)
        {
            if (t is FnPtrSig fn)
            {
                if (fn.Signature is not MethodSig f) throw new InvalidDataException("Invalid function pointer signature.");
                details.Add("fn:" + (int)f.CallingConvention + ":" + f.GenParamCount + ":" + f.Params.Count);
                Walk(f.RetType);
                foreach (var p in f.Params) Walk(p);
                if (f.ParamsAfterSentinel != null)
                {
                    details.Add("sentinel");
                    foreach (var p in f.ParamsAfterSentinel) Walk(p);
                }
            }
            else if (t is GenericInstSig g)
            {
                Walk(g.GenericType);
                foreach (var p in g.GenericArguments) Walk(p);
            }
            else if (t is TypeDefOrRefSig r) Scope(r.TypeDefOrRef.DefinitionAssembly);
            else if (t is ModifierSig m)
            {
                details.Add((m is CModReqdSig ? "modreq:" : "modopt:") + m.Modifier.FullName);
                Scope(m.Modifier.DefinitionAssembly);
            }
            if (t.Next != null) Walk(t.Next);
        }
        Walk(type);
        return type.FullName + "|" + string.Join(";", details);
    }

    internal static string MethodKey(MethodSig sig, Func<IAssembly,bool>? ignoreScope = null) =>
        ((int)sig.CallingConvention) + "|" + sig.GenParamCount + "|" + TypeKey(sig.RetType,ignoreScope) + "|" +
        string.Join(";", sig.Params.Select(p => TypeKey(p,ignoreScope))) + "|" +
        (sig.ParamsAfterSentinel == null ? "" : "sentinel:" + string.Join(";",sig.ParamsAfterSentinel.Select(p=>TypeKey(p,ignoreScope))));

    internal static string? Source(FnPtrSig pointer, Func<TypeSig,string?> alias, Func<IAssembly,bool> isFramework)
    {
        if (pointer.Signature is not MethodSig sig || !SupportedCallSite(sig)) return null;
        string convention = sig.CallingConvention switch
        {
            CallingConvention.Default => "",
            CallingConvention.C => " unmanaged[Cdecl]",
            CallingConvention.StdCall => " unmanaged[Stdcall]",
            CallingConvention.ThisCall => " unmanaged[Thiscall]",
            CallingConvention.FastCall => " unmanaged[Fastcall]",
            CallingConvention.Unmanaged => " unmanaged",
            _ => ""
        };
        var ret = sig.RetType;
        var modifiers = new List<string>();
        while (ret is CModOptSig opt && opt.Modifier.FullName.StartsWith("System.Runtime.CompilerServices.CallConv", StringComparison.Ordinal))
        {
            if (sig.CallingConvention != CallingConvention.Unmanaged ||
                opt.Modifier.DefinitionAssembly is not { } scope || !isFramework(scope)) return null;
            var name = opt.Modifier.Name.String["CallConv".Length..];
            if (name is not ("Cdecl" or "Stdcall" or "Thiscall" or "Fastcall" or "SuppressGCTransition" or "MemberFunction") ||
                modifiers.Contains(name)) return null;
            modifiers.Add(name);
            ret = opt.Next;
        }
        if (modifiers.Count != 0) convention += "[" + string.Join(",",modifiers) + "]";
        string? Part(TypeSig type, bool result)
        {
            string prefix = "";
            if (type is ModifierSig mod)
            {
                if (mod.Modifier.DefinitionAssembly is not { } scope || !isFramework(scope)) return null;
                prefix = (mod, mod.Modifier.FullName) switch
                {
                    (CModReqdSig, "System.Runtime.InteropServices.InAttribute") => result ? "ref readonly " : "in ",
                    (CModReqdSig, "System.Runtime.InteropServices.OutAttribute") when !result => "out ",
                    (CModOptSig, "System.Runtime.CompilerServices.RequiresLocationAttribute") when !result => "ref readonly ",
                    _ => ""
                };
                if (prefix.Length == 0 || mod.Next is not ByRefSig) return null;
                type = mod.Next;
            }
            if (type is ByRefSig byref)
            {
                if (prefix.Length == 0) prefix = "ref ";
                type = byref.Next;
            }
            var text = alias(type);
            if (text == null || text == "void" && (!result || prefix.Length != 0)) return null;
            return prefix + text;
        }
        var args = sig.Params.Select(p => Part(p,false)).Append(Part(ret,true)).ToArray();
        return args.Any(a => a == null) ? null : "delegate*" + convention + "<" + string.Join(",",args) + ">";
    }
}

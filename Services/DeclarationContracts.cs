using dnlib.DotNet;

namespace DotNetBundleStudio;

/// <summary>Known framework attributes whose declaration contracts can be
/// represented in the synthetic C# context. Arbitrary attributes are not edits.</summary>
internal static class DeclarationContracts
{
    internal const string Conditional="System.Diagnostics.ConditionalAttribute";
    internal const string MethodImpl="System.Runtime.CompilerServices.MethodImplAttribute";
    private const string Flow="System.Diagnostics.CodeAnalysis.";
    internal static bool Parameter(string name) => name is
        Flow+"AllowNullAttribute" or Flow+"DisallowNullAttribute" or Flow+"MaybeNullAttribute" or Flow+"NotNullAttribute" or
        Flow+"MaybeNullWhenAttribute" or Flow+"NotNullWhenAttribute" or Flow+"NotNullIfNotNullAttribute" or Flow+"DoesNotReturnIfAttribute";
    internal static bool Method(string name) => name is Conditional or "System.ObsoleteAttribute" or
        "System.Diagnostics.DebuggerHiddenAttribute" or "System.Diagnostics.DebuggerStepThroughAttribute" or "System.Diagnostics.DebuggerNonUserCodeAttribute" or
        Flow+"DoesNotReturnAttribute" or Flow+"MemberNotNullAttribute" or Flow+"MemberNotNullWhenAttribute";
    internal static bool Return(string name) => name is Flow+"MaybeNullAttribute" or Flow+"NotNullAttribute" or Flow+"NotNullIfNotNullAttribute";
    internal static string? Name(string source,Func<string,bool> filter)
    {
        var simple=source.Split('.').Last().Split(':').Last();
        if(!simple.EndsWith("Attribute",StringComparison.Ordinal))simple+="Attribute";
        foreach(var ns in new[]{"System.","System.Diagnostics.",Flow,"System.Runtime.CompilerServices."})
            if(filter(ns+simple))return ns+simple;
        return null;
    }
    internal static bool KnownSource(string source)=>Name(source,n=>Method(n)||Return(n)||n==MethodImpl)!=null;
    internal static string? Render(CustomAttribute attr,Func<IAssembly,bool> framework)
    {
        if(attr.AttributeType.DefinitionAssembly is not { } scope || !framework(scope))return null;
        // Only accept simple primitive and string arguments, including the
        // member-name arrays on MemberNotNull/MemberNotNullWhen.
        static string? Arg(CAArgument a)=>a.Value switch
        {
            null=>"null",
            UTF8String s=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s.String,true),
            bool b=>b?"true":"false",
            IList<CAArgument> list when list.All(x=>x.Value is UTF8String)=>"new string[] { "+string.Join(", ",list.Select(Arg))+" }",
            _=>null
        };
        var args=attr.ConstructorArguments.Select(Arg).ToList();
        if(args.Any(x=>x==null))return null;
        foreach(var n in attr.NamedArguments.OrderBy(n=>n.Name.String,StringComparer.Ordinal))
        {
            if(attr.TypeFullName!="System.ObsoleteAttribute" || n.IsField || n.Name.String is not ("DiagnosticId" or "UrlFormat"))return null;
            var text=Arg(n.Argument);
            if(text==null)return null;
            args.Add(n.Name.String+" = "+text);
        }
        return "global::"+attr.TypeFullName+"("+string.Join(", ",args)+")";
    }
    internal static IEnumerable<CustomAttribute> MethodAttributes(MethodDef m)=>m.CustomAttributes.Where(a=>Method(a.TypeFullName));
    internal static IEnumerable<CustomAttribute> ReturnAttributes(MethodDef m)=>
        m.ParamDefs.FirstOrDefault(p=>p.Sequence==0)?.CustomAttributes.Where(a=>Return(a.TypeFullName))??Enumerable.Empty<CustomAttribute>();
    internal static string? Source(MethodDef m,Func<IAssembly,bool> framework)
    {
        var list=new List<string>();
        foreach(var a in MethodAttributes(m)){
            var text=Render(a,framework);if(text==null)return null;
            list.Add("["+text+"] ");
        }
        foreach(var a in ReturnAttributes(m)){
            var text=Render(a,framework);if(text==null)return null;
            list.Add("[return: "+text+"] ");
        }
        return string.Concat(list);
    }
    internal static bool Same(MethodDef a,MethodDef b,Func<IAssembly,bool> framework)
    {
        static string? Key(CustomAttribute x,Func<IAssembly,bool> framework)=>Render(x,framework);
        bool Equal(IEnumerable<CustomAttribute> x,IEnumerable<CustomAttribute> y) {
            var left=x.Select(a=>Key(a,framework)).ToArray();var right=y.Select(a=>Key(a,framework)).ToArray();
            return left.All(s=>s!=null)&&right.All(s=>s!=null)&&left.OrderBy(s=>s,StringComparer.Ordinal).SequenceEqual(right.OrderBy(s=>s,StringComparer.Ordinal));
        }
        return Equal(MethodAttributes(a),MethodAttributes(b))&&Equal(ReturnAttributes(a),ReturnAttributes(b));
    }
}

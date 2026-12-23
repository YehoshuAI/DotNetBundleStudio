using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DotNetBundleStudio;

/// <summary>Make the decompiler's selected-accessor body editable without
/// changing the original compiler-generated metadata or backing-field identity.</summary>
internal static class AccessorSource
{
    internal const string FieldAlias = "__StudioBackingField";
    internal static bool IsAccessor(MethodDef method) =>
        method.DeclaringType.Properties.Any(p => p.GetMethod == method || p.SetMethod == method) ||
        method.DeclaringType.Events.Any(e => e.AddMethod == method || e.RemoveMethod == method);

    internal static FieldDef? BackingField(MethodDef method)
    {
        var property = method.DeclaringType.Properties.SingleOrDefault(p => p.GetMethod == method || p.SetMethod == method);
        if (property == null || method.DeclaringType.Fields.Any(f => f.Name == FieldAlias) ||
            method.DeclaringType.Methods.Any(m => m.Name == FieldAlias) ||
            method.DeclaringType.Properties.Any(p => p.Name == FieldAlias) ||
            method.DeclaringType.Events.Any(e => e.Name == FieldAlias)) return null;
        return method.DeclaringType.Fields.SingleOrDefault(f => f.Name == "<" + property.Name + ">k__BackingField" &&
            f.IsStatic == method.IsStatic && f.FieldSig.Type.FullName == property.PropertySig.RetType.FullName &&
            f.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"));
    }

    internal static string Normalize(string source, MethodDef method)
    {
        if (!IsAccessor(method)) return source;
        // The accessor's CompilerGenerated attribute remains on the real
        // method; in a standalone block it is not valid C# syntax.
        if (method.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute"))
        {
            var attribute = new System.Text.RegularExpressions.Regex(@"(?m)^\s*\[CompilerGenerated(?:Attribute)?\][ \t]*\r?\n").Match(source);
            if (attribute.Success && source.IndexOf('{') is var block && block >= 0 && attribute.Index < block)
                source = source.Remove(attribute.Index, attribute.Length).Insert(attribute.Index, "\n");
        }
        var field = BackingField(method);
        if (field == null) return source;
        var name = field.Name.String;
        // Only replace the invalid metadata identifier at lexical '<' tokens,
        // never occurrences within string literals or comments.
        var offsets = SyntaxFactory.ParseTokens(source).Where(t => t.IsKind(SyntaxKind.LessThanToken) &&
            t.SpanStart + name.Length <= source.Length &&
            source.AsSpan(t.SpanStart, name.Length).SequenceEqual(name.AsSpan()) &&
            (t.SpanStart + name.Length == source.Length || !SyntaxFacts.IsIdentifierPartCharacter(source[t.SpanStart + name.Length])))
            .Select(t => t.SpanStart).OrderByDescending(x => x).ToArray();
        foreach (var start in offsets) source = source.Remove(start, name.Length).Insert(start, FieldAlias);
        return source;
    }
}

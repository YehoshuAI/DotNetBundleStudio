using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotNetBundleStudio;

/// <summary>Restore a selected method's C# 13 byref-like anti-constraint when
/// the decompiler omits it. The underlying metadata is never changed here.</summary>
internal static class ModernGenericSource
{
    internal static string Normalize(string source, IReadOnlyCollection<string> parameters)
    {
        if (parameters.Count == 0) return source;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp14));
        var root = tree.GetCompilationUnitRoot();
        int offset = root.Usings.Count == 0 ? 0 : root.Usings.Last().FullSpan.End;
        const string prefix = "class __DBSDisplay {\n";
        var wrapper = CSharpSyntaxTree.ParseText(prefix + source[offset..] + "\n}", new CSharpParseOptions(LanguageVersion.CSharp14)).GetCompilationUnitRoot();
        if (wrapper.ContainsDiagnostics || wrapper.Members.Count != 1 ||
            wrapper.Members[0] is not ClassDeclarationSyntax cls || cls.Members.Count != 1 ||
            cls.Members[0] is not MethodDeclarationSyntax method || method.ExplicitInterfaceSpecifier != null ||
            method.TypeParameterList == null) return source; // Do not guess at malformed or explicit-implementation syntax.
        var insertions = new List<(int Offset, string Text)>();
        var missing = new List<string>();
        foreach (var parameter in method.TypeParameterList.Parameters)
        {
            if (!parameters.Contains(parameter.Identifier.ValueText)) continue;
            var clause = method.ConstraintClauses.SingleOrDefault(c => c.Name.Identifier.ValueText == parameter.Identifier.ValueText);
            if (clause == null) missing.Add(" where " + parameter.Identifier.Text + " : allows ref struct");
            else if (!clause.Constraints.Any(c => c.NormalizeWhitespace().ToFullString() == "allows ref struct"))
                insertions.Add((offset + clause.Span.End - prefix.Length, ", allows ref struct"));
        }
        if (missing.Count != 0)
        {
            int end = method.ConstraintClauses.Count == 0 ? method.ParameterList.Span.End : method.ConstraintClauses.Last().Span.End;
            insertions.Add((offset + end - prefix.Length, string.Concat(missing)));
        }
        // At a shared offset append to the old clause before adding new clauses.
        foreach (var insertion in insertions.GroupBy(i => i.Offset).OrderByDescending(g => g.Key))
            source = source.Insert(insertion.Key, string.Concat(insertion.Select(i => i.Text)));
        return source;
    }
}

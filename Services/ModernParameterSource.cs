using dnlib.DotNet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DotNetBundleStudio;

/// <summary>Convert the decompiler's metadata spelling of params collections
/// into C# syntax for the selected declaration only. Never alter the module.</summary>
internal static class ModernParameterSource
{
    internal static string Normalize(string source, MethodDef method)
    {
        var actual = method.Parameters.Where(p => p.IsNormalMethodParameter).ToArray();
        if (!actual.Any(p => p.ParamDef?.CustomAttributes.Any(a =>
            a.TypeFullName == "System.Runtime.CompilerServices.ParamCollectionAttribute") == true)) return source;
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var root = CSharpSyntaxTree.ParseText(source, options).GetCompilationUnitRoot();
        int offset = root.Usings.Count == 0 ? 0 : root.Usings.Last().FullSpan.End;
        const string prefix = "class __DBSDisplay {\n";
        var wrapper = CSharpSyntaxTree.ParseText(prefix + source[offset..] + "\n}", options).GetCompilationUnitRoot();
        if (wrapper.ContainsDiagnostics || wrapper.Members.Count != 1 ||
            wrapper.Members[0] is not ClassDeclarationSyntax cls || cls.Members.Count != 1) return source;
        var list = cls.Members[0] switch
        {
            MethodDeclarationSyntax m => m.ParameterList,
            ConstructorDeclarationSyntax c => c.ParameterList,
            _ => null
        };
        if (list == null || list.Parameters.Count != actual.Length) return source;
        var edits = new List<(int Start, int Length, string Text)>();
        for (int i = 0; i < actual.Length; i++)
        {
            var p = list.Parameters[i];
            if (p.Identifier.ValueText != actual[i].Name ||
                actual[i].ParamDef?.CustomAttributes.Any(a => a.TypeFullName == "System.Runtime.CompilerServices.ParamCollectionAttribute") != true ||
                p.Modifiers.Any(m => m.IsKind(SyntaxKind.ParamsKeyword))) continue;
            var attr = p.AttributeLists.SingleOrDefault(a => a.Attributes.Count == 1 &&
                a.Attributes[0].ArgumentList == null &&
                a.Attributes[0].Name.ToString() is "ParamCollection" or "ParamCollectionAttribute" or
                    "System.Runtime.CompilerServices.ParamCollection" or "System.Runtime.CompilerServices.ParamCollectionAttribute");
            if (attr == null) continue;
            var replacement = p.WithAttributeLists(p.AttributeLists.Remove(attr))
                .WithModifiers(SyntaxFactory.TokenList(SyntaxFactory.Token(SyntaxKind.ParamsKeyword).WithTrailingTrivia(SyntaxFactory.Space)));
            edits.Add((offset + p.SpanStart - prefix.Length, p.Span.Length, replacement.WithoutLeadingTrivia().WithoutTrailingTrivia().ToFullString()));
        }
        foreach (var e in edits.OrderByDescending(e => e.Start))
            source = source.Remove(e.Start, e.Length).Insert(e.Start, e.Text);
        return source;
    }
}

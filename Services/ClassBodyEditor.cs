using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using dnlib.DotNet;

namespace DotNetBundleStudio;

// Whole-class source view, atomic batch of existing ordinary method body edits.
// Structural changes must use the explicit metadata editor instead.
internal static class ClassBodyEditor
{
    internal static CompilationEngine.Result Patch(string path,string hash,int token,string source,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(source.Length>500000)throw new InvalidDataException("Class source exceeds the 500,000 character limit.");
        long bytes=0;
        using var module=AssemblySnapshot.Open(path,hash,ref bytes,ct);
        if(module.ResolveToken((uint)token) is not TypeDef type||type.MDToken.ToInt32()!=token||
            type.IsNested||type.IsValueType||type.IsInterface||type.HasGenericParameters||type.IsGlobalModuleType)
            throw new InvalidDataException("Class editing supports ordinary top-level non-generic classes.");
        string original=new DecompilerService().Run("class-edit",path,hash,token,false,ct);
        CompilationUnitSyntax Parse(string text){
            var root=CSharpSyntaxTree.ParseText(text,new CSharpParseOptions(LanguageVersion.Preview),cancellationToken:ct).GetCompilationUnitRoot(ct);
            if(root.GetDiagnostics().Any(d=>d.Severity==DiagnosticSeverity.Error))
                throw new InvalidDataException("Class source must be syntactically valid C#.");
            return root;
        }
        ClassDeclarationSyntax Find(CompilationUnitSyntax root){
            var matches=root.DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c=>c.Identifier.ValueText==type.Name.String&&
                !c.Ancestors().OfType<TypeDeclarationSyntax>().Any()).ToArray();
            if(matches.Length!=1)throw new InvalidDataException("Class declaration identity changed.");
            return matches[0];
        }
        var before=Parse(original);var after=Parse(source);
        var oldClass=Find(before);var newClass=Find(after);
        var oldMethods=oldClass.Members.OfType<MethodDeclarationSyntax>().ToArray();
        var newMethods=newClass.Members.OfType<MethodDeclarationSyntax>().ToArray();
        MethodDeclarationSyntax Strip(MethodDeclarationSyntax m)=>m.WithBody(SyntaxFactory.Block()).WithExpressionBody(null).WithSemicolonToken(default);
        CompilationUnitSyntax StripBodies(CompilationUnitSyntax root,MethodDeclarationSyntax[] methods)=>root.ReplaceNodes(methods,(a,b)=>Strip(b));
        if(oldMethods.Length!=newMethods.Length||!StripBodies(before,oldMethods).IsEquivalentTo(StripBodies(after,newMethods)))
            throw new InvalidDataException("Class signatures, fields, properties, constructors, nested types and other declarations must remain unchanged. Use individual member or metadata editing.");
        var changes=new List<(int Token,string Source)>();
        for(int i=0;i<oldMethods.Length;i++){
            ct.ThrowIfCancellationRequested();
            if(oldMethods[i].IsEquivalentTo(newMethods[i]))continue;
            string name=oldMethods[i].Identifier.ValueText;
            var matches=type.Methods.Where(m=>m.Name==name&&m.HasBody&&!m.IsSpecialName&&!m.HasGenericParameters).ToArray();
            if(matches.Length!=1||type.Methods.Count(m=>m.Name==name)!=1)
                throw new InvalidDataException("Class batch editing requires an unambiguous ordinary method: "+name+". Use Edit Method for overloads.");
            changes.Add((matches[0].MDToken.ToInt32(),newMethods[i].ToFullString()));
        }
        if(changes.Count is <1 or >16)throw new InvalidDataException("Change between one and sixteen ordinary method bodies per class edit.");
        // Use a unique adjacent scratch file to retain exact sibling dependency
        // resolution. The original image is never overwritten during validation.
        string scratch=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!,".studio-class-"+Guid.NewGuid().ToString("N")+".dll");
        bool created=false;byte[]? image=null;string nextPath=path,nextHash=hash;
        try{
            foreach(var change in changes){
                ct.ThrowIfCancellationRequested();
                var result=MethodEditor.Patch(nextPath,nextHash,change.Token,change.Source,ct);
                if(result.Image==null)return result;
                image=result.Image;
                if(!created){using var output=new FileStream(scratch,FileMode.CreateNew,FileAccess.Write,FileShare.None);created=true;output.Write(image);}
                else File.WriteAllBytes(scratch,image);
                nextPath=scratch;nextHash=ResourceInspector.Fingerprint(scratch);
            }
            ct.ThrowIfCancellationRequested();
            if(!string.Equals(ResourceInspector.Fingerprint(path),hash,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Original assembly changed during class editing.");
            return new(image,[],0);
        }finally{if(created)File.Delete(scratch);}
    }
}

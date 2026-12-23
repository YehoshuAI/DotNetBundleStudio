using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace DotNetBundleStudio;

/// <summary>Existing reference rows must keep their identities and signatures.
/// Newly imported references may be appended; old tokens must not be retargeted.</summary>
internal static class ReferenceMetadata
{
    internal static Dictionary<int,string> Capture(Stream stream,CancellationToken ct)
    {
        using var pe=new PEReader(stream,PEStreamOptions.LeaveOpen);
        var md=pe.GetMetadataReader();
        var rows=new Dictionary<int,string>();
        string S(StringHandle h)=>md.GetString(h);
        string B(BlobHandle h)=>h.IsNil?"":Convert.ToHexString(md.GetBlobBytes(h));
        void Add(EntityHandle h,params object[] values){
            ct.ThrowIfCancellationRequested();
            rows.Add(MetadataTokens.GetToken(h),JsonSerializer.Serialize(values));
        }
        foreach(var h in md.AssemblyReferences){
            var r=md.GetAssemblyReference(h);
            Add(h,S(r.Name),r.Version.ToString(),S(r.Culture),(int)r.Flags,B(r.PublicKeyOrToken),B(r.HashValue));
        }
        foreach(var h in md.TypeReferences){
            var r=md.GetTypeReference(h);
            Add(h,S(r.Namespace),S(r.Name),MetadataTokens.GetToken(r.ResolutionScope));
        }
        foreach(var h in md.MemberReferences){
            var r=md.GetMemberReference(h);
            Add(h,S(r.Name),MetadataTokens.GetToken(r.Parent),B(r.Signature));
        }
        for(int i=1;i<=md.GetTableRowCount(TableIndex.ModuleRef);i++){
            var h=MetadataTokens.ModuleReferenceHandle(i);
            Add(h,S(md.GetModuleReference(h).Name));
        }
        for(int i=1;i<=md.GetTableRowCount(TableIndex.TypeSpec);i++){
            var h=MetadataTokens.TypeSpecificationHandle(i);
            Add(h,B(md.GetTypeSpecification(h).Signature));
        }
        for(int i=1;i<=md.GetTableRowCount(TableIndex.MethodSpec);i++){
            var h=MetadataTokens.MethodSpecificationHandle(i);
            var r=md.GetMethodSpecification(h);
            Add(h,MetadataTokens.GetToken(r.Method),B(r.Signature));
        }
        return rows;
    }
    internal static void Verify(IReadOnlyDictionary<int,string> original,Stream stream,CancellationToken ct)
    {
        var after=Capture(stream,ct);
        foreach(var (token,row) in original){
            ct.ThrowIfCancellationRequested();
            if(!after.TryGetValue(token,out var current)||current!=row)
                throw new InvalidDataException("Original reference identity or signature changed (token 0x"+token.ToString("X8")+").");
        }
    }
}

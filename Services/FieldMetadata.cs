using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.Json;

namespace DotNetBundleStudio;

/// <summary>Preserve original field flags, signature blobs, constant rows and
/// attribute payloads. PreserveRids retains signature and constructor tokens.</summary>
internal static class FieldMetadata
{
    internal static Dictionary<int,string> Capture(Stream stream,CancellationToken ct)
    {
        using var pe=new PEReader(stream,PEStreamOptions.LeaveOpen);
        var md=pe.GetMetadataReader();
        var rows=new Dictionary<int,string>();
        string Blob(BlobHandle h)=>h.IsNil?"-":Convert.ToHexString(md.GetBlobBytes(h));
        foreach(var h in md.FieldDefinitions)
        {
            ct.ThrowIfCancellationRequested();
            var f=md.GetFieldDefinition(h);
            var c=f.GetDefaultValue();
            var constant=c.IsNil?"-":((int)md.GetConstant(c).TypeCode)+":"+Blob(md.GetConstant(c).Value);
            var attributes=f.GetCustomAttributes().Select(a=>{
                var attr=md.GetCustomAttribute(a);
                return MetadataTokens.GetToken(attr.Constructor)+":"+Blob(attr.Value);
            }).OrderBy(x=>x,StringComparer.Ordinal).ToArray();
            rows.Add(MetadataTokens.GetToken(h),JsonSerializer.Serialize(new object[]{md.GetString(f.Name),(int)f.Attributes,Blob(f.Signature),constant,attributes}));
        }
        return rows;
    }
    internal static void Verify(IReadOnlyDictionary<int,string> original,Stream stream,CancellationToken ct)
    {
        var after=Capture(stream,ct);
        foreach(var (token,row) in original)
        {
            ct.ThrowIfCancellationRequested();
            if(!after.TryGetValue(token,out var current)||current!=row)
                throw new InvalidDataException("Original field signature, constant or attribute metadata changed (token 0x"+token.ToString("X8")+").");
        }
    }
}

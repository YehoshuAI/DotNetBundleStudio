using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace DotNetBundleStudio;

/// <summary>Check original layout/marshaling/import rows by preserved metadata
/// token. This compares bytes without invoking the CLR marshaler or native code.</summary>
internal static class InteropMetadata
{
    internal static Dictionary<int,string> Capture(Stream image, CancellationToken ct)
    {
        using var pe=new PEReader(image, PEStreamOptions.LeaveOpen);
        var md=pe.GetMetadataReader();
        var result=new Dictionary<int,string>();
        string Blob(BlobHandle b)=>b.IsNil?"-":Convert.ToHexString(md.GetBlobBytes(b));
        string TypeName(EntityHandle h)=>h.Kind switch
        {
            HandleKind.TypeReference=> Name(md.GetTypeReference((TypeReferenceHandle)h).Namespace,md.GetTypeReference((TypeReferenceHandle)h).Name),
            HandleKind.TypeDefinition=> Name(md.GetTypeDefinition((TypeDefinitionHandle)h).Namespace,md.GetTypeDefinition((TypeDefinitionHandle)h).Name),
            _=>""
        };
        string Name(StringHandle ns,StringHandle name)=>md.GetString(ns)+"."+md.GetString(name);
        string LayoutAttributes(CustomAttributeHandleCollection attributes)
        {
            var keys=new List<string>();
            foreach(var h in attributes)
            {
                var a=md.GetCustomAttribute(h);
                EntityHandle owner=a.Constructor.Kind switch
                {
                    HandleKind.MemberReference=>md.GetMemberReference((MemberReferenceHandle)a.Constructor).Parent,
                    HandleKind.MethodDefinition=>md.GetMethodDefinition((MethodDefinitionHandle)a.Constructor).GetDeclaringType(),
                    _=>default
                };
                var name=TypeName(owner);
                if(name is LayoutContracts.FixedBuffer or LayoutContracts.InlineArray)
                    keys.Add(name+":"+Blob(a.Value));
            }
            return string.Join(";",keys.OrderBy(x=>x,StringComparer.Ordinal));
        }
        foreach(var h in md.TypeDefinitions)
        {
            ct.ThrowIfCancellationRequested();
            var t=md.GetTypeDefinition(h);var layout=t.GetLayout();
            result.Add(MetadataTokens.GetToken(h),
                ((int)(t.Attributes & (TypeAttributes.LayoutMask|TypeAttributes.StringFormatMask)))+"|"+layout.PackingSize+"|"+layout.Size+"|"+LayoutAttributes(t.GetCustomAttributes()));
        }
        foreach(var h in md.FieldDefinitions)
        {
            ct.ThrowIfCancellationRequested();
            var f=md.GetFieldDefinition(h);
            result.Add(MetadataTokens.GetToken(h),f.GetOffset()+"|"+Blob(f.GetMarshallingDescriptor())+"|"+LayoutAttributes(f.GetCustomAttributes()));
        }
        foreach(var h in md.MethodDefinitions)
        {
            ct.ThrowIfCancellationRequested();
            var m=md.GetMethodDefinition(h);var import=m.GetImport();
            result.Add(MetadataTokens.GetToken(h),import.Module.IsNil?"-":
                ((int)import.Attributes)+"|"+md.GetString(import.Name)+"|"+md.GetString(md.GetModuleReference(import.Module).Name));
            foreach(var p in m.GetParameters())
                result.Add(MetadataTokens.GetToken(p),Blob(md.GetParameter(p).GetMarshallingDescriptor()));
        }
        return result;
    }

    internal static void Verify(IReadOnlyDictionary<int,string> before,Stream output,CancellationToken ct)
    {
        var after=Capture(output,ct);
        foreach(var (token,key) in before)
        {
            ct.ThrowIfCancellationRequested();
            if(!after.TryGetValue(token,out var actual)||actual!=key)
                throw new InvalidDataException("Original layout, marshaling or P/Invoke metadata changed (token 0x"+token.ToString("X8")+").");
        }
    }
}

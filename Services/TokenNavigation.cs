using dnlib.DotNet;

namespace DotNetBundleStudio;

// Exact definition lookup in one explicitly selected, fingerprinted module.
internal static class TokenNavigation
{
    internal sealed record Destination(int token,string name,string kind,string signature,int? offset);
    internal static Destination Find(string path,string fingerprint,int token,int? offset,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if((token&0xffffff)==0 || (token>>>24) is not (2 or 4 or 6 or 20 or 23))
            throw new InvalidDataException("Enter a valid type, method, field, property or event definition token.");
        if(offset is <0 || (offset.HasValue && token>>>24!=6))
            throw new InvalidDataException("An IL offset requires a method definition.");
        long bytes=0;
        using var module=AssemblySnapshot.Open(path,fingerprint,ref bytes,ct);
        var definition=module.ResolveToken((uint)token);
        if(definition==null||definition.MDToken.ToInt32()!=token)
            throw new InvalidDataException("Token does not exist in the selected assembly.");
        if(offset.HasValue)
        {
            if(definition is not MethodDef method || !method.HasBody)
                throw new InvalidDataException("This method has no IL body.");
            bool found=false;int count=0;
            foreach(var instruction in method.Body.Instructions)
            {
                ct.ThrowIfCancellationRequested();
                if(++count>1_000_000)throw new InvalidDataException("IL navigation instruction limit exceeded.");
                if(instruction.Offset==(uint)offset.Value){found=true;break;}
                if(instruction.Offset>(uint)offset.Value)break;
            }
            if(!found)throw new InvalidDataException("Offset is not the start of an IL instruction.");
        }
        var result=definition switch
        {
            TypeDef t => new Destination(token,t.Name.String,"Type",t.FullName,offset),
            MethodDef m => new Destination(token,m.Name.String,m.IsConstructor?"Constructor":"Method",m.FullName,offset),
            FieldDef f => new Destination(token,f.Name.String,"Field",f.FullName,offset),
            PropertyDef p => new Destination(token,p.Name.String,"Property",p.FullName,offset),
            EventDef e => new Destination(token,e.Name.String,"Event",e.FullName,offset),
            _ => throw new InvalidDataException("Token is not a supported definition.")
        };
        ct.ThrowIfCancellationRequested();
        return result with { name=MemberSignatures.Limit(result.name), signature=MemberSignatures.Limit(result.signature) };
    }
}

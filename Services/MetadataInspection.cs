using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace DotNetBundleStudio;

internal static class MetadataInspection
{
    public static object Read(MetadataReader md, string path)
    {
        const int limit = 1000;
        string S(StringHandle h) { var s = md.GetString(h); return s.Length > 512 ? s[..512] + "…" : s; }
        string T(EntityHandle h) => h.IsNil ? "None" : $"0x{MetadataTokens.GetToken(h):X8}";
        string Key(BlobHandle h, bool full) {
            if (h.IsNil) return "None";
            var reader = md.GetBlobReader(h); if (reader.Length > 16384) return "Oversized key";
            var bytes = md.GetBlobBytes(h);
            if (full) bytes = SHA1.HashData(bytes).TakeLast(8).Reverse().ToArray();
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
        string Local(string name, Version version, string culture, string key)
        {
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..") return "Invalid name";
            try {
                var candidate = Path.Combine(Path.GetDirectoryName(path)!, name + ".dll");
                if (!File.Exists(candidate)) return "Not found beside assembly";
                if ((File.GetAttributes(candidate) & FileAttributes.ReparsePoint) != 0) return "Link skipped";
                using var stream = File.OpenRead(candidate); using var pe = new PEReader(stream);
                if (!pe.HasMetadata || pe.PEHeaders.CorHeader!.MetadataDirectory.Size > 64*1024*1024) return "Unverified local file";
                var r = pe.GetMetadataReader(); if (!r.IsAssembly) return "Local module";
                var a = r.GetAssemblyDefinition();
                var c = a.Culture.IsNil ? "neutral" : r.GetString(a.Culture);
                var kr = r.GetBlobReader(a.PublicKey); if (kr.Length > 16384) return "Oversized local key";
                var k = a.PublicKey.IsNil ? "None" : Convert.ToHexString(SHA1.HashData(r.GetBlobBytes(a.PublicKey)).TakeLast(8).Reverse().ToArray()).ToLowerInvariant();
                return r.GetString(a.Name) == name && a.Version == version && c == culture && k == key ? "Local identity match" : "Local identity mismatch";
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException) { return "Local file unreadable"; }
        }
        var sections = new List<object>();
        void Add(string title, int total, IEnumerable<object> rows) => sections.Add(new { title, total, rows = rows.Take(limit).ToArray() });
        object Row(string token, string name, string detail) => new { token, name, detail };
        Add("Assembly references", md.AssemblyReferences.Count, md.AssemblyReferences.Select(h => { var a=md.GetAssemblyReference(h); var n=S(a.Name); var c=a.Culture.IsNil?"neutral":S(a.Culture); var k=Key(a.PublicKeyOrToken,(a.Flags & AssemblyFlags.PublicKey)!=0); return Row(T(h),n,$"{a.Version} · {c} · Public key token: {k} · {Local(n,a.Version,c,k)}"); }));
        Add("Type references",md.TypeReferences.Count,md.TypeReferences.Select(h=>{var r=md.GetTypeReference(h);return Row(T(h),S(r.Namespace)+"."+S(r.Name),"Scope: "+T(r.ResolutionScope));}));
        Add("Member references",md.MemberReferences.Count,md.MemberReferences.Select(h=>{var r=md.GetMemberReference(h);return Row(T(h),S(r.Name),r.GetKind()+" · Parent: "+T(r.Parent));}));
        int modules=md.GetTableRowCount(TableIndex.ModuleRef);
        Add("Module references",modules,Enumerable.Range(1,modules).Select(i=>{var h=MetadataTokens.ModuleReferenceHandle(i);return Row(T(h),S(md.GetModuleReference(h).Name),"Module reference");}));
        Add("Custom attributes",md.CustomAttributes.Count,md.CustomAttributes.Select(h=>{var a=md.GetCustomAttribute(h);return Row(T(h),"Attribute", "Parent: "+T(a.Parent)+" · Constructor: "+T(a.Constructor));}));
        var imports=new List<object>(); int importCount=0;
        foreach(var h in md.MethodDefinitions){var m=md.GetMethodDefinition(h);if((m.Attributes & MethodAttributes.PinvokeImpl)==0)continue;importCount++;if(imports.Count>=limit)continue;var i=m.GetImport();imports.Add(Row(T(h),S(m.Name),S(md.GetModuleReference(i.Module).Name)+"!"+S(i.Name)+" · "+i.Attributes));}
        Add("P/Invoke",importCount,imports);
        var tables=Enum.GetValues<TableIndex>().Select(t=>new { table=t.ToString(), count=md.GetTableRowCount(t) }).Where(t=>t.count>0).ToArray();
        Add("Metadata tables",tables.Length,tables.Select(t=>Row("",t.table,t.count+" rows")));
        return sections;
    }
}

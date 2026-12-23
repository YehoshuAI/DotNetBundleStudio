using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace DotNetBundleStudio;

internal static class AssemblyInspector
{
    private const int ListLimit = 1000;
    public static object Inspect(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pe = new PEReader(stream);
        var headers = pe.PEHeaders;
        if (headers.PEHeader is null) throw new BadImageFormatException("Not a PE image.");
        var architecture = headers.CoffHeader.Machine.ToString();
        var cor = headers.CorHeader;
        var peSections = new List<object>();
        void Section(string title, params (string Name, object Value)[] values) => peSections.Add(new { title, rows = values.Select(v => new { token = "", name = v.Name, detail = v.Value.ToString() }).ToArray() });
        Section("File Header", ("Machine", headers.CoffHeader.Machine), ("Sections", headers.CoffHeader.NumberOfSections), ("Characteristics", headers.CoffHeader.Characteristics), ("Timestamp", headers.CoffHeader.TimeDateStamp));
        var optional = headers.PEHeader;
        Section("Optional Header", ("Magic", optional.Magic), ("Image base", $"0x{optional.ImageBase:X}"), ("Entry point RVA", $"0x{optional.AddressOfEntryPoint:X}"), ("Subsystem", optional.Subsystem), ("Image size", optional.SizeOfImage));
        foreach (var section in headers.SectionHeaders.Take(256))
            Section("Section: " + section.Name, ("Virtual address", $"0x{section.VirtualAddress:X}"), ("Virtual size", section.VirtualSize), ("Raw offset", section.PointerToRawData), ("Raw size", section.SizeOfRawData), ("Characteristics", section.SectionCharacteristics));
        if (cor is not null) Section("Cor20 Header", ("Flags", cor.Flags), ("Metadata RVA", $"0x{cor.MetadataDirectory.RelativeVirtualAddress:X}"), ("Metadata size", cor.MetadataDirectory.Size), ("Resources RVA", $"0x{cor.ResourcesDirectory.RelativeVirtualAddress:X}"), ("Resources size", cor.ResourcesDirectory.Size));
        if (cor is null) return new { peSections, kind = "Native PE (no CLR header)", architecture, size = stream.Length };
        if (!pe.HasMetadata) throw new BadImageFormatException("CLR header without metadata.");
        if (cor.MetadataDirectory.Size > 64 * 1024 * 1024) throw new InvalidDataException("Metadata exceeds the 64 MiB inspection limit.");
        var md = pe.GetMetadataReader();
        string Read(StringHandle h) { var s = md.GetString(h); return s.Length > 4096 ? s[..4096] + "…" : s; }
        string? name = null, version = null, culture = null, framework = null;
        bool publicKey = false;
        if (md.IsAssembly)
        {
            var a = md.GetAssemblyDefinition();
            name = Read(a.Name); version = a.Version.ToString(); culture = a.Culture.IsNil ? "neutral" : Read(a.Culture); publicKey = !a.PublicKey.IsNil;
            foreach (var handle in a.GetCustomAttributes())
            {
                var attr = md.GetCustomAttribute(handle);
                if (attr.Constructor.Kind != HandleKind.MemberReference) continue;
                var parent = md.GetMemberReference((MemberReferenceHandle)attr.Constructor).Parent;
                if (parent.Kind != HandleKind.TypeReference) continue;
                var type = md.GetTypeReference((TypeReferenceHandle)parent);
                if (Read(type.Namespace) != "System.Runtime.Versioning" || Read(type.Name) != "TargetFrameworkAttribute") continue;
                var blob = md.GetBlobReader(attr.Value);
                if (blob.ReadUInt16() == 1) { framework = blob.ReadSerializedString(); if (framework?.Length > 4096) framework = framework[..4096]; }
                break;
            }
        }
        var references = md.AssemblyReferences.Take(ListLimit).Select(h => { var r = md.GetAssemblyReference(h); return new { name = Read(r.Name), version = r.Version.ToString() }; }).ToArray();
        var resources = ResourceInspector.List(pe, md);
        var token = cor.EntryPointTokenOrRelativeVirtualAddress;
        string entry = token == 0 ? "None" : $"0x{token:X8}";
        if (token != 0 && (cor.Flags & CorFlags.NativeEntryPoint) == 0 && (token & unchecked((int)0xff000000)) == 0x06000000)
        {
            var row = token & 0xffffff;
            if (row > 0 && row <= md.MethodDefinitions.Count) entry += " · " + Read(md.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(row)).Name);
        }
        var provider = new MemberSignatures();
        int memberBudget = 30000;
        var memberList = new List<object>();
        void AddMember(int owner, EntityHandle handle, string kind, string memberName, string attributes, int rva, Func<string> decode)
        {
            if (memberBudget <= 0) return;
            memberBudget--;
            string signature;
            try { signature = MemberSignatures.Limit(decode()); }
            catch (BadImageFormatException) { signature = "[Invalid signature]"; }
            memberList.Add(new { owner, token = MetadataTokens.GetToken(handle), kind, name = MemberSignatures.Limit(memberName), attributes, rva, signature });
        }
        void CheckSignature(BlobHandle h) { if (md.GetBlobReader(h).Length > 4096) throw new BadImageFormatException("Signature exceeds inspection limit."); }
        string Accessor(MethodDefinitionHandle h) => h.IsNil ? "None" : md.GetMethodDefinition(h).Attributes.ToString();
        const int typeLimit = 20000;
        var typeList = md.TypeDefinitions.Take(typeLimit).Select(h =>
        {
            var t = md.GetTypeDefinition(h);
            var parent = t.GetDeclaringType();
            string baseName = "";
            if (!t.BaseType.IsNil && t.BaseType.Kind == HandleKind.TypeReference)
            {
                var b = md.GetTypeReference((TypeReferenceHandle)t.BaseType);
                baseName = Read(b.Namespace) + "." + Read(b.Name);
            }
            else if (!t.BaseType.IsNil && t.BaseType.Kind == HandleKind.TypeDefinition)
            {
                var b = md.GetTypeDefinition((TypeDefinitionHandle)t.BaseType);
                baseName = Read(b.Namespace) + "." + Read(b.Name);
            }
            var kind = (t.Attributes & TypeAttributes.Interface) != 0 ? "Interface" : baseName switch
            {
                "System.Enum" => "Enum", "System.ValueType" => "Struct",
                "System.MulticastDelegate" => "Delegate", _ => "Class"
            };
            int owner = MetadataTokens.GetToken(h);
            foreach (var mh in t.GetMethods())
            {
                if (memberBudget <= 0) break;
                var m = md.GetMethodDefinition(mh); var n = Read(m.Name);
                AddMember(owner, mh, n is ".ctor" or ".cctor" ? "Constructor" : "Method", n, m.Attributes.ToString(), m.RelativeVirtualAddress, () => {
                    CheckSignature(m.Signature); var sig = m.DecodeSignature(provider, null);
                    var names = new Dictionary<int, string>();
                    foreach (var ph in m.GetParameters()) { var p = md.GetParameter(ph); if (p.SequenceNumber > 0) names[p.SequenceNumber] = Read(p.Name) + " [" + p.Attributes + "]"; }
                    return sig.ReturnType + " " + n + (sig.GenericParameterCount > 0 ? "<" + sig.GenericParameterCount + " generic parameters>" : "") + "(" + string.Join(", ", sig.ParameterTypes.Select((v,i) => v + " " + names.GetValueOrDefault(i+1, "arg" + i))) + ")";
                });
            }
            foreach (var fh in t.GetFields()) { if (memberBudget <= 0) break; var f = md.GetFieldDefinition(fh); var n = Read(f.Name); AddMember(owner, fh, "Field", n, f.Attributes.ToString(), 0, () => { CheckSignature(f.Signature); return f.DecodeSignature(provider, null) + " " + n; }); }
            foreach (var ph in t.GetProperties()) { if (memberBudget <= 0) break; var p = md.GetPropertyDefinition(ph); var n = Read(p.Name); var a = p.GetAccessors(); AddMember(owner, ph, "Property", n, "get: " + Accessor(a.Getter) + "; set: " + Accessor(a.Setter), 0, () => { CheckSignature(p.Signature); var sig = p.DecodeSignature(provider, null); return sig.ReturnType + " " + n + (sig.ParameterTypes.Length > 0 ? "[" + string.Join(", ", sig.ParameterTypes) + "]" : ""); }); }
            foreach (var eh in t.GetEvents()) { if (memberBudget <= 0) break; var e = md.GetEventDefinition(eh); var n = Read(e.Name); var a = e.GetAccessors(); AddMember(owner, eh, "Event", n, "add: " + Accessor(a.Adder) + "; remove: " + Accessor(a.Remover), 0, () => provider.Resolve(md, e.Type) + " " + n); }
            string Short(StringHandle value) { var text = Read(value); return text.Length > 256 ? text[..256] + "…" : text; }
            return new { token = MetadataTokens.GetToken(h), parent = parent.IsNil ? 0 : MetadataTokens.GetToken(parent), name = Short(t.Name), ns = Short(t.Namespace), kind, attributes = t.Attributes.ToString(), methods = t.GetMethods().Count, fields = t.GetFields().Count, properties = t.GetProperties().Count };
        }).ToArray();
        return new { peSections, metadataSections = MetadataInspection.Read(md, path), typeList, memberList, memberLimitReached = memberBudget == 0, kind = md.IsAssembly ? "Managed assembly" : "Managed module", architecture, size = stream.Length, name, version, culture, framework, clrFlags = cor.Flags.ToString(), entry, publicKey, strongNameFlag = (cor.Flags & CorFlags.StrongNameSigned) != 0, types = md.TypeDefinitions.Count, methods = md.MethodDefinitions.Count, fields = md.FieldDefinitions.Count, properties = md.GetTableRowCount(TableIndex.Property), referenceCount = md.AssemblyReferences.Count, resourceCount = md.ManifestResources.Count, references, resources };
    }
}

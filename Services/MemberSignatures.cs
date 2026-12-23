using System.Collections.Immutable;
using System.Reflection.Metadata;

namespace DotNetBundleStudio;

internal sealed class MemberSignatures : ISignatureTypeProvider<string, object?>
{
    private int depth;
    private static string Name(MetadataReader r, StringHandle ns, StringHandle name) => Limit((ns.IsNil ? "" : r.GetString(ns) + ".") + r.GetString(name));
    internal static string Limit(string s) => s.Length > 1024 ? s[..1024] + "…" : s;
    public string GetArrayType(string elementType, ArrayShape shape) => Limit(elementType + "[" + new string(',', Math.Clamp(shape.Rank - 1, 0, 32)) + "]");
    public string GetByReferenceType(string elementType) => Limit(elementType + "&");
    public string GetFunctionPointerType(MethodSignature<string> signature) => Limit("methodptr(" + string.Join(", ", signature.ParameterTypes) + ") -> " + signature.ReturnType);
    public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => Limit(genericType + "<" + string.Join(", ", typeArguments) + ">");
    public string GetGenericMethodParameter(object? context, int index) => "!!" + index;
    public string GetGenericTypeParameter(object? context, int index) => "!" + index;
    public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => Limit(unmodifiedType + (isRequired ? " modreq(" : " modopt(") + modifier + ")");
    public string GetPinnedType(string elementType) => Limit(elementType + " pinned");
    public string GetPointerType(string elementType) => Limit(elementType + "*");
    public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
    public string GetSZArrayType(string elementType) => Limit(elementType + "[]");
    public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) { var t = reader.GetTypeDefinition(handle); return Name(reader, t.Namespace, t.Name); }
    public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) { var t = reader.GetTypeReference(handle); return Name(reader, t.Namespace, t.Name); }
    public string GetTypeFromSpecification(MetadataReader reader, object? context, TypeSpecificationHandle handle, byte rawTypeKind)
    {
        if (depth >= 32) throw new BadImageFormatException("Type specification nesting limit.");
        depth++;
        try { return reader.GetTypeSpecification(handle).DecodeSignature(this, context); }
        finally { depth--; }
    }
    public string Resolve(MetadataReader reader, EntityHandle handle) => handle.IsNil ? "Unknown" : handle.Kind switch
    {
        HandleKind.TypeDefinition => GetTypeFromDefinition(reader, (TypeDefinitionHandle)handle, 0),
        HandleKind.TypeReference => GetTypeFromReference(reader, (TypeReferenceHandle)handle, 0),
        HandleKind.TypeSpecification => GetTypeFromSpecification(reader, null, (TypeSpecificationHandle)handle, 0),
        _ => "Unknown"
    };
}

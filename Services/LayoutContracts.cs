using dnlib.DotNet;

namespace DotNetBundleStudio;

internal static class LayoutContracts
{
    internal const string FixedBuffer = "System.Runtime.CompilerServices.FixedBufferAttribute";
    internal const string InlineArray = "System.Runtime.CompilerServices.InlineArrayAttribute";
    internal sealed record Fixed(string Alias, int Length, TypeDef Holder, FieldDef Element);

    private static bool FrameworkMarker(CustomAttribute attribute) =>
        attribute.AttributeType.DefinitionAssembly is { } a &&
        a.Name.String is ("System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard") &&
        a.PublicKeyOrToken.Token.ToString() is ("7cec85d7bea7798e" or "b03f5f7f11d50a3a" or "cc7b13ffcd2ddd51" or "b77a5c561934e089");

    // Accept only the standard C# fixed-buffer representation, never an
    // arbitrary user-defined carrier type with a matching attribute name.
    internal static Fixed? ReadFixed(FieldDef field)
    {
        var attrs = field.CustomAttributes.Where(a=>a.TypeFullName==FixedBuffer).ToArray();
        if (attrs.Length != 1 || !FrameworkMarker(attrs[0]) || field.IsStatic || !field.DeclaringType.IsValueType || field.IsInitOnly ||
            field.FieldSig.Type is not ValueTypeSig sig || sig.TypeDefOrRef is not TypeDef holder ||
            holder.DeclaringType != field.DeclaringType || holder.Name != "<"+field.Name+">e__FixedBuffer" ||
            !holder.IsValueType || !holder.IsSealed || !holder.IsSequentialLayout || holder.HasGenericParameters ||
            holder.Fields.Count != 1 || holder.Methods.Count != 0 || holder.HasProperties || holder.HasEvents ||
            holder.HasInterfaces || holder.HasNestedTypes || holder.ClassLayout?.PackingSize != 0 ||
            !holder.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.CompilerServices.CompilerGeneratedAttribute") ||
            !holder.CustomAttributes.Any(a=>a.TypeFullName=="System.Runtime.CompilerServices.UnsafeValueTypeAttribute") ||
            attrs[0].ConstructorArguments.Count != 2 || attrs[0].NamedArguments.Count != 0 ||
            attrs[0].ConstructorArguments[0].Value is not CorLibTypeSig element ||
            attrs[0].ConstructorArguments[1].Value is not int count || count is < 1 or > 1048576)
            return null;
        var (name,width) = element.ElementType switch
        {
            ElementType.Boolean => ("bool",1), ElementType.Char=>("char",2),
            ElementType.I1=>("sbyte",1), ElementType.U1=>("byte",1), ElementType.I2=>("short",2),
            ElementType.U2=>("ushort",2), ElementType.I4=>("int",4), ElementType.U4=>("uint",4),
            ElementType.I8=>("long",8), ElementType.U8=>("ulong",8), ElementType.R4=>("float",4),
            ElementType.R8=>("double",8), _=>("",0)
        };
        var f=holder.Fields[0];
        if(width==0 || holder.ClassLayout.ClassSize!=(uint)(width*count) || f.Name!="FixedElementField" ||
            !f.IsPublic || f.IsStatic || f.IsInitOnly || f.HasMarshalType || f.HasFieldRVA ||
            f.FieldOffset != null || f.FieldSig.Type.ElementType!=element.ElementType ||
            f.FieldSig.Type is not CorLibTypeSig) return null;
        return new(name,count,holder,f);
    }

    internal static bool SameFixed(Fixed a, Fixed b) =>
        a.Alias==b.Alias && a.Length==b.Length && a.Holder.Name==b.Holder.Name &&
        a.Holder.ClassLayout?.ClassSize==b.Holder.ClassLayout?.ClassSize &&
        a.Holder.ClassLayout?.PackingSize==b.Holder.ClassLayout?.PackingSize &&
        a.Element.FieldSig.Type.FullName==b.Element.FieldSig.Type.FullName;

    internal static int InlineLength(TypeDef type)
    {
        var attrs=type.CustomAttributes.Where(a=>a.TypeFullName==InlineArray).ToArray();
        if(attrs.Length==0)return 0;
        if(attrs.Length!=1 || !FrameworkMarker(attrs[0]) || attrs[0].ConstructorArguments.Count!=1 || attrs[0].NamedArguments.Count!=0 ||
            attrs[0].ConstructorArguments[0].Value is not int length || length is < 1 or > 65536 ||
            !type.IsValueType || !type.IsSequentialLayout || type.Fields.Count(f=>!f.IsStatic)!=1 ||
            type.ClassLayout != null && (type.ClassLayout.ClassSize != 0 || type.ClassLayout.PackingSize != 0))
            throw new InvalidDataException("Unsupported inline-array layout.");
        return length;
    }

    internal static bool NeedsExactFields(TypeDef t) => t.IsExplicitLayout ||
        t.ClassLayout != null && (t.ClassLayout.ClassSize != 0 || t.ClassLayout.PackingSize != 0) ||
        t.IsSequentialLayout && !t.IsValueType || InlineLength(t)!=0;

    internal static string Source(TypeDef t)
    {
        var length=InlineLength(t);
        var layout=t.Attributes & TypeAttributes.LayoutMask;
        var charset=t.Attributes & TypeAttributes.StringFormatMask;
        var pack=t.ClassLayout?.PackingSize ?? 0;
        var size=t.ClassLayout?.ClassSize ?? 0;
        if(pack is not (0 or 1 or 2 or 4 or 8 or 16 or 32 or 64 or 128) || size>int.MaxValue)
            throw new InvalidDataException("Unsupported structure size or packing.");
        string format=charset switch {TypeAttributes.AnsiClass=>"Ansi",TypeAttributes.UnicodeClass=>"Unicode",TypeAttributes.AutoClass=>"Auto",
            _=>throw new InvalidDataException("Unsupported structure character set.")};
        string kind=layout switch {TypeAttributes.AutoLayout=>"Auto",TypeAttributes.SequentialLayout=>"Sequential",
            TypeAttributes.ExplicitLayout=>"Explicit",_=>throw new InvalidDataException("Unsupported structure layout.")};
        string prefix=length==0?"":"[global::System.Runtime.CompilerServices.InlineArray("+length+")] ";
        // Default C# layout should not introduce an attribute or ClassLayout row.
        if ((t.IsValueType && t.IsSequentialLayout || !t.IsValueType && t.IsAutoLayout) && pack==0 && size==0 && format=="Ansi")
            return prefix;
        if(t.IsAutoLayout && (pack!=0 || size!=0)) throw new InvalidDataException("Automatic layout with explicit size/packing is unsupported.");
        return prefix+"[global::System.Runtime.InteropServices.StructLayout(global::System.Runtime.InteropServices.LayoutKind."+kind+
            ", Pack="+pack+", Size="+size+", CharSet=global::System.Runtime.InteropServices.CharSet."+format+")] ";
    }

    internal static string FieldPrefix(FieldDef field, bool fieldLikeEvent=false)
    {
        if(!field.DeclaringType.IsExplicitLayout || field.IsStatic) return "";
        if(field.FieldOffset is not uint offset || offset>int.MaxValue)throw new InvalidDataException("Missing or invalid explicit field offset.");
        return "["+(fieldLikeEvent?"field: ":"")+"global::System.Runtime.InteropServices.FieldOffset("+offset+")] ";
    }

    internal static bool SameOwner(TypeDef a,TypeDef b) =>
        (a.Attributes & (TypeAttributes.LayoutMask|TypeAttributes.StringFormatMask)) ==
        (b.Attributes & (TypeAttributes.LayoutMask|TypeAttributes.StringFormatMask)) &&
        (a.ClassLayout?.PackingSize??0)==(b.ClassLayout?.PackingSize??0) &&
        (a.ClassLayout?.ClassSize??0)==(b.ClassLayout?.ClassSize??0) &&
        InlineLength(a)==InlineLength(b);
}

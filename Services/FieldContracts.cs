using dnlib.DotNet;
using System.Globalization;

namespace DotNetBundleStudio;

/// <summary>Project only C#-representable constant values and volatile
/// signatures. Unknown custom modifiers are not erased.</summary>
internal static class FieldContracts
{
    private const string DecimalConstant="System.Runtime.CompilerServices.DecimalConstantAttribute";
    internal static bool IsVolatile(FieldDef field, Func<IAssembly,bool> framework) =>
        field.FieldSig.Type is CModReqdSig mod && mod.Modifier.FullName=="System.Runtime.CompilerServices.IsVolatile" &&
        mod.Modifier.DefinitionAssembly is { } scope && framework(scope) &&
        mod.Next is not ModifierSig && !field.IsInitOnly && !field.IsLiteral;

    internal static bool HasDecimalConstant(FieldDef field) =>
        field.CustomAttributes.Any(a=>a.TypeFullName==DecimalConstant);

    internal static decimal? DecimalValue(FieldDef field, Func<IAssembly,bool> framework)
    {
        var attrs=field.CustomAttributes.Where(a=>a.TypeFullName==DecimalConstant).ToArray();
        if(attrs.Length!=1 || !field.IsStatic || !field.IsInitOnly || field.IsLiteral || field.HasConstant ||
            field.FieldSig.Type.FullName!="System.Decimal" || field.FieldSig.Type is not TypeDefOrRefSig sig ||
            sig.TypeDefOrRef.DefinitionAssembly is not { } typeScope || !framework(typeScope) ||
            attrs[0].AttributeType.DefinitionAssembly is not { } attrScope || !framework(attrScope) ||
            attrs[0].NamedArguments.Count!=0 || attrs[0].ConstructorArguments.Count!=5) return null;
        var args=attrs[0].ConstructorArguments;
        if(args[0].Value is not byte scale || scale>28 || args[1].Value is not byte sign || sign is not (0 or 128))return null;
        static int? Bits(object? v)=>v switch{int i=>i,uint u=>unchecked((int)u),_=>null};
        var hi=Bits(args[2].Value);var mid=Bits(args[3].Value);var lo=Bits(args[4].Value);
        if(hi==null||mid==null||lo==null)return null;
        return new decimal(lo.Value,mid.Value,hi.Value,sign!=0,scale);
    }

    internal static string? ConstantSource(FieldDef field,string alias,Func<IAssembly,bool> framework)
    {
        if(HasDecimalConstant(field))
        {
            var value=DecimalValue(field,framework);
            if(value==null)return null;
            var str=value.Value.ToString(CultureInfo.InvariantCulture);
            if(value.Value==0 && decimal.GetBits(value.Value)[3]<0)str="-"+str;
            return str+"M";
        }
        if(!field.IsLiteral || !field.IsStatic || field.IsInitOnly || field.Constant is not { } constant)return null;
        var valueText=constant.Value switch
        {
            null=>"null",
            bool b=>b?"true":"false",
            char c=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(c,true),
            string s=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s,true),
            UTF8String s=>Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s.String,true),
            sbyte or byte or short or ushort or int=>Convert.ToString(constant.Value,CultureInfo.InvariantCulture),
            uint u=>u.ToString(CultureInfo.InvariantCulture)+"U",
            long l=>l.ToString(CultureInfo.InvariantCulture)+"L",
            ulong u=>u.ToString(CultureInfo.InvariantCulture)+"UL",
            float f=>float.IsNaN(f)?"float.NaN":float.IsPositiveInfinity(f)?"float.PositiveInfinity":float.IsNegativeInfinity(f)?"float.NegativeInfinity":f.ToString("R",CultureInfo.InvariantCulture)+"F",
            double d=>double.IsNaN(d)?"double.NaN":double.IsPositiveInfinity(d)?"double.PositiveInfinity":double.IsNegativeInfinity(d)?"double.NegativeInfinity":d.ToString("R",CultureInfo.InvariantCulture)+"D",
            _=>null
        };
        if(valueText==null)return null;
        // Nonprimitive non-null constants must be enums; the compiler and
        // exact emitted constant/type check reject any incompatible encoding.
        return constant.Value!=null && field.FieldSig.Type is TypeDefOrRefSig and not CorLibTypeSig
            ? "("+alias+")"+valueText : valueText;
    }

    internal static bool SameConstant(FieldDef a,FieldDef b,Func<IAssembly,bool> framework)
    {
        if(HasDecimalConstant(a)||HasDecimalConstant(b))
        {
            var x=DecimalValue(a,framework);var y=DecimalValue(b,framework);
            return x!=null && y!=null && decimal.GetBits(x.Value).SequenceEqual(decimal.GetBits(y.Value));
        }
        if(a.IsLiteral!=b.IsLiteral || a.HasConstant!=b.HasConstant)return false;
        if(!a.HasConstant)return true;
        if(a.Constant.Type!=b.Constant.Type)return false;
        return (a.Constant.Value,b.Constant.Value) switch
        {
            (float x,float y)=>BitConverter.SingleToInt32Bits(x)==BitConverter.SingleToInt32Bits(y),
            (double x,double y)=>BitConverter.DoubleToInt64Bits(x)==BitConverter.DoubleToInt64Bits(y),
            (UTF8String x,UTF8String y)=>x.String==y.String,
            _=>Equals(a.Constant.Value,b.Constant.Value)
        };
    }
}

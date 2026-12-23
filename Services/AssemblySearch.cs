using System.Globalization;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace DotNetBundleStudio;

internal static class AssemblySearch
{
    internal const int MaxResults=500;
    internal sealed record Hit(string assemblyId,string assembly,int token,string kind,string name,string signature,int? offset,string? literal);
    internal sealed record Result(Hit[] hits,int total,int modulesScanned,int typesScanned,int membersScanned,long instructionsScanned);
    private static string? Constant(Instruction i)
    {
        if(i.IsLdcI4())return i.GetLdcI4Value().ToString(CultureInfo.InvariantCulture);
        return i.OpCode.Code switch{
            Code.Ldc_I8 when i.Operand is long l=>l.ToString(CultureInfo.InvariantCulture),
            Code.Ldc_R4 when i.Operand is float f=>f.ToString("R",CultureInfo.InvariantCulture),
            Code.Ldc_R8 when i.Operand is double d=>d.ToString("R",CultureInfo.InvariantCulture),
            _=>null};
    }
    internal static Result Search(IReadOnlyList<MethodAnalysis.Source> sources,string query,string kind,bool matchCase,bool exact,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(sources.Count is <1 or >8||sources.Select(s=>s.id).Distinct(StringComparer.Ordinal).Count()!=sources.Count)
            throw new InvalidDataException("Select up to eight distinct open managed assemblies.");
        if(string.IsNullOrWhiteSpace(query)||query.Length>256)throw new InvalidDataException("Enter a search term of 1 to 256 characters.");
        if(kind is not ("all" or "type" or "method" or "field" or "property" or "event" or "string" or "opcode" or "constant"))
            throw new InvalidDataException("Invalid search category.");
        var comparison=matchCase?StringComparison.Ordinal:StringComparison.OrdinalIgnoreCase;
        var hits=new List<Hit>();
        int total=0,types=0,members=0;
        long instructions=0,bytes=0;
        bool Category(string value)=>kind=="all"||kind==value;
        bool Matches(string value)=>exact?string.Equals(value,query,comparison):value.Contains(query,comparison);
        string Preview(string value)
        {
            int pos=value.IndexOf(query,comparison);
            int start=Math.Max(0,pos-80),length=Math.Min(420,value.Length-start);
            // Avoid splitting UTF-16 surrogate pairs at display boundaries.
            if(start>0&&char.IsLowSurrogate(value[start]))start--;
            int end=Math.Min(value.Length,start+length);
            if(end<value.Length&&end>start&&char.IsHighSurrogate(value[end-1]))end++;
            return (start>0?"…":"")+value[start..end]+(end<value.Length?"…":"");
        }
        foreach(var source in sources)
        {
            using var module=AssemblySnapshot.Open(source.path,source.fingerprint,ref bytes,ct);
            string assembly=MemberSignatures.Limit(module.Assembly?.FullNameToken??module.Name.String);
            void Add(string category,int token,string name,string signature,int? offset=null,string? literal=null)
            {
                total++;
                if(hits.Count<MaxResults)hits.Add(new(source.id,assembly,token,category,MemberSignatures.Limit(name),MemberSignatures.Limit(signature),offset,literal==null?null:Preview(literal)));
            }
            void Symbol(string category,int token,string name,string signature)
            {
                if(Category(category)&&(Matches(name)||Matches(signature)))Add(category,token,name,signature);
            }
            void MemberBudget()
            {
                ct.ThrowIfCancellationRequested();
                if(++members>500000)throw new InvalidDataException("Member search limit exceeded.");
            }
            foreach(var type in module.GetTypes())
            {
                ct.ThrowIfCancellationRequested();
                if(++types>100000)throw new InvalidDataException("Type search limit exceeded.");
                if(Category("type"))Symbol("type",type.MDToken.ToInt32(),type.Name.String,type.FullName);
                foreach(var method in type.Methods)
                {
                    MemberBudget();
                    if(Category("method"))Symbol("method",method.MDToken.ToInt32(),method.Name.String,method.FullName);
                    if(!(Category("string")||kind is "opcode" or "constant")||!method.HasBody)continue;
                    foreach(var i in method.Body.Instructions)
                    {
                        if(++instructions>5000000)throw new InvalidDataException("IL search limit exceeded.");
                        if((instructions&1023)==0)ct.ThrowIfCancellationRequested();
                        if(Category("string")&&i.OpCode.Code==Code.Ldstr&&i.Operand is string literal&&Matches(literal))
                            Add("string",method.MDToken.ToInt32(),method.Name.String,method.FullName,(int)i.Offset,literal);
                        if(kind=="opcode"&&Matches(i.OpCode.Name))
                            Add("opcode",method.MDToken.ToInt32(),method.Name.String,method.FullName,(int)i.Offset,i.OpCode.Name);
                        if(kind=="constant"&&Constant(i) is string number&&Matches(number))
                            Add("constant",method.MDToken.ToInt32(),method.Name.String,method.FullName,(int)i.Offset,number);
                    }
                }
                foreach(var field in type.Fields){MemberBudget();if(Category("field"))Symbol("field",field.MDToken.ToInt32(),field.Name.String,field.FullName);}
                foreach(var property in type.Properties){MemberBudget();if(Category("property"))Symbol("property",property.MDToken.ToInt32(),property.Name.String,property.FullName);}
                foreach(var evt in type.Events){MemberBudget();if(Category("event"))Symbol("event",evt.MDToken.ToInt32(),evt.Name.String,evt.FullName);}
            }
        }
        ct.ThrowIfCancellationRequested();
        return new(hits.ToArray(),total,sources.Count,types,members,instructions);
    }
}

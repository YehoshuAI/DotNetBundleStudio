using dnlib.DotNet;

namespace DotNetBundleStudio;

// Static audit of declared AssemblyRef identities in an explicit open scope.
// "Not open" never implies a missing runtime dependency; no probing or loading.
internal static class AssemblyDependencies
{
    internal const int MaxResults=500;
    internal sealed record Candidate(string assemblyId,string identity);
    internal sealed record Row(string sourceId,string source,int token,string reference,string status,Candidate[] candidates);
    internal sealed record Result(Row[] rows,int total,int exact,int ambiguous,int mismatch,int notOpen,int retargetable,int modulesScanned);
    private sealed record Entry(MethodAnalysis.Source Source,ModuleDefMD Module);
    internal static Result Analyze(IReadOnlyList<MethodAnalysis.Source> sources,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(sources.Count is <1 or >8||sources.Select(s=>s.id).Distinct(StringComparer.Ordinal).Count()!=sources.Count)
            throw new InvalidDataException("Select up to eight distinct open managed assemblies.");
        var loaded=new List<Entry>();var rows=new List<Row>();
        long bytes=0;int total=0,exact=0,ambiguous=0,mismatch=0,notOpen=0,retargetable=0;
        try{
            foreach(var source in sources)loaded.Add(new(source,AssemblySnapshot.Open(source.path,source.fingerprint,ref bytes,ct)));
            foreach(var entry in loaded){
                ct.ThrowIfCancellationRequested();
                string owner=MemberSignatures.Limit(entry.Module.Assembly?.FullNameToken??entry.Module.Name.String);
                foreach(var reference in entry.Module.GetAssemblyRefs()){
                    ct.ThrowIfCancellationRequested();
                    if(++total>100000)throw new InvalidDataException("Assembly reference analysis limit exceeded.");
                    var sameName=loaded.Where(x=>x.Module.Assembly is {} a&&string.Equals(a.Name.String,reference.Name.String,StringComparison.OrdinalIgnoreCase)).ToArray();
                    var matches=sameName.Where(x=>x.Module.Assembly is {} a&&a.IsContentTypeDefault==reference.IsContentTypeDefault&&AssemblyNameComparer.CompareAll.Equals(a,reference)).ToArray();
                    string status;Entry[] candidates;
                    if(reference.IsRetargetable){retargetable++;status="retargetable";candidates=sameName;}
                    else if(matches.Length==1){exact++;status="exact";candidates=matches;}
                    else if(matches.Length>1){ambiguous++;status="ambiguous";candidates=matches;}
                    else if(sameName.Length>0){mismatch++;status="mismatch";candidates=sameName;}
                    else{notOpen++;status="notOpen";candidates=[];}
                    if(rows.Count<MaxResults)rows.Add(new(entry.Source.id,owner,reference.MDToken.ToInt32(),
                        MemberSignatures.Limit(reference.FullNameToken),status,candidates.Select(c=>new Candidate(c.Source.id,MemberSignatures.Limit(c.Module.Assembly!.FullNameToken))).ToArray()));
                }
            }
            ct.ThrowIfCancellationRequested();
            return new(rows.ToArray(),total,exact,ambiguous,mismatch,notOpen,retargetable,loaded.Count);
        }finally{foreach(var entry in loaded)entry.Module.Dispose();}
    }
}

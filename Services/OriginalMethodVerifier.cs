using dnlib.DotNet;

namespace DotNetBundleStudio;

/// <summary>Compare all untouched original CIL bodies using an independently
/// read baseline. New compiler artifacts are verified separately.</summary>
internal static class OriginalMethodVerifier
{
    internal static void Verify(ModuleDefMD baseline,ModuleDefMD output,uint editedToken,CancellationToken ct)
    {
        foreach(var type in baseline.GetTypes())
        {
            ct.ThrowIfCancellationRequested();
            foreach(var method in type.Methods)
            {
                ct.ThrowIfCancellationRequested();
                if(method.MDToken.Raw==editedToken)continue;
                if(output.ResolveToken(method.MDToken.Raw) is not MethodDef written ||
                    written.DeclaringType.MDToken.Raw!=type.MDToken.Raw ||
                    written.FullName!=method.FullName || written.Attributes!=method.Attributes || written.ImplAttributes!=method.ImplAttributes ||
                    PointerSignatures.MethodKey(written.MethodSig)!=PointerSignatures.MethodKey(method.MethodSig))
                    throw new InvalidDataException("Untouched method contract changed (token 0x"+method.MDToken.Raw.ToString("X8")+").");
                GeneratedCodeMerger.VerifyBody(method,written,ct);
            }
        }
    }
}

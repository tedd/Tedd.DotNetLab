using System.Collections.Concurrent;
using System.Security.Cryptography;
using Tedd.DotNetLab.Contracts;
using Tedd.DotNetLab.Harness;

namespace Tedd.DotNetLab.Probes;

public sealed class HarnessProbeSupport(string workspace) : IHarnessProbeSupport
{
    private readonly string moduleHash=Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(typeof(ProbeRuntime).Assembly.Location)));
    private string? activePlan,activeScope;
    private bool timing;
    private readonly object control=new();
    public ProbeHelperDescriptor Describe()
    { lock(control) return new(ProbeRuntime.Version,moduleHash,typeof(ProbeRuntime).Module.ModuleVersionId.ToString("D"),ProbeRuntime.IsActive,activePlan,activeScope,timing); }
    public object Control(TargetIdentity target,ProbeControl request)
    {
        _ = workspace;
        if(request.Methods is <1 or >256||request.Threads is <1 or >64||request.MaximumNesting is <1 or >128)
            throw new LabException("resource_limit","Probe configuration exceeds limits.");
        if(target.Epoch!=request.ExpectedEpoch) throw new LabException("stale_epoch","Probe control epoch differs.");
        lock(control)
        {
            if(request.Action=="begin")
            {
                if(ProbeRuntime.IsActive) throw new LabException("lease_conflict","A probe session is active.");
                ProbeRuntime.Begin(request.Methods,request.Timing,request.Threads,request.MaximumNesting);
                activePlan=request.PlanHash; activeScope=request.MethodScope;
                timing=request.Timing;
                return Describe();
            }
            if(request.Action=="stop")
            {
                if(activePlan!=request.PlanHash||activeScope!=request.MethodScope||!ProbeRuntime.IsActive)
                    throw new LabException("probe_session_mismatch","Active helper session differs from the plan.");
                var snapshot=ProbeRuntime.Stop(); activePlan=activeScope=null; return snapshot;
            }
            throw new LabException("invalid_request","Unknown probe helper control action.");
        }
    }
}

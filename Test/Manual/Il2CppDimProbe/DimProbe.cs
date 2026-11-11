using System;
using System.Reflection;
using System.Text;
using Communication.Shared.Connection;
using DRPC.Shared.Interface;
using DRPC.Shared.Message;
using DRPC.Shared.Network;
using UnityEngine;

/// <summary>IL2CPP smoke probe for the IHubBase default interface method (DRPC.Shared).</summary>
public static class DimProbe
{
    static readonly StringBuilder Log = new();

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    static void Run()
    {
        try
        {
            bool dimImplemented = ProbeMetadata();
            bool bareForwarded = ProbeBareImplementer();
            bool hubCause = ProbeHubBaseDerived();

            Log.AppendLine(
                "DIM_PROBE_RESULT: DIM_IMPLEMENTED=" + dimImplemented +
                " BARE_DIM_FORWARDED=" + bareForwarded +
                " HUBBASE_CAUSE_RECORDED=" + hubCause);
        }
        catch (Exception exception)
        {
            Log.AppendLine("DIM_PROBE_RESULT: EXCEPTION=" + exception);
        }

        Debug.Log(Log.ToString());
        Application.Quit();
    }

    /// <summary>Reflection check: a default interface method is not abstract.</summary>
    static bool ProbeMetadata()
    {
        MethodInfo method = typeof(IHubBase).GetMethod(
            nameof(IHubBase.NotifyDisconnected),
            new[] { typeof(Exception), typeof(DisconnectReason) });
        if (method == null)
        {
            Log.AppendLine("METADATA: two-arg NotifyDisconnected not found");
            return false;
        }

        bool hasBody = !method.IsAbstract;
        Log.AppendLine("METADATA: two-arg NotifyDisconnected IsAbstract=" + method.IsAbstract);
        return hasBody;
    }

    /// <summary>Calls the DIM through a class that only implements the one-arg member.</summary>
    static bool ProbeBareImplementer()
    {
        BareHub hub = new BareHub();
        ((IHubBase)hub).NotifyDisconnected(null, DisconnectReason.FlowControl);
        Log.AppendLine("BARE: oneArgCalls=" + hub.OneArgCalls + " reason=" + (hub.Reason == null ? "null" : hub.Reason.GetType().Name));
        return hub.OneArgCalls == 1;
    }

    /// <summary>Calls the two-arg member through IHubBase on a HubBase-derived hub.</summary>
    static bool ProbeHubBaseDerived()
    {
        ProbeHub hub = new ProbeHub();
        hub.Disconnected += () => Log.AppendLine("HUB: Disconnected raised, LastDisconnectReason=" + hub.LastDisconnectReason);
        ((IHubBase)hub).NotifyDisconnected(null, DisconnectReason.FlowControl);
        Log.AppendLine("HUB: LastDisconnectReason=" + hub.LastDisconnectReason + " IsDisconnected=" + hub.IsDisconnected);
        return hub.LastDisconnectReason == DisconnectReason.FlowControl;
    }

    sealed class BareHub : IHubBase
    {
        public int OneArgCalls;
        public Exception Reason;

        public void OnReceiveRPCRequestMessage(ProcedureCallRequestMessage message) { }
        public void OnReceiveRPCResponseMessage(ProcedureCallResponseMessage message) { }
        public void OnReceiveRPCErrorMessage(ProcedureCallErrorMessage message) { }
        public void CancelPendingCalls(Exception reason) { }

        public void NotifyDisconnected(Exception reason)
        {
            OneArgCalls++;
            Reason = reason;
        }
    }

    sealed class ProbeHub : HubBase
    {
        public ProbeHub() : base(_ => null) { }
    }
}

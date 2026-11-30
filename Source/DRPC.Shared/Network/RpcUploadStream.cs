using Communication.Shared.Streaming;

namespace DRPC.Shared.Network;

/// <summary>
/// The one route DRPC opens for a client→server upload stream (F07b). A listener that whitelists
/// <see cref="StreamOptions.AllowedRoutes"/> must include it, otherwise DS_Communication refuses the open with
/// <see cref="StreamAbortReason.RouteRejected"/> before the handler ever runs.
/// </summary>
public static class RpcUploadStream
{
    /// <summary>The inbound route of an RPC upload stream.</summary>
    public const string Route = "drpc/upload/1";
}

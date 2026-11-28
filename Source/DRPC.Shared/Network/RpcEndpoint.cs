namespace DRPC.Shared.Network;

/// <summary>
/// One server address a client may connect to. <c>RpcEndpointOptions.Endpoints</c> holds an ordered list of
/// them: the client tries each in turn and, when a <c>RpcEndpointOptions.ReconnectPolicy</c> is set, repeats the
/// whole pass with backoff instead of failing on the first unreachable host.
/// </summary>
/// <param name="Host">Host name or address, resolved by the transport layer.</param>
/// <param name="Port">Server port (1–65535).</param>
public readonly record struct RpcEndpoint(string Host, int Port);

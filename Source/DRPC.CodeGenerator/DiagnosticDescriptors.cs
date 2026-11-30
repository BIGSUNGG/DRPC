using Microsoft.CodeAnalysis;

namespace DRPC.CodeGenerator;

internal static class DiagnosticDescriptors
{
    const string Category = "DRPC";

    /// <summary>DRPCGEN001: the hub type must be declared partial.</summary>
    public static readonly DiagnosticDescriptor MustBePartial = new(
        id: "DRPCGEN001",
        title: "DRPC hub type must be partial",
        messageFormat: "The DRPC hub type '{0}' must be declared partial.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN002: the hub must inherit ClientHub&lt;,&gt; or ServerHub&lt;,&gt;.</summary>
    public static readonly DiagnosticDescriptor InvalidHubBase = new(
        id: "DRPCGEN002",
        title: "DRPC hub must inherit ClientHub or ServerHub",
        messageFormat: "The type '{0}' must inherit ClientHub<TSPD, TCPD> (DRPC.Client.Network) or ServerHub<TSPD, TCPD> (DRPC.Server.Network).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN003: a contract parameter/return type is not payload-serializable.</summary>
    public static readonly DiagnosticDescriptor UnsupportedType = new(
        id: "DRPCGEN003",
        title: "DRPC contract type not supported",
        messageFormat: "Method '{0}' uses unsupported type '{1}'. Use primitives, string, enums, nullable primitives, byte[], arrays/List<T> of those, or a [Message]-attributed MessageProtocol type. Reason: {2}.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN005: the same MethodId is declared more than once.</summary>
    public static readonly DiagnosticDescriptor DuplicateMethodId = new(
        id: "DRPCGEN005",
        title: "DRPC MethodId is duplicated",
        messageFormat: "MethodId {0} is used more than once in declaration '{1}'.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN006: OneWay=true requires a void return.</summary>
    public static readonly DiagnosticDescriptor OneWayRequiresVoid = new(
        id: "DRPCGEN006",
        title: "DRPC OneWay requires void return",
        messageFormat: "Method '{0}' sets OneWay=true but does not return void.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN007: a generic type parameter lacks an allowed-type declaration.</summary>
    public static readonly DiagnosticDescriptor GenericDeclarationMissing = new(
        id: "DRPCGEN007",
        title: "DRPC generic procedure type parameter is not declared",
        messageFormat: "Method '{0}' has a generic type parameter without an allowed-type declaration: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN008: a call-site type argument is not declared for the generic procedure.</summary>
    public static readonly DiagnosticDescriptor GenericTypeArgumentNotDeclared = new(
        id: "DRPCGEN008",
        title: "DRPC generic procedure type argument is not declared",
        messageFormat: "The call '{0}' uses type argument '{1}', which is not declared for '{2}'. Declare it with [GenericProcedure] (slot {3}) or use a declared type.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN009: the generic procedure declaration itself is malformed or contradictory.</summary>
    public static readonly DiagnosticDescriptor GenericDeclarationInvalid = new(
        id: "DRPCGEN009",
        title: "DRPC generic procedure declaration is invalid",
        messageFormat: "Method '{0}' has an invalid generic procedure declaration: {1}",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN010: TimeoutMs must be positive or -1 (inherit).</summary>
    public static readonly DiagnosticDescriptor InvalidTimeoutMs = new(
        id: "DRPCGEN010",
        title: "DRPC TimeoutMs is invalid",
        messageFormat: "Method '{0}' sets TimeoutMs={1}; use a positive millisecond budget or omit it (-1) to inherit the hub default (HubBase.RpcTimeout).",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN011: TimeoutMs has no effect on OneWay calls (warning).</summary>
    public static readonly DiagnosticDescriptor TimeoutOnOneWay = new(
        id: "DRPCGEN011",
        title: "DRPC TimeoutMs has no effect on OneWay",
        messageFormat: "Method '{0}' sets TimeoutMs but OneWay=true never waits for a response; the timeout is ignored.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN012: a hub-declared constructor never reaches the generated handler registration.</summary>
    public static readonly DiagnosticDescriptor MissingHandlerRegistration = new(
        id: "DRPCGEN012",
        title: "DRPC hub constructor does not register the generated RPC handlers",
        messageFormat: "The hub '{0}' declares its own constructor but calls no hub method, so RegisterRpcHandlers() never runs and, before registration, every inbound call answers retryable Overloaded. Call RegisterRpcHandlers() from that constructor (directly, or through a helper it calls) or chain to a constructor that does with ': this(...)'. Registration performed later by another method cannot be verified statically.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN013: an explicit [RemoteProcedure] methodId is negative (other than -1 = auto).</summary>
    public static readonly DiagnosticDescriptor InvalidMethodId = new(
        id: "DRPCGEN013",
        title: "DRPC MethodId is invalid",
        messageFormat: "methodId must be -1 (auto) or a non-negative id; got {0}.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN014: the hub is nested inside another type, which the generated partial cannot extend.</summary>
    public static readonly DiagnosticDescriptor HubMustBeTopLevel = new(
        id: "DRPCGEN014",
        title: "DRPC hub must be a top-level type",
        messageFormat: "The hub '{0}' is nested in '{1}'. The generator extends the hub from a partial declaration emitted at namespace scope, so a nested hub cannot be completed — declare it as a top-level type in its own file.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN015: a download-stream method (IAsyncEnumerable&lt;T&gt;) declares something the stream cannot honor.</summary>
    public static readonly DiagnosticDescriptor InvalidStreamProcedure = new(
        id: "DRPCGEN015",
        title: "DRPC download-stream procedure is invalid",
        messageFormat: "Method '{0}' returns IAsyncEnumerable<T>, so it is served as a server→client download stream and cannot {1}.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    /// <summary>DRPCGEN016: an upload-stream method (an IAsyncEnumerable&lt;T&gt; parameter) declares something the stream cannot honor.</summary>
    public static readonly DiagnosticDescriptor InvalidUploadStreamProcedure = new(
        id: "DRPCGEN016",
        title: "DRPC upload-stream procedure is invalid",
        messageFormat: "Method '{0}' takes an IAsyncEnumerable<T> parameter, so it is served as a client→server upload stream and cannot {1}.",
        category: Category,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);
}

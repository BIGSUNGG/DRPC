using System.Linq;
using Microsoft.CodeAnalysis;
using DRPC.CodeGenerator.Reference;

namespace DRPC.CodeGenerator.Metadata;

/// <summary>A single contract method marked with [RemoteProcedure].</summary>
internal sealed class MethodMetadata
{
    /// <summary>The contract method symbol.</summary>
    public IMethodSymbol Symbol { get; }
    /// <summary>The RPC method name (the contract method's name).</summary>
    public string MethodName => Symbol.Name;

    /// <summary>Name-resolution table for type classification (e.g. message-kind checks). Passed through to the emitter unchanged.</summary>
    public AttributeReferences References { get; }

    /// <summary>Name of the declaring interface. Used as a prefix to keep generated payload helper names collision-free.</summary>
    public string DeclarationName { get; }

    /// <summary>The wire method id.</summary>
    public int MethodId { get; }
    /// <summary>Whether the id came from an explicit [RemoteProcedure] argument (vs. the name-hash fallback).</summary>
    public bool HasExplicitMethodId { get; }
    /// <summary>
    /// The explicitly supplied methodId when it is out of range (below -1); null when the id is usable. Reported as
    /// DRPCGEN013 by contract validation — the value is never used to generate code.
    /// </summary>
    public int? InvalidMethodId { get; }
    /// <summary>Whether the call is one-way (fire-and-forget, no response wait).</summary>
    public bool OneWay { get; }

    /// <summary>Per-call response wait budget in milliseconds. -1 (default) = inherit the hub default; positive = this call's own budget.</summary>
    public int TimeoutMs { get; }

    /// <summary>When true, gates the _Implementation call behind a _Validate (Task&lt;bool&gt;) check.</summary>
    public bool Validation { get; }

    /// <summary>Example: <c>global::DRPC.RpcDeliveryMode.Unreliable</c></summary>
    public string ModeExpression { get; }

    public ParameterMetadata[] Parameters { get; }
    public ITypeSymbol ReturnType { get; }

    /// <summary>Instantiation table for a generic method. Null for non-generic methods.</summary>
    public GenericMethodMetadata? Generic { get; }

    public bool IsGeneric => Generic != null;

    public bool IsVoidReturn => ReturnType.SpecialType == SpecialType.System_Void;

    /// <summary>
    /// The element type of an <c>IAsyncEnumerable&lt;T&gt;</c> return, or null for an ordinary method. F07a turns such a
    /// method into a server→client download stream: the caller enumerates it, the handler produces it.
    /// </summary>
    public ITypeSymbol? StreamElementType { get; }

    /// <summary>True when the method is served as a download stream (its return type is <c>IAsyncEnumerable&lt;T&gt;</c>).</summary>
    public bool IsStream => StreamElementType is not null;

    /// <summary>
    /// The <c>IAsyncEnumerable&lt;T&gt;</c> parameter whose elements travel client→server as an upload stream (F07b), or
    /// null for an ordinary method. At most one parameter can be the stream, so the payload stays one contiguous block.
    /// </summary>
    public ParameterMetadata? UploadStreamParameter { get; }

    /// <summary>The element type of <see cref="UploadStreamParameter"/>'s <c>IAsyncEnumerable&lt;T&gt;</c>.</summary>
    public ITypeSymbol? UploadStreamElementType { get; }

    /// <summary>True when the method receives a client→server upload stream.</summary>
    public bool IsUploadStream => UploadStreamParameter is not null;

    /// <summary>The upload element type as emitted code (fully qualified).</summary>
    public string UploadStreamElementDisplay => UploadStreamElementType!.ToDisplayString(RpcPayload.Qualified);

    /// <summary>
    /// The parameters that travel as serialized payload data. Identical to <see cref="Parameters"/> except for an upload
    /// stream parameter: its elements are framed on the stream, not inside the request payload.
    /// </summary>
    public ParameterMetadata[] PayloadParameters => _payloadParameters ??= Parameters
        .Where(p => !ReferenceEquals(p, UploadStreamParameter))
        .ToArray();

    ParameterMetadata[]? _payloadParameters;

    /// <summary>The stream element type as emitted code (fully qualified).</summary>
    public string StreamElementDisplay => StreamElementType!.ToDisplayString(RpcPayload.Qualified);

    /// <summary>Signature of the generated user implementation (partial) method.</summary>
    public string ImplementationSignature
    {
        get
        {
            string typeParams = IsGeneric ? $"<{string.Join(", ", Generic!.TypeParameterNames)}>" : string.Empty;
            if (IsStream)
            {
                // F07a: the handler produces the elements; the runtime does the framing and the flow control.
                return $"global::System.Collections.Generic.IAsyncEnumerable<{StreamElementDisplay}> {MethodName}_Implementation{typeParams}({ImplementationParameterList()})";
            }

            return IsVoidReturn
                ? $"global::System.Threading.Tasks.Task {MethodName}_Implementation{typeParams}({ImplementationParameterList()})"
                : $"global::System.Threading.Tasks.Task<{ReturnTypeDisplay}> {MethodName}_Implementation{typeParams}({ImplementationParameterList()})";
        }
    }

    /// <summary>Signature of the generated validation (partial) method when Validation=true. Parameters are identical to the original.</summary>
    public string ValidateSignature
    {
        get
        {
            string typeParams = IsGeneric ? $"<{string.Join(", ", Generic!.TypeParameterNames)}>" : string.Empty;
            return $"global::System.Threading.Tasks.Task<bool> {MethodName}_Validate{typeParams}({ParameterDeclarationList()})";
        }
    }

    /// <summary>
    /// The 8-hex signature hash of this contract method, used to build the peer-contract descriptor that both ends
    /// aggregate into <c>RpcContract</c>'s hash. Derived from the same wire identity that assigns an automatic
    /// MethodId, so it is stable across processes and declaration order.
    /// </summary>
    public string SignatureHash
        => StableHash(BuildWireIdentity(Symbol)).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Return type display used inside generated code (always fully qualified, safe across namespace differences).</summary>
    public string ReturnTypeDisplay => ReturnType.ToDisplayString(RpcPayload.Qualified);

    public MethodMetadata(IMethodSymbol methodSymbol, AttributeReferences references)
    {
        Symbol = methodSymbol;
        References = references;
        DeclarationName = methodSymbol.ContainingType?.Name ?? "Procedure";
        ReturnType = methodSymbol.ReturnType;
        Parameters = methodSymbol.Parameters
            .Select(p => new ParameterMetadata(p.Name, p.Type))
            .ToArray();

        AttributeData? attribute = methodSymbol.FindAttribute(references.RemoteProcedureAttributeType);
        ModeExpression = BuildModeExpression(attribute, references);
        (MethodId, HasExplicitMethodId, InvalidMethodId) = ResolveMethodId(attribute, methodSymbol);
        OneWay = ResolveNamedFlag(attribute, nameof(OneWay));
        TimeoutMs = ResolveNamedInt(attribute, nameof(TimeoutMs), -1);
        Validation = ResolveNamedFlag(attribute, nameof(Validation));
        CallContext = ResolveNamedFlag(attribute, nameof(CallContext));
        Generic = methodSymbol.IsGenericMethod ? GenericMethodMetadata.Build(methodSymbol, references) : null;
        StreamElementType = ResolveStreamElement(ReturnType);

        foreach (ParameterMetadata parameter in Parameters)
        {
            ITypeSymbol? element = ResolveStreamElement(parameter.Type);
            if (element is null)
            {
                continue;
            }

            // A second enumerable parameter is rejected by contract validation (DRPCGEN016); keeping the first here
            // lets the rest of the pipeline stay branch-free while the diagnostic explains the rule.
            if (UploadStreamParameter is null)
            {
                UploadStreamParameter = parameter;
                UploadStreamElementType = element;
            }
        }
    }

    /// <summary>Recognizes <c>System.Collections.Generic.IAsyncEnumerable&lt;T&gt;</c> without requiring the method to name it.
    /// A user type with the same name in another namespace is not a stream, so the namespace is checked as well.
    /// Works for a parameter type and a return type alike: the upload direction (F07b) reuses it on parameters.</summary>
    internal static ITypeSymbol? ResolveStreamElement(ITypeSymbol type)
        => type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named
           && named.Name == "IAsyncEnumerable"
           && named.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
            ? named.TypeArguments[0]
            : null;

    /// <summary>
    /// Parameter list of the emitted <c>_Implementation</c> declaration. The call-context parameter is appended here
    /// only — never in <see cref="ParameterDeclarationList"/> — so payload serialization, validation, MethodId and the
    /// contract hash all stay derived from the wire signature alone.
    /// </summary>
    string ImplementationParameterList()
    {
        string payload = ParameterDeclarationList();
        if (!CallContext)
        {
            return payload;
        }

        string context = $"{RpcCallContextType} rpcCallContext";
        return payload.Length == 0 ? context : payload + ", " + context;
    }

    /// <summary>The fully qualified call-context parameter type emitted into _Implementation declarations.</summary>
    public const string RpcCallContextType = "global::DRPC.Shared.Network.RpcCallContext";

    /// <summary>Argument passed for the call-context parameter, or an empty string when the method has none.</summary>
    public string CallContextArgument => CallContext ? ", CurrentCallContext" : string.Empty;

    /// <summary>True when the generated handler needs a trailing <c>RpcCallContext</c> parameter.</summary>
    public bool CallContext { get; }

    public string ParameterDeclarationList() => string.Join(", ", Parameters.Select(p =>
        $"{p.Type.ToDisplayString(RpcPayload.Qualified)} {p.Name}"));

    /// <summary>
    /// Declaration list of the parameters that travel as serialized payload data — everything except an upload stream
    /// parameter, whose element codec is generated separately.
    /// </summary>
    public string PayloadParameterDeclarationList() => string.Join(", ", PayloadParameters.Select(p =>
        $"{p.Type.ToDisplayString(RpcPayload.Qualified)} {p.Name}"));

    /// <summary>Builds the stable identity used for automatic wire MethodId assignment: interface FQN + method name + parameter-type signature. The same name always yields the same value, regardless of declaration order.</summary>
    static string BuildWireIdentity(IMethodSymbol method)
    {
        string owner = method.ContainingType?.ToDisplayString(RpcPayload.Qualified) ?? "";
        string signature = string.Join(",", method.Parameters.Select(p => p.Type.ToDisplayString(RpcPayload.Qualified)));
        return $"{owner}.{method.Name}({signature})";
    }

    /// <summary>FNV-1a 32-bit. string.GetHashCode is randomized per process, so it cannot serve as a wire contract.</summary>
    static int StableHash(string text)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (char c in text)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return (int)hash;
        }
    }

    /// <summary>
    /// Resolves the wire method id, whether it came from an explicit argument, and the rejected value when the user
    /// supplied a negative id other than -1 (DRPCGEN013).
    /// </summary>
    /// <remarks>
    /// The [RemoteProcedure] constructor declares <c>int methodId = -1</c>, where -1 means "assign the name hash".
    /// Roslyn reports that default in <see cref="AttributeData.ConstructorArguments"/> whether or not the argument was
    /// written, so "omitted" and an explicit -1 are indistinguishable — and identical in meaning, which is why the
    /// hash path covers both. Any value below -1 can only come from an argument the user wrote.
    /// </remarks>
    static (int methodId, bool explicitId, int? invalidId) ResolveMethodId(AttributeData? attribute, IMethodSymbol method)
    {
        if (attribute != null)
        {
            if (attribute.ConstructorArguments.Length >= 2 && attribute.ConstructorArguments[1].Value is int ctorId)
            {
                if (ctorId >= 0)
                {
                    return (ctorId, true, null);
                }

                if (ctorId != -1)
                {
                    return (0, false, ctorId);
                }
            }

            foreach (var named in attribute.NamedArguments)
            {
                if (named.Key == "MethodId" && named.Value.Value is int namedId)
                {
                    if (namedId >= 0)
                    {
                        return (namedId, true, null);
                    }

                    if (namedId != -1)
                    {
                        return (0, false, namedId);
                    }
                }
            }
        }

        return (StableHash(BuildWireIdentity(method)), false, null);
    }

    static bool ResolveNamedFlag(AttributeData? attribute, string key)
    {
        if (attribute == null)
        {
            return false;
        }

        foreach (var named in attribute.NamedArguments)
        {
            if (named.Key == key && named.Value.Value is bool flag)
            {
                return flag;
            }
        }

        return false;
    }

    static int ResolveNamedInt(AttributeData? attribute, string key, int fallback)
    {
        if (attribute == null)
        {
            return fallback;
        }

        foreach (var named in attribute.NamedArguments)
        {
            if (named.Key == key && named.Value.Value is int value)
            {
                return value;
            }
        }

        return fallback;
    }

    static string BuildModeExpression(AttributeData? attribute, AttributeReferences references)
    {
        const string fallback = "global::DRPC.RpcDeliveryMode.ReliableOrdered";

        if (attribute == null || attribute.ConstructorArguments.Length == 0)
        {
            return fallback;
        }

        object? raw = attribute.ConstructorArguments[0].Value;
        if (raw == null)
        {
            return fallback;
        }

        int value = System.Convert.ToInt32(raw);
        INamedTypeSymbol? mode = references.RpcDeliveryModeType;
        if (mode != null)
        {
            foreach (ISymbol member in mode.GetMembers())
            {
                if (member is IFieldSymbol { HasConstantValue: true } field &&
                    field.ConstantValue is int constant &&
                    constant == value)
                {
                    return $"global::DRPC.RpcDeliveryMode.{field.Name}";
                }
            }
        }

        return $"((global::DRPC.RpcDeliveryMode){value})";
    }

    internal sealed class ParameterMetadata
    {
        /// <summary>Parameter name.</summary>
        public string Name { get; }
        /// <summary>Parameter type.</summary>
        public ITypeSymbol Type { get; }

        /// <summary>Wraps a parameter symbol's name and type.</summary>
        public ParameterMetadata(string name, ITypeSymbol type)
        {
            Name = name;
            Type = type;
        }
    }
}

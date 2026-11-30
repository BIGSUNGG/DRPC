using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using DRPC.CodeGenerator.Metadata;
using DRPC.CodeGenerator.Reference;

namespace DRPC.CodeGenerator;

/// <summary>
/// Contract validation: the per-method checks of a contract interface — payload types (DRPCGEN003), method ids
/// (DRPCGEN005/013), one-way and timeout rules (DRPCGEN006/010/011), and generic procedure declarations
/// (DRPCGEN007/009). Used by the declaration pipeline (the diagnostic lands on the declared method itself, no hub
/// needed) and by the hub-side safety net for declarations that arrive from metadata.
/// </summary>
internal static class ContractValidation
{
    /// <summary>Validates one contract interface: its methods' ids, names, delivery rules, generic declarations, and payload types.</summary>
    /// <param name="declarations">The contract interface to validate.</param>
    /// <param name="references">Cached references to DRPC attribute symbols.</param>
    /// <param name="report">Receives diagnostics.</param>
    /// <param name="fallbackLocation">Location used when a symbol has no source location.</param>
    internal static bool Validate(DeclarationsMetadata declarations, AttributeReferences references,
        System.Action<Diagnostic> report, Location fallbackLocation)
    {
        var methodIds = new HashSet<int>();
        var methodNames = new HashSet<string>();

        foreach (MethodMetadata method in declarations.Methods)
        {
            IMethodSymbol symbol = method.Symbol;
            // Declarations from metadata (another assembly) have no source location —
            // anchor them to the hub class location so the diagnostic stays clickable.
            Location location = symbol.Locations.FirstOrDefault(static l => l.IsInSource) ?? fallbackLocation;

            // A rejected explicit methodId must not reach the duplicate-id table (its id was resolved to 0).
            if (method.InvalidMethodId is { } invalidMethodId)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.InvalidMethodId, location, invalidMethodId));
                return false;
            }

            if (!methodIds.Add(method.MethodId))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.DuplicateMethodId, location,
                    method.MethodId, declarations.Symbol.Name));
                return false;
            }

            if (!methodNames.Add(symbol.Name))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, symbol.Name,
                    declarations.Symbol.Name, "overloaded RPC method name — give one of them a different name"));
                return false;
            }

            if (method.OneWay && symbol.ReturnType.SpecialType != SpecialType.System_Void)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.OneWayRequiresVoid, location, symbol.Name));
                return false;
            }

            // F07a: an IAsyncEnumerable<T> return is served as a download stream, and a stream handler cannot be closed
            // over type arguments. (OneWay is already rejected above: it requires a void return.)
            if (method.IsStream && symbol.IsGenericMethod)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.InvalidStreamProcedure, location, symbol.Name,
                    "be generic — declare a closed IAsyncEnumerable<T> element type instead"));
                return false;
            }

            // F07b: an IAsyncEnumerable<T> parameter is served as an upload stream. These rejections keep one stream per
            // call, leave the method a response to answer in, and keep the elements out of the validation hook.
            if (method.IsUploadStream)
            {
                int uploadParameters = 0;
                foreach (MethodMetadata.ParameterMetadata parameter in method.Parameters)
                {
                    if (MethodMetadata.ResolveStreamElement(parameter.Type) is not null)
                    {
                        uploadParameters++;
                    }
                }

                string? uploadError =
                    uploadParameters > 1
                        ? "carry more than one IAsyncEnumerable<T> parameter — declare the extra data as part of the element type"
                    : symbol.IsGenericMethod
                        ? "be generic — declare a closed IAsyncEnumerable<T> element type instead"
                    : method.OneWay
                        ? "be one-way — an upload stream answers with the response payload"
                    : method.Validation
                        ? "enable Validation — the _Validate hook receives the elements and would consume the stream before the handler"
                    : method.IsStream
                        ? "receive and return a stream — one method moves data one way"
                        : null;

                if (uploadError is not null)
                {
                    report(Diagnostic.Create(DiagnosticDescriptors.InvalidUploadStreamProcedure, location, symbol.Name, uploadError));
                    return false;
                }
            }

            // Per-call timeout validation: must be -1 (inherit) or positive. 0/-N is rejected
            // at compile time instead of being silently ignored.
            if (method.TimeoutMs != -1 && method.TimeoutMs <= 0)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.InvalidTimeoutMs, location, symbol.Name,
                    method.TimeoutMs));
                return false;
            }

            if (method.OneWay && method.TimeoutMs > 0)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.TimeoutOnOneWay, location, symbol.Name));
            }

            if (symbol.IsGenericMethod)
            {
                foreach (ITypeParameterSymbol typeParameter in symbol.TypeParameters)
                {
                    if (typeParameter.ConstraintTypes.Length > 0 || typeParameter.HasReferenceTypeConstraint ||
                        typeParameter.HasValueTypeConstraint || typeParameter.HasUnmanagedTypeConstraint)
                    {
                        report(Diagnostic.Create(DiagnosticDescriptors.GenericDeclarationInvalid, location, symbol.Name,
                            $"type parameter '{typeParameter.Name}' has constraints; constrained type parameters are not supported"));
                        return false;
                    }
                }

                if (method.Generic?.Error is { } genericError)
                {
                    report(Diagnostic.Create(
                        method.Generic.ErrorId == "DRPCGEN007"
                            ? DiagnosticDescriptors.GenericDeclarationMissing
                            : DiagnosticDescriptors.GenericDeclarationInvalid,
                        location, symbol.Name, genericError));
                    return false;
                }
            }
            else if (method.Symbol.GetAttributes().Any(static a =>
                         a.AttributeClass?.ContainingNamespace?.ToDisplayString() == "DRPC" &&
                         a.AttributeClass?.Name == "GenericProcedureAttribute"))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.GenericDeclarationInvalid, location, symbol.Name,
                    "[GenericProcedure] is only valid on generic methods"));
                return false;
            }

            // Type validation: methods declared in source are already diagnosed by the
            // declarations provider within the same compilation (avoids duplicate reporting).
            // Only declarations arriving via metadata are diagnosed directly by this hub-side
            // safety net. Either way the check itself must always run — letting unsupported
            // types through crashes the emitter (CS8785).
            bool declaredInSource = symbol.Locations.Any(static l => l.IsInSource);
            if (!CheckPayloadTypes(method, references, declaredInSource ? NoReport : report, location))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A report sink that discards diagnostics (used to observe validation results without duplicate reporting).</summary>
    static readonly System.Action<Diagnostic> NoReport = static _ => { };

    /// <summary>Validates that [RemoteProcedure] parameter and return types are serializable as payloads (DRPCGEN003).
    /// Shared by the declarations-only provider and the hub-side safety net. Generics are checked per closed instantiation.</summary>
    internal static bool CheckPayloadTypes(MethodMetadata method, AttributeReferences references,
        System.Action<Diagnostic> report, Location location)
    {
        IEnumerable<IMethodSymbol> signatures = method.IsGeneric ? method.Generic!.ClosedMethods : new[] { method.Symbol };
        foreach (IMethodSymbol signature in signatures)
        {
            foreach (IParameterSymbol parameter in signature.Parameters)
            {
                if (parameter.RefKind != RefKind.None)
                {
                    report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                        parameter.Type.ToDisplayString(), "ref/in/out parameter"));
                    return false;
                }

                // F07b: the upload enumerable is the transport, not payload data — its ELEMENT type is the wire type
                // (checked below). Download's return type is skipped the same way.
                if (method.IsUploadStream && parameter.Name == method.UploadStreamParameter!.Name)
                {
                    continue;
                }

                if (!RpcPayload.IsSupported(parameter.Type, references, out _))
                {
                    report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                        parameter.Type.ToDisplayString(), UnsupportedReason(parameter.Type)));
                    return false;
                }
            }

            if (method.IsStream)
            {
                // F07a: the enumerable is the transport, so the ELEMENT is the wire type that must be serializable.
                if (!RpcPayload.IsSupported(method.StreamElementType!, references, out _))
                {
                    report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                        method.StreamElementType!.ToDisplayString(), UnsupportedReason(method.StreamElementType!)));
                    return false;
                }
            }
            else if (!RpcPayload.IsSupported(signature.ReturnType, references, allowVoid: true, out _))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                    signature.ReturnType.ToDisplayString(), UnsupportedReason(signature.ReturnType)));
                return false;
            }

            if (method.IsUploadStream && !RpcPayload.IsSupported(method.UploadStreamElementType!, references, out _))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                    method.UploadStreamElementType!.ToDisplayString(), UnsupportedReason(method.UploadStreamElementType!)));
                return false;
            }
        }

        return true;
    }

    /// <summary>The "Reason" phrase slot of DRPCGEN003.</summary>
    static string UnsupportedReason(ITypeSymbol type)
        => IsTask(type)
            ? "declare the contract with a plain return type (Task<int> -> int); the generated stub is already async"
            : "unsupported type";

    static bool IsTask(ITypeSymbol type)
    {
        string name = type.OriginalDefinition.ToDisplayString();
        return name == "System.Threading.Tasks.Task" || name == "System.Threading.Tasks.Task<TResult>";
    }
}

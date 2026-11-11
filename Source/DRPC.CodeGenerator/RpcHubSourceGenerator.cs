using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using DRPC.CodeGenerator.Metadata;
using DRPC.CodeGenerator.Reference;

namespace DRPC.CodeGenerator;

/// <summary>
/// Inspects a hub class and produces the generated source string. Diagnostics are reported via
/// <see cref="System.Action{Diagnostic}"/>.
/// </summary>
internal static class RpcHubSourceGenerator
{
    /// <summary>
    /// Generates the partial hub source for <paramref name="hubSymbol"/>. Returns null when the type is not a DRPC hub
    /// (a class whose base list merely contains "Hub" is a candidate, not a hub) or when a structural blocking
    /// diagnostic (non-partial hub, invalid hub base) was reported; on declaration-validation failure, returns a
    /// minimal skeleton so user partials keep their definitions.
    /// </summary>
    /// <param name="hubSymbol">The candidate class from a base list containing "Hub".</param>
    /// <param name="references">Cached references to DRPC attribute symbols.</param>
    /// <param name="compilation">The input compilation — used to bind calls inside hand-declared hub constructors.</param>
    /// <param name="report">Receives diagnostics.</param>
    /// <param name="fallbackLocation">Location used when a symbol has no source location.</param>
    public static string? Generate(INamedTypeSymbol hubSymbol, AttributeReferences references, Compilation compilation,
        System.Action<Diagnostic> report, Location fallbackLocation)
    {
        // The candidate filter is syntactic ("the base list mentions Hub"), so a user type deriving from its own
        // `Hub` base — or implementing an `IHubEvents`-style interface — arrives here too. Confirm the DRPC base first:
        // a non-DRPC class has no partial contract, so asking it to be partial would break an unrelated build.
        if (!TryResolveHub(hubSymbol, out INamedTypeSymbol? hubBase, out NetworkKind networkKind, out bool invalidBase))
        {
            if (invalidBase)
            {
                report(Diagnostic.Create(DiagnosticDescriptors.InvalidHubBase,
                    hubSymbol.Locations.FirstOrDefault() ?? fallbackLocation, hubSymbol.Name));
            }

            return null;
        }

        if (!hubSymbol.DeclaringSyntaxReferences.Any(static s => s.GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.ClassDeclarationSyntax c
                && c.Modifiers.Any(static m => m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PartialKeyword))))
        {
            report(Diagnostic.Create(DiagnosticDescriptors.MustBePartial,
                hubSymbol.Locations.FirstOrDefault() ?? fallbackLocation, hubSymbol.Name));
            return null;
        }

        // The generated partial is emitted at namespace scope, so a hub nested inside another type would get a
        // same-named top-level partial instead of extending itself — the user's hub then stays abstract and fails with
        // CS0534/CS0759 at the implementation. Name the real cause instead.
        if (hubSymbol.ContainingType is { } containingType)
        {
            report(Diagnostic.Create(DiagnosticDescriptors.HubMustBeTopLevel,
                hubSymbol.Locations.FirstOrDefault() ?? fallbackLocation, hubSymbol.Name,
                containingType.ToDisplayString()));
            return null;
        }

        INamedTypeSymbol? serverDeclarations = hubBase!.TypeArguments[0] as INamedTypeSymbol;
        INamedTypeSymbol? clientDeclarations = hubBase.TypeArguments[1] as INamedTypeSymbol;
        if (!Implements(serverDeclarations, AttributeReferences.ServerDeclarationsTypeName) ||
            !Implements(clientDeclarations, AttributeReferences.ClientDeclarationsTypeName))
        {
            report(Diagnostic.Create(DiagnosticDescriptors.InvalidHubBase,
                hubSymbol.Locations.FirstOrDefault() ?? fallbackLocation, hubSymbol.Name));
            return null;
        }

        var server = new DeclarationsMetadata(serverDeclarations!, references);
        var client = new DeclarationsMetadata(clientDeclarations!, references);
        var model = new TypeMetadata(hubSymbol, server, client, networkKind);

        if (!Validate(model.ServerDeclarations, references, report, fallbackLocation) ||
            !Validate(model.ClientDeclarations, references, report, fallbackLocation))
        {
            // On validation failure, still emit definition declarations so the user's partial
            // implementations are not left orphaned (prevents a wall of CS0759 follow-up errors).
            // The build failure itself is covered by the already-reported diagnostic.
            return Emitter.RpcHubEmitter.EmitSkeleton(model);
        }

        // Checked only on the emit path: the skeleton carries no RegisterRpcHandlers method, so asking the
        // user to call it there would be unfollowable (and the already-reported error blocks the build anyway).
        ReportUnregisteredConstructors(model, compilation, report);

        return Emitter.RpcHubEmitter.Emit(model);
    }

    /// <summary>
    /// Reports DRPCGEN012 for each hub-declared constructor that neither chains with <c>: this(...)</c>/<c>: base(&lt;hub&gt;)</c>
    /// nor reaches any hub method, so the generated <c>RegisterRpcHandlers()</c> never runs. Such a hub compiles but its
    /// inbound method table stays empty, so every inbound call fails as UnknownMethod with no build-time signal — the
    /// diagnostic turns that into a build error.
    /// </summary>
    /// <remarks>Hubs whose incoming contract declares no method are skipped: an empty table is their correct end state
    /// (that is how raw-probe hubs are built), so a constructor that registers nothing is not a defect there.</remarks>
    static void ReportUnregisteredConstructors(TypeMetadata model, Compilation compilation,
        System.Action<Diagnostic> report)
    {
        if (model.Incoming.Length == 0)
        {
            return;
        }

        INamedTypeSymbol hubSymbol = model.Symbol;

        foreach (IMethodSymbol constructor in hubSymbol.InstanceConstructors)
        {
            if (constructor.IsImplicitlyDeclared)
            {
                continue;
            }

            foreach (Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax syntax in constructor
                         .DeclaringSyntaxReferences
                         .Select(static reference => reference.GetSyntax())
                         .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>())
            {
                // A this(...) chain reaches the constructor that registers (which is checked on its own). A base(<hub>)
                // chain does the same for a derived hub, which cannot inherit its base's constructor.
                if (syntax.Initializer is { } initializer &&
                    (initializer.ThisOrBaseKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword) ||
                     ChainsToHubConstructor(initializer, compilation)))
                {
                    continue;
                }

                if (ReachesRegistration(syntax, hubSymbol, compilation))
                {
                    continue;
                }

                report(Diagnostic.Create(DiagnosticDescriptors.MissingHandlerRegistration,
                    syntax.GetLocation(), hubSymbol.Name));
            }
        }
    }

    /// <summary>
    /// Whether a constructor initializer targets a constructor declared by a DRPC hub type — a user hub whose base chain
    /// contains <c>ClientHub&lt;,&gt;</c>/<c>ServerHub&lt;,&gt;</c> (<see cref="TryResolveHub"/> accepts it). That hub publishes the
    /// same generated table for the same closed contract arguments, so forwarding to its constructor registers this
    /// hub's inbound handlers too. Chaining straight to a framework base (<c>HubBase</c>·<c>ClientHub&lt;,&gt;</c>·
    /// <c>ServerHub&lt;,&gt;</c> themselves) registers nothing, so the body still has to do it.
    /// </summary>
    /// <remarks>The target constructor is diagnosed on its own, so a base hub that registers nothing is reported at the
    /// base hub — a forwarding chain cannot hide that. An initializer whose target does not bind counts as a hub chain:
    /// half-written code must not be reported as a registration failure.</remarks>
    static bool ChainsToHubConstructor(Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorInitializerSyntax initializer,
        Compilation compilation)
    {
        SymbolInfo info = compilation.GetSemanticModel(initializer.SyntaxTree).GetSymbolInfo(initializer);
        if (info.Symbol is null && info.CandidateSymbols.Length == 0)
        {
            return true;
        }

        // An overload-ambiguous initializer keeps its candidates; taking the first one is enough to ask "is this a hub's?".
        ISymbol? target = info.Symbol ?? info.CandidateSymbols[0];
        return target is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } containingType } &&
               TryResolveHub(containingType, out _, out _, out _);
    }

    /// <summary>
    /// Whether the constructor body (block or expression body) reaches a registration path: it calls an ordinary method
    /// declared by the hub type or by one of its base types. The call is bound by symbol, not by spelling, so
    /// <c>RegisterRpcHandlers()</c>, <c>this.RegisterRpcHandlers()</c>, <c>base.Init()</c> and a helper method that
    /// registers all count the same way. A call that cannot be bound counts as reaching one — the generated method does
    /// not exist in the input compilation, and half-written code must not be reported as a registration failure.
    /// </summary>
    /// <remarks>Registration performed by a method the constructor does not call cannot be proven statically, so only a
    /// constructor that reaches no hub method at all is reported (a call to an unrelated type is not a registration path).</remarks>
    static bool ReachesRegistration(Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax constructor,
        INamedTypeSymbol hubSymbol, Compilation compilation)
    {
        // Only the body counts here: a `: base(...)` initializer is judged separately (see ChainsToHubConstructor).
        Microsoft.CodeAnalysis.SyntaxNode? body = constructor.Body ?? (Microsoft.CodeAnalysis.SyntaxNode?)constructor.ExpressionBody;
        if (body is null)
        {
            return false;
        }

        SemanticModel semanticModel = compilation.GetSemanticModel(body.SyntaxTree);

        foreach (Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax invocation in
                 body.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
        {
            SymbolInfo info = semanticModel.GetSymbolInfo(invocation);
            if (info.Symbol is null && info.CandidateSymbols.Length == 0)
            {
                // Unresolved — cannot be proven wrong, so it counts as a registration path (false positives first).
                return true;
            }

            // An overload-ambiguous call keeps its candidates; taking the first one is enough to ask "is this the hub's?".
            ISymbol? callee = info.Symbol ?? info.CandidateSymbols[0];
            if (callee is IMethodSymbol { MethodKind: MethodKind.Ordinary } method &&
                IsDeclaredByHubOrBase(method.ContainingType, hubSymbol))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="containingType"/> is the hub type itself or one of its base types — where the
    /// generated registration method and the user's own helper methods live.</summary>
    static bool IsDeclaredByHubOrBase(INamedTypeSymbol? containingType, INamedTypeSymbol hubSymbol)
    {
        for (INamedTypeSymbol? current = hubSymbol; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, containingType))
            {
                return true;
            }
        }

        return false;
    }

    static bool Validate(DeclarationsMetadata declarations, AttributeReferences references,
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

                if (!RpcPayload.IsSupported(parameter.Type, references, out _))
                {
                    report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                        parameter.Type.ToDisplayString(), UnsupportedReason(parameter.Type)));
                    return false;
                }
            }

            if (!RpcPayload.IsSupported(signature.ReturnType, references, allowVoid: true, out _))
            {
                report(Diagnostic.Create(DiagnosticDescriptors.UnsupportedType, location, method.MethodName,
                    signature.ReturnType.ToDisplayString(), UnsupportedReason(signature.ReturnType)));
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

    static bool Implements(INamedTypeSymbol? type, string interfaceMetadataName)
        => type != null && type.AllInterfaces.Any(i => i.ToDisplayString() == interfaceMetadataName);

    /// <summary>
    /// Finds the hub base along the base-type chain. Client-side <c>ClientHub&lt;&gt;</c>
    /// (DRPC.Client.Network) is a client endpoint; server-side <c>ServerHub&lt;&gt;</c>
    /// (DRPC.Server.Network) is a server endpoint (ADR-0001).
    /// </summary>
    internal static bool TryResolveHub(INamedTypeSymbol hubSymbol, out INamedTypeSymbol? hubBase, out NetworkKind networkKind,
        out bool invalidBase)
    {
        hubBase = null;
        networkKind = NetworkKind.Client;
        invalidBase = false;

        for (INamedTypeSymbol? current = hubSymbol.BaseType;
             current != null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            if (current.TypeArguments.Length != 2 || current.OriginalDefinition.TypeParameters.Length != 2)
            {
                continue;
            }

            string ns = current.OriginalDefinition.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            string name = current.OriginalDefinition.Name;

            if (ns == "DRPC.Client.Network" && name == "ClientHub")
            {
                hubBase = current;
                networkKind = NetworkKind.Client;
                return true;
            }

            if (ns == "DRPC.Server.Network" && name == "ServerHub")
            {
                hubBase = current;
                networkKind = NetworkKind.Server;
                return true;
            }

            if (ns == "DRPC.Shared.Network" && name == "HubBase")
            {
                // It is a hub, but neither the client nor server side is declared →
                // report why generation is impossible.
                hubBase = null;
                invalidBase = true;
                return false;
            }
        }

        return false;
    }
}

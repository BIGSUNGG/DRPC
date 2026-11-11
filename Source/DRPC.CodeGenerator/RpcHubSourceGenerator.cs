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

        if (!ContractValidation.Validate(model.ServerDeclarations, references, report, fallbackLocation) ||
            !ContractValidation.Validate(model.ClientDeclarations, references, report, fallbackLocation))
        {
            // On validation failure, still emit definition declarations so the user's partial
            // implementations are not left orphaned (prevents a wall of CS0759 follow-up errors).
            // The build failure itself is covered by the already-reported diagnostic.
            return Emitter.RpcHubEmitter.EmitSkeleton(model);
        }

        // Checked only on the emit path: the skeleton carries no RegisterRpcHandlers method, so asking the
        // user to call it there would be unfollowable (and the already-reported error blocks the build anyway).
        ConstructorRegistrationCheck.ReportUnregisteredConstructors(model, compilation, report);

        return Emitter.RpcHubEmitter.Emit(model);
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

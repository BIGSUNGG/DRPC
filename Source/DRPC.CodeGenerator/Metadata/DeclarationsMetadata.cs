using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using DRPC.CodeGenerator.Reference;

namespace DRPC.CodeGenerator.Metadata;

/// <summary>A contract interface (IServerProcedureDeclarations / IClientProcedureDeclarations) and its RPC methods.</summary>
internal sealed class DeclarationsMetadata
{
    /// <summary>The contract interface symbol.</summary>
    public INamedTypeSymbol Symbol { get; }
    /// <summary>The [RemoteProcedure] methods of the contract (declared here and inherited), in closure order.</summary>
    public MethodMetadata[] Methods { get; }

    /// <summary>
    /// Collects the [RemoteProcedure] methods of the interface and of every interface it inherits.
    /// </summary>
    /// <remarks>
    /// The whole interface closure counts, mirroring the hub-side base check (<c>Implements</c> walks <c>AllInterfaces</c>):
    /// a method inherited from a base contract is part of the wire contract and must be registered, while looking at
    /// <c>GetMembers()</c> alone dropped it without a diagnostic and generated a hub the implementation could not satisfy.
    /// A method reachable through more than one path is registered once — the dedupe key is the signature plus the
    /// resolved MethodId, so two <em>different</em> declarations sharing a MethodId survive it and keep tripping
    /// DRPCGEN005, and a signature re-declared with a different explicit id survives as well instead of being dropped
    /// in favour of whichever interface the closure listed second.
    /// </remarks>
    public DeclarationsMetadata(INamedTypeSymbol declarationSymbol, AttributeReferences references)
    {
        Symbol = declarationSymbol;

        var methods = new List<MethodMetadata>();
        var signatures = new HashSet<string>(System.StringComparer.Ordinal);

        foreach (INamedTypeSymbol contract in declarationSymbol.AllInterfaces.Prepend(declarationSymbol))
        {
            foreach (IMethodSymbol method in contract
                         .GetMembers()
                         .OfType<IMethodSymbol>()
                         .Where(static m => m.MethodKind == MethodKind.Ordinary)
                         .Where(static m => !m.IsImplicitlyDeclared)
                         .Where(m => m.FindAttribute(references.RemoteProcedureAttributeType) != null))
            {
                MethodMetadata metadata = new(method, references);
                if (!signatures.Add(SignatureKey(method, metadata)))
                {
                    continue;
                }

                methods.Add(metadata);
            }
        }

        Methods = methods.ToArray();
    }

    /// <summary>
    /// Identity of a contract method: name, arity, parameter types and the resolved MethodId. Deliberately not the
    /// MethodId alone — two <em>different</em> methods sharing a MethodId is a contract error (DRPCGEN005), not a
    /// duplicate to merge away. The MethodId is part of the key for the same reason on the method side: the same
    /// signature re-declared in a derived contract with a different explicit id must survive as a second entry, so the
    /// identity checks report it instead of silently dropping whichever declaration <c>AllInterfaces</c> listed second.
    /// </summary>
    static string SignatureKey(IMethodSymbol method, MethodMetadata metadata)
        => $"{method.Name}|{method.Arity}|{string.Join(",", method.Parameters.Select(static p => p.Type.ToDisplayString(RpcPayload.Qualified)))}|{metadata.MethodId}";
}

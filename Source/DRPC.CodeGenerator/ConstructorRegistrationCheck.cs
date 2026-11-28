using System.Linq;
using Microsoft.CodeAnalysis;
using DRPC.CodeGenerator.Metadata;

namespace DRPC.CodeGenerator;

/// <summary>
/// Handler-registration check (DRPCGEN012): a hub that declares its own constructor must reach the generated
/// <c>RegisterRpcHandlers()</c> from it, otherwise the inbound method table is never published and every inbound call answers
/// retryable <c>Overloaded</c> with no build-time signal.
/// </summary>
internal static class ConstructorRegistrationCheck
{
    /// <summary>
    /// Reports DRPCGEN012 for each hub-declared constructor that neither chains with <c>: this(...)</c> nor reaches a
    /// registration path declared by the hub itself, so the generated <c>RegisterRpcHandlers()</c> never runs. Such a hub
    /// compiles but never publishes its inbound method table, so every inbound call answers retryable <c>Overloaded</c> with no
    /// build-time signal — the diagnostic turns that into a build error.
    /// </summary>
    /// <remarks>Hubs whose incoming contract declares no method are skipped: an empty table is their correct end state
    /// (that is how raw-probe hubs are built), so a constructor that registers nothing is not a defect there.
    /// <para>A derived hub gets no exemption for <c>: base(&lt;hub&gt;)</c> or for a helper declared on the base hub. The
    /// generator emits <c>{Method}_Requested</c> per hub, and registration publishes the <em>instance</em> method table,
    /// so a base hub's <c>RegisterRpcHandlers()</c> binds the base's delegates: the derived hub's own
    /// <c>{Method}_Implementation</c> would never run. The derived hub must call its own <c>RegisterRpcHandlers()</c>.</para>
    /// </remarks>
    internal static void ReportUnregisteredConstructors(TypeMetadata model, Compilation compilation,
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
                // chain does NOT count: it publishes the base hub's instance table, so the derived hub's own
                // {Method}_Requested delegates are never registered.
                if (syntax.Initializer is { } initializer &&
                    initializer.ThisOrBaseKeyword.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ThisKeyword))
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
    /// Whether the constructor body (block or expression body) reaches a registration path: it calls an ordinary method
    /// declared by the hub type <em>itself</em>. The call is bound by symbol, not by spelling, so
    /// <c>RegisterRpcHandlers()</c>, <c>this.RegisterRpcHandlers()</c> and a helper method on the hub that registers all
    /// count the same way. A call that cannot be bound counts as reaching one — the generated method does not exist in
    /// the input compilation, and half-written code must not be reported as a registration failure.
    /// </summary>
    /// <remarks>A method declared by a base hub is deliberately not a registration path: registering publishes the
    /// instance method table with the delegates of the type that ran the registration, so a base helper would bind the
    /// base hub's <c>{Method}_Requested</c> implementations and silently bypass the derived ones. Constructor
    /// initializers are not inspected here — only <c>: this(...)</c> counts as reaching registration.</remarks>
    static bool ReachesRegistration(Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax constructor,
        INamedTypeSymbol hubSymbol, Compilation compilation)
    {
        // Only the body counts here: constructor initializers are judged separately (see ReportUnregisteredConstructors).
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
                SymbolEqualityComparer.Default.Equals(method.ContainingType, hubSymbol))
            {
                return true;
            }
        }

        return false;
    }
}

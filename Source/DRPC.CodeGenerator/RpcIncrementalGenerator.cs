using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using DRPC.CodeGenerator.Metadata;
using DRPC.CodeGenerator.Reference;

namespace DRPC.CodeGenerator;

/// <summary>
/// Finds <c>partial class X : ClientHub&lt;…&gt;</c> / <c>ServerHub&lt;…&gt;</c> and generates the RPC stubs.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class RpcIncrementalGenerator : IIncrementalGenerator
{
    /// <summary>Registers the syntax providers and source outputs: hub stub generation, declaration type validation (DRPCGEN003), and generic call-site checks (DRPCGEN008).</summary>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // One AttributeReferences per compilation. It used to be built per candidate, repeating the three
        // GetTypeByMetadataName lookups behind it. It keeps no Compilation of its own, so the pipelines that need a
        // SemanticModel combine the compilation as well — the symbols it resolves belong to that same compilation.
        IncrementalValueProvider<AttributeReferences> attributeReferences =
            context.CompilationProvider
                .Select(static (compilation, _) => new AttributeReferences(compilation))
                .WithTrackingName("drpc-references");

        IncrementalValuesProvider<ClassDeclarationSyntax> candidates =
            context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax classDecl
                    && classDecl.BaseList != null
                    // Filter hub candidates by syntax only: non-partial classes must pass
                    // through too, so DRPCGEN001 can be raised for them.
                    && classDecl.BaseList.Types.Any(static b => b.Type.ToString().IndexOf("Hub", System.StringComparison.Ordinal) >= 0),
                static (ctx, _) => (ClassDeclarationSyntax)ctx.Node)
                .WithTrackingName("drpc-hub-candidates");

        // Generic stub call sites (DRPCGEN008): structurally validate unresolved {Method}Async calls.
        IncrementalValuesProvider<InvocationExpressionSyntax> stubCalls =
            context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is InvocationExpressionSyntax inv
                    && inv.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: { } methodName }
                    && methodName.EndsWith("Async", System.StringComparison.Ordinal),
                static (ctx, _) => (InvocationExpressionSyntax)ctx.Node)
                .WithTrackingName("drpc-stub-calls");

        // Contract metadata cache for the stub-call pipeline below. That callback runs once per {Method}Async call site,
        // and the call sites name the same few contract interfaces, so the per-contract metadata (one MethodMetadata per
        // [RemoteProcedure]) is memoised instead of rebuilt per call site. Owned by the pipeline — one instance per
        // compilation value, never a static field: symbols are only valid inside their own compilation and a static
        // cache would survive an edit and a domain reload.
        IncrementalValueProvider<GenericCallSiteCheck.ContractMetadataCache> contractMetadata =
            context.CompilationProvider
                .Select(static (_, _) => new GenericCallSiteCheck.ContractMetadataCache())
                .WithTrackingName("drpc-contract-metadata");

        // Declaration type validation (DRPCGEN003): [RemoteProcedure] methods get
        // parameter/return type validation in their declaring assembly regardless of any hub —
        // the diagnostic appears right at the method declaration. Every attributed method is a candidate;
        // the attribute check below is semantic (a syntax name filter would drop diagnostics for aliased attributes).
        IncrementalValuesProvider<MethodDeclarationSyntax> rpcDeclarations =
            context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 },
                static (ctx, _) => (MethodDeclarationSyntax)ctx.Node)
                .WithTrackingName("drpc-declaration-candidates");

        context.RegisterSourceOutput(rpcDeclarations.Combine(attributeReferences).Combine(context.CompilationProvider), static (spc, pair) =>
        {
            var (declaration, compilation) = pair;
            var (syntax, references) = declaration;

            // Checked before any semantic work: a project without a DRPC.Attribute reference is not a target.
            if (references.RemoteProcedureAttributeType == null)
            {
                return;
            }

            SemanticModel semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
            if (semanticModel.GetDeclaredSymbol(syntax) is not IMethodSymbol method ||
                !method.HasAttribute(references.RemoteProcedureAttributeType))
            {
                return; // Method without [RemoteProcedure] — not a target.
            }

            RpcHubSourceGenerator.CheckPayloadTypes(new MethodMetadata(method, references), references,
                spc.ReportDiagnostic, syntax.Identifier.GetLocation());
        });

        context.RegisterSourceOutput(stubCalls.Combine(attributeReferences).Combine(contractMetadata).Combine(context.CompilationProvider), static (spc, pair) =>
        {
            var (call, compilation) = pair;
            var (callWithCache, cache) = call;
            var (invocation, references) = callWithCache;

            // Checked before GetSemanticModel: a project without DRPC.Attribute must not build a semantic model
            // per call site — this used to be the most expensive no-op path in unrelated builds.
            if (references.RemoteProcedureAttributeType == null)
            {
                return; // Project without a DRPC.Attribute reference — not a target.
            }

            SemanticModel semanticModel = compilation.GetSemanticModel(invocation.SyntaxTree);
            Diagnostic? diagnostic = GenericCallSiteCheck.Check(invocation, semanticModel, references, cache);
            if (diagnostic != null)
            {
                spc.ReportDiagnostic(diagnostic);
            }
        });

        context.RegisterSourceOutput(candidates.Combine(attributeReferences).Combine(context.CompilationProvider), static (spc, pair) =>
        {
            var (candidate, compilation) = pair;
            var (syntax, references) = candidate;

            if (references.RemoteProcedureAttributeType == null)
            {
                return; // Project without a DRPC.Attribute reference — not a target.
            }

            SemanticModel semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
            if (semanticModel.GetDeclaredSymbol(syntax) is not INamedTypeSymbol hubSymbol)
            {
                return;
            }

            string? source = RpcHubSourceGenerator.Generate(hubSymbol, references, compilation,
                diagnostic => spc.ReportDiagnostic(diagnostic),
                syntax.Identifier.GetLocation());

            if (source != null)
            {
                spc.AddSource(HintName(hubSymbol), SourceText.From(source, Encoding.UTF8));
            }
        });
    }

    /// <summary>
    /// Deterministic, unique hint name for a top-level hub: namespace + simple name (+ arity when the hub is generic).
    /// A bare simple name collides when one assembly holds two hubs of the same name (e.g. <c>Client.GameHub</c> and
    /// <c>Server.GameHub</c>) and the collision surfaces only as CS8785. The global namespace is spelled
    /// <c>global</c> so it stays distinct from a user namespace of the same name. Nested hubs never reach here —
    /// the generator rejects them with DRPCGEN014 because a namespace-scope partial cannot extend a nested type.
    /// </summary>
    static string HintName(INamedTypeSymbol hubSymbol)
    {
        string ns = hubSymbol.ContainingNamespace is { IsGlobalNamespace: false } containing
            ? containing.ToDisplayString()
            : "global";
        string arity = hubSymbol.Arity == 0 ? string.Empty : $".arity{hubSymbol.Arity}";

        return $"{ns}.{hubSymbol.Name}{arity}.g.cs";
    }
}

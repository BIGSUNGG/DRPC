using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace DRPC.CodeGenerator.Tests;

/// <summary>
/// Pins the incremental shape of the generator pipeline: the candidate stages (syntax filter, attribute match) are
/// scoped to their own declarations, so one line changed in an unrelated file reuses them instead of re-walking the
/// whole candidate set. The stages below the split read symbols and semantic models, so they re-run whenever the
/// compilation changes — that is inherent, and this test does not claim otherwise.
/// </summary>
public class IncrementalPipelineCachingTests
{
    const string Hub = """
        using DRPC;
        using DRPC.Client.Network;
        using DRPC.Shared.Interface;
        using System.Threading.Tasks;

        public interface ITestServerProcedures : IServerProcedureDeclarations
        {
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int a, int b);
        }

        public interface ITestClientProcedures : IClientProcedureDeclarations { }

        public partial class TestClientHub : ClientHub<ITestServerProcedures, ITestClientProcedures>
        {
            private partial Task<int> Add_Implementation(int a, int b) => Task.FromResult(a + b);

            public static Task<int> Call(TestClientHub hub) => hub.AddAsync(1, 2);
        }
        """;

    const string UnrelatedBefore = "public class Unrelated { public int Value = 1; }";
    const string UnrelatedAfter = "public class Unrelated { public int Value = 2; }";

    [Fact]
    public void Candidate_stages_are_reused_after_an_unrelated_edit()
    {
        SyntaxTree hubTree = Parse("Hub.cs", Hub);
        SyntaxTree unrelatedTree = Parse("Unrelated.cs", UnrelatedBefore);
        var compilation = CSharpCompilation.Create(
            "DrpcGenIncrementalTests",
            new[] { hubTree, unrelatedTree },
            GeneratorHarness.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new[] { new RpcIncrementalGenerator().AsSourceGenerator() },
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None,
                trackIncrementalGeneratorSteps: true));

        // First pass populates every stage (all outputs are New).
        driver = driver.RunGenerators(compilation);

        // Second pass: the hub file keeps its tree instance, only the unrelated file is re-parsed with one value changed.
        CSharpCompilation edited = compilation.ReplaceSyntaxTree(unrelatedTree, Parse("Unrelated.cs", UnrelatedAfter));
        driver = driver.RunGenerators(edited);

        GeneratorRunResult result = Assert.Single(driver.GetRunResult().Results);

        // Not a vacuous run: the hub and its [RemoteProcedure] declaration were still seen by the pipeline.
        Assert.NotEmpty(result.GeneratedSources);
        Assert.Contains("drpc-hub-symbols", result.TrackedSteps.Keys);

        AssertCandidateStageReused(result, "drpc-hub-candidates");
        AssertCandidateStageReused(result, "drpc-declaration-candidates");
        AssertCandidateStageReused(result, "drpc-stub-calls");
    }

    static SyntaxTree Parse(string path, string text)
        => CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Latest), path);

    /// <summary>
    /// Asserts that a candidate stage was not recomputed: every output was either reused untouched
    /// (<see cref="IncrementalStepRunReason.Cached"/>) or recomputed into the same declaration
    /// (<see cref="IncrementalStepRunReason.Unchanged"/>). A re-run that produces a different value ("Modified") or a new
    /// candidate ("New") fails here, because both mean the stage depends on something outside its own declarations.
    /// </summary>
    /// <param name="result">The second-pass run result (the one tracked after the unrelated edit).</param>
    /// <param name="trackingName">Tracking name registered with <c>WithTrackingName</c> on the candidate provider.</param>
    static void AssertCandidateStageReused(GeneratorRunResult result, string trackingName)
    {
        Assert.True(result.TrackedSteps.TryGetValue(trackingName, out ImmutableArray<IncrementalGeneratorRunStep> steps),
            $"no tracked generator step is named '{trackingName}'");
        Assert.NotEmpty(steps);

        foreach (IncrementalGeneratorRunStep step in steps)
        {
            Assert.NotEmpty(step.Outputs);

            foreach (var (_, reason) in step.Outputs)
            {
                Assert.True(reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged,
                    $"candidate stage '{trackingName}' was recomputed after an unrelated edit: {reason}");
            }
        }
    }
}

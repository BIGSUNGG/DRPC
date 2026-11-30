using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Xunit;

namespace DRPC.CodeGenerator.Tests;

/// <summary>
/// Generator diagnostics (DRPCGEN001–014, excluding 004) and the shape of the generated output.
/// Behavior pinned against the legacy version: Outgoing generates only <c>{Method}Async</c> (no sync [Obsolete] stubs).
/// </summary>
public class RpcHubGeneratorTests
{
    const string AddContract = "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 3)] int Add(int value1, int value2);";

    /// <summary>
    /// FNV-1a 32-bit, identical to the generator. The test pins the wire contract that implicit MethodIds
    /// are not process-random (string.GetHashCode).
    /// </summary>
    static int NameHash(string text)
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

    [Fact]
    public void Outgoing_generates_async_only_stub()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(AddContract));

        Assert.Contains("public async global::System.Threading.Tasks.Task<global::System.Int32> AddAsync(global::System.Int32 value1, global::System.Int32 value2, global::System.Threading.CancellationToken cancellationToken = default)", result.GeneratedSource);
        Assert.Contains("RequestRPC(3, __payload, global::DRPC.RpcDeliveryMode.ReliableOrdered, cancellationToken)", result.GeneratedSource);
        Assert.DoesNotContain("[global::System.Obsolete", result.GeneratedSource);
        Assert.DoesNotContain("public int Add(", result.GeneratedSource);
        Assert.Empty(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void Omitted_mode_defaults_to_reliable_ordered()
    {
        // Bare [RemoteProcedure] = default ReliableOrdered. The MethodId is assigned automatically as a name hash.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub("[RemoteProcedure] int A();"));

        Assert.Contains($"RequestRPC({NameHash("global::ITestServerProcedures.A()")}, __payload, global::DRPC.RpcDeliveryMode.ReliableOrdered, cancellationToken)", result.GeneratedSource);
    }

    [Fact]
    public void Per_method_delivery_override_is_emitted()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.Unreliable, 4)] void Ping(int seq);"));

        Assert.Contains("RequestRPC(4, __payload, global::DRPC.RpcDeliveryMode.Unreliable, cancellationToken)", result.GeneratedSource);
    }

    [Fact]
    public void OneWay_uses_send_rpc_and_skips_response_read()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableUnordered, 5, OneWay = true)] void Note(string text);"));

        Assert.Contains("await SendRPC(5, __payload, global::DRPC.RpcDeliveryMode.ReliableUnordered)", result.GeneratedSource);
        Assert.DoesNotContain("OneWayMethodIds", result.GeneratedSource);
    }

    [Fact]
    public void Roundtrip_stubs_accept_cancellation_token_but_oneway_does_not()
    {
        var roundtrip = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Q();"));

        // Zero-result roundtrip stubs take the cancellation token without a leading comma.
        Assert.Contains("QAsync(global::System.Threading.CancellationToken cancellationToken = default)", roundtrip.GeneratedSource);

        var oneWay = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8, OneWay = true)] void N();"));

        Assert.DoesNotContain("NAsync(global::System.Threading.CancellationToken", oneWay.GeneratedSource);
        Assert.Contains("await SendRPC(8, __payload", oneWay.GeneratedSource);
    }

    [Fact]
    public void Void_without_oneway_still_waits_for_empty_response()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 6)] void Do();"));

        Assert.Contains("await RequestRPC(6, __payload", result.GeneratedSource);
    }

    [Fact]
    public void Incoming_generates_dispatch_and_partial_implementation_hook()
    {
        string source = GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Compute(int value);",
            hubBody: "private partial Task<int> Compute_Implementation(int value) => Task.FromResult(value);");

        var result = GeneratorHarness.Run(source);

        Assert.Contains("private async global::System.Threading.Tasks.Task<byte[]> Compute_Requested(byte[] __parameterData)", result.GeneratedSource);
        Assert.Contains("private partial global::System.Threading.Tasks.Task<global::System.Int32> Compute_Implementation(global::System.Int32 value);", result.GeneratedSource);
        Assert.Contains("__actions.Add(1, Compute_Requested);", result.GeneratedSource);
        Assert.Contains("__modes[1] = global::DRPC.RpcDeliveryMode.ReliableOrdered;", result.GeneratedSource);
    }

    [Fact]
    public void Server_endpoint_generates_listen_async_and_client_endpoint_connect_async()
    {
        var server = GeneratorHarness.Run(GeneratorHarness.ServerHub(AddContract));
        var client = GeneratorHarness.Run(GeneratorHarness.ClientHub(AddContract));

        Assert.Contains("ListenAsync(int port, string? connectionKey, global::System.Func<TestServerHub, global::System.Threading.Tasks.Task> onConnected", server.GeneratedSource);
        Assert.Contains("global::DRPC.Server.Network.RpcHost.ListenAsync", server.GeneratedSource);
        Assert.Contains("ConnectAsync(string host, int port, string? connectionKey", client.GeneratedSource);
        Assert.Contains("global::DRPC.Client.Network.RpcClient.ConnectAsync", client.GeneratedSource);
    }

    [Fact]
    public void Endpoint_generates_options_overload_routing_to_with_options_helpers()
    {
        var server = GeneratorHarness.Run(GeneratorHarness.ServerHub(AddContract));
        var client = GeneratorHarness.Run(GeneratorHarness.ClientHub(AddContract));

        Assert.Contains("ListenAsync(int port, global::DRPC.Shared.Network.RpcEndpointOptions options, global::System.Func<TestServerHub, global::System.Threading.Tasks.Task> onConnected", server.GeneratedSource);
        Assert.Contains("global::DRPC.Server.Network.RpcHost.ListenWithOptionsAsync(port, options,", server.GeneratedSource);
        Assert.Contains("ConnectAsync(string host, int port, global::DRPC.Shared.Network.RpcEndpointOptions options", client.GeneratedSource);
        Assert.Contains("global::DRPC.Client.Network.RpcClient.ConnectWithOptionsAsync(host, port, options,", client.GeneratedSource);
    }

    [Fact]
    public void Client_and_server_hubs_of_one_contract_publish_the_same_peer_contract_descriptor()
    {
        const string ServerContract = "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);";
        const string ClientContract = "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2)] void Notify();";

        string serverDescriptor = ContractDescriptorOf(GeneratorHarness.Run(GeneratorHarness.ServerHub(ServerContract, ClientContract)));
        string clientDescriptor = ContractDescriptorOf(GeneratorHarness.Run(GeneratorHarness.ClientHub(ServerContract, ClientContract)));

        // Each hub implements only half of the contract, so hashing only its own inbound table would make every pair
        // disagree. The union is what both ends must see.
        Assert.Equal(serverDescriptor, clientDescriptor);
        Assert.Contains("ITestServerProcedures:1=", serverDescriptor);
        Assert.Contains("ITestClientProcedures:2=", serverDescriptor);
        Assert.Contains(";", serverDescriptor);
    }

    [Fact]
    public void CallContext_opt_in_adds_the_context_parameter_and_publishes_the_flag()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1, CallContext = true)] int Watch(int delayMs);",
            hubBody: "private partial Task<int> Watch_Implementation(int delayMs, global::DRPC.Shared.Network.RpcCallContext rpcCallContext) => Task.FromResult(delayMs);"));

        Assert.Contains("private partial global::System.Threading.Tasks.Task<global::System.Int32> Watch_Implementation(global::System.Int32 delayMs, global::DRPC.Shared.Network.RpcCallContext rpcCallContext);", result.GeneratedSource);
        Assert.Contains("await Watch_Implementation(delayMs, CurrentCallContext).ConfigureAwait(false);", result.GeneratedSource);
        Assert.Contains("PublishMethodTable(__actions, __modes, __names, true);", result.GeneratedSource);
    }

    [Fact]
    public void CallContext_is_absent_unless_the_contract_opts_in()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: "private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);"));

        // The hot path must stay allocation- and ambient-free for the hubs that never asked for a context.
        Assert.DoesNotContain("RpcCallContext", result.GeneratedSource);
        Assert.DoesNotContain("CurrentCallContext", result.GeneratedSource);
        Assert.Contains("PublishMethodTable(__actions, __modes, __names, false);", result.GeneratedSource);
    }

    static string ContractDescriptorOf(GeneratorHarness.GeneratorResult result)
    {
        const string Call = "PublishContract(\"";
        int start = result.GeneratedSource.IndexOf(Call, StringComparison.Ordinal);
        Assert.True(start >= 0, "the hub did not publish a contract descriptor");
        start += Call.Length;
        int end = result.GeneratedSource.IndexOf('"', start);
        Assert.True(end > start);
        return result.GeneratedSource[start..end];
    }

    [Fact]
    public void Registration_is_seeded_only_from_incoming_contract()
    {
        // Server hub: Incoming = server contract. Client contracts are outgoing, so they are not registered.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int In();",
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Out();"));

        Assert.Contains("__actions.Add(1, In_Requested);", result.GeneratedSource);
        Assert.DoesNotContain("Out_Requested", result.GeneratedSource);
        Assert.Contains("Task<global::System.Int32> OutAsync(global::System.Threading.CancellationToken cancellationToken = default)", result.GeneratedSource);
    }

    /// <summary>The session-factory parameter every hand-written hub constructor needs (fully qualified — the harness source has no DRPC usings).</summary>
    const string HubCtorSignature =
        "public TestServerHub(global::System.Func<global::DRPC.Shared.Network.HubBase, global::Communication.Shared.Sessions.ISession> sessionFactory)";

    [Fact]
    public void Generated_constructor_registers_handlers_through_RegisterRpcHandlers()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: "private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);"));

        // Registration moved out of the constructor body into one published table (no per-entry dictionary writes).
        Assert.Contains("RegisterRpcHandlers();", result.GeneratedSource);
        Assert.Contains("protected void RegisterRpcHandlers()", result.GeneratedSource);
        Assert.Contains("PublishMethodTable(__actions, __modes, __names, false);", result.GeneratedSource);
        Assert.DoesNotContain("MethodCallActions.Add(", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void User_constructor_calling_RegisterRpcHandlers_has_no_DRPCGEN012()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                    RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void User_constructor_without_registration_reports_DRPCGEN012_error()
    {
        string source = GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """);

        var result = GeneratorHarness.Run(source);
        Diagnostic registration = Assert.Single(result.WithId("DRPCGEN012"));

        // Reported on the offending constructor — the hub would compile and then answer every inbound call with Overloaded.
        Assert.Equal(DiagnosticSeverity.Error, registration.Severity);
        // The message names the actual symptom (retryable Overloaded), not the empty-table UnknownMethod it used to claim.
        Assert.Contains("retryable Overloaded", registration.GetMessage());
        int ctorLine = Array.FindIndex(source.Split('\n'), static line => line.Contains(HubCtorSignature));
        Assert.Equal(ctorLine, registration.Location.GetLineSpan().StartLinePosition.Line);

        // The source is still generated, so adding the call fixes the build immediately (the method exists).
        Assert.Contains("protected void RegisterRpcHandlers()", result.GeneratedSource);
    }

    [Fact]
    public void User_constructor_chaining_with_this_has_no_DRPCGEN012()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                public TestServerHub()
                    : this(static hub => throw new global::System.NotSupportedException())
                {
                }

                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                    RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        // The chain reaches the registering constructor, so no diagnostic — and the hub still compiles.
        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void User_constructor_this_qualified_registration_has_no_DRPCGEN012()
    {
        // A `this.`-qualified call is a registration path — the check binds the call symbol, not its spelling.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                    this.RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void User_constructor_registering_through_helper_method_has_no_DRPCGEN012()
    {
        // Indirect registration through a hub method the constructor calls is still a registration path.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                    Init();
                }

                void Init() => RegisterRpcHandlers();

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void User_constructor_calling_registration_through_base_hub_reports_DRPCGEN012()
    {
        // A `base.`-qualified call into a helper declared on a base hub does not register the derived hub: the helper
        // runs the base hub's generated RegisterRpcHandlers(), which publishes the base hub's {Method}_Requested
        // delegates. The derived hub's own implementation would never run, so the derived constructor is flagged.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Server.Network;
            using DRPC.Shared.Interface;
            using DRPC.Shared.Network;
            using Communication.Shared.Sessions;
            using MessageProtocol;
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);
            }

            public interface ITestClientProcedures : IClientProcedureDeclarations
            {
            }

            public partial class TestBaseHub : ServerHub<ITestServerProcedures, ITestClientProcedures>
            {
                public TestBaseHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                    Init();
                }

                protected void Init() => RegisterRpcHandlers();

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }

            public partial class TestDerivedHub : TestBaseHub
            {
                public TestDerivedHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                    base.Init();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }
            """);

        Diagnostic registration = Assert.Single(result.WithId("DRPCGEN012"));
        // Anchored at the derived constructor — the one that forwards to the base helper.
        Assert.Contains("base.Init();",
            registration.Location.SourceTree!.GetText().ToString(registration.Location.SourceSpan));
    }

    [Fact]
    public void Derived_hub_constructor_forwarding_to_base_hub_reports_DRPCGEN012()
    {
        // The generator emits {Method}_Requested per hub, so a base hub's registration table holds the base hub's
        // delegates. `: base(sessionFactory)` with an empty body therefore leaves the derived hub's implementations
        // unregistered — historically silent (no diagnostic, no runtime warning), so it is now an error.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Server.Network;
            using DRPC.Shared.Interface;
            using DRPC.Shared.Network;
            using Communication.Shared.Sessions;
            using MessageProtocol;
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);
            }

            public interface ITestClientProcedures : IClientProcedureDeclarations
            {
            }

            public partial class TestBaseHub : ServerHub<ITestServerProcedures, ITestClientProcedures>
            {
                public TestBaseHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                    RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }

            public partial class TestDerivedHub : TestBaseHub
            {
                public TestDerivedHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }
            """);

        Diagnostic registration = Assert.Single(result.WithId("DRPCGEN012"));
        Assert.Equal(DiagnosticSeverity.Error, registration.Severity);
        Assert.Contains("RegisterRpcHandlers", registration.GetMessage());
    }

    [Fact]
    public void Derived_hub_calling_its_own_RegisterRpcHandlers_has_no_DRPCGEN012_and_publishes_its_own_table()
    {
        // The supported shape for a derived hub: call its own RegisterRpcHandlers() so the published table holds the
        // derived hub's delegates. Both hubs emit the method, so the derived one's presence is pinned positionally
        // (after its own partial class header).
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Server.Network;
            using DRPC.Shared.Interface;
            using DRPC.Shared.Network;
            using Communication.Shared.Sessions;
            using MessageProtocol;
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);
            }

            public interface ITestClientProcedures : IClientProcedureDeclarations
            {
            }

            public partial class TestBaseHub : ServerHub<ITestServerProcedures, ITestClientProcedures>
            {
                public TestBaseHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                    RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }

            public partial class TestDerivedHub : TestBaseHub
            {
                public TestDerivedHub(Func<HubBase, ISession> sessionFactory)
                    : base(sessionFactory)
                {
                    RegisterRpcHandlers();
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
            }
            """);

        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));

        const string derivedHeader = "public partial class TestDerivedHub";
        int derivedAt = result.GeneratedSource.IndexOf(derivedHeader, StringComparison.Ordinal);
        Assert.True(derivedAt >= 0);
        string derivedSource = result.GeneratedSource.Substring(derivedAt);
        Assert.Contains("protected void RegisterRpcHandlers()", derivedSource);
        Assert.Contains("PublishMethodTable(__actions, __modes, __names, false);", derivedSource);
        Assert.Contains("__actions.Add(1, Add_Requested);", derivedSource);
        // One registration method per hub — the derived hub is not relying on the base's.
        Assert.Equal(2, result.GeneratedSource.Split("protected void RegisterRpcHandlers()").Length - 1);
    }

    [Fact]
    public void User_constructor_chaining_to_framework_base_still_reports_DRPCGEN012()
    {
        // The base-chain exemption stops at user hubs: chaining straight to the framework base (ServerHub<,>) publishes
        // no table, so the empty constructor is still flagged — the false-positive fix did not defuse the diagnostic.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        Diagnostic registration = Assert.Single(result.WithId("DRPCGEN012"));
        Assert.Equal(DiagnosticSeverity.Error, registration.Severity);
    }

    [Fact]
    public void User_constructor_calling_only_foreign_methods_reports_DRPCGEN012()
    {
        // The rule is not "any call passes": a call to an unrelated type registers nothing.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Add(int value);",
            hubBody: $$"""
                {{HubCtorSignature}}
                    : base(sessionFactory)
                {
                    global::System.Console.WriteLine("ready");
                }

                private partial Task<int> Add_Implementation(int value) => Task.FromResult(value);
                """));

        Assert.Single(result.WithId("DRPCGEN012"));
    }

    [Fact]
    public void Hub_with_no_incoming_methods_needs_no_registration_call()
    {
        // Empty incoming contract: the inbound table is correctly empty, so a constructor that registers nothing is
        // not a defect (the E2E RogueClientHub shape). Requiring the call there would be a false build error.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            serverContractBody: "",
            hubBody: """
                public TestClientHub(global::System.Func<global::DRPC.Shared.Network.HubBase, global::Communication.Shared.Sessions.ISession> sessionFactory)
                    : base(sessionFactory)
                {
                }
                """));

        Assert.DoesNotContain("DRPCGEN012", result.Diagnostics.Select(static d => d.Id));

        // The method is still emitted (a hand-written hub may call it) and still publishes through one step.
        Assert.Contains("protected void RegisterRpcHandlers()", result.GeneratedSource);
        Assert.Contains("PublishMethodTable(__actions, __modes, __names, false);", result.GeneratedSource);
    }

    [Fact]
    public void Primitive_payload_is_flat_concatenation()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 9)] int Mix(int a, string label, float ratio);"));

        Assert.Contains("__buf.WriteInt32(a);", result.GeneratedSource);
        Assert.Contains("__buf.WriteString(label);", result.GeneratedSource);
        Assert.Contains("__buf.WriteSingle(ratio);", result.GeneratedSource);
        Assert.Contains("a = __rd.ReadInt32();", result.GeneratedSource);
    }

    [Fact]
    public void NonId_message_argument_uses_typed_serializer()
    {
        string source = GeneratorHarness.ClientHub(
                "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)] void Send(Player player);")
            + """
              [MessageProtocol.Message(MessageProtocol.MessageKind.NonId)]
              public partial class Player
              {
                  public int Id { get; set; }
              }
              """;

        var result = GeneratorHarness.Run(source);

        Assert.Contains("MessageSerializer.Serialize(player, ref __buf);", result.GeneratedSource);
        Assert.Contains("MessageSerializer.Deserialize<global::Player>(ref __rd)", result.GeneratedSource);
    }

    [Fact]
    public void Named_kind_argument_Message_attribute_is_recognized()
    {
        // 3.0.0 [Message] new-syntax coverage: a NonId declaration that passes kind as a named argument (kind:)
        // must be recognized the same way as positional arguments — NonId style (type-fixed serialization).
        string source = GeneratorHarness.ClientHub(
                "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)] void Send(Player player);")
            + """
              [MessageProtocol.Message(kind: MessageProtocol.MessageKind.NonId)]
              public partial class Player
              {
                  public int Id { get; set; }
              }
              """;

        var result = GeneratorHarness.Run(source);

        Assert.Contains("MessageSerializer.Serialize(player, ref __buf);", result.GeneratedSource);
        Assert.Contains("MessageSerializer.Deserialize<global::Player>(ref __rd)", result.GeneratedSource);
    }

    [Fact]
    public void Group_root_argument_keeps_polymorphic_object_dispatch()
    {
        string source = GeneratorHarness.ClientHub(
                "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)] void Send(ChatLine line);")
            + """
              [MessageProtocol.Message(MessageProtocol.MessageKind.Parent, 30)]
              public partial class ChatLine
              {
                  public string Text { get; set; } = string.Empty;
              }

              [MessageProtocol.Message(MessageProtocol.MessageKind.Child, 1)]
              public partial class ShoutChatLine : ChatLine
              {
              }
              """;

        var result = GeneratorHarness.Run(source);

        Assert.Contains("MessageSerializer.SerializeToWriter(line, ref __buf);", result.GeneratedSource);
        Assert.Contains("(global::ChatLine)global::MessageProtocol.Serialize.MessageSerializer.DeserializeFromReader(ref __rd)", result.GeneratedSource);
    }

    [Fact]
    public void Collection_payload_emits_length_prefix_and_loop()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Sum(List<int> values, byte[] blob);"));

        Assert.Contains("__buf.WriteInt32(values.Count);", result.GeneratedSource);
        Assert.Contains("for (int __i1 = 0; __i1 < values.Count; __i1++)", result.GeneratedSource);
        Assert.Contains("__buf.WriteInt32(blob.Length);", result.GeneratedSource);
        Assert.Contains("__buf.WriteBytes(blob);", result.GeneratedSource);
        Assert.Contains("values = new global::System.Collections.Generic.List<global::System.Int32>(__length1);", result.GeneratedSource);
    }

    [Fact]
    public void Collection_read_guards_length_prefix_before_allocating()
    {
        // A hostile peer can send only a 4-byte length prefix, so the read side must validate the
        // count against the remaining payload before it allocates the container. `int` elements are a
        // value type, so the negative check and the remaining-byte bound (4 bytes per element) apply —
        // and no absolute count cap is emitted for them.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Sum(List<int> values, int[] numbers);"));

        string listNegativeGuard = "if (__length1 < 0)";
        string arrayNegativeGuard = "if (__length2 < 0)";
        string listByteGuard = "if ((long)__length1 * 4 > __rd.Remaining)";
        string arrayByteGuard = "if ((long)__length2 * 4 > __rd.Remaining)";
        Assert.Contains(listNegativeGuard, result.GeneratedSource);
        Assert.Contains(arrayNegativeGuard, result.GeneratedSource);
        Assert.Contains(listByteGuard, result.GeneratedSource);
        Assert.Contains(arrayByteGuard, result.GeneratedSource);
        Assert.Contains("throw new global::System.IO.InvalidDataException(\"Collection length prefix (\" + __length1 + \") is negative.\");", result.GeneratedSource);
        Assert.Contains("throw new global::System.IO.InvalidDataException(\"Collection length prefix (\" + __length2 + \") is negative.\");", result.GeneratedSource);
        Assert.Contains("throw new global::System.IO.InvalidDataException(\"Collection length prefix (\" + __length1 + \") exceeds the remaining payload (\" + __rd.Remaining + \").\");", result.GeneratedSource);
        Assert.Contains("throw new global::System.IO.InvalidDataException(\"Collection length prefix (\" + __length2 + \") exceeds the remaining payload (\" + __rd.Remaining + \").\");", result.GeneratedSource);

        // Value elements must not be capped by an absolute count: a legal maximum frame may carry more than 2^20 of them.
        Assert.DoesNotContain("1048576", result.GeneratedSource);

        string listAllocation = "values = new global::System.Collections.Generic.List<global::System.Int32>(__length1);";
        string arrayAllocation = "numbers = new global::System.Int32[__length2];";
        Assert.Contains(listAllocation, result.GeneratedSource);
        Assert.Contains(arrayAllocation, result.GeneratedSource);
        Assert.True(result.GeneratedSource.IndexOf(listNegativeGuard, StringComparison.Ordinal) < result.GeneratedSource.IndexOf(listByteGuard, StringComparison.Ordinal));
        Assert.True(result.GeneratedSource.IndexOf(listByteGuard, StringComparison.Ordinal) < result.GeneratedSource.IndexOf(listAllocation, StringComparison.Ordinal));
        Assert.True(result.GeneratedSource.IndexOf(arrayNegativeGuard, StringComparison.Ordinal) < result.GeneratedSource.IndexOf(arrayByteGuard, StringComparison.Ordinal));
        Assert.True(result.GeneratedSource.IndexOf(arrayByteGuard, StringComparison.Ordinal) < result.GeneratedSource.IndexOf(arrayAllocation, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("bool", 1, false)]
    [InlineData("byte", 1, false)]
    [InlineData("char", 2, false)]
    [InlineData("short", 2, false)]
    [InlineData("int", 4, false)]
    [InlineData("long", 8, false)]
    [InlineData("decimal", 16, false)]
    [InlineData("string", 4, true)]
    [InlineData("int?", 1, true)]
    [InlineData("TestColor", 4, false)]
    [InlineData("List<int>", 4, true)]
    [InlineData("EmptyPing", 1, true)]
    public void Collection_read_bounds_each_element_type_by_its_minimum_wire_size(string elementType, int minimumBytes,
        bool countCapped)
    {
        // The byte bound is only sound if the per-element minimum is right, so the emitted multiplier is pinned
        // per element shape. Enums bound by their underlying integer, Nullable<T> by its presence flag, and a
        // container by its own length prefix. A message element is at least 1 byte: DRPC delegates message
        // serialization to the MessageProtocol generated serializer, which always writes the header byte first
        // (NonId = 0x10, ID kinds = the id), so a member-less NonId message still occupies one byte per element.
        string source = GeneratorHarness.ClientHub(
                $"[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Count(List<{elementType}> values);")
            + """
              public enum TestColor
              {
                  Red,
              }

              [MessageProtocol.Message(MessageProtocol.MessageKind.NonId)]
              public partial class EmptyPing
              {
              }
              """;

        var result = GeneratorHarness.Run(source);

        string negativeGuard = "if (__length1 < 0)";
        string byteGuard = $"if ((long)__length1 * {minimumBytes} > __rd.Remaining)";
        string countCap = "if (__length1 > 1048576)";
        string allocation = "(__length1);";

        Assert.Contains(negativeGuard, result.GeneratedSource);
        Assert.Contains(byteGuard, result.GeneratedSource);
        Assert.Contains(allocation, result.GeneratedSource);

        int negativeAt = result.GeneratedSource.IndexOf(negativeGuard, StringComparison.Ordinal);
        int bytesAt = result.GeneratedSource.IndexOf(byteGuard, StringComparison.Ordinal);
        Assert.True(negativeAt < bytesAt);
        Assert.True(bytesAt < result.GeneratedSource.IndexOf(allocation, StringComparison.Ordinal));

        // A count cap is only justified where heap cost per element is decoupled from payload bytes: reference
        // elements (8-byte reference plus an object header) and Nullable<T>, whose null instance costs the 1-byte
        // presence flag on the wire while the container still allocates a full struct slot for it. Other value
        // elements must stay uncapped: a legal maximum frame can carry more than 2^20 of them (e.g. a List<bool> of
        // ~1 MB), and rejecting those would be a contract regression.
        if (countCapped)
        {
            Assert.Contains(countCap, result.GeneratedSource);
            int capAt = result.GeneratedSource.IndexOf(countCap, StringComparison.Ordinal);
            Assert.True(negativeAt < capAt);
            Assert.True(capAt < bytesAt);
        }
        else
        {
            Assert.DoesNotContain("1048576", result.GeneratedSource);
        }
    }

    [Fact]
    public void Nullable_element_collection_caps_the_count_before_the_byte_bound()
    {
        // A null Nullable<T> element occupies one wire byte (the presence flag) but a full struct slot on the heap
        // (20 bytes for decimal?). A 4 MB frame of 0x00 bytes therefore passes the byte bound with a count of 4M and
        // would force a 4,194,304 × 20 bytes = 80 MB backing-store allocation, so the absolute count cap must be
        // emitted — and must run before the byte bound that cannot bound it.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Count(List<decimal?> values, decimal?[] numbers);"));

        // __length1 = the List<decimal?> prefix, __length2 = the decimal?[] prefix. A `* 1` byte bound proves the
        // element is bounded by its presence flag alone, which is exactly why the count cap is needed.
        foreach (int depth in new[] { 1, 2 })
        {
            string negativeGuard = $"if (__length{depth} < 0)";
            string countCap = $"if (__length{depth} > 1048576)";
            string byteGuard = $"if ((long)__length{depth} * 1 > __rd.Remaining)";

            int negativeAt = result.GeneratedSource.IndexOf(negativeGuard, StringComparison.Ordinal);
            int capAt = result.GeneratedSource.IndexOf(countCap, StringComparison.Ordinal);
            int bytesAt = result.GeneratedSource.IndexOf(byteGuard, StringComparison.Ordinal);

            Assert.True(negativeAt >= 0);
            Assert.True(capAt >= 0, $"count cap missing for __length{depth}");
            Assert.True(bytesAt >= 0);
            Assert.True(negativeAt < capAt);
            Assert.True(capAt < bytesAt, $"the count cap must precede the byte bound for __length{depth}");
        }

        Assert.Contains(
            "exceeds the element count limit (1048576).",
            result.GeneratedSource);
    }

    [Fact]
    public void Nullable_payload_emits_presence_flag()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Opt(int? maybe);"));

        Assert.Contains("__buf.WriteBoolean(maybe.HasValue);", result.GeneratedSource);
        Assert.Contains("if (maybe is { } __value1)", result.GeneratedSource);
        Assert.Contains("if (__rd.ReadBoolean())", result.GeneratedSource);
    }

    [Fact]
    public void String_read_normalizes_peer_null_unless_the_contract_is_nullable()
    {
        // RPC-SEC-001: MessageProtocol reads the -1 length prefix as null, so a peer can hand null to a parameter the
        // contract declares non-nullable — the implementation then NREs and the caller sees Unhandled. Only an
        // explicitly nullable `string?` keeps the null (its contract already tells the caller to expect it). The
        // directive matters: the harness compiles with the nullable context off, where every reference type read gets the
        // guard and `?` is only a warning-suppressing annotation.
        var result = GeneratorHarness.Run("#nullable enable\n" + GeneratorHarness.ServerHub(
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)]
            int Count(string text);

            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)]
            int MaybeCount(string? maybe);
            """,
            hubBody: """
                     private partial Task<int> Count_Implementation(string text) => Task.FromResult(text.Length);

                     private partial Task<int> MaybeCount_Implementation(string? maybe) => Task.FromResult(maybe?.Length ?? -1);
                     """));

        Assert.Contains("text = __rd.ReadString() ?? string.Empty;", result.GeneratedSource);
        Assert.Contains("maybe = __rd.ReadString()!;", result.GeneratedSource);
        Assert.DoesNotContain("maybe = __rd.ReadString() ?? string.Empty;", result.GeneratedSource);
    }

    [Fact]
    public void String_return_read_normalizes_peer_null_unless_the_contract_is_nullable()
    {
        // The return path is peer-supplied too: __ReadReturn_* runs on the caller and decodes the response payload the peer
        // wrote, so a non-nullable `string` return takes the same rule as a parameter (an explicitly nullable `string?`
        // keeps the null). The documented behavior used to say the opposite for returns, which let a peer null through.
        var result = GeneratorHarness.Run("#nullable enable\n" + GeneratorHarness.ClientHub(
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)]
            string Name();

            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 8)]
            string? MaybeName();
            """));

        Assert.Contains("__result = __rd.ReadString() ?? string.Empty;", result.GeneratedSource);
        Assert.Contains("__result = __rd.ReadString()!;", result.GeneratedSource);
    }

    // ── Diagnostics ───────────────────────────────────────────────────────────

    [Fact]
    public void DRPCGEN001_when_hub_is_not_partial()
    {
        string source = GeneratorHarness.ClientHub(AddContract).Replace("public partial class TestClientHub", "public class TestClientHub");
        var result = GeneratorHarness.Run(source);

        Assert.True(result.HasDiagnostic("DRPCGEN001"));
        Assert.Empty(result.GeneratedSource);
    }

    [Fact]
    public void DRPCGEN002_when_inheriting_hubbase_directly()
    {
        string source = GeneratorHarness.ClientHub(AddContract).Replace(
            "ClientHub<ITestServerProcedures, ITestClientProcedures>",
            "global::DRPC.Shared.Network.HubBase<ITestServerProcedures, ITestClientProcedures>");
        var result = GeneratorHarness.Run(source);

        Assert.True(result.HasDiagnostic("DRPCGEN002"));
    }

    [Fact]
    public void DRPCGEN003_when_parameter_type_is_unsupported()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Bad(System.Collections.Generic.Dictionary<string,int> map);"));

        Diagnostic_AssertIds(result, "DRPCGEN003");
    }

    [Fact]
    public void DRPCGEN003_when_contract_returns_task()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] global::System.Threading.Tasks.Task<int> Bad();"));

        Diagnostic_AssertIds(result, "DRPCGEN003");
        Assert.Contains("plain return type", result.WithId("DRPCGEN003").Single().GetMessage());
    }

    [Fact]
    public void DRPCGEN003_when_methods_are_overloaded()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Same(int a);
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2)] int Same(string a);
            """));

        Diagnostic_AssertIds(result, "DRPCGEN003");
    }

    [Fact]
    public void Implicit_method_id_is_a_stable_name_hash()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered)] int Implicit();"));

        // Same identifier always yields the same value — pins that this is not string.GetHashCode (process-random).
        Assert.DoesNotContain("RequestRPC(0,", result.GeneratedSource);
        Assert.Contains($"RequestRPC({NameHash("global::ITestServerProcedures.Implicit()")}, __payload", result.GeneratedSource);
    }

    [Fact]
    public void Implicit_method_ids_do_not_shift_when_declaration_order_changes()
    {
        var ab = GeneratorHarness.Run(GeneratorHarness.ClientHub("[RemoteProcedure] int A();\n[RemoteProcedure] int B();"));
        var ba = GeneratorHarness.Run(GeneratorHarness.ClientHub("[RemoteProcedure] int B();\n[RemoteProcedure] int A();"));

        int a = NameHash("global::ITestServerProcedures.A()");
        int b = NameHash("global::ITestServerProcedures.B()");

        foreach (string source in new[] { ab.GeneratedSource, ba.GeneratedSource })
        {
            Assert.Contains($"RequestRPC({a}, __payload", source);
            Assert.Contains($"RequestRPC({b}, __payload", source);
        }

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void DRPCGEN005_when_method_ids_duplicate()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int A();
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int B();
            """));

        Diagnostic_AssertIds(result, "DRPCGEN005");
        Assert.DoesNotContain("RegisterRpcHandlers", result.GeneratedSource);
    }

    [Fact]
    public void DRPCGEN006_when_oneway_returns_value()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1, OneWay = true)] int Bad();"));

        Diagnostic_AssertIds(result, "DRPCGEN006");
    }

    [Fact]
    public void OneWay_stubs_consult_the_receiver_filter_before_they_build_the_payload()
    {
        var oneWay = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableUnordered, 5, OneWay = true)] void Note(string text);"));

        Assert.Contains("if (!ShouldSendToPeer(\"Note\"))", oneWay.GeneratedSource);

        // Payload first would make a rejected broadcast allocate; the gate has to come before it.
        int gate = oneWay.GeneratedSource.IndexOf("if (!ShouldSendToPeer(", StringComparison.Ordinal);
        Assert.True(gate >= 0);
        Assert.True(oneWay.GeneratedSource.IndexOf("__WriteParams_", gate, StringComparison.Ordinal) > gate);

        // Round trips never gate: a dropped request would strand the awaiting caller.
        var roundtrip = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 6)] int Ping();"));
        Assert.DoesNotContain("ShouldSendToPeer", roundtrip.GeneratedSource);
    }

    [Fact]
    public void Generated_hub_compiles_with_user_implementations()
    {
        // The MessageProtocol generator is not running here, so no message types are used.
        // (DTO roundtrips are verified with the real generator by the RUDP loopback in DRPC.E2E.Tests.)
        string source = GeneratorHarness.ClientHub(
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 3)] int Add(int value1, int value2);
            [RemoteProcedure(RpcDeliveryMode.Sequenced, 4)] string Greet(string name);
            [RemoteProcedure(RpcDeliveryMode.ReliableUnordered, 5, OneWay = true)] void Note(string text);
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 6)] float[] History(int count, float? last);
            """,
            """
            [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 0)] int ClientSide(int value);
            """,
            "private partial Task<int> ClientSide_Implementation(int value) => Task.FromResult(value);");

        var result = GeneratorHarness.Run(source);

        Assert.Empty(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Validation_emits_gate_and_partial_declaration()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 3, Validation = true)] int Add(int value1, int value2);",
            hubBody: """
                private partial Task<bool> Add_Validate(int value1, int value2) => Task.FromResult(true);
                private partial Task<int> Add_Implementation(int value1, int value2) => Task.FromResult(value1 + value2);
                """));

        // The gate precedes the implementation call, followed by a partial declaration that fails compilation when unimplemented (fail-closed).
        Assert.Contains("if (!await Add_Validate(value1, value2).ConfigureAwait(false))", result.GeneratedSource);
        Assert.Contains("throw new global::DRPC.Shared.RpcValidationFailedException(\"Add\");", result.GeneratedSource);
        Assert.Contains("private partial global::System.Threading.Tasks.Task<bool> Add_Validate(global::System.Int32 value1, global::System.Int32 value2);", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Validation_without_user_validate_partial_fails_to_compile()
    {
        // Without the implementation, the partial declaration disappears from compilation and the call site fails to compile (fail-closed).
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 3, Validation = true)] int Add(int value1, int value2);",
            hubBody: "private partial Task<int> Add_Implementation(int value1, int value2) => Task.FromResult(value1 + value2);"));

        Assert.NotEmpty(result.CompileErrors());
    }

    [Fact]
    public void Validation_absent_emits_no_validate()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(AddContract,
            hubBody: "private partial Task<int> Add_Implementation(int value1, int value2) => Task.FromResult(value1 + value2);"));

        Assert.DoesNotContain("_Validate", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    static void Diagnostic_AssertIds(GeneratorHarness.GeneratorResult result, string id)
    {
        Assert.Contains(id, result.Diagnostics.Select(static d => d.Id));
        // A hub halted by a diagnostic leaves no stubs behind — RegisterRpcHandlers exists only on the full-emit path,
        // never in the skeleton emitted after a validation failure.
        Assert.DoesNotContain("RegisterRpcHandlers", result.GeneratedSource);
    }
    [Fact]
    public void Per_call_timeout_is_emitted_into_request_calls()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 9, TimeoutMs = 1500)] int Slow();"));

        Assert.Contains(
            "RequestRPC(9, __payload, global::DRPC.RpcDeliveryMode.ReliableOrdered, global::System.TimeSpan.FromMilliseconds(1500), cancellationToken)",
            result.GeneratedSource);
        Assert.False(result.HasDiagnostic("DRPCGEN010"));
        Assert.False(result.HasDiagnostic("DRPCGEN011"));
    }

    [Fact]
    public void Omitted_timeout_keeps_call_shape_byte_identical()
    {
        // With TimeoutMs omitted (-1), nothing is injected into the call arguments — generated text for existing consumers stays byte-identical.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(AddContract));

        Assert.Contains("RequestRPC(3, __payload, global::DRPC.RpcDeliveryMode.ReliableOrdered, cancellationToken)",
            result.GeneratedSource);
        Assert.DoesNotContain("TimeSpan.FromMilliseconds", result.GeneratedSource);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-7)]
    public void Invalid_timeout_value_is_rejected(int timeoutMs)
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            $"[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2, TimeoutMs = {timeoutMs})] int Bad();"));

        Assert.True(result.HasDiagnostic("DRPCGEN010"));
    }

    [Fact]
    public void Timeout_on_one_way_warns_but_still_generates()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 4, OneWay = true, TimeoutMs = 100)] void N();"));

        Assert.True(result.HasDiagnostic("DRPCGEN011"));
        Assert.Contains("await SendRPC(4, __payload, global::DRPC.RpcDeliveryMode.ReliableOrdered)", result.GeneratedSource);
    }

    [Fact]
    public void DRPCGEN003_fires_in_declaration_assembly_without_hub()
    {
        // Type validation runs on declarations even without a hub — so contract-only assemblies are caught on their own builds too.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Shared.Interface;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(0)]
                int Join(Untagged player);
            }

            public class Untagged { public int Id { get; set; } }
            """);

        Diagnostic_AssertIds(result, "DRPCGEN003");
        // The diagnostic points at the method declaration — not a location-less bare CSC error.
        Assert.True(result.WithId("DRPCGEN003").Single().Location.IsInSource);
        Assert.Contains("Join", result.WithId("DRPCGEN003").Single().GetMessage());
    }

    [Fact]
    public void DRPCGEN003_when_type_implements_message_serializable_without_attribute()
    {
        // Strict rule: implementing IMessageSerializable<T> alone is not enough — the [Message] marker attribute is required.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Shared.Interface;
            using MessageProtocol.Serialize;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(0)]
                void Send(ManualMessage message);
            }

            public class ManualMessage : IMessageSerializable<ManualMessage>
            {
            }
            """);

        Diagnostic_AssertIds(result, "DRPCGEN003");
    }

    [Fact]
    public void validation_failure_emits_skeleton_so_no_CS0759_wall()
    {
        // On validation failure, a skeleton containing only the defining declaration is emitted so the user's partial implementation is not orphaned.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Join(Untagged player);",
            hubBody: """
                private partial global::System.Threading.Tasks.Task<int> Join_Implementation(Untagged player)
                    => global::System.Threading.Tasks.Task.FromResult(0);
                """) + """

            public class Untagged { public int Id { get; set; } }
            """);

        Diagnostic_AssertIds(result, "DRPCGEN003");
        // Skeleton: the defining declaration the user implementation attaches to exists.
        Assert.Contains("Join_Implementation", result.GeneratedSource);
        // No follow-on compile errors (no CS0759 wall) — DRPCGEN003 is the only error.
        Assert.Empty(result.CompileErrors());
    }

    // ── Non-DRPC candidates, multi-hub assemblies, inherited contracts ─────────

    [Fact]
    public void Non_drpc_class_with_hub_like_base_reports_no_diagnostic()
    {
        // The candidate filter is syntactic ("the base list mentions Hub"), so a class deriving from its own Hub base
        // or implementing an IHubEvents interface reaches the generator. Neither is a DRPC hub: no diagnostic at all
        // (an unrelated build must not fail with DRPCGEN001), and no source is emitted.
        var result = GeneratorHarness.Run("""
            using DRPC;

            public class Hub { }

            public class ChatHub : Hub
            {
            }

            public interface IHubEvents { }

            public class LobbyClient : IHubEvents
            {
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.HintNames);
    }

    [Fact]
    public void Same_hub_name_in_two_namespaces_yields_two_sources_with_distinct_hint_names()
    {
        // Hint names used to be the simple name only: the second AddSource threw and the user saw CS8785 instead of code.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Client.Network;
            using DRPC.Shared.Interface;

            namespace Client
            {
                public interface IServerProcedures : IServerProcedureDeclarations
                {
                    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Ping();
                }

                public interface IClientProcedures : IClientProcedureDeclarations { }

                public partial class GameHub : ClientHub<IServerProcedures, IClientProcedures> { }
            }

            namespace Server
            {
                public interface IServerProcedures : IServerProcedureDeclarations
                {
                    [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Ping();
                }

                public interface IClientProcedures : IClientProcedureDeclarations { }

                public partial class GameHub : ClientHub<IServerProcedures, IClientProcedures> { }
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.HintNames.Length);
        Assert.Equal(2, result.HintNames.Distinct().Count());
        Assert.Contains("Client.GameHub.g.cs", result.HintNames);
        Assert.Contains("Server.GameHub.g.cs", result.HintNames);
    }

    [Fact]
    public void Inherited_contract_methods_are_generated_once()
    {
        // A contract that inherits another contract used to drop the inherited [RemoteProcedure] methods silently and
        // emit an empty hub (the implementation was then blocked with CS0759). The whole interface closure counts.
        // The same signature is also visible through two paths (IBase and IRight) — it must be registered once.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Server.Network;
            using DRPC.Shared.Interface;
            using System.Threading.Tasks;

            public interface IBaseServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Inherited();
            }

            public interface ILeftProcedures : IBaseServerProcedures { }

            public interface IRightProcedures : IBaseServerProcedures
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] new int Inherited();
            }

            public interface IDerivedProcedures : ILeftProcedures, IRightProcedures
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2)] int Own();
            }

            public interface IClientProcedures : IClientProcedureDeclarations { }

            public partial class TestServerHub : ServerHub<IDerivedProcedures, IClientProcedures>
            {
                private partial Task<int> Inherited_Implementation() => Task.FromResult(1);

                private partial Task<int> Own_Implementation() => Task.FromResult(2);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("private partial global::System.Threading.Tasks.Task<global::System.Int32> Inherited_Implementation();", result.GeneratedSource);
        Assert.Contains("__actions.Add(1, Inherited_Requested);", result.GeneratedSource);
        Assert.Contains("__actions.Add(2, Own_Requested);", result.GeneratedSource);
        Assert.Equal(2, CountTokens(result.GeneratedSource, "__actions.Add("));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Duplicate_method_id_across_inherited_contracts_still_reports_DRPCGEN005()
    {
        // The signature dedupe must not hide the id check: two different methods (different signatures) sharing one
        // MethodId are still a contract error, even when one of them is inherited.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Client.Network;
            using DRPC.Shared.Interface;

            public interface IBaseServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Inherited();
            }

            public interface IDerivedServerProcedures : IBaseServerProcedures
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 7)] int Own();
            }

            public interface IClientProcedures : IClientProcedureDeclarations { }

            public partial class TestClientHub : ClientHub<IDerivedServerProcedures, IClientProcedures> { }
            """);

        Diagnostic_AssertIds(result, "DRPCGEN005");
    }

    [Fact]
    public void Internal_hub_is_generated_as_internal()
    {
        // The generated partial fixed `public`, so an internal hub failed with CS0262 (conflicting accessibility).
        string source = GeneratorHarness.ClientHub(AddContract)
            .Replace("public partial class TestClientHub", "internal partial class TestClientHub");
        var result = GeneratorHarness.Run(source);

        Assert.Empty(result.Diagnostics);
        Assert.Contains("internal partial class TestClientHub", result.GeneratedSource);
        Assert.DoesNotContain("public partial class TestClientHub", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void DRPCGEN013_when_explicit_method_id_is_negative()
    {
        // -2 (and anything else below -1) used to fall back to the name hash silently, so the wire id the user wrote
        // was never the id in use. Only an explicit argument can be below -1: the constructor default is -1 (auto).
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, -2)] int Bad();"));

        Diagnostic_AssertIds(result, "DRPCGEN013");
        Diagnostic diagnostic = result.WithId("DRPCGEN013").Single();
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("methodId must be -1 (auto) or a non-negative id; got -2.", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("[RemoteProcedure]")]
    [InlineData("[RemoteProcedure(RpcDeliveryMode.ReliableOrdered)]")]
    [InlineData("[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, -1)]")]
    [InlineData("[RemoteProcedure(methodId: -1)]")]
    [InlineData("[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 0)]")]
    [InlineData("[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 424242)]")]
    public void Valid_method_ids_report_no_DRPCGEN013(string attribute)
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub($"{attribute} int Ok();"));

        Assert.False(result.HasDiagnostic("DRPCGEN013"));
        Assert.DoesNotContain(result.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Nested_hub_is_rejected_with_a_named_diagnostic()
    {
        // The generated partial is emitted at namespace scope, so a nested hub could never be completed — the user
        // used to see CS0534/CS0759 on the implementation instead. DRPCGEN014 names the real cause.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Client.Network;
            using DRPC.Shared.Interface;

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Ping();
            }

            public interface ITestClientProcedures : IClientProcedureDeclarations { }

            public static class Outer
            {
                public partial class InnerHub : ClientHub<ITestServerProcedures, ITestClientProcedures> { }
            }
            """);

        Diagnostic_AssertIds(result, "DRPCGEN014");
        Diagnostic diagnostic = result.WithId("DRPCGEN014").Single();
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("InnerHub", diagnostic.GetMessage());
        Assert.Contains("Outer", diagnostic.GetMessage());
        Assert.Empty(result.HintNames);
    }

    [Fact]
    public void Signature_redeclared_with_a_different_method_id_reports_a_conflict()
    {
        // The dedupe key is signature + resolved MethodId, so a derived contract that re-declares the same signature
        // with ANOTHER explicit id survives as a second entry and trips the identity checks. Dropping it silently would
        // leave the wire id to AllInterfaces enumeration order.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Client.Network;
            using DRPC.Shared.Interface;

            public interface IBaseProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 1)] int Foo();
            }

            public interface ITestServerProcedures : IBaseProcedures
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 2)] new int Foo();
            }

            public interface ITestClientProcedures : IClientProcedureDeclarations { }

            public partial class TestClientHub : ClientHub<ITestServerProcedures, ITestClientProcedures> { }
            """);

        Assert.Contains(result.Diagnostics, static d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(result.Diagnostics, static d => d.Id is "DRPCGEN003" or "DRPCGEN005");
    }

    // ── Incremental pipeline: behavior in unrelated projects and unrelated attribute names ─────────

    [Fact]
    public void Compilation_without_drpc_reference_reports_nothing_and_generates_nothing()
    {
        // Projects that do not reference DRPC still feed the generator: a *Hub base list, an attributed method and an
        // {Method}Async call site reach it syntactically. It must stay silent instead of analysing them, and it must not
        // throw (a generator exception would surface here as CS8785).
        var result = GeneratorHarness.Run("""
            using System.Threading.Tasks;

            public interface IServer
            {
                [RemoteProcedure] int Ping();
            }

            public partial class TestHub : ClientHub<IServer>
            {
            }

            public static class Caller
            {
                public static Task<int> Call(TestHub hub) => hub.PingAsync();
            }
            """, GeneratorHarness.ReferencesWithoutDrpc);

        Assert.Empty(result.Diagnostics);
        Assert.Empty(result.HintNames);
    }

    [Fact]
    public void Unrelated_attributes_named_remote_procedure_are_not_validated()
    {
        // The declaration pipeline judges the resolved attribute, not its name: [Obsolete("RemoteProcedure")] and an
        // unrelated Legacy.RemoteProcedure must not be validated — a DRPCGEN003 on them would be a false positive. The
        // payload type is unsupported on purpose, so only the real [RemoteProcedure] method may report.
        var result = GeneratorHarness.Run("""
            using System;
            using DRPC;
            using DRPC.Shared.Interface;

            public class Untagged { public int Id { get; set; } }

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [RemoteProcedure(0)] int Join(Untagged player);

                [Obsolete("RemoteProcedure")] void Legacy(Untagged player);

                [Legacy.RemoteProcedure] void Other(Untagged player);
            }

            namespace Legacy
            {
                public sealed class RemoteProcedureAttribute : Attribute { }
            }
            """);

        // Only the real [RemoteProcedure] method is validated.
        Diagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DRPCGEN003", diagnostic.Id);
        Assert.Contains("Join", diagnostic.GetMessage());
    }

    [Fact]
    public void Aliased_remote_procedure_attribute_is_still_validated()
    {
        // A syntax prefilter keyed on the attribute NAME would drop this candidate, because the source spells the
        // attribute [Rpc] while its name lives in the using alias — the DRPCGEN003 for the unsupported payload would
        // then vanish silently. Pins that candidate selection is symbol-based (this is why a name prefilter was
        // rejected when the generator cost was reduced).
        var result = GeneratorHarness.Run("""
            using System;
            using DRPC;
            using DRPC.Shared.Interface;
            using Rpc = DRPC.RemoteProcedure;

            public class UntaggedAlias { public int Id { get; set; } }

            public interface ITestServerProcedures : IServerProcedureDeclarations
            {
                [Rpc(0)] int Aliased(UntaggedAlias player);
            }
            """);

        Diagnostic diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("DRPCGEN003", diagnostic.Id);
        Assert.Contains("Aliased", diagnostic.GetMessage());
    }

    [Fact]
    public void Shared_contract_emits_payload_helpers_once()
    {
        // One interface on both sides of the hub (ServerHub<T, T>, or a contract pair sharing a base contract) is reached
        // twice from the contract closure. The payload helpers are named after (interface FQN, method name) only, so they
        // used to be emitted once per side and the generated partial failed with CS0111.
        var result = GeneratorHarness.Run("""
            using DRPC;
            using DRPC.Client.Network;
            using DRPC.Shared.Interface;
            using System.Threading.Tasks;

            public interface ISharedProcedures : IServerProcedureDeclarations, IClientProcedureDeclarations
            {
                [RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 21)] int Echo(int value);
            }

            public partial class SharedHub : ClientHub<ISharedProcedures, ISharedProcedures>
            {
                private partial Task<int> Echo_Implementation(int value) => Task.FromResult(value);
            }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(1, CountTokens(result.GeneratedSource, "static byte[] __WriteParams_ISharedProcedures_Echo("));
        Assert.Equal(1, CountTokens(result.GeneratedSource, "static byte[] __WriteReturn_ISharedProcedures_Echo("));
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Stream_method_emits_a_download_enumerable_and_an_element_payload_pair()
    {
        // F07a: an IAsyncEnumerable<T> return means "server→client download stream". The stub is not a Task, and the
        // payload helpers describe the element, not the enumerable (which is not a wire type).
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 31)] IAsyncEnumerable<int> Count(int count);"));

        Assert.Empty(result.Diagnostics);
        Assert.Contains(" CountAsync(global::System.Int32 count", result.GeneratedSource);
        Assert.Contains("OpenDownloadStreamAsync<", result.GeneratedSource);
        Assert.Contains("(31, __payload, __ReadElement_", result.GeneratedSource);
        Assert.Contains("__WriteElement_", result.GeneratedSource);
        Assert.Contains("__ReadElement_", result.GeneratedSource);
        Assert.DoesNotContain("__WriteReturn_ITestServerProcedures_Count(", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Stream_method_is_served_by_a_stream_handler_instead_of_a_call_action()
    {
        // A stream method must not land in __actions: that table answers one call with one byte[], and its handler
        // signature cannot carry an element sequence.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 32)] IAsyncEnumerable<int> Count(int count);",
            hubBody: """
                private partial async IAsyncEnumerable<int> Count_Implementation(int count)
                {
                    for (int i = 0; i < count; i++)
                    {
                        yield return i;
                    }

                    await Task.CompletedTask;
                }
                """));

        Assert.Empty(result.Diagnostics);
        Assert.Contains("__streams.Add(32, Count_Streamed)", result.GeneratedSource);
        Assert.Contains("PublishStreamHandlers(__streams)", result.GeneratedSource);
        Assert.DoesNotContain("__actions.Add(32", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void DRPCGEN015_when_a_stream_method_is_generic()
    {
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 34)] IAsyncEnumerable<T> Count<T>(int count) where T : struct;"));

        Diagnostic_AssertIds(result, "DRPCGEN015");
        Assert.Contains("be generic", result.WithId("DRPCGEN015").Single().GetMessage());
    }

    [Fact]
    public void Upload_method_emits_a_task_stub_and_an_element_payload_pair()
    {
        // F07b: an IAsyncEnumerable<T> parameter means "client→server upload stream". The stub stays a Task — the
        // elements are the argument's stream, and the method's return payload is still the answer.
        var result = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 35)] int Sum(IAsyncEnumerable<int> values, int scale);"));

        Assert.Empty(result.Diagnostics);
        Assert.Contains(" SumAsync(global::System.Collections.Generic.IAsyncEnumerable<", result.GeneratedSource);
        Assert.Contains("SendUploadStreamAsync<global::System.Int32>(35, __payload, values,", result.GeneratedSource);
        Assert.Contains("__WriteElement_", result.GeneratedSource);
        Assert.Contains("__ReadElement_", result.GeneratedSource);
        Assert.Contains("__WriteReturn_ITestServerProcedures_Sum(", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void Upload_method_is_served_by_an_upload_handler_instead_of_a_call_action()
    {
        // The upload handler receives raw element frames, so it cannot live in __actions (one byte[] in, one out) and it
        // is not a download handler either — a separate table is what keeps the two directions apart.
        var result = GeneratorHarness.Run(GeneratorHarness.ServerHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 36)] int Sum(IAsyncEnumerable<int> values);",
            hubBody: """
                private partial async Task<int> Sum_Implementation(IAsyncEnumerable<int> values)
                {
                    int total = 0;
                    await foreach (int value in values)
                    {
                        total += value;
                    }

                    return total;
                }
                """));

        Assert.Empty(result.Diagnostics);
        Assert.Contains("__uploads.Add(36, Sum_Uploaded)", result.GeneratedSource);
        Assert.Contains("PublishUploadHandlers(__uploads)", result.GeneratedSource);
        Assert.Contains("ReadUploadElementsAsync<", result.GeneratedSource);
        Assert.DoesNotContain("__actions.Add(36", result.GeneratedSource);
        Assert.DoesNotContain("__streams.Add", result.GeneratedSource);
        Assert.Empty(result.CompileErrors());
    }

    [Fact]
    public void DRPCGEN016_rejects_upload_stream_shapes()
    {
        // An upload answers with the method's return payload, so every shape that hides or duplicates that answer is
        // refused at generation time instead of half-working at run time.
        var oneWay = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableUnordered, 37, OneWay = true)] void N(IAsyncEnumerable<int> values);"));
        Diagnostic_AssertIds(oneWay, "DRPCGEN016");
        Assert.Contains("be one-way", oneWay.WithId("DRPCGEN016").Single().GetMessage());

        var validation = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 38, Validation = true)] int N(IAsyncEnumerable<int> values);"));
        Diagnostic_AssertIds(validation, "DRPCGEN016");
        Assert.Contains("enable Validation", validation.WithId("DRPCGEN016").Single().GetMessage());

        var two = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 39)] int N(IAsyncEnumerable<int> a, IAsyncEnumerable<int> b);"));
        Diagnostic_AssertIds(two, "DRPCGEN016");
        Assert.Contains("more than one", two.WithId("DRPCGEN016").Single().GetMessage());

        var both = GeneratorHarness.Run(GeneratorHarness.ClientHub(
            "[RemoteProcedure(RpcDeliveryMode.ReliableOrdered, 40)] IAsyncEnumerable<int> N(IAsyncEnumerable<int> values);"));
        Diagnostic_AssertIds(both, "DRPCGEN016");
        Assert.Contains("receive and return a stream", both.WithId("DRPCGEN016").Single().GetMessage());
    }

    static int CountTokens(string source, string token) => source.Split(token).Length - 1;
}

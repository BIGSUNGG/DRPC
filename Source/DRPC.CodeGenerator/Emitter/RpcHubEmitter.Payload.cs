using System.Linq;
using System.Text;
using DRPC.CodeGenerator.Metadata;

namespace DRPC.CodeGenerator.Emitter;

/// <summary>
/// Payload helper rendering. Concatenates parameters and return values through
/// MessageBufferWriter/Reader.
/// </summary>
internal static partial class RpcHubEmitter
{
    const string BufferCreate = "global::MessageProtocol.Serialize.MessageBufferWriter.Create(64)";
    const string ReaderCtor = "new global::MessageProtocol.Serialize.MessageBufferReader(__data)";

    /// <summary>Inline payload write at the call site. Emits an empty array when there are no parameters.</summary>
    static void EmitPayloadWrite(StringBuilder sb, string indent, MethodMetadata method, string arguments, string target)
    {
        if (method.PayloadParameters.Length == 0)
        {
            sb.AppendLine($"{indent}byte[] {target} = global::System.Array.Empty<byte>();");
            return;
        }

        sb.AppendLine($"{indent}byte[] {target} = {WriteParams(method)}({arguments});");
    }

    /// <summary>Payload helpers for one method (parameter write/read, return write/read).</summary>
    static void EmitPayloadHelpers(StringBuilder sb, MethodMetadata method, string indent)
    {
        if (method.PayloadParameters.Length > 0)
        {
            sb.AppendLine($"{indent}static byte[] {WriteParams(method)}({method.PayloadParameterDeclarationList()})");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __buf = {BufferCreate};");
            sb.AppendLine($"{indent}    try");
            sb.AppendLine($"{indent}    {{");
            for (int i = 0; i < method.PayloadParameters.Length; i++)
            {
                RpcPayload.EmitWrite(sb, indent + "        ", method.PayloadParameters[i].Type, method.PayloadParameters[i].Name,
                    method.References, depth: i + 1);
            }

            sb.AppendLine($"{indent}        return __buf.ToArray();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}    finally");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}        __buf.Dispose();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}}}");
            sb.AppendLine();

            sb.AppendLine($"{indent}static void {ReadParams(method)}(byte[] __data, {OutParameters(method)})");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __rd = {ReaderCtor};");
            foreach (var parameter in method.PayloadParameters)
            {
                sb.AppendLine($"{indent}    {parameter.Name} = {DefaultLiteral(parameter.Type)};");
            }

            for (int i = 0; i < method.PayloadParameters.Length; i++)
            {
                RpcPayload.EmitRead(sb, indent + "    ", method.PayloadParameters[i].Type, method.PayloadParameters[i].Name,
                    declare: false, method.References, depth: i + 1);
            }

            sb.AppendLine($"{indent}}}");
            sb.AppendLine();
        }

        if (method.IsStream || method.IsUploadStream)
        {
            // F07a/F07b: a stream has no single value for its enumerable — the ELEMENT is the wire type, encoded exactly as
            // a return value would be, so an element and a task-returning method's value share one codec.
            Microsoft.CodeAnalysis.ITypeSymbol element = method.IsStream ? method.StreamElementType! : method.UploadStreamElementType!;
            string elementType = element.ToDisplayString(RpcPayload.Qualified);
            sb.AppendLine($"{indent}static byte[] {WriteElement(method)}({elementType} __value)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __buf = {BufferCreate};");
            sb.AppendLine($"{indent}    try");
            sb.AppendLine($"{indent}    {{");
            RpcPayload.EmitWrite(sb, indent + "        ", element, "__value", method.References, depth: 1);
            sb.AppendLine($"{indent}        return __buf.ToArray();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}    finally");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}        __buf.Dispose();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}}}");
            sb.AppendLine();

            sb.AppendLine($"{indent}static {elementType} {ReadElement(method)}(byte[] __data)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __rd = {ReaderCtor};");
            RpcPayload.EmitRead(sb, indent + "    ", element, "__result", declare: true, method.References, depth: 1, peerSupplied: true);
            sb.AppendLine($"{indent}    return __result;");
            sb.AppendLine($"{indent}}}");
            sb.AppendLine();

            if (method.IsStream)
            {
                // A download stream has no return payload to encode — the elements are the whole answer.
                return;
            }
        }

        if (!method.IsVoidReturn)
        {
            string returnType = method.ReturnTypeDisplay;
            sb.AppendLine($"{indent}static byte[] {WriteReturn(method)}({returnType} __value)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __buf = {BufferCreate};");
            sb.AppendLine($"{indent}    try");
            sb.AppendLine($"{indent}    {{");
            RpcPayload.EmitWrite(sb, indent + "        ", method.ReturnType, "__value", method.References, depth: 1);
            sb.AppendLine($"{indent}        return __buf.ToArray();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}    finally");
            sb.AppendLine($"{indent}    {{");
            sb.AppendLine($"{indent}        __buf.Dispose();");
            sb.AppendLine($"{indent}    }}");
            sb.AppendLine($"{indent}}}");
            sb.AppendLine();

            sb.AppendLine($"{indent}static {returnType} {ReadReturn(method)}(byte[] __data)");
            sb.AppendLine($"{indent}{{");
            sb.AppendLine($"{indent}    var __rd = {ReaderCtor};");
            // Caller side of __ReadReturn: __data is the peer's response payload, so a non-nullable string return is
            // normalized exactly like a parameter (peerSupplied stays true).
            RpcPayload.EmitRead(sb, indent + "    ", method.ReturnType, "__result", declare: true, method.References, depth: 1, peerSupplied: true);
            sb.AppendLine($"{indent}    return __result;");
            sb.AppendLine($"{indent}}}");
            sb.AppendLine();
        }
    }

    static string OutParameters(MethodMetadata method) => string.Join(", ", method.PayloadParameters.Select(p =>
        $"out {p.Type.ToDisplayString(RpcPayload.Qualified)} {p.Name}"));

    static string DefaultLiteral(Microsoft.CodeAnalysis.ITypeSymbol type)
        => type.IsReferenceType ? "default!" : "default";
}

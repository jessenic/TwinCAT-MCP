using System.Reflection;
using System.Runtime.InteropServices;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace TwinCatMcp.Server;

/// <summary>
/// Returns a tool's exception message to the client. Without this the MCP SDK answers every failure with
/// only "An error occurred invoking '&lt;tool&gt;'." — the agent (and the user) can't tell a wrong argument
/// from an ambiguous name or a COM error. Cancellation and protocol errors pass through unchanged.
/// </summary>
internal static class ToolErrorFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Create(McpRequestHandler<CallToolRequestParams, CallToolResult> next)
        => async (context, cancellationToken) =>
        {
            try
            {
                return await next(context, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not McpProtocolException)
            {
                return new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = Describe(context.Params?.Name, ex) }],
                };
            }
        };

    internal static string Describe(string? tool, Exception ex)
    {
        var root = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
        var kind = root switch
        {
            ArgumentException => "Invalid argument",
            COMException com => $"COM error 0x{com.HResult:X8}",
            _ => root.GetType().Name,
        };
        return $"Error in '{tool}': {kind}: {root.Message}";
    }
}

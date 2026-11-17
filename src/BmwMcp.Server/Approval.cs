using System.Text.Json;
using BmwMcp.Core;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BmwMcp.Server;

/// <summary>
/// Gets the user's yes for a write. Preferred: MCP elicitation, where the client (Claude Code) shows the
/// question to the user directly, so Claude cannot answer it. Fallback: a one-time token the user has to approve in chat.
/// </summary>
public static class Approval
{
    public enum Answer { Approved, Declined, NotSupported }

    public static async Task<Answer> AskAsync(McpServer server, SafetySettings s, string message, CancellationToken ct)
    {
        if (!s.UseElicitation || server.ClientCapabilities?.Elicitation is null) return Answer.NotSupported;
        try
        {
            var result = await server.ElicitAsync(new ElicitRequestParams
            {
                Message = message,
                RequestedSchema = new ElicitRequestParams.RequestSchema
                {
                    Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                    {
                        ["approve"] = new ElicitRequestParams.BooleanSchema
                        {
                            Title = "Approve this write to the car",
                            Description = "Tick to allow it. Leave unticked or decline to cancel.",
                            Default = false,
                        },
                    },
                    Required = ["approve"],
                },
            }, ct);
            if (!result.IsAccepted || result.Content is null) return Answer.Declined;
            return result.Content.TryGetValue("approve", out var v) && v.ValueKind == JsonValueKind.True ? Answer.Approved : Answer.Declined;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Client advertised elicitation but failed; fall back to the token path.
            return Answer.NotSupported;
        }
    }
}

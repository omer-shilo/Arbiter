using System.Text;
using Arbiter.Protocol;

namespace Arbiter.Routing;

/// <summary>
/// Shared chars/4 estimate for a whole chat request: message text, tool-call arguments,
/// and tool schemas. Every consumer (routing, escalation, FinOps fallback) uses this
/// definition so token estimates do not drift between features.
/// </summary>
public static class RequestTokenEstimator
{
    public static int Estimate(ChatCompletionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var builder = new StringBuilder();
        if (request.Messages is not null)
        {
            foreach (var message in request.Messages)
            {
                if (message.Content is { } content)
                {
                    builder.Append(content.ExtractText()).Append('\n');
                }

                if (message.ToolCalls is not null)
                {
                    foreach (var call in message.ToolCalls)
                    {
                        builder.Append(call.Function?.Name).Append('\n')
                            .Append(call.Function?.Arguments).Append('\n');
                    }
                }
            }
        }

        if (request.Tools is not null)
        {
            foreach (var tool in request.Tools)
            {
                builder.Append(tool.Function.Name).Append('\n')
                    .Append(tool.Function.Description).Append('\n');
                if (tool.Function.Parameters is { } parameters)
                {
                    builder.Append(parameters.GetRawText()).Append('\n');
                }
            }
        }

        return TokenEstimator.Estimate(builder.ToString());
    }
}

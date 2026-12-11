using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;

namespace Otomo.Runtime.Context;

/// <summary>
/// Token budget estimates (spec 06 §5.5): <c>o200k_base</c> for every model (close enough for budgeting) plus 4 tokens of
/// overhead per message.
/// </summary>
public static class TokenEstimator
{
    public const int MessageOverhead = 4;

    /// <summary>A rough flat cost for an image part.</summary>
    public const int ImageTokens = 1000;

    private static readonly Lazy<Tokenizer> Tokenizer = new(() => TiktokenTokenizer.CreateForEncoding("o200k_base"));

    public static int Count(string? text) => string.IsNullOrEmpty(text) ? 0 : Tokenizer.Value.CountTokens(text);

    public static int Count(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var total = 0;
        foreach (var message in messages)
        {
            total += MessageOverhead;
            foreach (var content in message.Contents)
            {
                total += content switch
                {
                    TextContent text => Count(text.Text),
                    FunctionCallContent call => Count(call.Name) + Count(JsonSerializer.Serialize(call.Arguments)),
                    FunctionResultContent result => Count(result.Result?.ToString()),
                    DataContent => ImageTokens,
                    _ => 0,
                };
            }
        }
        return total;
    }

    public static int Count(IEnumerable<AITool> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return tools.Sum(t => Count(t.Name) + Count(t.Description) + (t is AIFunctionDeclaration f ? Count(f.JsonSchema.GetRawText()) : 0));
    }
}

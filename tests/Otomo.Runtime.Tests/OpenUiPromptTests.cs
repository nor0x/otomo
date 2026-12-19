using Otomo.Runtime.Context;
using Shouldly;

namespace Otomo.Runtime.Tests;

/// <summary>OU-02: the generated "Interactive UI" section (spec 27 §5.2) is embedded and stays within its budget.</summary>
public sealed class OpenUiPromptTests
{
    /// <summary>The section rides on every request of an agent with <c>Ui.Inline</c>, so its size is capped.</summary>
    public const int MaxTokens = 6000;

    [Fact]
    public void Prompt_is_embedded_and_within_budget()
    {
        var prompt = PromptTexts.Get("openui.md");

        prompt.ShouldContain("```openui");
        TokenEstimator.Count(prompt).ShouldBeLessThanOrEqualTo(MaxTokens);
    }
}

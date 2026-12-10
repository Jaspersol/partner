using Partner.Core.Agent.Skills;

namespace Partner.Core.Tests.Agent.Skills;

public sealed class LoadSkillToolTests
{
    [Fact]
    public async Task InvokeAsync_ReturnsInstructionsForEnabledSkill()
    {
        var skill = new SkillDefinition
        {
            SkillId = "partner-config",
            Name = "Partner configuration",
            Description = "Explain the app configuration.",
            Directory = Path.Combine(Path.GetTempPath(), "partner-config"),
            Instructions = "Read runtime.json before explaining settings.",
        };
        var registry = new InMemorySkillRegistry();
        registry.Reload([skill]);

        var result = await new LoadSkillTool(registry).InvokeAsync("{\"skill_id\":\"partner-config\"}");

        Assert.True(result.Ok);
        Assert.Equal(skill.Instructions, result.Content);
    }

    [Fact]
    public async Task InvokeAsync_DoesNotReturnDisabledOrUnknownSkill()
    {
        var registry = new InMemorySkillRegistry();
        registry.Reload([]);

        var result = await new LoadSkillTool(registry).InvokeAsync("{\"skill_id\":\"partner-config\"}");

        Assert.False(result.Ok);
        Assert.Contains("No enabled skill", result.Content);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"skill_id\":\"\"}")]
    public async Task InvokeAsync_RejectsMalformedOrEmptyArguments(string arguments)
    {
        var result = await new LoadSkillTool(new InMemorySkillRegistry()).InvokeAsync(arguments);

        Assert.False(result.Ok);
    }
}

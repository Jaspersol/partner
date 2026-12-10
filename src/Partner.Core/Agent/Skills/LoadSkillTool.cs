using System.Text.Json;
using Partner.Core.Agent.Tools;

namespace Partner.Core.Agent.Skills;

/// <summary>Returns the instructions for a skill already present in the current registry.</summary>
public sealed class LoadSkillTool(ISkillRegistry registry) : ITool
{
    public const string ToolName = "load_skill";

    public ToolSpec Spec { get; } = new(
        ToolName,
        "Load the full instructions for an available skill by its skill ID before following it.",
        """
        {
          "type": "object",
          "properties": {
            "skill_id": { "type": "string", "description": "The skill ID from the available skills list." }
          },
          "required": ["skill_id"],
          "additionalProperties": false
        }
        """);

    public Task<ToolResult> InvokeAsync(string argumentsJson, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("skill_id", out var skillIdValue)
                || skillIdValue.ValueKind != JsonValueKind.String)
            {
                return Task.FromResult(new ToolResult(false, "skill_id must be a string."));
            }

            var skillId = skillIdValue.GetString();
            if (string.IsNullOrWhiteSpace(skillId))
            {
                return Task.FromResult(new ToolResult(false, "skill_id must not be empty."));
            }

            var skill = registry.Find(skillId);
            return Task.FromResult(skill is null
                ? new ToolResult(false, $"No enabled skill has ID '{skillId}'.")
                : new ToolResult(true, skill.Instructions));
        }
        catch (JsonException)
        {
            return Task.FromResult(new ToolResult(false, "Arguments must be valid JSON."));
        }
    }
}

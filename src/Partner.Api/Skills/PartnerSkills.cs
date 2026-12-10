using Partner.Core.Agent.Skills;

namespace Partner.Api.Skills;

internal static class PartnerSkills
{
    public const string ConfigId = "partner-config";
    private const string ResourceName = "Partner.Api.Skills.partner-config";
    private static readonly SkillLoader Loader = new();
    private static readonly Lazy<SkillDefinition> Config = new(ReadConfigSkill);

    public static SkillDefinition ConfigSkill => Config.Value;

    public static SkillLoadResult Load(string workspace)
    {
        var loaded = Loader.Load(workspace);
        var skills = loaded.Skills.Any(candidate => candidate.SkillId == ConfigId)
            ? loaded.Skills
            : loaded.Skills.Append(Config.Value).OrderBy(skill => skill.SkillId, StringComparer.Ordinal).ToArray();
        return loaded with { Skills = skills };
    }

    public static bool IsBundled(SkillDefinition skill) => ReferenceEquals(skill, Config.Value);

    private static SkillDefinition ReadConfigSkill()
    {
        using var stream = typeof(PartnerSkills).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing skill resource {ResourceName}.");
        using var reader = new StreamReader(stream);
        var warnings = new List<string>();
        var skill = Loader.Parse(ConfigId, AppContext.BaseDirectory, ResourceName, reader.ReadToEnd(), warnings)
            ?? throw new InvalidOperationException(string.Join("\n", warnings));
        return skill;
    }
}
